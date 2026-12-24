namespace SMSwitch.IntegrationTests
{
	public sealed class VerificationTests
	{
		/// <summary>The cap has to hold for guesses in flight together, not only for one after another.</summary>
		[Fact]
		public async Task Parallel_guesses_reach_the_provider_no_more_often_than_the_cap()
		{
			await using var scope = await TestScope.CreateAsync();
			await scope.SendOtp();
			scope.Twilio.WhileVerifying = _ => Task.Delay(100);

			var responses = await Task.WhenAll(Enumerable.Range(0, 50).Select(_ => scope.Verify("00000")));

			Assert.All(responses, response => Assert.False(response.Verified));
			Assert.Equal(3, scope.Twilio.Verifications);
		}

		[Fact]
		public async Task The_third_guess_may_still_be_the_right_one()
		{
			await using var scope = await TestScope.CreateAsync();
			await scope.SendOtp();

			Assert.False((await scope.Verify("00000")).Expired);
			Assert.False((await scope.Verify("00000")).Expired);
			Assert.True((await scope.Verify("12345")).Verified);

			// Only the wrong guesses are on record.
			Assert.Equal(2, Assert.Single(await scope.Sessions()).FailedVerificationAttemptsDateTimeOffset.Count);
		}

		[Fact]
		public async Task The_last_wrong_guess_reports_the_session_expired()
		{
			await using var scope = await TestScope.CreateAsync();
			await scope.SendOtp();

			await scope.Verify("00000");
			await scope.Verify("00000");

			Assert.True((await scope.Verify("00000")).Expired);
			Assert.False((await scope.Verify("12345")).Verified);
			Assert.Equal(3, scope.Twilio.Verifications);
		}

		[Fact]
		public async Task Only_one_of_two_parallel_correct_guesses_is_accepted()
		{
			await using var scope = await TestScope.CreateAsync();
			await scope.SendOtp();
			// The provider says yes to both.
			scope.Twilio.WhileVerifying = _ => Task.Delay(100);

			var responses = await Task.WhenAll(scope.Verify("12345"), scope.Verify("12345"));

			Assert.Single(responses, response => response.Verified);
		}

		/// <summary>A send waits on its provider for up to a minute; what happens meanwhile must survive it.</summary>
		[Fact]
		public async Task A_resend_keeps_the_failures_recorded_while_it_was_sending()
		{
			await using var scope = await TestScope.CreateAsync();
			await scope.SendOtp();
			var sending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
			var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
			scope.Plivo.WhileSending = () => { sending.TrySetResult(); return finish.Task; };

			var resend = scope.SendOtp(cooldown: 0);
			await sending.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
			await scope.Verify("00000");
			await scope.Verify("00000");
			finish.SetResult();
			Assert.True((await resend).IsSent);

			var session = Assert.Single(await scope.Sessions());
			Assert.Equal(2, session.FailedVerificationAttemptsDateTimeOffset.Count);
			Assert.Equal(2, session.SentAttempts.Count);
		}

		[Fact]
		public async Task A_resend_does_not_undo_a_verification()
		{
			await using var scope = await TestScope.CreateAsync();
			await scope.SendOtp();
			var sending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
			var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
			scope.Plivo.WhileSending = () => { sending.TrySetResult(); return finish.Task; };

			var resend = scope.SendOtp(cooldown: 0);
			await sending.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
			Assert.True((await scope.Verify("12345")).Verified);
			finish.SetResult();
			await resend;

			Assert.NotNull(Assert.Single(await scope.Sessions()).SuccessfullyVerifiedTimestampUTC);
		}
	}
}
