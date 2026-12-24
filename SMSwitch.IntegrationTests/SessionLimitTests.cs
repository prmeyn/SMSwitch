using MongoDB.Driver;
using SMSwitch.Common.DTOs;
using SMSwitch.Database.DTOs;

namespace SMSwitch.IntegrationTests
{
	/// <summary>
	/// The attempt limit is per session, so without a limit on sessions a guesser simply asked for
	/// another code and got a fresh set of guesses.
	/// </summary>
	public sealed class SessionLimitTests
	{
		private static async Task UseUpSession(TestScope scope)
		{
			Assert.True((await scope.SendOtp()).IsSent);
			for (var i = 0; i < 3; i++)
			{
				Assert.False((await scope.Verify("00000")).Verified);
			}
		}

		[Fact]
		public async Task By_default_the_sixth_unverified_session_in_an_hour_is_refused()
		{
			await using var scope = await TestScope.CreateAsync();
			for (var i = 0; i < 5; i++)
			{
				await UseUpSession(scope);
			}
			var sent = scope.Twilio.OtpsSent;

			Assert.False((await scope.SendOtp()).IsSent);
			Assert.Equal(sent, scope.Twilio.OtpsSent);
			Assert.Equal(15, scope.Twilio.Verifications);
			Assert.Equal(5, (await scope.Sessions()).Count);
		}

		[Fact]
		public async Task The_last_session_allowed_still_works_and_can_be_resent()
		{
			await using var scope = await TestScope.CreateAsync(sessionLimit: 2);
			await UseUpSession(scope);

			Assert.True((await scope.SendOtp()).IsSent);
			Assert.True((await scope.SendOtp(cooldown: 0)).IsSent);
			Assert.True((await scope.Verify("12345")).Verified);
		}

		[Fact]
		public async Task Verified_sessions_do_not_count()
		{
			await using var scope = await TestScope.CreateAsync(sessionLimit: 1);
			for (var i = 0; i < 3; i++)
			{
				Assert.True((await scope.SendOtp()).IsSent);
				Assert.True((await scope.Verify("12345")).Verified);
			}
		}

		[Fact]
		public async Task Another_number_is_not_affected()
		{
			await using var scope = await TestScope.CreateAsync(sessionLimit: 1);
			await UseUpSession(scope);
			Assert.False((await scope.SendOtp()).IsSent);

			var other = new MobileNumber { CountryIsoCodeString = "DK", CountryPhoneCode = "+45", PhoneNumber = "87654321" };
			Assert.True((await scope.Request().SendOTP(other, [], UserAgent.WebBrowser, cancellationToken: TestContext.Current.CancellationToken)).IsSent);
		}

		/// <summary>A provider outage must not lock out everyone who retried during it.</summary>
		[Fact]
		public async Task Sessions_whose_code_never_went_out_do_not_count()
		{
			await using var scope = await TestScope.CreateAsync(sessionLimit: 1);
			scope.Twilio.Accepts = scope.Plivo.Accepts = false;
			for (var i = 0; i < 3; i++)
			{
				Assert.False((await scope.SendOtp()).IsSent);
			}

			scope.Twilio.Accepts = true;
			Assert.True((await scope.SendOtp()).IsSent);
		}

		[Fact]
		public async Task Sessions_older_than_an_hour_do_not_count()
		{
			await using var scope = await TestScope.CreateAsync(sessionLimit: 1);
			await UseUpSession(scope);
			await scope.Database.GetCollection<SMSwitchSession>(nameof(SMSwitchSession)).UpdateManyAsync(
				_ => true, Builders<SMSwitchSession>.Update.Set(session => session.StartTimeUTC, DateTimeOffset.UtcNow.AddMinutes(-61)),
				cancellationToken: TestContext.Current.CancellationToken);

			Assert.True((await scope.SendOtp()).IsSent);
		}

		[Fact]
		public async Task Zero_turns_the_limit_off()
		{
			await using var scope = await TestScope.CreateAsync(sessionLimit: 0);
			for (var i = 0; i < 7; i++)
			{
				await UseUpSession(scope);
			}
		}

		[Fact]
		public async Task Plain_messages_are_not_limited()
		{
			await using var scope = await TestScope.CreateAsync(sessionLimit: 1);
			await UseUpSession(scope);

			Assert.True(await scope.Request().SendSMS(TestScope.Number, "Hello", cancellationToken: TestContext.Current.CancellationToken));
			Assert.True(await scope.Request().SendSMS(TestScope.Number, "Hello again", cancellationToken: TestContext.Current.CancellationToken));
		}
	}
}
