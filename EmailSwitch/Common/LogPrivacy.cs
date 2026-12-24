using EmailSwitch.Common.DTOs;
using System.Text.RegularExpressions;

namespace EmailSwitch.Common
{
	/// <summary>
	/// What may be written to a log about a person. Logs are copied to more places, and read by more
	/// people, than the database, and nothing here deletes them.
	/// </summary>
	internal static partial class LogPrivacy
	{
		/// <summary>The first letter and the domain: enough to follow one address through a log, not to write to it.</summary>
		internal static string ForLog(this EmailIdentifier email) => email.ToString().ForLog();

		/// <summary>
		/// Text with every address in it shortened the same way. For what a provider or the database
		/// says: a bounce reason, a rejection and a duplicate key error all quote the recipient.
		/// </summary>
		internal static string ForLog(this string? text) =>
			string.IsNullOrEmpty(text) ? string.Empty : Address().Replace(text, "$1***@$2");

		/// <summary>The exception itself when it quotes no address, otherwise its full text without them.</summary>
		internal static Exception ForLog(this Exception exception)
		{
			var text = exception.ToString();
			var safe = text.ForLog();
			return safe == text ? exception : new RedactedException(safe);
		}

		// Deliberately broad: taking something else for an address costs a little detail in a log.
		// The timeout is a guard; the pattern has no nested repetition.
		[GeneratedRegex(@"([^\s@<>()\[\]{}""'`,;:=\\/])[^\s@<>()\[\]{}""'`,;:=\\/]*@([\p{L}\p{N}.-]+)", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 1000)]
		private static partial Regex Address();

		/// <summary>Stands in for an exception in a log, stack trace included.</summary>
		private sealed class RedactedException(string text) : Exception(text)
		{
			public override string ToString() => Message;
		}
	}
}
