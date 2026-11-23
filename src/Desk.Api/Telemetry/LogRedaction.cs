using System.Text.RegularExpressions;
using OpenTelemetry;
using OpenTelemetry.Logs;

namespace Desk.Api.Telemetry;

/// <summary>
/// README §7.3 and ADR-0037 §6: emails and user names never leave the process in an exported log. Runs before the OTLP
/// exporter and replaces the value of every attribute that names a person (<see cref="PersonalKeys"/>) or looks like
/// an email address, and replaces a logged exception with <see cref="RedactedException"/>, whose message and stack
/// text have every email-shaped token removed (A-705-4: an Identity or Postgres message can quote one). The console
/// sink is unchanged (Render keeps it for a short time, inside the platform). The message template is exported, never
/// the formatted message, so the values appear nowhere else.
/// </summary>
public sealed partial class LogRedaction : BaseProcessor<LogRecord>
{
    public const string Redacted = "[redacted]";

    /// <summary>The structured-log keys that carry an account's email, user name or id.</summary>
    internal static readonly HashSet<string> PersonalKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "Email", "User", "UserName", "UserId", "Admin", "Login",
    };

    public override void OnEnd(LogRecord data)
    {
        if (data.Exception is { } exception and not RedactedException)
            data.Exception = new RedactedException(exception);
        if (data.Attributes is not { Count: > 0 } attributes)
            return;
        List<KeyValuePair<string, object?>>? copy = null;
        for (var i = 0; i < attributes.Count; i++)
        {
            var (key, value) = attributes[i];
            if (!IsPersonal(key, value))
                continue;
            copy ??= [.. attributes];
            copy[i] = new(key, Redacted);
        }
        if (copy is not null)
            data.Attributes = copy;
    }

    internal static bool IsPersonal(string key, object? value) =>
        key != "{OriginalFormat}" && (PersonalKeys.Contains(key) || value is string s && s.Contains('@'));

    /// <summary>Every email-shaped token in <paramref name="text"/> replaced with <see cref="Redacted"/>.</summary>
    internal static string Scrub(string text) => EmailShaped().Replace(text, Redacted);

    [GeneratedRegex(@"[^\s@'""()<>\[\],;:=]+@[^\s@'""()<>\[\],;:=]+")]
    private static partial Regex EmailShaped();
}

/// <summary>
/// The exported stand-in for a logged exception: the original type's full name and its message, then its full text
/// (inner exceptions and stack included), with every email-shaped token removed. The exporter writes this type's
/// name as <c>exception.type</c>, so the original type leads the message.
/// </summary>
public sealed class RedactedException(Exception original)
    : Exception(LogRedaction.Scrub($"{original.GetType().FullName}: {original.Message}"))
{
    public override string? StackTrace => original.StackTrace;

    public override string ToString() => LogRedaction.Scrub(original.ToString());
}
