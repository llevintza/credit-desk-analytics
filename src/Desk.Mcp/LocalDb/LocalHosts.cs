using System.Net;
using System.Net.Sockets;
using Desk.Data;
using Microsoft.Extensions.Configuration;
using Npgsql;

namespace Desk.Mcp.LocalDb;

/// <summary>
/// The local-DB mode's host check (ADR-0031 §3, #558): before anything connects, every data source's connection string
/// must name only local hosts. It is pure string work: no DNS lookup and no socket, so a name that merely resolves to
/// a loopback address (or one that starts with <c>localhost.</c>) is still refused. Neon is never a valid target.
/// Only names that never leave the machine pass: a bare name such as the compose service <c>postgres</c> goes through
/// DNS, and with a resolver search domain it could reach a remote server the string check can't see (#637). The compose
/// stack publishes its database on <c>localhost:5432</c>, so the loopback names cover it.
/// </summary>
internal static class LocalHosts
{
    /// <summary>Every source the read handlers connect to (README §5.1); each falls back to <c>DATABASE_URL</c>.</summary>
    public static readonly IReadOnlyList<string> Sources =
    [
        ConnectionStrings.Core, ConnectionStrings.Market, ConnectionStrings.Surveillance,
        ConnectionStrings.Pricing, ConnectionStrings.Reference, ConnectionStrings.App,
    ];

    /// <summary>Host names allowed as written: loopback only, never a name that needs DNS.</summary>
    private static readonly HashSet<string> Names = new(StringComparer.OrdinalIgnoreCase) { "localhost", "127.0.0.1" };

    public const string Allowed = "localhost, 127.0.0.1 and [::1]";

    /// <summary>
    /// Checks every source. Returns null when all are local, else a message that names the source and the refused host
    /// only, never the connection string (which may carry a password).
    /// </summary>
    public static string? Check(IConfiguration config)
    {
        foreach (var source in Sources)
        {
            string raw;
            try
            {
                raw = ConnectionStrings.Resolve(config, source);
            }
            catch (InvalidOperationException)
            {
                return $"No connection string for the {source} source: set ConnectionStrings__{source} or DATABASE_URL to a local database.";
            }
            catch (Exception e) when (e is ArgumentException or UriFormatException or FormatException)
            {
                return $"The {source} connection string can't be read; fix ConnectionStrings__{source} (or DATABASE_URL).";
            }

            string? hosts;
            try
            {
                hosts = new NpgsqlConnectionStringBuilder(raw).Host;
            }
            catch (Exception e) when (e is ArgumentException or FormatException or KeyNotFoundException)
            {
                return $"The {source} connection string can't be read; fix ConnectionStrings__{source} (or DATABASE_URL).";
            }
            // No host would let Npgsql fall back to PGHOST, which this check can't see: refuse it.
            if (string.IsNullOrWhiteSpace(hosts))
                return $"Refusing --db: the {source} connection string names no host. Name one of {Allowed}.";
            foreach (var entry in hosts.Split(','))
            {
                var host = HostOf(entry);
                if (!IsLocal(host))
                    return $"Refusing --db: the {source} database host '{Printable(host)}' is not local. Only {Allowed} are allowed; "
                        + "Neon and other remote databases are never a target (ADR-0031).";
            }
        }
        return null;
    }

    /// <summary>The host part of one multi-host entry: <c>host</c>, <c>host:port</c>, <c>[v6]</c>, <c>[v6]:port</c> or a bare v6 literal.</summary>
    internal static string HostOf(string entry)
    {
        if (entry.StartsWith('['))
        {
            var close = entry.IndexOf(']');
            if (close < 0) return entry;
            var rest = entry[(close + 1)..];
            // Anything after the bracket but a port makes the whole entry the "host", which then fails the check.
            return rest.Length == 0 || (rest[0] == ':' && rest.Length > 1 && rest[1..].All(char.IsAsciiDigit)) ? entry[..(close + 1)] : entry;
        }
        var colons = entry.Count(c => c == ':');
        if (colons == 1)
        {
            var at = entry.IndexOf(':');
            return entry[(at + 1)..].All(char.IsAsciiDigit) ? entry[..at] : entry;
        }
        return entry; // no port, or a bare IPv6 literal
    }

    /// <summary>
    /// True for <c>localhost</c>, <c>127.0.0.1</c> and the IPv6 loopback in any spelling (<c>::1</c>, <c>[::1]</c>,
    /// <c>0:0:0:0:0:0:0:1</c>), with no scope id. Everything else is refused, including the compose service name
    /// <c>postgres</c>, <c>localhost.evil.com</c>, IPv4-mapped <c>::ffff:127.0.0.1</c>, other 127/8 addresses and Unix socket paths.
    /// </summary>
    internal static bool IsLocal(string host)
    {
        if (host.Length == 0 || host.Any(char.IsWhiteSpace)) return false;
        if (Names.Contains(host)) return true;
        var literal = host.StartsWith('[') && host.EndsWith(']') ? host[1..^1] : host;
        return literal.Contains(':') && !literal.Contains('%')
            && IPAddress.TryParse(literal, out var ip) && ip.AddressFamily == AddressFamily.InterNetworkV6
            && ip.Equals(IPAddress.IPv6Loopback);
    }

    /// <summary>The host as shown in the refusal: control characters dropped and the length capped, so the message stays one line.</summary>
    internal static string Printable(string host)
    {
        var clean = new string([.. host.Where(c => !char.IsControl(c))]);
        return clean.Length <= 120 ? clean : clean[..120] + "…";
    }
}
