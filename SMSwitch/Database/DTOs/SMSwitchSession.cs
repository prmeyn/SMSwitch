using MongoDB.Bson;
using MongoDB.Bson.Serialization.Attributes;
using SMSwitch.Common;

namespace SMSwitch.Database.DTOs
{
	public sealed class SMSwitchSession
	{
		[BsonId]
		public required string SessionId { get; init; }
		public required string CountryPhoneCodeAndPhoneNumber { get; init; }
		public required DateTimeOffset StartTimeUTC { get; init; }
		public DateTimeOffset? SuccessfullyVerifiedTimestampUTC { get; set; }
		/// <summary>
		/// Stored as a document with a date inside, which the TTL index and queries address. Pinned, so an
		/// application changing the driver's default format does not silently stop expiry.
		/// </summary>
		[BsonRepresentation(BsonType.Document)]
		public required DateTimeOffset ExpiryTimeUTC { get; init; }
		public Queue<SmsProvider>? SmsProvidersQueue { get; set; }
		public List<AttemptDetailsSendOTP> SentAttempts { get; init; } = [];
		public List<DateTimeOffset> FailedVerificationAttemptsDateTimeOffset { get; set; } = [];

		/// <summary>
		/// The phone number, while this is its live session. A sparse unique index on it allows one live session at a time; it is
		/// unset once the session is finished. Absent rather than null when not held, because a sparse
		/// index does include nulls.
		/// </summary>
		[BsonIgnoreIfNull]
		public string? LiveClaimKey { get; set; }

		/// <summary>Present while a request is sending for this session.</summary>
		[BsonIgnoreIfNull]
		public SendClaim? SendClaim { get; set; }

		internal bool HasNotExpired(byte maximumFailedAttemptsToVerify) =>
			(SmsProvidersQueue?.Any() ?? true) && // if it has become empty from failed attempts then it has expired
			FailedVerificationAttemptsDateTimeOffset.Count() < maximumFailedAttemptsToVerify &&
			SuccessfullyVerifiedTimestampUTC == null &&
			DateTimeOffset.UtcNow < ExpiryTimeUTC;
	}
}
