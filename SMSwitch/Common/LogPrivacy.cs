using SMSwitch.Common.DTOs;

namespace SMSwitch.Common
{
	/// <summary>
	/// What may be written to a log about a person. Logs are copied to more places, and read by more
	/// people, than the database, and nothing here deletes them.
	/// </summary>
	internal static class LogPrivacy
	{
		/// <summary>The country code and last two digits: enough to follow one number through a log, not to call it.</summary>
		internal static string ForLog(this MobileNumber? number)
		{
			if (number is null)
			{
				return "<none>";
			}
			var national = number.PhoneNumberAsNumericString;
			return $"{number.CountryPhoneCodeAsNumericString}***{(national.Length > 5 ? national[^2..] : "")}";
		}

		/// <summary>
		/// Text from a provider or the database, without the number (or message) it may quote back:
		/// "Invalid parameter `To`: +4512345678", or a duplicate key error naming its key.
		/// </summary>
		internal static string? ForLog(this string? text, MobileNumber? number, string? message = null)
		{
			if (string.IsNullOrEmpty(text))
			{
				return text;
			}
			if (!string.IsNullOrEmpty(message))
			{
				text = text.Replace(message, "<message>");
			}
			if (number is not null && number.IsValid())
			{
				text = text
					.Replace(number.CountryPhoneCodeAndPhoneNumber, number.ForLog())
					.Replace(number.PhoneNumberAsNumericString, "***");
			}
			return text;
		}

		/// <summary>The exception itself when it quotes nothing personal, otherwise its full text without that.</summary>
		internal static Exception ForLog(this Exception exception, MobileNumber? number, string? message = null)
		{
			var text = exception.ToString();
			var safe = text.ForLog(number, message)!;
			return safe == text ? exception : new RedactedException(safe);
		}

		/// <summary>Stands in for an exception in a log, stack trace included.</summary>
		private sealed class RedactedException(string text) : Exception(text)
		{
			public override string ToString() => Message;
		}
	}
}
