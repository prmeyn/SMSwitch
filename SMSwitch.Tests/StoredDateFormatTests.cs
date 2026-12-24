using MongoDB.Bson;
using MongoDB.Bson.Serialization.Attributes;
using SMSwitch.Database.DTOs;
using SMSwitch.Services.Plivo.Database.DTOs;
using System.Reflection;

namespace SMSwitch.Tests
{
	/// <summary>
	/// The TTL indexes address the date inside the document a DateTimeOffset is stored as. An application
	/// that changes the driver's default format would otherwise stop expiry without any error.
	/// </summary>
	public sealed class StoredDateFormatTests
	{
		[Theory]
		[InlineData(typeof(SMSwitchSession), nameof(SMSwitchSession.ExpiryTimeUTC))]
		[InlineData(typeof(SMSwitchSendSMSSession), nameof(SMSwitchSendSMSSession.ExpiryTimeUTC))]
		[InlineData(typeof(PlivoSession), nameof(PlivoSession.TimeStamp))]
		public void Fields_with_a_TTL_index_have_their_format_pinned(Type type, string property) =>
			Assert.Equal(BsonType.Document, type.GetProperty(property)!.GetCustomAttribute<BsonRepresentationAttribute>()?.Representation);
	}
}
