using EmailSwitch.EmailTemplates.DTOs;
using MongoDB.Bson.Serialization.Attributes;

namespace EmailSwitch.Database.DTOs
{
	/// <summary>
	/// A session's rendered email, kept so a resend carries the same code. It holds that code in
	/// cleartext, along with the recipient's verified numbers and addresses, so it lives apart from the
	/// session: a TTL index can only delete whole documents, and this one has to go when the code
	/// expires while the session stays for <c>SessionRetentionDays</c>.
	/// </summary>
	internal sealed class EmailSwitchRenderedEmail
	{
		[BsonId]
		public required string SessionId { get; init; }

		public required EmailContent Content { get; init; }

		[BsonDateTimeOptions(Kind = DateTimeKind.Utc)]
		public required DateTime ExpiresAtUTC { get; init; }
	}
}
