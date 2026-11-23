using System.Diagnostics;
using OpenTelemetry;

namespace Desk.Api.Telemetry;

/// <summary>
/// ADR-0037 §5 (A-705-3): runs before the exporter and removes the span attributes that identify a visitor or the
/// database login. That covers the client address and User-Agent (ADR-0038 never exports a User-Agent), the query
/// string (already <c>Redacted</c> by the instrumentations; dropped so not even its keys leave), and the query on
/// outbound URLs. On database spans it removes the user and the host. <c>db.query.text</c> stays: every client value
/// is a parameter (the SQL-safety rule), and Npgsql never records parameter values.
/// </summary>
public sealed class SpanScrubber : BaseProcessor<Activity>
{
    /// <summary>Removed from every span.</summary>
    internal static readonly string[] Dropped =
    [
        "user_agent.original", "client.address", "client.port", "network.peer.address", "network.peer.port", "url.query",
        "db.user", "db.connection_string",
    ];

    /// <summary>Also removed from database spans: the database host (the managed instance's name).</summary>
    internal static readonly string[] DroppedOnDatabase = ["server.address", "server.port"];

    public override void OnEnd(Activity data)
    {
        foreach (var key in Dropped)
            if (data.GetTagItem(key) is not null) data.SetTag(key, null);
        if (data.Source.Name == "Npgsql")
            foreach (var key in DroppedOnDatabase)
                if (data.GetTagItem(key) is not null) data.SetTag(key, null);
        if (data.GetTagItem("url.full") is string url && WithoutQuery(url) is { } trimmed)
            data.SetTag("url.full", trimmed);
    }

    /// <summary>The URL without its query and fragment, or null when it has neither.</summary>
    internal static string? WithoutQuery(string url)
    {
        var cut = url.IndexOfAny(['?', '#']);
        return cut < 0 ? null : url[..cut];
    }
}
