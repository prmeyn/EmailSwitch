using EmailSwitch.Common;
using EmailSwitch.Common.DTOs;
using EmailSwitch.Common.Logo;
using EmailSwitch.Database.DTOs;
using EmailSwitch.EmailTemplates.DTOs;
using HumanLanguages;
using Microsoft.Extensions.Logging;
using MongoDB.Bson;
using MongoDB.Driver;
using MongoDbService;
using MongoDbTokenManager;
using SMSwitch.Common.DTOs;
using uSignIn.CommonSettings.Settings;

namespace EmailSwitch.Database
{
	public sealed class EmailSwitchDbService
	{
		private readonly IMongoCollection<EmailSwitchSession> _emailSwitchSessionCollection;
		private readonly IMongoCollection<EmailSwitchRenderedEmail> _renderedEmailCollection;
		private readonly EmailSwitchInitializer _emailSwitchInitializer;
		private readonly AbstractTokenService _tokenService;
		private readonly EmailSwitchGeneralInitializer _emailSwitchGeneralInitializer;
		private readonly SettingsService _settingsService;
		private readonly ILogger<EmailSwitchDbService> _logger;
		/// <summary>
		/// GetOrCreateAndGetLatestSession keeps at most one live session per address, so this only
		/// has to be large enough to cover stale rows that have not yet aged out of the filter.
		/// </summary>
		private const int MaximumCandidateSessions = 16;

		private const int IndexOptionsConflictErrorCode = 85;
		private const int IndexKeySpecsConflictErrorCode = 86;

		private readonly BackgroundIndexes _indexes;

		public EmailSwitchDbService(
			MongoService mongoService,
			EmailSwitchInitializer emailSwitchInitializer,
			AbstractTokenService tokenService,
			EmailSwitchGeneralInitializer emailSwitchGeneralInitializer,
			SettingsService settingsService,
			ILogger<EmailSwitchDbService> logger)
		{
			_emailSwitchSessionCollection = mongoService.Database.GetCollection<EmailSwitchSession>(nameof(EmailSwitchSession), new MongoCollectionSettings() { ReadConcern = ReadConcern.Majority, WriteConcern = WriteConcern.WMajority });
			_renderedEmailCollection = mongoService.Database.GetCollection<EmailSwitchRenderedEmail>(nameof(EmailSwitchRenderedEmail), new MongoCollectionSettings() { ReadConcern = ReadConcern.Majority, WriteConcern = WriteConcern.WMajority });

			_emailSwitchInitializer = emailSwitchInitializer;
			_tokenService = tokenService;
			_emailSwitchGeneralInitializer = emailSwitchGeneralInitializer;
			_settingsService = settingsService;
			_logger = logger;
			_indexes = new BackgroundIndexes(
				CreateIndexes,
				exception => _logger.LogWarning(exception.ForLog(), "Unable to ensure the indexes on {Collection}; until they exist queries scan the collection, parallel requests can open two sessions, and expired emails are not removed.", nameof(EmailSwitchSession)));
		}

		/// <summary>Completes when the current attempt to create the indexes has ended.</summary>
		internal Task IndexesSettled => _indexes.Ensure();

		/// <summary>
		/// Creates every index, started by the first query and shared by all callers. Only opening a
		/// session waits for it, because the unique index is what keeps parallel requests from opening
		/// two; everything else is slower without its index, not wrong.
		///
		/// Each is tried even when another fails, so one that MongoDB refuses does not cost the rest.
		/// </summary>
		private async Task CreateIndexes()
		{
			var failures = new List<Exception>();

			foreach (var create in new Func<Task>[]
			{
				// Sparse, so it only covers sessions currently holding the claim. That is what makes
				// creation atomic without penalising the ones that have handed it back.
				() => _emailSwitchSessionCollection.Indexes.CreateOneAsync(new CreateIndexModel<EmailSwitchSession>(
					Builders<EmailSwitchSession>.IndexKeys.Ascending(session => session.LiveClaimKey),
					new CreateIndexOptions { Unique = true, Sparse = true })),

				// Without it cleartext codes outlive their session.
				() => _renderedEmailCollection.Indexes.CreateOneAsync(new CreateIndexModel<EmailSwitchRenderedEmail>(
					Builders<EmailSwitchRenderedEmail>.IndexKeys.Ascending(email => email.ExpiresAtUTC),
					new CreateIndexOptions { ExpireAfter = TimeSpan.Zero })),

				// Compound, matching GetLatestSession: equality on EmailId then descending
				// ExpiryTimeUTC, which serves both the range predicate and the sort. Left unnamed so
				// MongoDB auto-names it and recreating an existing index is a no-op.
				() => _emailSwitchSessionCollection.Indexes.CreateOneAsync(new CreateIndexModel<EmailSwitchSession>(
					Builders<EmailSwitchSession>.IndexKeys
						.Ascending(session => session.EmailId)
						.Descending(session => session.ExpiryTimeUTC))),

				// Sparse: only attempts that actually recorded a provider id are worth indexing, and
				// every attempt written before that field existed has none. Single-field, but on a
				// different key from ExpiryTimeUTC, so FindRetentionIndexName - which requires both
				// ElementCount == 1 and the ExpiryTimeUTC key - cannot mistake it for the TTL index.
				() => _emailSwitchSessionCollection.Indexes.CreateOneAsync(new CreateIndexModel<EmailSwitchSession>(
					Builders<EmailSwitchSession>.IndexKeys.Ascending(ProviderMessageIdPath),
					new CreateIndexOptions { Sparse = true })),

				EnsureRetentionIndex
			})
			{
				try
				{
					await create();
				}
				catch (MongoCommandException exception)
				{
					// Refused by the server. Anything else - it cannot be reached - would only repeat.
					failures.Add(exception);
				}
			}

			if (failures.Count > 0)
			{
				throw new AggregateException(failures);
			}
		}

		/// <summary>
		/// Creates the TTL index that reaps sessions <c>SessionRetentionDays</c> after they expire.
		/// Sessions hold the verified address, so keeping them forever is a storage-limitation problem
		/// as much as a disk one; a retention of zero or less is honoured as an explicit choice to
		/// keep them and simply creates no index.
		///
		/// Separate from the lookup index because a TTL index cannot be compound. Left unnamed so the
		/// server derives ExpiryTimeUTC_1 - requesting the same key pattern under a different name is
		/// itself a conflict later.
		/// </summary>
		private async Task EnsureRetentionIndex()
		{
			var sessionRetentionDays = _emailSwitchInitializer.EmailControls.SessionRetentionDays;

			if (sessionRetentionDays <= 0)
			{
				// Not merely "create nothing". On a collection that already carries the TTL index,
				// returning here left it in place, so sessions went on being reaped on the old
				// schedule while the configuration - and the README - said to keep them forever.
				await DropRetentionIndex();
				return;
			}

			var indexModel = new CreateIndexModel<EmailSwitchSession>(
				Builders<EmailSwitchSession>.IndexKeys.Ascending(session => session.ExpiryTimeUTC),
				new CreateIndexOptions { ExpireAfter = TimeSpan.FromDays(sessionRetentionDays) });

			try
			{
				await _emailSwitchSessionCollection.Indexes.CreateOneAsync(indexModel);
			}
			catch (MongoCommandException exception) when (exception.Code is IndexOptionsConflictErrorCode or IndexKeySpecsConflictErrorCode)
			{
				// The index exists with a different expireAfterSeconds. MongoDB refuses to recreate
				// it, so amend it in place - otherwise changing SessionRetentionDays, which the README
				// documents doing, would throw on every call.
				await AmendRetentionOnExistingIndex(sessionRetentionDays);
			}
		}

		/// <summary>
		/// The name of the existing single-field ExpiryTimeUTC index, or null if there is not one.
		/// Both collMod and dropIndex address an index by name and fail on a name that is not there,
		/// so neither can assume the server-derived ExpiryTimeUTC_1.
		///
		/// The single-key requirement is the point of this method. The compound lookup index also
		/// contains ExpiryTimeUTC, so a matcher that forgot <c>ElementCount == 1</c> would hand back
		/// the index every read depends on - and its callers would then either put an expiry on it or
		/// drop it outright.
		/// </summary>
		private async Task<string?> FindRetentionIndexName()
		{
			using var cursor = await _emailSwitchSessionCollection.Indexes.ListAsync();
			var indexes = await cursor.ToListAsync();

			var existing = indexes.FirstOrDefault(index =>
				index.TryGetValue("key", out var key)
				&& key is BsonDocument keyDocument
				&& keyDocument.ElementCount == 1
				&& keyDocument.Contains(nameof(EmailSwitchSession.ExpiryTimeUTC)));

			return existing is not null && existing.TryGetValue("name", out var name) ? name.AsString : null;
		}

		/// <summary>
		/// Removes the TTL index so sessions stop being reaped, which is what a retention of zero or
		/// less asks for. A no-op when there is no such index, so a collection that never had one is
		/// left alone.
		/// </summary>
		private async Task DropRetentionIndex()
		{
			var indexName = await FindRetentionIndexName();

			if (indexName is null)
			{
				return;
			}

			await _emailSwitchSessionCollection.Indexes.DropOneAsync(indexName);

			_logger.LogInformation(
				"Session retention is disabled, so the {IndexName} TTL index on {Collection} was dropped; sessions are now kept indefinitely.",
				indexName,
				nameof(EmailSwitchSession));
		}

		/// <summary>
		/// Amends the expiry on the existing index in place. MongoDB refuses to recreate an index with
		/// different options, so changing the setting - which the README documents doing - would
		/// otherwise throw on every call.
		/// </summary>
		private async Task AmendRetentionOnExistingIndex(int sessionRetentionDays)
		{
			var indexName = await FindRetentionIndexName();

			if (indexName is null)
			{
				// Nothing single-field on ExpiryTimeUTC to amend, so the conflict was about something
				// else. Leave the collection alone rather than inventing an index.
				_logger.LogWarning("Unable to apply a session retention of {SessionRetentionDays} days: no single-field {Field} index was found to amend.", sessionRetentionDays, nameof(EmailSwitchSession.ExpiryTimeUTC));
				return;
			}

			await _emailSwitchSessionCollection.Database.RunCommandAsync<BsonDocument>(new BsonDocument
			{
				{ "collMod", _emailSwitchSessionCollection.CollectionNamespace.CollectionName },
				{ "index", new BsonDocument
					{
						{ "name", indexName },
						{ "expireAfterSeconds", TimeSpan.FromDays(sessionRetentionDays).TotalSeconds }
					}
				}
			});
		}

		internal async Task<EmailSwitchSession?> GetOrCreateAndGetLatestSession(EmailIdentifier emailPendingVerification, MobileNumber[] verifiedMobileNumbers, EmailIdentifier[] verifiedEmails, HashSet<LanguageIsoCode> preferredLanguageIsoCodeList, UserAgent userAgent)
		{
			var latestSession = await GetLatestSession(emailPendingVerification);
			if (latestSession != null)
			{
				return latestSession;
			}

			// Nothing live was found, so a predecessor may still be holding the claim for this
			// address. Hand it back before trying to take it, or a user whose session merely timed
			// out could never open another one.
			await ReleaseStaleClaim(emailPendingVerification.ToString(), _emailSwitchInitializer.EmailControls.MaximumFailedAttemptsToVerify);

			if (!await IsUnderSessionLimit(emailPendingVerification))
			{
				_logger.LogWarning("Not opening a session for {Email}: it has opened the maximum of {MaximumUnverifiedSessionsPerHour} in an hour without verifying one.", emailPendingVerification.ForLog(), _emailSwitchInitializer.EmailControls.MaximumUnverifiedSessionsPerHour);
				return null;
			}

			// The unique index has to be there before the insert below can rely on it.
			await _indexes.Ensure();

			// The session id is needed to mint the token and to build the logo URL, so it is settled
			// before the session itself is constructed.
			var sessionId = Guid.NewGuid().ToString();
			var startTimeUTC = DateTime.UtcNow;
			var sessionTimeoutInSeconds = _emailSwitchInitializer.EmailControls.SessionTimeoutInSeconds;

			var generatedCode = await _tokenService.Generate(
								logId: typeof(EmailSwitchDbService).FullName ?? nameof(EmailSwitchDbService),
								id: sessionId,
								validityInSeconds: sessionTimeoutInSeconds,
								numberOfDigits: _emailSwitchGeneralInitializer.EmailSwitchGeneralSettings.OtpLength);

			var expiryTimeUTC = startTimeUTC.AddSeconds(sessionTimeoutInSeconds);

			latestSession = new EmailSwitchSession()
			{
				SessionId = sessionId,
				EmailId = emailPendingVerification.ToString(),
				LiveClaimKey = emailPendingVerification.ToString(),
				StartTimeUTC = startTimeUTC,
				ExpiryTimeUTC = expiryTimeUTC
			};

			// Before the session, so a live session always has an email to send. If the insert below loses
			// or never happens, this ages out unused, exactly as the token does.
			await _renderedEmailCollection.InsertOneAsync(new EmailSwitchRenderedEmail()
			{
				SessionId = sessionId,
				ExpiresAtUTC = expiryTimeUTC,
				Content = EmailTemplates.TemplateCreator.CreateSendOTPEmail(
					emailPendingVerification: emailPendingVerification,
					verifiedMobileNumbers: verifiedMobileNumbers,
					verifiedEmails: verifiedEmails,
					preferredLanguageIsoCodeList: preferredLanguageIsoCodeList,
					userAgent: userAgent,
					generatedCode: generatedCode,
					// Shown to the reader a little short of the real deadline, so a code is not
					// advertised as valid in the seconds while it is expiring.
					expiryDateTimeOffset: startTimeUTC.AddSeconds(sessionTimeoutInSeconds - 10),
					signatureLogoUri: new Uri(_settingsService.BaseUri, EmailSignatureLogoEndpoint.EmailSignatureLogoRelativeUrl(sessionId)))
			});

			try
			{
				await _emailSwitchSessionCollection.InsertOneAsync(latestSession);
			}
			catch (MongoWriteException exception) when (exception.WriteError?.Category == ServerErrorCategory.DuplicateKey)
			{
				// Another request opened the live session for this address between our lookup and our
				// insert, and the unique claim index arbitrated. Theirs stands; ours was never
				// emailed, and the token minted for it is never handed out and ages out on its own.
				// Without this both callers would send a different code to the same inbox, and only
				// one of the two would verify.
				_logger.LogInformation("A concurrent request already opened the live session for {Email}; reusing it rather than sending a second code.", emailPendingVerification.ForLog());

				return await GetLatestSession(emailPendingVerification);
			}

			return latestSession;
		}

		/// <summary>
		/// Whether this address may open another session. The attempt limit is per session, so without
		/// this a guesser asks for a new code and gets a fresh set of guesses. Sessions whose code never
		/// went out are left out, so a provider outage does not lock out everyone who retried during it.
		/// </summary>
		private async Task<bool> IsUnderSessionLimit(EmailIdentifier email)
		{
			var maximum = _emailSwitchInitializer.EmailControls.MaximumUnverifiedSessionsPerHour;
			if (maximum <= 0)
			{
				return true;
			}

			var filter = Builders<EmailSwitchSession>.Filter;
			var opened = await _emailSwitchSessionCollection.CountDocumentsAsync(
				filter.And(
					Filter(email),
					filter.Eq(session => session.SuccessfullyVerifiedTimestampUTC, null),
					filter.Gt(session => session.StartTimeUTC, DateTime.UtcNow.AddHours(-1)),
					filter.Or(
						filter.ElemMatch(session => session.SentAttempts, attempt => attempt.SentSuccessfully),
						filter.Gt(session => session.VerificationAttemptsCount, 0))),
				new CountOptions { Limit = maximum });

			return opened < maximum;
		}

		/// <summary>
		/// Hands back the live-session claim from a session that can no longer be used - verified,
		/// timed out, or out of verification attempts.
		///
		/// The conditions mirror exactly what <see cref="GetLatestSession"/> will and will not return.
		/// That equivalence is the point: releasing a claim must never resurrect a session the reader
		/// would have refused, and must never withhold a session the caller could already have had.
		/// </summary>
		private async Task ReleaseStaleClaim(string emailId, byte maximumFailedAttemptsToVerify)
		{
			await _emailSwitchSessionCollection.UpdateManyAsync(
				Builders<EmailSwitchSession>.Filter.And(
					Builders<EmailSwitchSession>.Filter.Eq(session => session.LiveClaimKey, emailId),
					Builders<EmailSwitchSession>.Filter.Or(
						Builders<EmailSwitchSession>.Filter.Ne(session => session.SuccessfullyVerifiedTimestampUTC, null),
						Builders<EmailSwitchSession>.Filter.Lte(session => session.ExpiryTimeUTC, DateTime.UtcNow),
						AttemptsExhausted(maximumFailedAttemptsToVerify))),
				Builders<EmailSwitchSession>.Update.Unset(session => session.LiveClaimKey));
		}

		/// <summary>
		/// Sessions with no verification attempt left. The complement of the condition
		/// <see cref="TryReserveVerificationAttempt"/> claims against, expressed the same two ways so
		/// that sessions written before <see cref="EmailSwitchSession.VerificationAttemptsCount"/>
		/// existed are judged by their audit list instead.
		/// </summary>
		private static FilterDefinition<EmailSwitchSession> AttemptsExhausted(byte maximumFailedAttemptsToVerify) =>
			maximumFailedAttemptsToVerify == 0
				// Nothing may be attempted at all, so every session is exhausted by definition - and
				// the array index below has no meaningful form for it.
				? Builders<EmailSwitchSession>.Filter.Empty
				: Builders<EmailSwitchSession>.Filter.Or(
					Builders<EmailSwitchSession>.Filter.Gte(session => session.VerificationAttemptsCount, maximumFailedAttemptsToVerify),
					Builders<EmailSwitchSession>.Filter.Exists(
						$"{nameof(EmailSwitchSession.FailedVerificationAttemptsUTC)}.{maximumFailedAttemptsToVerify - 1}",
						true));

		internal async Task<EmailSwitchSession?> GetLatestSession(EmailIdentifier emailPendingVerification)
		{
			_ = _indexes.Ensure();

			// Storing the timestamps as plain BSON dates lets the server apply the expiry and
			// already-verified rules and do the sort, so at most a handful of documents come back.
			// The two remaining conditions in HasNotExpired count array members, which is awkward to
			// express as a filter and pointless against a set this small, so they stay in memory.
			var candidates = await _emailSwitchSessionCollection
				.Find(Builders<EmailSwitchSession>.Filter.And(
					Filter(emailPendingVerification),
					Builders<EmailSwitchSession>.Filter.Eq(session => session.SuccessfullyVerifiedTimestampUTC, null),
					Builders<EmailSwitchSession>.Filter.Gt(session => session.ExpiryTimeUTC, DateTime.UtcNow)))
				.SortByDescending(session => session.ExpiryTimeUTC)
				.Limit(MaximumCandidateSessions)
				.ToListAsync();

			return candidates.FirstOrDefault(session => session.HasNotExpired(_emailSwitchInitializer.EmailControls.MaximumFailedAttemptsToVerify));
		}

		private FilterDefinition<EmailSwitchSession> Filter(string sessionId) => Builders<EmailSwitchSession>.Filter.Eq(t => t.SessionId, sessionId);
		private FilterDefinition<EmailSwitchSession> Filter(EmailIdentifier emailPendingVerification) => Builders<EmailSwitchSession>.Filter.Eq(t => t.EmailId, emailPendingVerification.ToString());

		/// <summary>
		/// Gives a session its send budget, unless a parallel request already has. Null means not started
		/// and empty means spent, so only null is ever filled.
		/// </summary>
		internal Task StartSendBudget(string sessionId, Queue<EmailProvider> budget) =>
			_emailSwitchSessionCollection.UpdateOneAsync(
				Builders<EmailSwitchSession>.Filter.And(
					Filter(sessionId),
					Builders<EmailSwitchSession>.Filter.Eq(session => session.EmailProvidersQueue, null)),
				Builders<EmailSwitchSession>.Update.Set(session => session.EmailProvidersQueue, budget));

		/// <summary>
		/// Takes the next slot out of the send budget and returns the provider it is for, or null when
		/// none is left or the session is finished.
		///
		/// Taken before the send, in one server-side operation. Reading the budget, sending, and writing
		/// back what was left let parallel requests all send on the same slot. A server that stops in
		/// between costs a slot, which is the safe way round for a limit.
		/// </summary>
		internal async Task<EmailProvider?> TryClaimSendSlot(string sessionId)
		{
			var before = await _emailSwitchSessionCollection.FindOneAndUpdateAsync(
				Builders<EmailSwitchSession>.Filter.And(
					Filter(sessionId),
					Builders<EmailSwitchSession>.Filter.Eq(session => session.SuccessfullyVerifiedTimestampUTC, null),
					Builders<EmailSwitchSession>.Filter.Gt(session => session.ExpiryTimeUTC, DateTime.UtcNow),
					Builders<EmailSwitchSession>.Filter.Exists($"{nameof(EmailSwitchSession.EmailProvidersQueue)}.0")),
				Builders<EmailSwitchSession>.Update.PopFirst(nameof(EmailSwitchSession.EmailProvidersQueue)),
				new FindOneAndUpdateOptions<EmailSwitchSession, EmailSwitchSession?> { ReturnDocument = ReturnDocument.Before });

			return before?.EmailProvidersQueue?.Peek();
		}

		/// <summary>
		/// Records one attempt, and retires the rendered email once no slot is left to send it with. The
		/// session stays verifiable - that goes through the token, not the body.
		///
		/// Not an upsert. A filter that matches nothing means the session has since been reaped by the
		/// retention TTL index, and a reaped session must stay reaped rather than be written back.
		/// </summary>
		internal async Task RegisterSendAttempt(string sessionId, AttemptDetailsSendOTP attempt)
		{
			var updated = await _emailSwitchSessionCollection.FindOneAndUpdateAsync(
				Filter(sessionId),
				Builders<EmailSwitchSession>.Update.Push(session => session.SentAttempts, attempt),
				new FindOneAndUpdateOptions<EmailSwitchSession, EmailSwitchSession?> { ReturnDocument = ReturnDocument.After });

			if (updated?.EmailProvidersQueue is { Count: 0 })
			{
				await _emailSwitchSessionCollection.UpdateOneAsync(Filter(sessionId), RetireLegacyRenderedEmail);
				await RetireRenderedEmail(sessionId);
			}
		}

		/// <summary>The session's rendered email, or null once it has been retired or has expired.</summary>
		internal async Task<EmailContent?> GetRenderedEmail(EmailSwitchSession session) =>
			session.SendOTPEmail
			?? (await _renderedEmailCollection
				.Find(Builders<EmailSwitchRenderedEmail>.Filter.Eq(email => email.SessionId, session.SessionId))
				.FirstOrDefaultAsync())?.Content;

		private Task RetireRenderedEmail(string sessionId) =>
			_renderedEmailCollection.DeleteOneAsync(Builders<EmailSwitchRenderedEmail>.Filter.Eq(email => email.SessionId, sessionId));

		/// <summary>For sessions written by 10.5.9 and earlier, which carry the email themselves.</summary>
		private static UpdateDefinition<EmailSwitchSession> RetireLegacyRenderedEmail =>
			Builders<EmailSwitchSession>.Update.Unset(session => session.SendOTPEmail);

		/// <summary>
		/// Claims one verification attempt against this session, or returns null if there is no slot
		/// left - or no live session to claim against.
		///
		/// This is what actually enforces <c>MaximumFailedAttemptsToVerify</c>. Reading the session,
		/// testing <see cref="EmailSwitchSession.HasNotExpired"/> and counting the failure afterwards
		/// is check-then-act: guesses issued in parallel all passed the test before any of them had
		/// been recorded, so the cap held for sequential guesses and not at all for concurrent ones.
		/// Since MongoDbTokenManager 10.2.0 dropped its own attempt limit, that was the only guard on
		/// a six digit code.
		///
		/// The increment therefore happens <em>before</em> the guess is checked, in the same
		/// findAndModify that tests the limit, so the server serialises the claims.
		///
		/// The liveness conditions are repeated here rather than trusted from the caller's earlier
		/// read, because that read is exactly the stale value being guarded against.
		/// </summary>
		internal async Task<EmailSwitchSession?> TryReserveVerificationAttempt(string sessionId, byte maximumFailedAttemptsToVerify)
		{
			if (maximumFailedAttemptsToVerify == 0)
			{
				// No attempt is permitted at all, and the index expression below has no meaningful
				// form for it.
				return null;
			}

			var withinTheCap = Builders<EmailSwitchSession>.Filter.And(
				Builders<EmailSwitchSession>.Filter.Lt(session => session.VerificationAttemptsCount, maximumFailedAttemptsToVerify),
				// The pre-counter equivalent: if the array has an element at index cap-1 it already
				// holds cap of them. Expressed as an existence test so a session written before
				// VerificationAttemptsCount existed is still capped by its audit list.
				Builders<EmailSwitchSession>.Filter.Exists(
					$"{nameof(EmailSwitchSession.FailedVerificationAttemptsUTC)}.{maximumFailedAttemptsToVerify - 1}",
					false));

			return await _emailSwitchSessionCollection.FindOneAndUpdateAsync(
				Builders<EmailSwitchSession>.Filter.And(
					Filter(sessionId),
					Builders<EmailSwitchSession>.Filter.Eq(session => session.SuccessfullyVerifiedTimestampUTC, null),
					Builders<EmailSwitchSession>.Filter.Gt(session => session.ExpiryTimeUTC, DateTime.UtcNow),
					withinTheCap),
				Builders<EmailSwitchSession>.Update.Inc(session => session.VerificationAttemptsCount, 1),
				new FindOneAndUpdateOptions<EmailSwitchSession> { ReturnDocument = ReturnDocument.After });
		}

		/// <summary>
		/// Records a wrong guess and returns how many this session has now had, or null if the
		/// session is gone.
		///
		/// The audit record of guesses that were genuinely wrong. The cap itself is claimed earlier by
		/// <see cref="TryReserveVerificationAttempt"/>, so this no longer gates anything - a correct
		/// guess must not land here, or the trail reports a failure that never happened.
		///
		/// Still a single atomic $push rather than a read-modify-replace of the session. That path lost
		/// concurrent failures - two guesses racing both read the same list, both appended one, and the
		/// later write won - so parallel guesses barely advanced the count.
		/// </summary>
		internal async Task<int?> RegisterFailedVerificationAttempt(string sessionId)
		{
			var updated = await _emailSwitchSessionCollection.FindOneAndUpdateAsync(
				Filter(sessionId),
				Builders<EmailSwitchSession>.Update.Push(session => session.FailedVerificationAttemptsUTC, DateTime.UtcNow),
				new FindOneAndUpdateOptions<EmailSwitchSession> { ReturnDocument = ReturnDocument.After });

			return updated?.FailedVerificationAttemptsUTC.Count;
		}

		/// <summary>
		/// Stamps the session verified and returns whether this call did it. Only one can: this, not the
		/// token, is what makes a correct code count once.
		///
		/// The rendered email goes with it - a spent code has no reason to stay readable. Failing to delete
		/// it does not undo the verification; it expires with the code.
		/// </summary>
		internal async Task<bool> RegisterSuccessfulVerification(string sessionId)
		{
			var result = await _emailSwitchSessionCollection.UpdateOneAsync(
				Builders<EmailSwitchSession>.Filter.And(
					Filter(sessionId),
					Builders<EmailSwitchSession>.Filter.Eq(session => session.SuccessfullyVerifiedTimestampUTC, null)),
				Builders<EmailSwitchSession>.Update.Combine(
					Builders<EmailSwitchSession>.Update.Set(session => session.SuccessfullyVerifiedTimestampUTC, DateTime.UtcNow),
					RetireLegacyRenderedEmail,
					// Released here rather than left for the next create to reclaim lazily: this
					// session is finished, and the next send for this address deserves a new one.
					Builders<EmailSwitchSession>.Update.Unset(session => session.LiveClaimKey)));

			if (result.ModifiedCount == 0)
			{
				return false;
			}

			try
			{
				await RetireRenderedEmail(sessionId);
			}
			catch (Exception exception)
			{
				_logger.LogWarning(exception.ForLog(), "Verified SessionId: {SessionId} but could not delete its rendered email; it will expire by itself.", sessionId);
			}

			return true;
		}

		private static readonly string ProviderMessageIdPath =
			$"{nameof(EmailSwitchSession.SentAttempts)}.{nameof(AttemptDetailsSendOTP.ProviderMessageId)}";

		/// <summary>
		/// The live session that produced <paramref name="providerMessageId"/>, or null if there is not
		/// one.
		///
		/// The liveness conditions mirror <see cref="GetLatestSession"/> exactly, for the same reason
		/// <see cref="ReleaseStaleClaim"/> does: a delivery event must never resurrect a session a
		/// reader would refuse. A bounce for a session that has since been verified, timed out or been
		/// superseded has nothing useful to trigger - the code either worked or is already gone.
		///
		/// <see cref="EmailSwitchSession.LiveClaimKey"/> is required to still be held, which is the part
		/// that matters most in practice. If the user gave up and requested a new code, a later bounce
		/// for the old message must not send that superseded code again: it would no longer verify, and
		/// the recipient would be looking at two different codes with no way to tell which is current.
		/// </summary>
		internal async Task<EmailSwitchSession?> GetLiveSessionByProviderMessageId(string providerMessageId)
		{
			_ = _indexes.Ensure();

			var candidates = await _emailSwitchSessionCollection
				.Find(Builders<EmailSwitchSession>.Filter.And(
					Builders<EmailSwitchSession>.Filter.Eq(ProviderMessageIdPath, providerMessageId),
					Builders<EmailSwitchSession>.Filter.Eq(session => session.SuccessfullyVerifiedTimestampUTC, null),
					Builders<EmailSwitchSession>.Filter.Gt(session => session.ExpiryTimeUTC, DateTime.UtcNow),
					Builders<EmailSwitchSession>.Filter.Exists(session => session.LiveClaimKey, true)))
				.Limit(MaximumCandidateSessions)
				.ToListAsync();

			return candidates.FirstOrDefault(session => session.HasNotExpired(_emailSwitchInitializer.EmailControls.MaximumFailedAttemptsToVerify));
		}

		/// <summary>
		/// Whether any session, live or not, was sent under this id. Tells a report that came too early,
		/// before its send was recorded, from one about a session that is simply over.
		/// </summary>
		internal Task<bool> IsKnownProviderMessageId(string providerMessageId) =>
			_emailSwitchSessionCollection
				.Find(Builders<EmailSwitchSession>.Filter.Eq(ProviderMessageIdPath, providerMessageId))
				.AnyAsync();

		/// <summary>
		/// Claims a delivery event for this session, returning true only if it had not already been
		/// claimed. Webhooks retry, so a redelivered bounce would otherwise spend a second budget slot
		/// and mail the recipient twice.
		///
		/// <c>$addToSet</c> plus the modified count makes testing and claiming one server-side
		/// operation. Loading the session, checking the list and writing afterwards is check-then-act,
		/// which is exactly how the verification cap came to admit sixteen concurrent guesses against a
		/// limit of three.
		/// </summary>
		internal async Task<bool> TryClaimDeliveryEvent(string sessionId, string deliveryEventKey)
		{
			var result = await _emailSwitchSessionCollection.UpdateOneAsync(
				Filter(sessionId),
				Builders<EmailSwitchSession>.Update.AddToSet(session => session.HandledDeliveryEventKeys, deliveryEventKey));

			// $addToSet is itself the test: it modifies nothing when the key is already present, so a
			// modified count of zero means somebody else claimed this event - or the session is gone.
			// No accompanying filter, which would only restate what the operator already guarantees.
			return result.ModifiedCount > 0;
		}

		/// <summary>Reloads a session by id, however stale the caller's copy has become.</summary>
		internal async Task<EmailSwitchSession?> GetSession(string sessionId) =>
			await _emailSwitchSessionCollection.Find(Filter(sessionId)).FirstOrDefaultAsync();

		internal async Task RegisterRenderRequest(string id)
		{
			// A single targeted push, rather than read-modify-replace, so concurrent opens of the
			// same email cannot overwrite each other's render records.
			await _emailSwitchSessionCollection.UpdateOneAsync(
				Filter(id),
				Builders<EmailSwitchSession>.Update.Push(session => session.LogoRenderedAttemptsUTC, DateTime.UtcNow));
		}
	}
}
