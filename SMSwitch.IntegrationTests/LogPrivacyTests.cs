using MongoDB.Bson;
using MongoDB.Driver;
using SMSwitch.Database.DTOs;

namespace SMSwitch.IntegrationTests
{
	/// <summary>Logs go to more places, and more people, than the database does.</summary>
	public sealed class LogPrivacyTests
	{
		private const string Message = "Your order 4711 has shipped";

		private static void AssertNothingPersonal(TestScope scope)
		{
			var log = scope.Log;
			Assert.NotEmpty(log);
			Assert.All(log, entry => Assert.DoesNotContain("12345678", entry));
			Assert.All(log, entry => Assert.DoesNotContain(Message, entry));
			// Still enough to tell one number's entries from another's.
			Assert.Contains(log, entry => entry.Contains("45***78"));
		}

		[Fact]
		public async Task Ordinary_use_logs_no_number_or_message()
		{
			await using var scope = await TestScope.CreateAsync(sessionLimit: 1);

			await scope.Verify("00000");
			await scope.SendOtp();
			await scope.SendOtp();
			for (var i = 0; i < 4; i++)
			{
				await scope.Verify("00000");
			}
			await scope.SendOtp();
			await scope.Request().SendSMS(TestScope.Number, Message, cancellationToken: TestContext.Current.CancellationToken);
			await scope.Request().SendSMS(TestScope.Number, Message, cancellationToken: TestContext.Current.CancellationToken);

			AssertNothingPersonal(scope);
		}

		/// <summary>Providers quote the number back: "Invalid parameter `To`: +4512345678".</summary>
		[Fact]
		public async Task A_failure_that_quotes_the_number_or_message_is_logged_without_them()
		{
			await using var scope = await TestScope.CreateAsync();
			scope.Twilio.WhileSending = () => throw new InvalidOperationException("Invalid parameter `To`: +4512345678", new ArgumentException("+45 12345678"));
			Assert.False((await scope.SendOtp()).IsSent);

			scope.Twilio.WhileSending = () => throw new InvalidOperationException($"Cannot send '{Message}' to 4512345678");
			Assert.False(await scope.Request().SendSMS(TestScope.Number, Message, cancellationToken: TestContext.Current.CancellationToken));

			AssertNothingPersonal(scope);
			// The reason and where it happened are kept.
			Assert.Contains(scope.Log, entry => entry.Contains("Invalid parameter `To`") && entry.Contains(nameof(FakeProvider)));
		}

		[Fact]
		public async Task Failed_sends_log_no_number_or_message()
		{
			await using var scope = await TestScope.CreateAsync();
			scope.Twilio.Accepts = scope.Plivo.Accepts = false;

			await scope.SendOtp();
			await scope.Request().SendSMS(TestScope.Number, Message, cancellationToken: TestContext.Current.CancellationToken);

			AssertNothingPersonal(scope);
		}

		[Fact]
		public async Task The_message_text_is_not_stored()
		{
			await using var scope = await TestScope.CreateAsync();
			await scope.Request().SendSMS(TestScope.Number, Message, cancellationToken: TestContext.Current.CancellationToken);

			var collection = scope.Database.GetCollection<BsonDocument>(nameof(SMSwitchSendSMSSession));
			var stored = await collection.Find(new BsonDocument()).SingleAsync(TestContext.Current.CancellationToken);
			Assert.DoesNotContain("4711", stored.ToJson());
			// It is still recognised as the same message.
			Assert.True(await scope.Request().SendSMS(TestScope.Number, Message, cancellationToken: TestContext.Current.CancellationToken));
			Assert.Equal(1, scope.Twilio.MessagesSent);

			// Sessions written by earlier versions carry the text, and still load.
			await collection.UpdateOneAsync(new BsonDocument(), new BsonDocument("$set", new BsonDocument("ShortMessageServiceMessage", Message)),
				cancellationToken: TestContext.Current.CancellationToken);
			var typed = await scope.Database.GetCollection<SMSwitchSendSMSSession>(nameof(SMSwitchSendSMSSession)).Find(_ => true).SingleAsync(TestContext.Current.CancellationToken);
			Assert.Equal(Message, typed.ShortMessageServiceMessage);
		}
	}
}
