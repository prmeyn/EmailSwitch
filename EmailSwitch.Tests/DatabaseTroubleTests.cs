using EmailSwitch.Database.DTOs;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Bson;
using MongoDB.Driver;
using System.Diagnostics;

namespace EmailSwitch.Tests
{
	/// <summary>What callers see while the database is down, or refuses an index.</summary>
	public sealed class DatabaseTroubleTests
	{
		private const int TimeoutInMilliseconds = 1000;

		/// <summary>
		/// Callers used to try to create the indexes one after another, each waiting out the driver's
		/// timeout (30 seconds by default), and then once more for the query itself.
		/// </summary>
		[Theory]
		[InlineData(true)]
		[InlineData(false)]
		public async Task Callers_during_an_outage_each_wait_one_timeout_not_everyone_elses(bool sending)
		{
			var unreachable = $"mongodb://127.0.0.1:1/?serverSelectionTimeoutMS={TimeoutInMilliseconds}&connectTimeoutMS={TimeoutInMilliseconds}";
			await using var provider = TestHost.Build(TestHost.BaseSettings(unreachable).WithPriority("DevConsole"));
			var service = provider.GetRequiredService<EmailSwitchService>();
			var elapsed = Stopwatch.StartNew();

			await Task.WhenAll(Enumerable.Range(0, 10).Select(async _ =>
			{
				if (sending)
				{
					Assert.False((await service.SendOTP("user@example.com", [], [], [], SMSwitch.Common.DTOs.UserAgent.WebBrowser)).IsSent);
				}
				else
				{
					Assert.False((await service.VerifyOTP("user@example.com", "123456")).Verified);
				}
			}));

			Assert.InRange(elapsed.ElapsedMilliseconds, 0, 3 * TimeoutInMilliseconds);
		}

		/// <summary>One index that cannot be created used to stop the ones after it, the unique one included.</summary>
		[Fact]
		public async Task One_refused_index_does_not_cost_the_others()
		{
			await using var fixture = new EmailSwitchIntegrationFixture();
			var sessions = fixture.Database.GetCollection<BsonDocument>(nameof(EmailSwitchSession));
			// The lookup index's own name, on another field, so MongoDB refuses that one.
			await sessions.Indexes.CreateOneAsync(new CreateIndexModel<BsonDocument>(new BsonDocument("Other", 1), new CreateIndexOptions { Name = "EmailId_1_ExpiryTimeUTC_-1" }),
				cancellationToken: TestContext.Current.CancellationToken);

			var opened = await Task.WhenAll(Enumerable.Range(0, 12).Select(_ => fixture.DbService.GetOrCreateAndGetLatestSession(
				"user@example.com", [], [], [new HumanLanguages.LanguageIsoCode()], SMSwitch.Common.DTOs.UserAgent.WebBrowser)));

			Assert.Single(opened.Select(session => session!.SessionId).Distinct());
			var keys = (await (await sessions.Indexes.ListAsync(TestContext.Current.CancellationToken)).ToListAsync(TestContext.Current.CancellationToken)).Select(index => index["key"].ToJson()).ToList();
			Assert.Contains(keys, key => key.Contains("LiveClaimKey"));
			Assert.Contains(keys, key => key.Contains("ProviderMessageId"));
		}
	}
}
