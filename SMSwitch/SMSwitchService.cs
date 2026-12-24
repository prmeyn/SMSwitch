using HumanLanguages;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using SMSwitch.Common;
using SMSwitch.Common.DTOs;
using SMSwitch.Countries.Database;
using SMSwitch.Database;
using SMSwitch.Database.DTOs;

namespace SMSwitch
{
	public sealed class SMSwitchService : IServiceMobileNumbers
	{

		private readonly SMSwitchInitializer _smSwitchInitializer;

		private readonly IServiceProvider _serviceProvider;

		private readonly SMSwitchDbService _smSwitchDbService;
		private readonly CountryDbService _countryDbService;
		private readonly ILogger<SMSwitchService> _logger;


		public SMSwitchService(
			SMSwitchInitializer smSwitchInitializer,
			IServiceProvider serviceProvider,
			SMSwitchDbService smSwitchDbService,
			CountryDbService countryDbService,
			ILogger<SMSwitchService> logger
			)
		{
			_smSwitchInitializer = smSwitchInitializer;
			_serviceProvider = serviceProvider;
			_smSwitchDbService = smSwitchDbService;
			_countryDbService = countryDbService;
			_logger = logger;
		}

		/// <summary>
		/// Replaces the switch that used to be repeated in SendOTP, SendSMS and VerifyOTP, each
		/// with its own unreachable <see cref="NotImplementedException"/>. Adding a provider is now
		/// a registration in <see cref="ServiceCollectionExtensions.AddSMSwitchServices"/>.
		/// </summary>
		private IServiceMobileNumbers ProviderFor(SmsProvider smsProvider) =>
			_serviceProvider.GetRequiredKeyedService<IServiceMobileNumbers>(smsProvider);

		// IServiceMobileNumbers is the single-provider contract and carries only the delivery
		// confirmation timeout, because deduplicating repeated sends is this class's job rather than
		// a provider's. Implemented explicitly so that the richer overloads above are what ordinary
		// callers see, with no overload ambiguity. Reached through the interface, the one timeout
		// serves as both, which is exactly how the single parameter used to behave.
		Task<SMSwitchResponseSendOTP> IServiceMobileNumbers.SendOTP(MobileNumber mobileWithCountryCode, HashSet<LanguageIsoCode> preferredLanguageIsoCodeList, UserAgent userAgent, byte deliveryConfirmationTimeoutInSeconds, CancellationToken cancellationToken) =>
			SendOTP(mobileWithCountryCode, preferredLanguageIsoCodeList, userAgent, deliveryConfirmationTimeoutInSeconds, deliveryConfirmationTimeoutInSeconds, cancellationToken);

		Task<bool> IServiceMobileNumbers.SendSMS(MobileNumber mobileWithCountryCode, string shortMessageServiceMessage, byte deliveryConfirmationTimeoutInSeconds, CancellationToken cancellationToken) =>
			SendSMS(mobileWithCountryCode, shortMessageServiceMessage, deliveryConfirmationTimeoutInSeconds, deliveryConfirmationTimeoutInSeconds, cancellationToken);

		private static SMSwitchResponseSendOTP? SentWithin(SMSwitchSession session, byte seconds) =>
			session.SentAttempts.LastOrDefault() is { Response.IsSent: true } latest && latest.AttemptTimeInUTC.AddSeconds(seconds) > DateTimeOffset.UtcNow
				? latest.Response
				: null;

		/// <summary>
		/// A claim outlasts one provider call: the confirmation wait plus time for the API requests
		/// around it. It is renewed for each provider tried.
		/// </summary>
		private static SendClaim NewSendClaim(byte deliveryConfirmationTimeoutInSeconds) =>
			Renewed(new SendClaim(Guid.NewGuid().ToString(), default), deliveryConfirmationTimeoutInSeconds);

		private static SendClaim Renewed(SendClaim claim, byte deliveryConfirmationTimeoutInSeconds) =>
			claim with { ExpiresAtUTC = DateTime.UtcNow.AddSeconds(deliveryConfirmationTimeoutInSeconds + 120) };

		/// <param name="resendCooldownPeriodInSeconds">
		/// How long a repeated send returns the previous result instead of sending again.
		/// </param>
		/// <param name="deliveryConfirmationTimeoutInSeconds">
		/// How long a provider waits for delivery confirmation before giving up. This is what the
		/// call can block for, so keep it short on an interactive request path.
		/// </param>
		public async Task<SMSwitchResponseSendOTP> SendOTP(MobileNumber mobileWithCountryCode, HashSet<LanguageIsoCode> preferredLanguageIsoCodeList, UserAgent userAgent, byte resendCooldownPeriodInSeconds = 60, byte deliveryConfirmationTimeoutInSeconds = 60, CancellationToken cancellationToken = default)
		{
			if (!(mobileWithCountryCode?.IsValid() ?? false))
			{
				_logger.LogWarning("Refusing to send OTP: the mobile number is missing or contains no digits");
				return new SMSwitchResponseSendOTP()
				{
					IsSent = false
				};
			}

			SMSwitchResponseSendOTP? responseSendOTP = null;
			SMSwitchSession? session = null;
			try
			{
				session = await _smSwitchDbService.GetOrCreateAndGetLatestSession(mobileWithCountryCode, cancellationToken);

				if (session is null)
				{
					_logger.LogWarning("Not sending an OTP to {PhoneNumber}: it has opened the maximum of {MaximumUnverifiedSessionsPerHour} sessions in an hour without verifying one", mobileWithCountryCode.CountryPhoneCodeAndPhoneNumber, _smSwitchInitializer.SmsControls.MaximumUnverifiedSessionsPerHour);
					return new SMSwitchResponseSendOTP()
					{
						IsSent = false
					};
				}

				if (SentWithin(session, resendCooldownPeriodInSeconds) is { } alreadySent)
				{
					_logger.LogInformation("OTP already sent to {PhoneNumber} with SessionId: {SessionId}", mobileWithCountryCode.CountryPhoneCodeAndPhoneNumber, session.SessionId);
					return alreadySent;
				}

				var claim = NewSendClaim(deliveryConfirmationTimeoutInSeconds);
				var claimedSession = await _smSwitchDbService.TryClaimSend(session, claim, cancellationToken);
				if (claimedSession is null)
				{
					// Someone else is sending for this number right now. Their result is this caller's too.
					var finished = await _smSwitchDbService.WaitForSend(session, DateTime.UtcNow.AddSeconds(deliveryConfirmationTimeoutInSeconds), cancellationToken);
					return finished?.SentAttempts.LastOrDefault()?.Response ?? new SMSwitchResponseSendOTP() { IsSent = false };
				}

				session = claimedSession;
				Queue<SmsProvider>? smsProvidersQueue = null;
				var attempts = new List<AttemptDetailsSendOTP>();
				try
				{
					// Again, on the session as it was when claimed: another send may have finished in between.
					if (SentWithin(session, resendCooldownPeriodInSeconds) is { } justSent)
					{
						return justSent;
					}

					smsProvidersQueue = ProviderFailover.BuildQueue(
						_smSwitchInitializer.SmsControls,
						mobileWithCountryCode.CountryPhoneCodeAsNumericString,
						session.SmsProvidersQueue);

					responseSendOTP = await ProviderFailover.TrySendThroughQueue(
						smsProvidersQueue,
						hasEarlierAttempts: session.SentAttempts.Any(),
						send: async smsProvider =>
						{
							await _smSwitchDbService.PrepareProviderCall(session, Renewed(claim, deliveryConfirmationTimeoutInSeconds), smsProvidersQueue, cancellationToken);
							return await ProviderFor(smsProvider).SendOTP(mobileWithCountryCode, preferredLanguageIsoCodeList, userAgent, deliveryConfirmationTimeoutInSeconds, cancellationToken);
						},
						succeeded: response => response.IsSent,
						recordAttempt: (smsProvider, response) => attempts.Add(new AttemptDetailsSendOTP(DateTimeOffset.UtcNow, smsProvider, response)));
				}
				finally
				{
					await _smSwitchDbService.FinishSend(session, claim, smsProvidersQueue, attempts);
				}

				if (responseSendOTP == null || !responseSendOTP.IsSent)
				{
					_logger.LogError("Unable to send OTP to {PhoneNumber} with SessionId: {SessionId}", mobileWithCountryCode?.CountryPhoneCodeAndPhoneNumber, session?.SessionId);
				}
			}
			catch (Exception exception)
			{
				_logger.LogError(exception, "Unable to send OTP to {PhoneNumber} with SessionId: {SessionId}", mobileWithCountryCode?.CountryPhoneCodeAndPhoneNumber, session?.SessionId);
			}

			return responseSendOTP ?? new SMSwitchResponseSendOTP() { IsSent = false };
		}

		/// <param name="resendCooldownPeriodInSeconds">
		/// How long a repeated send of the same message to the same number returns the previous
		/// result instead of sending again.
		/// </param>
		/// <param name="deliveryConfirmationTimeoutInSeconds">
		/// How long a provider waits for delivery confirmation before giving up. This is what the
		/// call can block for, so keep it short on an interactive request path.
		/// </param>
		public async Task<bool> SendSMS(MobileNumber mobileWithCountryCode, string shortMessageServiceMessage, byte resendCooldownPeriodInSeconds = 60, byte deliveryConfirmationTimeoutInSeconds = 60, CancellationToken cancellationToken = default)
		{
			if (!(mobileWithCountryCode?.IsValid() ?? false))
			{
				_logger.LogWarning("Refusing to send SMS: the mobile number is missing or contains no digits");
				return false;
			}

			try
			{
				var dedupeKey = SMSwitchDbService.DedupeKeyFor(mobileWithCountryCode, shortMessageServiceMessage);
				if (await _smSwitchDbService.WasRecentlySent(dedupeKey, resendCooldownPeriodInSeconds, cancellationToken))
				{
					_logger.LogInformation("Message already sent to {PhoneNumber}", mobileWithCountryCode.CountryPhoneCodeAndPhoneNumber);
					return true;
				}

				var session = await _smSwitchDbService.GetOrCreateAndGetLatestSendSMSSession(mobileWithCountryCode, shortMessageServiceMessage, cancellationToken);
				var claim = NewSendClaim(deliveryConfirmationTimeoutInSeconds);
				var claimedSession = await _smSwitchDbService.TryClaimSend(session, claim, cancellationToken);
				if (claimedSession is null)
				{
					// Someone else is sending this message right now. Their result is this caller's too.
					var finished = await _smSwitchDbService.WaitForSend(session, DateTime.UtcNow.AddSeconds(deliveryConfirmationTimeoutInSeconds), cancellationToken);
					return finished?.SuccessfullySentTimestampUTC is not null;
				}

				session = claimedSession;
				var isSent = false;
				Queue<SmsProvider>? smsProvidersQueue = null;
				var attempts = new List<AttemptDetailsSendSMS>();
				try
				{
					// Again, now that this session is the live one: a send that finished since the first
					// look has given the live session up, which is how this request came to open its own.
					if (await _smSwitchDbService.WasRecentlySent(dedupeKey, resendCooldownPeriodInSeconds, cancellationToken))
					{
						return true;
					}

					smsProvidersQueue = ProviderFailover.BuildQueue(
						_smSwitchInitializer.SmsControls,
						mobileWithCountryCode.CountryPhoneCodeAsNumericString,
						session.SmsProvidersQueue);

					isSent = await ProviderFailover.TrySendThroughQueue(
						smsProvidersQueue,
						hasEarlierAttempts: session.SentAttempts.Any(),
						send: async smsProvider =>
						{
							await _smSwitchDbService.PrepareProviderCall(session, Renewed(claim, deliveryConfirmationTimeoutInSeconds), smsProvidersQueue, cancellationToken);
							return await ProviderFor(smsProvider).SendSMS(mobileWithCountryCode, shortMessageServiceMessage, deliveryConfirmationTimeoutInSeconds, cancellationToken);
						},
						succeeded: sent => sent,
						recordAttempt: (smsProvider, sent) => attempts.Add(new AttemptDetailsSendSMS(DateTimeOffset.UtcNow, smsProvider, sent)));
				}
				finally
				{
					await _smSwitchDbService.FinishSend(session, claim, smsProvidersQueue, attempts);
				}

				if (!isSent)
				{
					_logger.LogError("Unable to send SMS to {PhoneNumber} with SessionId: {SessionId}", mobileWithCountryCode?.CountryPhoneCodeAndPhoneNumber, session?.SessionId);
				}

				return isSent;
			}
			catch (Exception exception)
			{
				_logger.LogError(exception, "Unable to send SMS to {PhoneNumber} with message: {shortMessageServiceMessage}", mobileWithCountryCode?.CountryPhoneCodeAndPhoneNumber, shortMessageServiceMessage);
				return false;
			}
		}

		public async Task<SMSwitchResponseVerifyOTP> VerifyOTP(MobileNumber mobileWithCountryCode, string OTP, CancellationToken cancellationToken = default)
		{
			if (!(mobileWithCountryCode?.IsValid() ?? false))
			{
				_logger.LogWarning("Refusing to verify OTP: the mobile number is missing or contains no digits");
				return new SMSwitchResponseVerifyOTP()
				{
					Verified = false,
					Expired = true
				};
			}

			try
			{
				var session = await _smSwitchDbService.GetLatestSession(mobileWithCountryCode, cancellationToken);

				if (session is null)
				{
					_logger.LogInformation("Session not found: Unable to verify OTP for {PhoneNumber}", mobileWithCountryCode.CountryPhoneCodeAndPhoneNumber);
				}
				else if (session.SmsProvidersQueue?.Any() ?? false)
				{
					// Claimed before the provider is asked, so guesses in flight together cannot all pass a
					// limit that none of them has been counted against yet.
					if (await _smSwitchDbService.TryReserveVerificationAttempt(session.SessionId, cancellationToken) is not var (reservedSession, reservedAt))
					{
						_logger.LogInformation("No verification attempt left for {PhoneNumber} with SessionId: {SessionId}", mobileWithCountryCode.CountryPhoneCodeAndPhoneNumber, session.SessionId);
						return new SMSwitchResponseVerifyOTP()
						{
							Verified = false,
							Expired = true
						};
					}

					var mobileNumberVerified = await ProviderFor((reservedSession.SmsProvidersQueue ?? session.SmsProvidersQueue).Peek())
						.VerifyOTP(mobileWithCountryCode, OTP, cancellationToken);

					var updatedSession = reservedSession;
					if (mobileNumberVerified.Verified)
					{
						updatedSession = await _smSwitchDbService.RecordSuccessfulVerification(session.SessionId, reservedAt, cancellationToken);
						if (updatedSession is null)
						{
							// The session expired or was verified by a concurrent request while this
							// provider call was in flight, so this success cannot be honoured.
							_logger.LogInformation("Verification succeeded too late to be accepted for {PhoneNumber} with SessionId: {SessionId}", mobileWithCountryCode.CountryPhoneCodeAndPhoneNumber, session.SessionId);
							return new SMSwitchResponseVerifyOTP()
							{
								Verified = false,
								Expired = true
							};
						}

						// Deliberately not awaited: recording the observed number length must not
						// slow down or fail a verification. The continuation keeps a failure from
						// becoming an unobserved task exception.
						_ = _countryDbService.FeedbackAsync(
							countryPhoneCode: mobileWithCountryCode.CountryPhoneCodeAsNumericString,
							phoneNumberLength: (byte)mobileWithCountryCode.PhoneNumberAsNumericString.Length,
							countryIsoCode: mobileWithCountryCode.CountryIsoCode)
							.ContinueWith(
								task => _logger.LogError(task.Exception, "Unable to record country feedback for {CountryIsoCode}", mobileWithCountryCode.CountryIsoCode),
								TaskContinuationOptions.OnlyOnFaulted);
					}

					mobileNumberVerified.Expired = !updatedSession.HasNotExpired(_smSwitchInitializer.SmsControls.MaximumFailedAttemptsToVerify);
					return mobileNumberVerified;
				}
			}
			catch (Exception exception)
			{
				// SendOTP and SendSMS both contain their failures; this method used to let a
				// database error escape to the caller instead.
				_logger.LogError(exception, "Unable to verify OTP for {PhoneNumber}", mobileWithCountryCode.CountryPhoneCodeAndPhoneNumber);
			}

			return new SMSwitchResponseVerifyOTP()
			{
				Verified = false,
				Expired = true
			};
		}
	}
}
