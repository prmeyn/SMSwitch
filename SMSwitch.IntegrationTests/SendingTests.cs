using MongoDB.Bson;
using MongoDB.Driver;
using SMSwitch.Database.DTOs;

namespace SMSwitch.IntegrationTests
{
	public sealed class SendingTests
	{
		private const string Message = "Get the app";

		[Fact]
		public async Task Parallel_first_sends_on_two_servers_send_one_code()
		{
			await using var scope = await TestScope.CreateAsync();
			var secondServer = scope.NewServer();
			scope.Twilio.WhileSending = () => Task.Delay(300);

			var responses = await Task.WhenAll(Enumerable.Range(0, 10).Select(i => scope.SendOtp(server: i % 2 == 0 ? null : secondServer)));

			Assert.All(responses, response => Assert.True(response.IsSent));
			Assert.All(responses, response => Assert.Equal(5, response.OtpLength));
			Assert.Equal(1, scope.Twilio.OtpsSent + scope.Plivo.OtpsSent);
			Assert.Single(await scope.Sessions());
		}

		[Fact]
		public async Task Parallel_resends_send_one_code()
		{
			await using var scope = await TestScope.CreateAsync();
			await scope.SendOtp();
			scope.Plivo.WhileSending = () => Task.Delay(1000);

			await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => scope.SendOtp(cooldown: 0)));

			Assert.Equal(1, scope.Plivo.OtpsSent);
		}

		[Fact]
		public async Task A_repeat_inside_the_cooldown_does_not_send_and_one_after_it_uses_the_next_provider()
		{
			await using var scope = await TestScope.CreateAsync();

			Assert.True((await scope.SendOtp()).IsSent);
			Assert.True((await scope.SendOtp()).IsSent);
			Assert.Equal(1, scope.Twilio.OtpsSent);

			Assert.True((await scope.SendOtp(cooldown: 0)).IsSent);
			Assert.Equal(1, scope.Twilio.OtpsSent);
			Assert.Equal(1, scope.Plivo.OtpsSent);
		}

		[Fact]
		public async Task When_every_provider_fails_the_next_send_starts_a_new_session()
		{
			await using var scope = await TestScope.CreateAsync();
			scope.Twilio.Accepts = scope.Plivo.Accepts = false;

			Assert.False((await scope.SendOtp()).IsSent);
			Assert.Equal(2, scope.Twilio.OtpsSent);
			Assert.Equal(2, scope.Plivo.OtpsSent);

			scope.Twilio.Accepts = true;
			Assert.True((await scope.SendOtp()).IsSent);
			Assert.Equal(2, (await scope.Sessions()).Count);
		}

		/// <summary>A finished, exhausted or timed-out session must not keep its number from getting a new one.</summary>
		[Theory]
		[InlineData("12345")]
		[InlineData("00000")]
		public async Task A_number_can_start_again_once_its_session_is_used_up(string otp)
		{
			await using var scope = await TestScope.CreateAsync();
			await scope.SendOtp();
			for (var i = 0; i < 3; i++)
			{
				await scope.Verify(otp);
			}

			Assert.True((await scope.SendOtp()).IsSent);
			Assert.Equal(2, (await scope.Sessions()).Count);
			Assert.True((await scope.Verify("12345")).Verified);
		}

		/// <summary>The code can reach the phone, and come back, before the send has finished.</summary>
		[Fact]
		public async Task A_code_can_be_verified_while_its_send_is_still_waiting_for_confirmation()
		{
			await using var scope = await TestScope.CreateAsync();
			var sending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
			var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
			scope.Twilio.WhileSending = () => { sending.TrySetResult(); return finish.Task; };

			var send = scope.SendOtp();
			await sending.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
			Assert.True((await scope.Verify("12345")).Verified);
			finish.SetResult();
			await send;
		}

		[Fact]
		public async Task The_same_message_inside_the_cooldown_is_sent_once()
		{
			await using var scope = await TestScope.CreateAsync();

			Assert.True(await scope.Request().SendSMS(TestScope.Number, Message, cancellationToken: TestContext.Current.CancellationToken));
			Assert.True(await scope.Request().SendSMS(TestScope.Number, Message, cancellationToken: TestContext.Current.CancellationToken));
			Assert.Equal(1, scope.Twilio.MessagesSent);

			Assert.True(await scope.Request().SendSMS(TestScope.Number, "Something else", cancellationToken: TestContext.Current.CancellationToken));
			Assert.Equal(2, scope.Twilio.MessagesSent);

			Assert.True(await scope.Request().SendSMS(TestScope.Number, Message, resendCooldownPeriodInSeconds: 0, cancellationToken: TestContext.Current.CancellationToken));
			Assert.Equal(3, scope.Twilio.MessagesSent);
		}

		[Fact]
		public async Task The_same_message_from_parallel_requests_is_sent_once()
		{
			await using var scope = await TestScope.CreateAsync();
			var secondServer = scope.NewServer();
			scope.Twilio.WhileSending = () => Task.Delay(300);

			var sent = await Task.WhenAll(Enumerable.Range(0, 10).Select(i =>
				scope.Request(i % 2 == 0 ? null : secondServer).SendSMS(TestScope.Number, Message, deliveryConfirmationTimeoutInSeconds: 10, cancellationToken: TestContext.Current.CancellationToken)));

			Assert.All(sent, Assert.True);
			Assert.Equal(1, scope.Twilio.MessagesSent + scope.Plivo.MessagesSent);
		}

		/// <summary>
		/// A server that stopped mid-send leaves its claim behind with the queue already saved: the code
		/// it sent still verifies, and once the claim lapses the number can be sent to again.
		/// </summary>
		[Fact]
		public async Task A_server_stopping_mid_send_neither_loses_the_code_nor_blocks_the_number()
		{
			await using var scope = await TestScope.CreateAsync();
			await scope.SendOtp();
			var sessions = scope.Database.GetCollection<SMSwitchSession>(nameof(SMSwitchSession));
			var update = Builders<SMSwitchSession>.Update;
			await sessions.UpdateManyAsync(_ => true, update
				.Set(session => session.SentAttempts, [])
				.Set(session => session.SendClaim, new SendClaim("stopped", DateTime.UtcNow.AddSeconds(-1))),
				cancellationToken: TestContext.Current.CancellationToken);

			Assert.True((await scope.SendOtp()).IsSent);
			Assert.Equal(2, scope.Twilio.OtpsSent);
			var session = Assert.Single(await scope.Sessions());
			Assert.Null(session.SendClaim);
			Assert.True((await scope.Verify("12345")).Verified);
		}

		/// <summary>Sessions in flight when this version is deployed have neither new field.</summary>
		[Fact]
		public async Task A_session_from_an_earlier_version_can_still_be_resent_and_verified()
		{
			await using var scope = await TestScope.CreateAsync();
			await scope.SendOtp();
			await scope.Database.GetCollection<BsonDocument>(nameof(SMSwitchSession)).UpdateManyAsync(
				new BsonDocument(), new BsonDocument("$unset", new BsonDocument { { "LiveClaimKey", "" }, { "SendClaim", "" } }),
				cancellationToken: TestContext.Current.CancellationToken);

			Assert.True((await scope.SendOtp(cooldown: 0)).IsSent);
			Assert.Equal(1, scope.Plivo.OtpsSent);
			Assert.Single(await scope.Sessions());
			Assert.True((await scope.Verify("12345")).Verified);
		}

		[Fact]
		public async Task A_finished_session_leaves_no_claim_fields_behind()
		{
			await using var scope = await TestScope.CreateAsync();
			await scope.SendOtp();
			await scope.Verify("12345");

			var stored = await scope.Database.GetCollection<BsonDocument>(nameof(SMSwitchSession)).Find(new BsonDocument()).SingleAsync(TestContext.Current.CancellationToken);
			Assert.False(stored.Contains("LiveClaimKey"));
			Assert.False(stored.Contains("SendClaim"));
		}
	}
}
