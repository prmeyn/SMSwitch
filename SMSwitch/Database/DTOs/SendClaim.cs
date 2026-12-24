using MongoDB.Bson.Serialization.Attributes;

namespace SMSwitch.Database.DTOs
{
	/// <summary>
	/// Held by the one request that is sending for a session. It lapses by itself, so a server that
	/// stops mid-send does not block the session for good.
	/// </summary>
	public sealed record SendClaim(
		string ClaimId,
		[property: BsonDateTimeOptions(Kind = DateTimeKind.Utc)] DateTime ExpiresAtUTC);
}
