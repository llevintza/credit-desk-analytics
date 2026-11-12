using System.Net;
using MaxMind.Db;

namespace Desk.Api.Analytics;

/// <summary>
/// ADR-0034 §7 (B2): the country of a client address from DB-IP's "IP to Country Lite" (CC BY 4.0, "IP Geolocation by
/// DB-IP"), an MMDB file at <c>GEOIP_COUNTRY_DB_PATH</c>, read memory-mapped with <c>MaxMind.Db</c>.
/// <para>
/// The file is optional. Local, compose, CI and Testcontainers runs have none, and the image gets one only with #658
/// (a pinned, checksum-verified file in <c>deploy/Dockerfile</c>). Without it, or when it can't be read, every country is
/// <c>null</c> (B4 behaviour), logged once. The file is opened on the first lookup, never fetched.
/// </para>
/// </summary>
public sealed class CountryLookup : IDisposable
{
    public const string PathKey = "GEOIP_COUNTRY_DB_PATH";

    private readonly Lazy<Reader?> _reader;

    public CountryLookup(IConfiguration config, ILogger<CountryLookup> logger)
    {
        var path = config[PathKey];
        _reader = new Lazy<Reader?>(() => Open(path, logger), LazyThreadSafetyMode.ExecutionAndPublication);
    }

    /// <summary>The file opened (after the first lookup); diagnostics and tests.</summary>
    internal bool Available => _reader.Value is not null;

    /// <summary>ISO 3166-1 alpha-2 in upper case, or null: no file, not found, or not a two-letter code.</summary>
    public string? Find(IPAddress? address)
    {
        if (address is null || _reader.Value is not { } reader) return null;
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        try
        {
            var record = reader.Find<Dictionary<string, object>>(address);
            return record?.GetValueOrDefault("country") is Dictionary<string, object> country
                   && country.GetValueOrDefault("iso_code") is string { Length: 2 } iso
                   && char.IsAsciiLetter(iso[0]) && char.IsAsciiLetter(iso[1])
                ? iso.ToUpperInvariant()
                : null;
        }
        catch (Exception ex) when (ex is InvalidDatabaseException or DeserializationException)
        {
            return null; // a damaged or unexpected record: unknown, as if the file had none
        }
    }

    private static Reader? Open(string? path, ILogger logger)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            logger.LogInformation("{Key} is not set: sign-in countries are recorded as unknown.", PathKey);
            return null;
        }
        try
        {
            return new Reader(path, FileAccessMode.MemoryMapped);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDatabaseException or ArgumentException)
        {
            logger.LogWarning("The GeoIP country file at {Key} could not be read ({Error}): sign-in countries are recorded as unknown.",
                PathKey, ex.GetType().Name);
            return null;
        }
    }

    public void Dispose()
    {
        if (_reader.IsValueCreated) _reader.Value?.Dispose();
    }
}
