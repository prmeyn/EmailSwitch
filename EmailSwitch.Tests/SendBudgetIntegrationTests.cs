using EmailSwitch.Database.DTOs;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Bson;
using MongoDB.Driver;
using SMSwitch.Common.DTOs;
using System.Net;
using System.Text.RegularExpressions;

namespace EmailSwitch.Tests
{
	/// <summary>
	/// The send budget and the rendered email, through the public API over a real MongoDB with only the
	/// two provider sockets faked.
	/// </summary>
	public sealed class SendBudgetIntegrationTests
	{
		/// <summary>
		/// Each request used to read the budget, send, and write back what it thought was left, so
		/// parallel requests all sent on the same slot.
		/// </summary>
		[Theory]
		[InlineData(1)]
		[InlineData(2)]
		public async Task Parallel_sends_cannot_exceed_the_budget(byte rounds)
		{
			await using var host = new Host(rounds);
			host.Brevo.Delay = host.Resend.Delay = TimeSpan.FromMilliseconds(200);

			var responses = await Task.WhenAll(Enumerable.Range(0, 12).Select(_ => host.Send()));

			// Two providers per round.
			Assert.InRange(host.EmailsSent, 1, 2 * rounds);
			// Whoever found no slot left was still told about the code that is on its way.
			Assert.All(responses, response => Assert.True(response.IsSent));
			Assert.Equal(host.EmailsSent, (await host.Session()).SentAttempts.Count);
			Assert.False((await host.Send()).IsSent);
		}

		[Fact]
		public async Task A_failing_provider_costs_its_slot_and_the_next_one_sends()
		{
			await using var host = new Host(rounds: 1);
			host.Brevo.StatusCode = HttpStatusCode.InternalServerError;

			Assert.True((await host.Send()).IsSent);

			var session = await host.Session();
			Assert.Equal([false, true], session.SentAttempts.Select(attempt => attempt.SentSuccessfully));
			Assert.Empty(session.EmailProvidersQueue!);
		}

		[Fact]
		public async Task Every_resend_carries_the_same_code_and_it_verifies()
		{
			await using var host = new Host(rounds: 2);

			for (var i = 0; i < 4; i++)
			{
				Assert.True((await host.Send()).IsSent);
			}

			Assert.False((await host.Send()).IsSent);
			var code = Assert.Single(host.Brevo.Codes.Concat(host.Resend.Codes).Distinct());
			Assert.True((await host.Service.VerifyOTP(Host.Email, code)).Verified);
		}

		/// <summary>
		/// Someone who gives up leaves budget behind, so nothing retired the email: the code, and every
		/// verified number and address it lists, stayed in the session for its whole retention.
		/// </summary>
		[Fact]
		public async Task The_session_never_holds_the_code_or_the_contact_details()
		{
			await using var host = new Host(rounds: 2);
			await host.Send();

			var stored = (await host.RawSession()).ToJson();

			Assert.DoesNotContain(host.Brevo.Codes.Single(), stored);
			Assert.DoesNotContain("87654321", stored);
			Assert.DoesNotContain("other@example.com", stored);
		}

		/// <summary>Whatever does hold the code must be deleted by the server when the code expires.</summary>
		[Fact]
		public async Task Every_document_holding_the_code_expires_with_it()
		{
			await using var host = new Host(rounds: 2);
			await host.Send();
			var code = host.Brevo.Codes.Single();
			var session = await host.Session();
			var holders = 0;

			var cancellationToken = TestContext.Current.CancellationToken;
			foreach (var name in await (await host.Database.ListCollectionNamesAsync(cancellationToken: cancellationToken)).ToListAsync(cancellationToken))
			{
				var collection = host.Database.GetCollection<BsonDocument>(name);
				foreach (var document in await collection.Find(new BsonDocument()).ToListAsync(cancellationToken))
				{
					if (!document.ToJson().Contains(code))
					{
						continue;
					}
					holders++;
					var indexes = await (await collection.Indexes.ListAsync(cancellationToken)).ToListAsync(cancellationToken);
					var expiry = Assert.Single(indexes, index => index.Contains("expireAfterSeconds"));
					Assert.Equal(0, expiry["expireAfterSeconds"].ToDouble());
					Assert.Equal(session.ExpiryTimeUTC, document[expiry["key"].AsBsonDocument.GetElement(0).Name].ToUniversalTime());
				}
			}

			Assert.Equal(1, holders);
		}

		[Fact]
		public async Task Verifying_or_spending_the_budget_deletes_the_email_at_once()
		{
			await using var verified = new Host(rounds: 2);
			await verified.Send();
			Assert.True((await verified.Service.VerifyOTP(Host.Email, verified.Brevo.Codes.Single())).Verified);
			Assert.False(await verified.AnythingHolds(verified.Brevo.Codes.Single()));

			await using var spent = new Host(rounds: 1);
			await spent.Send();
			await spent.Send();
			Assert.False(await spent.AnythingHolds(spent.Brevo.Codes.Single()));
			Assert.True((await spent.Service.VerifyOTP(Host.Email, spent.Brevo.Codes.Single())).Verified);
		}

		// -------------------------------------------------------------- the limit per address

		private static async Task UseUpSession(Host host)
		{
			Assert.True((await host.Send()).IsSent);
			for (var i = 0; i < 3; i++)
			{
				Assert.False((await host.Service.VerifyOTP(Host.Email, "wrong")).Verified);
			}
		}

		/// <summary>
		/// The attempt limit is per session, so without this a guesser asked for another code and got a
		/// fresh set of guesses. The fifth, still allowed, has to work.
		/// </summary>
		[Fact]
		public async Task By_default_the_sixth_unverified_session_in_an_hour_is_refused()
		{
			await using var host = new Host(rounds: 1);
			for (var i = 0; i < 5; i++)
			{
				await UseUpSession(host);
			}
			var sent = host.EmailsSent;

			var refused = await host.Send();

			Assert.False(refused.IsSent);
			Assert.Equal(6, refused.OtpLength);
			// Plus-addressing reaches the same inbox, so it is the same address here.
			Assert.False((await host.Send("user+tag@example.com")).IsSent);
			Assert.Equal(sent, host.EmailsSent);

			Assert.True((await host.Send("someone.else@example.com")).IsSent);
		}

		[Fact]
		public async Task Verified_sessions_do_not_count()
		{
			await using var host = new Host(rounds: 1, sessionLimit: 1);
			for (var i = 0; i < 3; i++)
			{
				Assert.True((await host.Send()).IsSent);
				Assert.True((await host.Service.VerifyOTP(Host.Email, host.Brevo.Codes[^1])).Verified);
			}
		}

		/// <summary>A provider outage must not lock out everyone who retried during it.</summary>
		[Fact]
		public async Task Sessions_whose_code_never_went_out_do_not_count()
		{
			await using var host = new Host(rounds: 1, sessionLimit: 1);
			host.Brevo.StatusCode = host.Resend.StatusCode = HttpStatusCode.InternalServerError;
			for (var i = 0; i < 2; i++)
			{
				Assert.False((await host.Send()).IsSent);
				await host.Age(TimeSpan.Zero);
			}

			host.Brevo.StatusCode = HttpStatusCode.OK;
			Assert.True((await host.Send()).IsSent);
		}

		[Fact]
		public async Task Sessions_older_than_an_hour_do_not_count()
		{
			await using var host = new Host(rounds: 1, sessionLimit: 1);
			await UseUpSession(host);
			Assert.False((await host.Send()).IsSent);

			await host.Age(TimeSpan.FromMinutes(61));

			Assert.True((await host.Send()).IsSent);
		}

		[Fact]
		public async Task Zero_turns_the_limit_off()
		{
			await using var host = new Host(rounds: 1, sessionLimit: 0);
			for (var i = 0; i < 7; i++)
			{
				await UseUpSession(host);
			}
		}

		private sealed class Host : IAsyncDisposable
		{
			internal const string Email = "user@example.com";

			private readonly ServiceProvider _provider;
			private readonly string _databaseName = "EmailSwitchBudget_" + Guid.NewGuid();

			internal Provider Brevo { get; } = new("""{"messageId":"<abc@smtp-relay.mailin.fr>"}""");
			internal Provider Resend { get; } = new("""{"id":"49a3999c-0ce1-4ea6-ab68-afcd6dc2e794"}""");
			internal IMongoDatabase Database { get; }

			internal Host(byte rounds, int? sessionLimit = null)
			{
				var connectionString = Environment.GetEnvironmentVariable("MONGODB_CONNECTION_STRING") ?? "mongodb://localhost:27017";
				var settings = TestHost.BaseSettings(connectionString).WithBrevo().WithResend().WithPriority("Brevo", "Resend");
				settings["MongoDbSettings:DatabaseName"] = _databaseName;
				settings["EmailSwitchSettings:Controls:MaxRoundRobinAttempts"] = rounds.ToString();
				settings["EmailSwitchSettings:Controls:MaximumUnverifiedSessionsPerHour"] = sessionLimit?.ToString();
				_provider = TestHost.Build(settings, resendHandler: Resend, brevoHandler: Brevo);
				Database = _provider.GetRequiredService<MongoDbService.MongoService>().Database;
			}

			internal EmailSwitchService Service => _provider.GetRequiredService<EmailSwitchService>();
			internal int EmailsSent => Brevo.Codes.Count + Resend.Codes.Count;

			internal Task<Common.DTOs.EmailSwitchResponseSendOTP> Send(string email = Email) => Service.SendOTP(
				email,
				[new MobileNumber { CountryIsoCodeString = "DK", CountryPhoneCode = "45", PhoneNumber = "87654321" }],
				["other@example.com"],
				[],
				UserAgent.WebBrowser);

			/// <summary>Times out every session and moves its start back.</summary>
			internal Task Age(TimeSpan by) => Database.GetCollection<EmailSwitchSession>(nameof(EmailSwitchSession)).UpdateManyAsync(
				_ => true,
				Builders<EmailSwitchSession>.Update
					.Set(session => session.StartTimeUTC, DateTime.UtcNow - by)
					.Set(session => session.ExpiryTimeUTC, DateTime.UtcNow.AddSeconds(-1)));

			internal Task<EmailSwitchSession> Session() => Database.GetCollection<EmailSwitchSession>(nameof(EmailSwitchSession)).Find(_ => true).SingleAsync();
			internal Task<BsonDocument> RawSession() => Database.GetCollection<BsonDocument>(nameof(EmailSwitchSession)).Find(new BsonDocument()).SingleAsync();

			internal async Task<bool> AnythingHolds(string code)
			{
				foreach (var name in await (await Database.ListCollectionNamesAsync()).ToListAsync())
				{
					if ((await Database.GetCollection<BsonDocument>(name).Find(new BsonDocument()).ToListAsync()).Any(document => document.ToJson().Contains($"Verification Code: {code}")))
					{
						return true;
					}
				}
				return false;
			}

			public async ValueTask DisposeAsync()
			{
				await Database.Client.DropDatabaseAsync(_databaseName);
				await _provider.DisposeAsync();
			}
		}

		private sealed class Provider(string body) : HttpMessageHandler
		{
			private readonly List<string> _codes = [];

			internal TimeSpan Delay { get; set; }
			internal HttpStatusCode StatusCode { get; set; } = HttpStatusCode.OK;
			internal IReadOnlyList<string> Codes { get { lock (_codes) { return [.. _codes]; } } }

			protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
			{
				var payload = await request.Content!.ReadAsStringAsync(cancellationToken);
				await Task.Delay(Delay, cancellationToken);
				lock (_codes)
				{
					_codes.Add(Regex.Match(payload, @"Verification Code: (\d+)").Groups[1].Value);
				}
				return new HttpResponseMessage(StatusCode) { Content = new StringContent(body) };
			}
		}
	}
}
