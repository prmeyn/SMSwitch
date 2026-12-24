using Meyn.Utilities;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using MongoDB.Bson;
using MongoDB.Driver;
using MongoDbService;
using SMSwitch.Common;
using SMSwitch.Common.DTOs;
using SMSwitch.Database.DTOs;

namespace SMSwitch.Database
{
	public sealed class SMSwitchDbService : IHostedService
	{
		private IMongoCollection<SMSwitchSession> _smSwitchSessionCollection;
		private IMongoCollection<SMSwitchSendSMSSession> _smSwitchSendSmsSessionCollection;
		private readonly LiveSessions<SMSwitchSession> _liveSessions;
		private readonly LiveSessions<SMSwitchSendSMSSession> _liveSendSmsSessions;
		private readonly SMSwitchInitializer _smSwitchInitializer;

		/// <summary>
		/// A single number should only ever have a handful of live sessions at once, so reading
		/// more than this many candidates means something else has gone wrong.
		/// </summary>
		private const int MaximumCandidateSessionsToConsider = 10;

		private readonly ILogger<SMSwitchDbService> _logger;

		/// <summary>
		/// Sessions are the audit trail, so they outlive their usefulness for verification by a grace
		/// period rather than disappearing the moment they lapse. How long is
		/// <c>SMSwitchSettings:Controls:SessionRetentionDays</c>; null keeps them indefinitely.
		/// </summary>
		private TimeSpan? SessionRetentionAfterExpiry =>
			_smSwitchInitializer.SmsControls.SessionRetentionDays > 0
				? TimeSpan.FromDays(_smSwitchInitializer.SmsControls.SessionRetentionDays)
				: null;

		public SMSwitchDbService(
			MongoService mongoService,
			SMSwitchInitializer smSwitchInitializer,
			ILogger<SMSwitchDbService> logger)
		{
			_smSwitchInitializer = smSwitchInitializer;
			_logger = logger;

			_smSwitchSessionCollection = mongoService.Database.GetCollection<SMSwitchSession>(nameof(SMSwitchSession), new MongoCollectionSettings() { ReadConcern = ReadConcern.Majority, WriteConcern = WriteConcern.WMajority });

			_smSwitchSendSmsSessionCollection = mongoService.Database.GetCollection<SMSwitchSendSMSSession>(nameof(SMSwitchSendSMSSession), new MongoCollectionSettings() { ReadConcern = ReadConcern.Majority, WriteConcern = WriteConcern.WMajority });

			_liveSessions = new(
				_smSwitchSessionCollection,
				failuresField: nameof(SMSwitchSession.FailedVerificationAttemptsDateTimeOffset),
				completedField: nameof(SMSwitchSession.SuccessfullyVerifiedTimestampUTC),
				MaximumFailedAttempts);
			_liveSendSmsSessions = new(
				_smSwitchSendSmsSessionCollection,
				failuresField: nameof(SMSwitchSendSMSSession.FailedAttemptsDateTimeOffset),
				completedField: nameof(SMSwitchSendSMSSession.SuccessfullySentTimestampUTC),
				MaximumFailedAttempts);
		}

		private byte MaximumFailedAttempts => _smSwitchInitializer.SmsControls.MaximumFailedAttemptsToVerify;

		/// <summary>
		/// Creates the indexes the queries in this service rely on. This used to be started from
		/// the constructor and never awaited, so a failure was discarded silently and the first
		/// queries could run before the index existed.
		/// </summary>
		public async Task StartAsync(CancellationToken cancellationToken)
		{
			var indexKeys = Builders<SMSwitchSession>.IndexKeys.Ascending(x => x.CountryPhoneCodeAndPhoneNumber);
			await _smSwitchSessionCollection.Indexes.CreateOneAsync(new CreateIndexModel<SMSwitchSession>(indexKeys), cancellationToken: cancellationToken);

			// DedupeKey is what GetLatestSendSMSSession looks up by, so it needs its own index now
			// that it is no longer the _id.
			var sendSmsIndexKeys = Builders<SMSwitchSendSMSSession>.IndexKeys.Ascending(x => x.DedupeKey);
			await _smSwitchSendSmsSessionCollection.Indexes.CreateOneAsync(new CreateIndexModel<SMSwitchSendSMSSession>(sendSmsIndexKeys), cancellationToken: cancellationToken);

			await _liveSessions.EnsureIndexAsync(cancellationToken);
			await _liveSendSmsSessions.EnsureIndexAsync(cancellationToken);

			// The driver stores a DateTimeOffset as a { DateTime, Ticks, Offset } document, and a
			// TTL index needs a real BSON date, so these go on the DateTime sub-field rather than
			// on ExpiryTimeUTC itself.
			await TtlIndexes.EnsureAsync(
				_smSwitchSessionCollection,
				$"{nameof(SMSwitchSession.ExpiryTimeUTC)}.DateTime",
				SessionRetentionAfterExpiry,
				_logger,
				cancellationToken);

			await TtlIndexes.EnsureAsync(
				_smSwitchSendSmsSessionCollection,
				$"{nameof(SMSwitchSendSMSSession.ExpiryTimeUTC)}.DateTime",
				SessionRetentionAfterExpiry,
				_logger,
				cancellationToken);
		}

		public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

		private FilterDefinition<SMSwitchSession> Filter(MobileNumber mobileWithCountryCode) => Builders<SMSwitchSession>.Filter.Eq(t => t.CountryPhoneCodeAndPhoneNumber, mobileWithCountryCode.CountryPhoneCodeAndPhoneNumber);
		private FilterDefinition<SMSwitchSession> Filter(string sessionId) => Builders<SMSwitchSession>.Filter.Eq(t => t.SessionId, sessionId);
		private FilterDefinition<SMSwitchSendSMSSession> FilterSendSMSSessionByDedupeKey(string dedupeKey) => Builders<SMSwitchSendSMSSession>.Filter.Eq(t => t.DedupeKey, dedupeKey);

		internal Task<SMSwitchSession?> GetOrCreateAndGetLatestSession(MobileNumber mobileWithCountryCode, CancellationToken cancellationToken = default)
		{
			var key = mobileWithCountryCode.CountryPhoneCodeAndPhoneNumber;
			return _liveSessions.GetOrCreateAsync(
				key,
				getLive: () => GetLatestSession(mobileWithCountryCode, cancellationToken),
				mayOpen: () => IsUnderSessionLimit(mobileWithCountryCode, cancellationToken),
				create: () => new SMSwitchSession()
				{
					SessionId = Guid.NewGuid().ToString(),
					LiveClaimKey = key,
					CountryPhoneCodeAndPhoneNumber = key,
					StartTimeUTC = DateTimeOffset.UtcNow,
					ExpiryTimeUTC = DateTimeOffset.UtcNow.AddSeconds(_smSwitchInitializer.SmsControls.SessionTimeoutInSeconds)
				},
				cancellationToken);
		}

		/// <summary>
		/// Whether this number may open another session. The attempt limit is per session, so without
		/// this a guesser asks for a new code and gets a fresh set of guesses, each one also costing a
		/// message. Sessions whose code never went out are left out, so a provider outage does not lock
		/// out everyone who retried during it.
		/// </summary>
		private async Task<bool> IsUnderSessionLimit(MobileNumber mobileWithCountryCode, CancellationToken cancellationToken)
		{
			var maximum = _smSwitchInitializer.SmsControls.MaximumUnverifiedSessionsPerHour;
			if (maximum <= 0)
			{
				return true;
			}

			var filter = Builders<SMSwitchSession>.Filter;
			var opened = await _smSwitchSessionCollection.CountDocumentsAsync(
				Filter(mobileWithCountryCode)
					& filter.Eq(t => t.SuccessfullyVerifiedTimestampUTC, null)
					& filter.Gt(t => t.StartTimeUTC, DateTimeOffset.UtcNow.AddHours(-1))
					& (filter.ElemMatch(t => t.SentAttempts, attempt => attempt.Response.IsSent)
						| filter.SizeGt(t => t.FailedVerificationAttemptsDateTimeOffset, 0)),
				new CountOptions { Limit = maximum },
				cancellationToken);

			return opened < maximum;
		}

		internal Task<SMSwitchSession?> TryClaimSend(SMSwitchSession session, SendClaim claim, CancellationToken cancellationToken = default) =>
			_liveSessions.TryClaimSendAsync(session.SessionId, claim, cancellationToken);

		internal Task<SMSwitchSession?> WaitForSend(SMSwitchSession session, DateTime deadline, CancellationToken cancellationToken = default) =>
			_liveSessions.WaitForSendAsync(session.SessionId, current => current.SendClaim, deadline, cancellationToken);

		internal Task PrepareProviderCall(SMSwitchSession session, SendClaim claim, Queue<SmsProvider> queue, CancellationToken cancellationToken = default) =>
			_liveSessions.PrepareProviderCallAsync(session.SessionId, claim, queue, cancellationToken);

		internal Task FinishSend(SMSwitchSession session, SendClaim claim, Queue<SmsProvider>? queue, IReadOnlyCollection<AttemptDetailsSendOTP> attempts) =>
			_liveSessions.FinishSendAsync(session.SessionId, claim, queue,
				attempts.Count == 0 ? null : Builders<SMSwitchSession>.Update.PushEach(t => t.SentAttempts, attempts));

		/// <summary>
		/// Claims one verification attempt before the provider is asked, or returns null when there is
		/// none left or the session is finished. Counting only after the provider had answered let every
		/// guess already in flight past <c>MaximumFailedAttemptsToVerify</c>.
		///
		/// The attempt is entered as a failure straight away, so a guess whose outcome is never learned
		/// still counts. <see cref="RecordSuccessfulVerification"/> takes it back out.
		/// </summary>
		internal async Task<(SMSwitchSession Session, DateTimeOffset ReservedAt)?> TryReserveVerificationAttempt(string sessionId, CancellationToken cancellationToken = default)
		{
			if (MaximumFailedAttempts == 0)
			{
				return null;
			}

			var reservedAt = DateTimeOffset.UtcNow;
			var session = await _smSwitchSessionCollection.FindOneAndUpdateAsync(
				Unfinished(sessionId) & Builders<SMSwitchSession>.Filter.Not(
					Builders<SMSwitchSession>.Filter.SizeGte(t => t.FailedVerificationAttemptsDateTimeOffset, MaximumFailedAttempts)),
				Builders<SMSwitchSession>.Update.Push(t => t.FailedVerificationAttemptsDateTimeOffset, reservedAt),
				new FindOneAndUpdateOptions<SMSwitchSession, SMSwitchSession?> { ReturnDocument = ReturnDocument.After },
				cancellationToken);

			return session is null ? null : (session, reservedAt);
		}

		/// <summary>
		/// Marks the session verified, but only while it is still unverified and unexpired, so one of two
		/// parallel correct guesses is accepted. The attempt limit is not tested again: this guess was
		/// admitted when it was reserved.
		/// </summary>
		internal async Task<SMSwitchSession?> RecordSuccessfulVerification(string sessionId, DateTimeOffset reservedAt, CancellationToken cancellationToken = default)
		{
			return await _smSwitchSessionCollection.FindOneAndUpdateAsync(
				Unfinished(sessionId),
				Builders<SMSwitchSession>.Update
					.Set(t => t.SuccessfullyVerifiedTimestampUTC, DateTimeOffset.UtcNow)
					.Pull(t => t.FailedVerificationAttemptsDateTimeOffset, reservedAt)
					.Unset(t => t.LiveClaimKey),
				new FindOneAndUpdateOptions<SMSwitchSession, SMSwitchSession?> { ReturnDocument = ReturnDocument.After },
				cancellationToken);
		}

		private FilterDefinition<SMSwitchSession> Unfinished(string sessionId) =>
			Filter(sessionId)
			& Builders<SMSwitchSession>.Filter.Eq(t => t.SuccessfullyVerifiedTimestampUTC, null)
			& Builders<SMSwitchSession>.Filter.Gt(t => t.ExpiryTimeUTC, DateTimeOffset.UtcNow);

		internal async Task<SMSwitchSession?> GetLatestSession(MobileNumber mobileWithCountryCode, CancellationToken cancellationToken = default)
		{
			var filter = Filter(mobileWithCountryCode)
				& Builders<SMSwitchSession>.Filter.Gt(t => t.ExpiryTimeUTC, DateTimeOffset.UtcNow)
				& Builders<SMSwitchSession>.Filter.Eq(t => t.SuccessfullyVerifiedTimestampUTC, null);

			// HasNotExpired applies conditions the filter above does not, so the newest match is not
			// necessarily usable and this cannot be Limit(1). It is bounded all the same: without a
			// limit this materialised every unexpired unverified session for the number.
			var candidateRecords = await _smSwitchSessionCollection.Find(filter)
				.SortByDescending(record => record.ExpiryTimeUTC)
				.Limit(MaximumCandidateSessionsToConsider)
				.ToListAsync(cancellationToken);

			return candidateRecords.FirstOrDefault(r => r.HasNotExpired(_smSwitchInitializer.SmsControls.MaximumFailedAttemptsToVerify));
		}

		internal static string DedupeKeyFor(MobileNumber mobileWithCountryCode, string shortMessageServiceMessage) =>
			CryptoUtils.ComputeSha512Hash($"{mobileWithCountryCode.CountryPhoneCodeAndPhoneNumber}-{shortMessageServiceMessage}");

		/// <summary>
		/// Whether this message went out within the cooldown. Asked of finished sessions, because a
		/// session is finished by the very send the cooldown is about.
		/// </summary>
		internal async Task<bool> WasRecentlySent(string dedupeKey, byte cooldownInSeconds, CancellationToken cancellationToken = default) =>
			cooldownInSeconds > 0 && await _smSwitchSendSmsSessionCollection.Find(
				FilterSendSMSSessionByDedupeKey(dedupeKey)
				& Builders<SMSwitchSendSMSSession>.Filter.Gt(t => t.SuccessfullySentTimestampUTC, DateTimeOffset.UtcNow.AddSeconds(-cooldownInSeconds)))
				.AnyAsync(cancellationToken);

		internal async Task<SMSwitchSendSMSSession> GetOrCreateAndGetLatestSendSMSSession(MobileNumber mobileWithCountryCode, string shortMessageServiceMessage, CancellationToken cancellationToken = default)
		{
			var dedupeKey = DedupeKeyFor(mobileWithCountryCode, shortMessageServiceMessage);

			// Completed or expired sessions with the same dedupe key are left as they are, so re-sending
			// the same text to the same number later starts a new session.
			var session = await _liveSendSmsSessions.GetOrCreateAsync(
				dedupeKey,
				getLive: () => GetLatestSendSMSSession(dedupeKey, cancellationToken),
				mayOpen: () => Task.FromResult(true),
				create: () => new SMSwitchSendSMSSession()
				{
					SessionId = Guid.NewGuid().ToString(),
					LiveClaimKey = dedupeKey,
					DedupeKey = dedupeKey,
					CountryPhoneCodeAndPhoneNumber = mobileWithCountryCode.CountryPhoneCodeAndPhoneNumber,
					ShortMessageServiceMessage = shortMessageServiceMessage,
					StartTimeUTC = DateTimeOffset.UtcNow,
					ExpiryTimeUTC = DateTimeOffset.UtcNow.AddSeconds(_smSwitchInitializer.SmsControls.SessionTimeoutInSeconds)
				},
				cancellationToken);

			return session!;
		}

		internal Task<SMSwitchSendSMSSession?> TryClaimSend(SMSwitchSendSMSSession session, SendClaim claim, CancellationToken cancellationToken = default) =>
			_liveSendSmsSessions.TryClaimSendAsync(session.SessionId, claim, cancellationToken);

		internal Task<SMSwitchSendSMSSession?> WaitForSend(SMSwitchSendSMSSession session, DateTime deadline, CancellationToken cancellationToken = default) =>
			_liveSendSmsSessions.WaitForSendAsync(session.SessionId, current => current.SendClaim, deadline, cancellationToken);

		internal Task PrepareProviderCall(SMSwitchSendSMSSession session, SendClaim claim, Queue<SmsProvider> queue, CancellationToken cancellationToken = default) =>
			_liveSendSmsSessions.PrepareProviderCallAsync(session.SessionId, claim, queue, cancellationToken);

		internal Task FinishSend(SMSwitchSendSMSSession session, SendClaim claim, Queue<SmsProvider>? queue, IReadOnlyCollection<AttemptDetailsSendSMS> attempts)
		{
			if (attempts.Count == 0)
			{
				return _liveSendSmsSessions.FinishSendAsync(session.SessionId, claim, queue, outcome: null);
			}

			var outcome = Builders<SMSwitchSendSMSSession>.Update
				.PushEach(t => t.SentAttempts, attempts)
				.PushEach(t => t.FailedAttemptsDateTimeOffset, attempts.Where(attempt => !attempt.IsSent).Select(attempt => attempt.AttemptTimeInUTC));

			if (attempts.FirstOrDefault(attempt => attempt.IsSent) is { } sent)
			{
				outcome = outcome.Set(t => t.SuccessfullySentTimestampUTC, sent.AttemptTimeInUTC).Unset(t => t.LiveClaimKey);
			}

			return _liveSendSmsSessions.FinishSendAsync(session.SessionId, claim, queue, outcome);
		}

		private async Task<SMSwitchSendSMSSession?> GetLatestSendSMSSession(string dedupeKey, CancellationToken cancellationToken = default)
		{
			var filter = FilterSendSMSSessionByDedupeKey(dedupeKey)
				& Builders<SMSwitchSendSMSSession>.Filter.Gt(t => t.ExpiryTimeUTC, DateTimeOffset.UtcNow)
				& Builders<SMSwitchSendSMSSession>.Filter.Eq(t => t.SuccessfullySentTimestampUTC, null);

			var candidateRecords = await _smSwitchSendSmsSessionCollection.Find(filter)
				.SortByDescending(record => record.ExpiryTimeUTC)
				.Limit(MaximumCandidateSessionsToConsider)
				.ToListAsync(cancellationToken);

			return candidateRecords.FirstOrDefault(r => r.HasNotExpired(_smSwitchInitializer.SmsControls.MaximumFailedAttemptsToVerify));
		}
	}
}
