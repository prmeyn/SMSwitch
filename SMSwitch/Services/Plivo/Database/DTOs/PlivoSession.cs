using MongoDB.Bson;
using MongoDB.Bson.Serialization.Attributes;

namespace SMSwitch.Services.Plivo.Database.DTOs
{
	public sealed class PlivoSession
	{
		[BsonId]
		public required string CountryPhoneCodeAndPhoneNumber { get; set; }
		public required string SessionUUID { get; set; }
		/// <summary>
		/// Stored as a document with a date inside, which the TTL index and queries address. Pinned, so an
		/// application changing the driver's default format does not silently stop expiry.
		/// </summary>
		[BsonRepresentation(BsonType.Document)]
		public required DateTimeOffset TimeStamp { get; set; }
		public List<PlivoNotification> Notifications { get; init; } = [];
	}
}
