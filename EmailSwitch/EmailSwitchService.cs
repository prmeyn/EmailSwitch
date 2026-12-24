using EmailSwitch.Common;
using EmailSwitch.Common.DTOs;
using EmailSwitch.Database;
using EmailSwitch.Database.DTOs;
using EmailSwitch.EmailTemplates.DTOs;
using EmailSwitch.Services.SendGrid;
using HumanLanguages;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using MongoDbTokenManager;
using SMSwitch.Common.DTOs;

namespace EmailSwitch
{
	public sealed class EmailSwitchService
	{
		private readonly EmailSwitchInitializer _emailSwitchInitializer;
		private readonly EmailSwitchGeneralInitializer _emailSwitchGeneralInitializer;
		private readonly IServiceProvider _serviceProvider;
		private readonly EmailSwitchDbService _emailSwitchDbService;
		private readonly AbstractTokenService _tokenService;
		private readonly ILogger<EmailSwitchService> _logger;

		public EmailSwitchService(
			EmailSwitchInitializer emailSwitchInitializer,
			EmailSwitchGeneralInitializer emailSwitchGeneralInitializer,
			IServiceProvider serviceProvider,
			EmailSwitchDbService emailSwitchDbService,
			AbstractTokenService tokenService,
			ILogger<EmailSwitchService> logger
			)
		{
			_emailSwitchInitializer = emailSwitchInitializer;
			_emailSwitchGeneralInitializer = emailSwitchGeneralInitializer;
			_serviceProvider = serviceProvider;
			_emailSwitchDbService = emailSwitchDbService;
			_tokenService = tokenService;
			_logger = logger;
		}

		/// <summary>
		/// Reported on every response, successful or not. A caller sizes its code input off this, and
		/// a failed send used to hand back zero - SendGridService already went out of its way to
		/// populate it on its own failure paths, so the ones here were simply inconsistent.
		/// </summary>
		private EmailSwitchResponseSendOTP FailedSend(DateTimeOffset? expiry = null) =>
			new()
			{
				IsSent = false,
				OtpLength = _emailSwitchGeneralInitializer.EmailSwitchGeneralSettings.OtpLength,
				ExpiryDateTimeOffset = expiry ?? default
			};

		/// <summary>
		/// Resolved per provider rather than injected, so a provider whose configuration is absent is
		/// never constructed - that is what lets a DevConsole-only setup run without SendGrid
		/// credentials. Adding a provider is a registration change in ServiceCollectionExtensions,
		/// not an edit here.
		/// </summary>
		private IServiceEmails ProviderFor(EmailProvider emailProvider) =>
			_serviceProvider.GetRequiredKeyedService<IServiceEmails>(emailProvider);

		public async Task<EmailSwitchResponseSendOTP> SendOTP(EmailIdentifier email, MobileNumber[] verifiedMobileNumbers, EmailIdentifier[] verifiedEmails, HashSet<LanguageIsoCode> preferredLanguageIsoCodeList, UserAgent userAgent)
		{
			EmailSwitchResponseSendOTP? responseSendOTP = null;
			EmailSwitchSession? session = null;
			try
			{
				session = await _emailSwitchDbService.GetOrCreateAndGetLatestSession(email, verifiedMobileNumbers, verifiedEmails, preferredLanguageIsoCodeList, userAgent);

				// Without a session there is no templated email to send, so bail out rather than
				// relying on the catch below to mop up a NullReferenceException further in.
				if (session is null)
				{
					_logger.LogWarning("No session to send an OTP to {Email} with", email.ForLog());
					return FailedSend();
				}

				// Only a null queue means "not started yet". An empty one means this session has
				// spent its send budget and must not be silently refilled.
				if (session.EmailProvidersQueue is null)
				{
					await _emailSwitchDbService.StartSendBudget(session.SessionId, BuildProviderQueue(_emailSwitchInitializer.EmailControls));
				}
				else if (session.EmailProvidersQueue.Count == 0 && session.SentAttempts.Count > 0)
				{
					_logger.LogWarning("Send budget already spent for {Email} with SessionId: {SessionId}; not sending again.", email.ForLog(), session.SessionId);
					return FailedSend(session.ExpiryTimeUTC);
				}

				// Null when parallel requests have spent the budget since the session was read, or have
				// taken every slot and are still sending. Their email is this caller's too.
				var sendOTPEmail = await _emailSwitchDbService.GetRenderedEmail(session);
				responseSendOTP = (sendOTPEmail is null ? null : await SpendBudget(email, session, sendOTPEmail))
					?? await OutcomeOfParallelSends(session);

				// The session owns the deadline, and the caller needs it to show a countdown. Without
				// this the property went back as default(DateTimeOffset) on every successful send.
				if (responseSendOTP is not null)
				{
					responseSendOTP.ExpiryDateTimeOffset = session.ExpiryTimeUTC;
				}

				if (responseSendOTP == null || !responseSendOTP.IsSent)
				{
					_logger.LogCritical("Unable to send OTP to {Email} with SessionId: {SessionId}", email.ForLog(), session.SessionId);
				}
			}
			catch (Exception exception)
			{
				_logger.LogCritical(exception.ForLog(), "Unable to send OTP to {Email} with SessionId: {SessionId}", email.ForLog(), session?.SessionId);
			}
			return responseSendOTP ?? FailedSend(session?.ExpiryTimeUTC);
		}

		/// <summary>
		/// Spends slots of the session's budget until one provider accepts or none is left, recording
		/// each attempt as it is made. Shared by the initial send and by the delivery-failover resend so
		/// there is exactly one place that knows how a slot is spent. Null when there was no slot to spend.
		/// </summary>
		private async Task<EmailSwitchResponseSendOTP?> SpendBudget(EmailIdentifier email, EmailSwitchSession session, EmailContent sendOTPEmail)
		{
			EmailSwitchResponseSendOTP? responseSendOTP = null;

			// Every attempt spends one slot, success included, so a caller cannot mail the same address
			// indefinitely by resending. Only a failure falls through to the next provider.
			while (responseSendOTP?.IsSent != true
				&& await _emailSwitchDbService.TryClaimSendSlot(session.SessionId) is { } emailProvider)
			{
				responseSendOTP = await ProviderFor(emailProvider).SendOTP(email, sendOTPEmail);

				try
				{
					await _emailSwitchDbService.RegisterSendAttempt(session.SessionId, new AttemptDetailsSendOTP(
						DateTime.UtcNow,
						emailProvider,
						responseSendOTP.IsSent,
						responseSendOTP.ProviderMessageId));
				}
				catch (Exception exception)
				{
					// Contained separately, and deliberately does not change IsSent: if the email went out,
					// reporting otherwise would invite the caller to resend and mail the recipient twice.
					// What is lost is the audit record; the slot itself was spent before the send.
					_logger.LogCritical(exception.ForLog(), "Tried to send the OTP to {Email} but could not record it against SessionId: {SessionId}.", email.ForLog(), session.SessionId);
				}
			}

			return responseSendOTP;
		}

		/// <summary>As long as a caller is held waiting for someone else's send.</summary>
		private static readonly TimeSpan _parallelSendWait = TimeSpan.FromSeconds(15);

		/// <summary>
		/// What to tell a caller who found every slot taken by requests that arrived with it: whether one
		/// of them got the code out. Answering "not sent" while the code is on its way would have the user
		/// start over for nothing.
		/// </summary>
		private async Task<EmailSwitchResponseSendOTP?> OutcomeOfParallelSends(EmailSwitchSession asRead)
		{
			// At least one: a budget read as empty with nothing recorded yet is a last slot still sending.
			var slotsAsRead = Math.Max(1, asRead.EmailProvidersQueue?.Count ?? BuildProviderQueue(_emailSwitchInitializer.EmailControls).Count);
			var deadline = DateTime.UtcNow.Add(_parallelSendWait);

			while (await _emailSwitchDbService.GetSession(asRead.SessionId) is { } session)
			{
				var sinceRead = session.SentAttempts.Skip(asRead.SentAttempts.Count).ToList();

				if (sinceRead.Any(attempt => attempt.SentSuccessfully))
				{
					return new EmailSwitchResponseSendOTP()
					{
						IsSent = true,
						OtpLength = _emailSwitchGeneralInitializer.EmailSwitchGeneralSettings.OtpLength
					};
				}

				if (sinceRead.Count >= slotsAsRead || DateTime.UtcNow >= deadline)
				{
					break;
				}

				await Task.Delay(TimeSpan.FromMilliseconds(250));
			}

			return null;
		}

		/// <summary>
		/// Sends an existing session's already-rendered email through the next provider in its budget,
		/// after a delivery event reported that a previously accepted message will never arrive.
		///
		/// Deliberately reuses the stored body rather than rendering a new one: the recipient must get
		/// the <em>same</em> code. A new code would leave two live in their inbox with no way to tell
		/// which the session will accept, and the token behind the session has not changed anyway.
		///
		/// Returns whether a provider accepted the resend.
		/// </summary>
		internal async Task<bool> ResendThroughNextProvider(EmailSwitchSession session)
		{
			if (await _emailSwitchDbService.GetRenderedEmail(session) is not { } sendOTPEmail)
			{
				// Retired when the budget was spent or the code used, so a parallel request got here first.
				_logger.LogWarning(
					"Delivery failure reported for SessionId: {SessionId} but no rendered email is left to resend.",
					session.SessionId);

				return false;
			}

			return (await SpendBudget(session.EmailId, session, sendOTPEmail))?.IsSent == true;
		}

		/// <summary>
		/// One slot per provider per round-robin attempt. This queue is the cap on how many emails a
		/// single session can send: it is built once when the session starts, and every send attempt
		/// spends a slot. Internal so the budget can be tested without a datastore.
		/// </summary>
		internal static Queue<EmailProvider> BuildProviderQueue(EmailControls emailControls)
		{
			var emailProvidersQueue = new Queue<EmailProvider>();

			for (int i = 0; i < emailControls.MaxRoundRobinAttempts; i++)
			{
				foreach (EmailProvider emailProvider in emailControls.Priority)
				{
					emailProvidersQueue.Enqueue(emailProvider);
				}
			}

			return emailProvidersQueue;
		}

		public async Task<EmailSwitchResponseVerifyOTP> VerifyOTP(EmailIdentifier email, string OTP)
		{
			bool verified = false;

			// GetLatestSession filters out sessions that have expired or exhausted their verification
			// attempts, so a null session means there is no live OTP to check against and the caller
			// needs to request a new code.
			bool expired = true;

			try
			{
				var session = await _emailSwitchDbService.GetLatestSession(email);

				if (session is null)
				{
					_logger.LogInformation("Session not found: Unable to verify OTP for {Email}", email.ForLog());
				}
				else
				{
					// GetLatestSession only discovers which session to guess against; the value it
					// returns is already stale by the time it arrives. The slot is claimed server side
					// instead, before the guess is checked, so concurrent guesses cannot all pass a cap
					// that none of them has yet been counted against.
					var reserved = await _emailSwitchDbService.TryReserveVerificationAttempt(
						session.SessionId,
						_emailSwitchInitializer.EmailControls.MaximumFailedAttemptsToVerify);

					if (reserved is null)
					{
						// Out of attempts, or the session was verified or expired between the two
						// reads. Either way there is nothing left to guess against, so the token is
						// never touched.
						_logger.LogInformation("No verification attempt left: Unable to verify OTP for {Email} with SessionId: {SessionId}", email.ForLog(), session.SessionId);
					}
					else
					{
						expired = false;

						// Marking the session is what makes a code work only once: of two concurrent
						// requests holding the same correct one, the server lets a single one mark it. The
						// token goes afterwards. Using the token up first meant that a server stopping in
						// between left a live session whose code was gone, and every resend repeated it.
						if (await _tokenService.Validate(session.SessionId, token: OTP))
						{
							verified = await _emailSwitchDbService.RegisterSuccessfulVerification(session.SessionId);
							if (verified)
							{
								await DiscardToken(session.SessionId);
							}
						}
						else
						{
							// Audit only - the attempt itself was already claimed above. Kept as an
							// atomic $push so parallel failures are each recorded.
							await _emailSwitchDbService.RegisterFailedVerificationAttempt(session.SessionId);
						}
					}
				}
			}
			catch (Exception exception)
			{
				// A stored token written by an older MongoDbTokenManager cannot be deserialized by
				// the current one, which surfaces here as a FormatException. Report a failed
				// verification rather than letting it escape to the caller as a server error.
				//
				// verified is only ever true once the session has been marked, which nothing after it can
				// undo. If marking it failed, the code is still there and can be entered again.
				_logger.LogCritical(exception.ForLog(), "Unable to verify OTP for {Email}", email.ForLog());

				// Reported as expired whenever the guess could not actually be checked. A token
				// written by MongoDbTokenManager 10.0.0 can never be read by the current one, so
				// leaving this false told the caller "that code is not correct" and invited them to
				// retype it forever. Asking for a new code is the one thing that does work.
				if (!verified)
				{
					expired = true;
				}
			}

			return new EmailSwitchResponseVerifyOTP()
			{
				Verified = verified,
				Expired = !verified && expired
			};
		}

		/// <summary>
		/// Tidying only: the session is marked verified, so the token cannot be used again, and it expires
		/// by itself. Failing to delete it must not take a verification back.
		/// </summary>
		private async Task DiscardToken(string sessionId)
		{
			try
			{
				await _tokenService.Consume(sessionId);
			}
			catch (Exception exception)
			{
				_logger.LogWarning(exception.ForLog(), "Verified SessionId: {SessionId} but could not delete its token; it will expire by itself.", sessionId);
			}
		}
	}
}
