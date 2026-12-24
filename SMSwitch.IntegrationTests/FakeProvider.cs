using HumanLanguages;
using SMSwitch.Common;
using SMSwitch.Common.DTOs;

namespace SMSwitch.IntegrationTests
{
	/// <summary>A provider that sends nothing, counts its calls, and can be held open mid-call.</summary>
	internal sealed class FakeProvider : IServiceMobileNumbers
	{
		private int _otpsSent;
		private int _messagesSent;
		private int _verifications;

		public int OtpsSent => Volatile.Read(ref _otpsSent);
		public int MessagesSent => Volatile.Read(ref _messagesSent);
		public int Verifications => Volatile.Read(ref _verifications);

		public string CorrectOtp { get; init; } = "12345";
		public Func<Task> WhileSending { get; set; } = () => Task.CompletedTask;
		public Func<string, Task> WhileVerifying { get; set; } = _ => Task.CompletedTask;
		public bool Accepts { get; set; } = true;

		public async Task<SMSwitchResponseSendOTP> SendOTP(MobileNumber mobileWithCountryCode, HashSet<LanguageIsoCode> preferredLanguageIsoCodeList, UserAgent userAgent, byte deliveryConfirmationTimeoutInSeconds = 60, CancellationToken cancellationToken = default)
		{
			Interlocked.Increment(ref _otpsSent);
			await WhileSending();
			return new SMSwitchResponseSendOTP { IsSent = Accepts, OtpLength = 5 };
		}

		public async Task<bool> SendSMS(MobileNumber mobileWithCountryCode, string shortMessageServiceMessage, byte deliveryConfirmationTimeoutInSeconds = 60, CancellationToken cancellationToken = default)
		{
			Interlocked.Increment(ref _messagesSent);
			await WhileSending();
			return Accepts;
		}

		public async Task<SMSwitchResponseVerifyOTP> VerifyOTP(MobileNumber mobileWithCountryCode, string OTP, CancellationToken cancellationToken = default)
		{
			Interlocked.Increment(ref _verifications);
			await WhileVerifying(OTP);
			return new SMSwitchResponseVerifyOTP { Verified = OTP == CorrectOtp };
		}
	}
}
