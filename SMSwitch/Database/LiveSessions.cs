using MongoDB.Bson;
using MongoDB.Driver;
using SMSwitch.Common;
using SMSwitch.Database.DTOs;

namespace SMSwitch.Database
{
	/// <summary>
	/// What the OTP and the plain-SMS session collections share: at most one live session per key, and
	/// at most one request sending for a session at a time. Both are decided by the server, because
	/// two requests - or two servers - can arrive at the same moment.
	///
	/// Fields are addressed by name so one implementation serves both documents, which call their
	/// failure list and their completion timestamp different things.
	/// </summary>
	internal sealed class LiveSessions<TSession>
	{
		internal const string LiveClaimKeyField = nameof(SMSwitchSession.LiveClaimKey);
		internal const string SendClaimField = nameof(SMSwitchSession.SendClaim);
		private const string QueueField = nameof(SMSwitchSession.SmsProvidersQueue);
		// The BSON date inside the document a DateTimeOffset is stored as.
		private const string ExpiryField = $"{nameof(SMSwitchSession.ExpiryTimeUTC)}.DateTime";
		private const string SendClaimIdField = $"{SendClaimField}.{nameof(SendClaim.ClaimId)}";
		private const string SendClaimExpiryField = $"{SendClaimField}.{nameof(SendClaim.ExpiresAtUTC)}";

		private static readonly FilterDefinitionBuilder<TSession> _filter = Builders<TSession>.Filter;
		private static readonly UpdateDefinitionBuilder<TSession> _update = Builders<TSession>.Update;

		private readonly IMongoCollection<TSession> _collection;
		private readonly string _failuresField;
		private readonly string _completedField;
		private readonly byte _maximumFailures;

		internal LiveSessions(IMongoCollection<TSession> collection, string failuresField, string completedField, byte maximumFailures)
		{
			_collection = collection;
			_failuresField = failuresField;
			_completedField = completedField;
			_maximumFailures = maximumFailures;
		}

		/// <summary>
		/// The unique index that makes opening a session atomic. Sparse, so it covers only sessions
		/// holding the key, and sessions written before the field existed are left out.
		/// </summary>
		internal Task EnsureIndexAsync(CancellationToken cancellationToken) =>
			_collection.Indexes.CreateOneAsync(
				new CreateIndexModel<TSession>(
					Builders<TSession>.IndexKeys.Ascending(LiveClaimKeyField),
					new CreateIndexOptions { Unique = true, Sparse = true }),
				cancellationToken: cancellationToken);

		/// <summary>The live session for the key, a new one, or null when <paramref name="mayOpen"/> refuses a new one.</summary>
		internal async Task<TSession?> GetOrCreateAsync(string key, Func<Task<TSession?>> getLive, Func<Task<bool>> mayOpen, Func<TSession> create, CancellationToken cancellationToken)
		{
			for (var attempt = 0; attempt < 20; attempt++)
			{
				if (await getLive() is { } live)
				{
					return live;
				}

				await ReleaseUnusableAsync(key, cancellationToken);

				if (!await mayOpen())
				{
					return default;
				}

				var session = create();
				try
				{
					await _collection.InsertOneAsync(session, cancellationToken: cancellationToken);
					return session;
				}
				catch (MongoWriteException exception) when (exception.WriteError?.Category == ServerErrorCategory.DuplicateKey)
				{
					// Another request opened it first. Majority reads may not show it for a moment.
					await Task.Delay(TimeSpan.FromMilliseconds(50), cancellationToken);
				}
			}

			throw new InvalidOperationException("Another request holds the live session but it could not be read.");
		}

		/// <summary>
		/// Takes the key from a session nothing can use any more. The conditions mirror HasNotExpired:
		/// a session it still accepts must keep its key, and one it refuses must not block a new one.
		/// </summary>
		private Task ReleaseUnusableAsync(string key, CancellationToken cancellationToken) =>
			_collection.UpdateManyAsync(
				_filter.Eq(LiveClaimKeyField, key) & _filter.Or(
					_filter.Ne(_completedField, BsonNull.Value),
					_filter.Lte(ExpiryField, DateTime.UtcNow),
					_filter.Size(QueueField, 0),
					_maximumFailures == 0 ? _filter.Empty : _filter.Exists($"{_failuresField}.{_maximumFailures - 1}")),
				_update.Unset(LiveClaimKeyField),
				cancellationToken: cancellationToken);

		/// <summary>
		/// Claims the right to send, returning the session as it stands now, or null when another
		/// request holds it or the session is finished.
		/// </summary>
		internal async Task<TSession?> TryClaimSendAsync(string sessionId, SendClaim claim, CancellationToken cancellationToken)
		{
			var now = DateTime.UtcNow;
			return await _collection.FindOneAndUpdateAsync(
				_filter.Eq("_id", sessionId)
					& _filter.Eq(_completedField, BsonNull.Value)
					& _filter.Gt(ExpiryField, now)
					& (_filter.Exists(SendClaimField, false) | _filter.Lte(SendClaimExpiryField, now)),
				_update.Set(SendClaimField, claim),
				new FindOneAndUpdateOptions<TSession, TSession?> { ReturnDocument = ReturnDocument.After },
				cancellationToken);
		}

		/// <summary>
		/// Saves the queue and extends the claim just before a provider is called. Saving it first is
		/// what lets a code be verified that arrives before its send has finished, or after the sending
		/// server stopped.
		/// </summary>
		internal async Task PrepareProviderCallAsync(string sessionId, SendClaim claim, Queue<SmsProvider> queue, CancellationToken cancellationToken)
		{
			var result = await _collection.UpdateOneAsync(
				HeldBy(sessionId, claim),
				_update.Combine(_update.Set(QueueField, queue), _update.Set(SendClaimExpiryField, claim.ExpiresAtUTC)),
				cancellationToken: cancellationToken);

			if (result.MatchedCount == 0)
			{
				throw new InvalidOperationException($"The claim to send for session {sessionId} was lost, so nothing more is sent.");
			}
		}

		/// <summary>
		/// Records what was sent and gives the claim back. Only the fields a send owns are written: the
		/// provider call can take a minute, and replacing the document erased whatever was recorded
		/// meanwhile, wrong guesses included.
		/// </summary>
		internal async Task FinishSendAsync(string sessionId, SendClaim claim, Queue<SmsProvider>? queue, UpdateDefinition<TSession>? outcome)
		{
			// Not cancellable: the message has gone out whether or not the caller is still there.
			var updates = new List<UpdateDefinition<TSession>> { _update.Unset(SendClaimField) };
			if (queue is not null)
			{
				updates.Add(_update.Set(QueueField, queue));
			}
			if (outcome is not null)
			{
				updates.Add(outcome);
			}

			var result = await _collection.UpdateOneAsync(HeldBy(sessionId, claim), _update.Combine(updates));
			if (result.MatchedCount == 0 && outcome is not null)
			{
				// The claim lapsed and may be someone else's now. The attempts still happened.
				await _collection.UpdateOneAsync(_filter.Eq("_id", sessionId), outcome);
			}
		}

		private static FilterDefinition<TSession> HeldBy(string sessionId, SendClaim claim) =>
			_filter.Eq("_id", sessionId) & _filter.Eq(SendClaimIdField, claim.ClaimId);

		/// <summary>
		/// Waits for the request holding the claim and returns the session it left behind, or null if
		/// it had not finished by <paramref name="deadline"/>.
		/// </summary>
		internal async Task<TSession?> WaitForSendAsync(string sessionId, Func<TSession, SendClaim?> claimOf, DateTime deadline, CancellationToken cancellationToken)
		{
			while (true)
			{
				var session = await _collection.Find(_filter.Eq("_id", sessionId)).FirstOrDefaultAsync(cancellationToken);
				if (session is null || claimOf(session) is not { } claim || claim.ExpiresAtUTC <= DateTime.UtcNow)
				{
					return session;
				}
				if (DateTime.UtcNow >= deadline)
				{
					return default;
				}
				await Task.Delay(TimeSpan.FromMilliseconds(250), cancellationToken);
			}
		}
	}
}
