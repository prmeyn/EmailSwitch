using EmailSwitch.Common;
using EmailSwitch.Common.DTOs;
using EmailSwitch.Webhooks;
using Microsoft.Extensions.DependencyInjection;
using SMSwitch.Common.DTOs;
using System.Net;

namespace EmailSwitch.Tests
{
	/// <summary>Logs go to more places, and more people, than the database does.</summary>
	public sealed class LogPrivacyTests
	{
		private const string Address = "Jane.Doe+shop@example.com";

		private static void AssertNothingPersonal(TestHost.LogCapture log)
		{
			Assert.NotEmpty(log.Messages);
			Assert.All(log.Messages, entry =>
			{
				Assert.DoesNotContain("jane.doe", entry, StringComparison.OrdinalIgnoreCase);
				Assert.DoesNotContain("someone@example.org", entry, StringComparison.OrdinalIgnoreCase);
			});
		}

		private static async Task WithHost(HttpMessageHandler brevo, Func<ServiceProvider, TestHost.LogCapture, Task> body, string environment = "Development", params string[] providers)
		{
			var settings = TestHost.BaseSettings(Environment.GetEnvironmentVariable("MONGODB_CONNECTION_STRING") ?? "mongodb://localhost:27017")
				.WithBrevo().WithPriority(providers.Length == 0 ? ["Brevo"] : providers);
			settings["MongoDbSettings:DatabaseName"] = "EmailSwitchLogs_" + Guid.NewGuid();
			settings["EmailSwitchSettings:Controls:MaximumUnverifiedSessionsPerHour"] = "1";
			var log = new TestHost.LogCapture();
			await using var provider = TestHost.Build(settings, environment, log, brevoHandler: brevo);
			var mongo = provider.GetRequiredService<MongoDbService.MongoService>();
			try
			{
				await body(provider, log);
			}
			finally
			{
				await mongo.MongoClient.DropDatabaseAsync(mongo.DatabaseName);
			}
		}

		[Fact]
		public Task Ordinary_use_logs_no_address() => WithHost(new Answer(HttpStatusCode.OK, """{"messageId":"<m@x>"}"""), async (provider, log) =>
		{
			var service = provider.GetRequiredService<EmailSwitchService>();

			await service.VerifyOTP(Address, "000000");
			await service.SendOTP(Address, [], [], [], UserAgent.WebBrowser);
			await service.SendOTP(Address, [], [], [], UserAgent.WebBrowser);
			for (var i = 0; i < 4; i++)
			{
				await service.VerifyOTP(Address, "000000");
			}
			await service.SendOTP(Address, [], [], [], UserAgent.WebBrowser);

			AssertNothingPersonal(log);
			// Still enough to tell one address's entries from another's.
			Assert.Contains(log.Messages, entry => entry.Contains("j***@example.com"));
		});

		[Fact]
		public Task A_rejection_that_quotes_addresses_is_logged_without_them() => WithHost(
			new Answer(HttpStatusCode.BadRequest, $$"""{"code":"invalid","message":"{{Address}} is not valid, try <someone@example.org>"}"""),
			async (provider, log) =>
			{
				await provider.GetRequiredService<EmailSwitchService>().SendOTP(Address, [], [], [], UserAgent.WebBrowser);

				AssertNothingPersonal(log);
				Assert.Contains(log.Messages, entry => entry.Contains("is not valid, try"));
			});

		[Fact]
		public Task A_failure_that_quotes_the_address_is_logged_without_it() => WithHost(
			new Answer(new HttpRequestException($"550 mailbox {Address} unavailable")),
			async (provider, log) =>
			{
				await provider.GetRequiredService<EmailSwitchService>().SendOTP(Address, [], [], [], UserAgent.WebBrowser);

				// HttpClient's own entries are left out: this made-up error is worded by the test, and a real
				// one names the server, not the recipient.
				var ours = log.Messages.Where(entry => !entry.StartsWith("HTTP request failed", StringComparison.Ordinal)).ToList();
				Assert.All(ours, entry => Assert.DoesNotContain("jane.doe", entry, StringComparison.OrdinalIgnoreCase));
				Assert.Contains(ours, entry => entry.Contains("550 mailbox") && entry.Contains(nameof(HttpRequestException)));
			});

		[Fact]
		public Task A_delivery_report_that_quotes_the_address_is_logged_without_it() => WithHost(new Answer(HttpStatusCode.OK, "{}"), async (provider, log) =>
		{
			await provider.GetRequiredService<DeliveryFailoverService>().Handle(
				new DeliveryEvent(EmailProvider.Brevo, "<unknown@x>", "hardBounce", IsTerminalFailure: true, $"550 5.1.1 <{Address}> user unknown"));

			AssertNothingPersonal(log);
			Assert.Contains(log.Messages, entry => entry.Contains("550 5.1.1"));
		});

		[Fact]
		public Task The_refusal_of_DevConsole_in_production_names_no_address() => WithHost(new Answer(HttpStatusCode.OK, "{}"), async (provider, log) =>
		{
			await provider.GetRequiredService<EmailSwitchService>().SendOTP(Address, [], [], [], UserAgent.WebBrowser);

			AssertNothingPersonal(log);
		}, "Production", "DevConsole");

		[Fact]
		public void Identifier_errors_name_no_address()
		{
			var error = Assert.ThrowsAny<Exception>(() => new EmailIdentifier(Address, "someone@example.org"));

			Assert.DoesNotContain("@", error.Message);
		}

		private sealed class Answer(HttpStatusCode status, string body, Exception? failure = null) : HttpMessageHandler
		{
			internal Answer(Exception failure) : this(HttpStatusCode.OK, "", failure) { }

			protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
				failure is null
					? Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body) })
					: Task.FromException<HttpResponseMessage>(failure);
		}
	}
}
