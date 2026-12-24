using MongoDB.Bson;
using MongoDB.Bson.Serialization.Attributes;
using SMSwitch.Common;

namespace SMSwitch.Database.DTOs
{
	public sealed class SMSwitchSendSMSSession
	{
		[BsonId]
		public required string SessionId { get; init; }
		/// <summary>
		/// Hash of the recipient and the message text, used to find an in-flight session for the
		/// same message. It deliberately is not the _id: Mongo refuses to modify _id, so a session
		/// keyed by this hash could never be superseded once the first one completed.
		/// </summary>
		public required string DedupeKey { get; init; }
		public required string CountryPhoneCodeAndPhoneNumber { get; init; }
		/// <summary>
		/// The text, on sessions written by 10.6.0 and earlier; empty since. What it said is not needed to
		/// recognise a repeat (<see cref="DedupeKey"/>), and it stayed readable for the whole retention.
		/// </summary>
		[BsonDefaultValue("")]
		[BsonIgnoreIfDefault]
		public required string ShortMessageServiceMessage { get; init; }
		public required DateTimeOffset StartTimeUTC { get; init; }
		/// <summary>
		/// Stored as a document with a date inside, which the TTL index and queries address. Pinned, so an
		/// application changing the driver's default format does not silently stop expiry.
		/// </summary>
		[BsonRepresentation(BsonType.Document)]
		public required DateTimeOffset ExpiryTimeUTC { get; init; }
		public Queue<SmsProvider>? SmsProvidersQueue { get; set; }
		public List<AttemptDetailsSendSMS> SentAttempts { get; init; } = [];
		public List<DateTimeOffset> FailedAttemptsDateTimeOffset { get; set; } = [];
		public DateTimeOffset? SuccessfullySentTimestampUTC { get; set; }

		/// <summary>
		/// The <see cref="DedupeKey"/>, while this is its live session. A sparse unique index on it allows one live session at a time; it is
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
			FailedAttemptsDateTimeOffset.Count() < maximumFailedAttemptsToVerify &&
			SuccessfullySentTimestampUTC == null &&
			DateTimeOffset.UtcNow < ExpiryTimeUTC;
	}
}
