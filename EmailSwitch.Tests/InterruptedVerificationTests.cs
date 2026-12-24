using EmailSwitch.Common;
using EmailSwitch.Database.DTOs;
using EmailSwitch.Webhooks;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Driver;
using MongoDbTokenManager;
using SMSwitch.Common.DTOs;

namespace EmailSwitch.Tests
{
	/// <summary>A server that stops, or a report that arrives, between two writes.</summary>
	public sealed class InterruptedVerificationTests
	{
		private const string Email = "user@example.com";

		private static async Task WithHost(Func<ServiceProvider, StoppingTokenService, TestHost.LogCapture, Task> body)
		{
			var settings = TestHost.BaseSettings(Environment.GetEnvironmentVariable("MONGODB_CONNECTION_STRING") ?? "mongodb://localhost:27017").WithPriority("DevConsole");
			settings["MongoDbSettings:DatabaseName"] = "EmailSwitchInterrupted_" + Guid.NewGuid();
			var log = new TestHost.LogCapture();
			StoppingTokenService? tokens = null;
			await using var provider = TestHost.Build(settings, loggerProvider: log, configureServices: services =>
				services.AddSingleton<AbstractTokenService>(sp => tokens = new StoppingTokenService(sp.GetRequiredService<MongoDbTokenManager.Database.MongoDbTokenService>())));
			var mongo = provider.GetRequiredService<MongoDbService.MongoService>();
			provider.GetRequiredService<AbstractTokenService>();
			try
			{
				await body(provider, tokens!, log);
			}
			finally
			{
				await mongo.MongoClient.DropDatabaseAsync(mongo.DatabaseName);
			}
		}

		/// <summary>
		/// The code used to be used up first and the session marked afterwards. Stopping in between left a
		/// live session whose code was gone: it could not be verified, and every resend repeated it.
		/// </summary>
		[Fact]
		public Task A_code_still_works_after_the_server_stopped_while_checking_it() => WithHost(async (provider, tokens, log) =>
		{
			var service = provider.GetRequiredService<EmailSwitchService>();
			await service.SendOTP(Email, [], [], [], UserAgent.WebBrowser);
			var code = log.CapturedOtp;

			tokens.StopAfterChecking = true;
			await service.VerifyOTP(Email, code);
			tokens.StopAfterChecking = false;

			Assert.True((await service.VerifyOTP(Email, code)).Verified);
		});

		[Fact]
		public Task A_verified_code_counts_even_when_it_cannot_be_cleaned_up() => WithHost(async (provider, tokens, log) =>
		{
			var service = provider.GetRequiredService<EmailSwitchService>();
			await service.SendOTP(Email, [], [], [], UserAgent.WebBrowser);
			tokens.FailToConsume = true;

			Assert.True((await service.VerifyOTP(Email, log.CapturedOtp)).Verified);
			Assert.False((await service.VerifyOTP(Email, log.CapturedOtp)).Verified);
		});

		[Fact]
		public Task Of_many_parallel_correct_codes_one_is_accepted() => WithHost(async (provider, tokens, log) =>
		{
			var service = provider.GetRequiredService<EmailSwitchService>();
			for (var round = 0; round < 5; round++)
			{
				await service.SendOTP(Email, [], [], [], UserAgent.WebBrowser);
				var code = log.CapturedOtp;

				var responses = await Task.WhenAll(Enumerable.Range(0, 3).Select(_ => service.VerifyOTP(Email, code)));

				Assert.Single(responses, response => response.Verified);
			}
		});

		/// <summary>The provider can report a bounce before the send that caused it has been recorded.</summary>
		[Fact]
		public Task A_report_that_arrives_before_its_send_is_recorded_is_not_lost() => WithHost(async (provider, tokens, log) =>
		{
			var now = DateTime.UtcNow;
			var sessions = provider.GetRequiredService<MongoDbService.MongoService>().Database.GetCollection<EmailSwitchSession>(nameof(EmailSwitchSession));
			await sessions.InsertOneAsync(new EmailSwitchSession { SessionId = "s", EmailId = Email, LiveClaimKey = Email, StartTimeUTC = now, ExpiryTimeUTC = now.AddMinutes(4), EmailProvidersQueue = new() });

			var handling = provider.GetRequiredService<DeliveryFailoverService>().Handle(new DeliveryEvent(EmailProvider.Brevo, "<early@x>", "hardBounce", IsTerminalFailure: true, null));
			await Task.Delay(700);
			await sessions.UpdateOneAsync(s => s.SessionId == "s", Builders<EmailSwitchSession>.Update.Push(s => s.SentAttempts, new AttemptDetailsSendOTP(now, EmailProvider.Brevo, true, "<early@x>")));

			// Recognised: this session just has no budget left to resend with.
			Assert.Equal(DeliveryFailoverOutcome.NoBudgetLeft, await handling);
		});

		/// <summary>The real token service, on a server that stops, or a database that fails, at a chosen moment.</summary>
		private sealed class StoppingTokenService(AbstractTokenService inner) : AbstractTokenService
		{
			public bool StopAfterChecking { get; set; }
			public bool FailToConsume { get; set; }

			public override Task Consume(TokenIdentifier id) => FailToConsume ? throw new TimeoutException("Database unavailable.") : inner.Consume(id);
			public override Task<string> Generate(string logId, TokenIdentifier id, int validityInSeconds, int numberOfDigits = 0) => inner.Generate(logId, id, validityInSeconds, numberOfDigits);
			public override async Task<bool> Validate(TokenIdentifier id, string token) => Stop(await inner.Validate(id, token));
			public override async Task<bool> ConsumeAndValidate(TokenIdentifier id, string token) => Stop(await inner.ConsumeAndValidate(id, token));

			private bool Stop(bool result) => StopAfterChecking ? throw new OperationCanceledException("The server stopped here.") : result;
		}
	}
}
