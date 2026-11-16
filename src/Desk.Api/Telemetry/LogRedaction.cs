using OpenTelemetry;
using OpenTelemetry.Logs;

namespace Desk.Api.Telemetry;

/// <summary>
/// README §7.3 and ADR-0037 §6: emails and user names never leave the process in an exported log. Runs before the OTLP
/// exporter and replaces the value of every attribute that names a person (<see cref="PersonalKeys"/>) or looks like
/// an email address. The console sink is unchanged (Render keeps it for a short time, inside the platform).
/// The message template is exported, never the formatted message, so the values appear nowhere else.
/// </summary>
public sealed class LogRedaction : BaseProcessor<LogRecord>
{
    public const string Redacted = "[redacted]";

    /// <summary>The structured-log keys that carry an account's email, user name or id.</summary>
    internal static readonly HashSet<string> PersonalKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "Email", "User", "UserName", "UserId", "Admin", "Login",
    };

    public override void OnEnd(LogRecord data)
    {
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
}
