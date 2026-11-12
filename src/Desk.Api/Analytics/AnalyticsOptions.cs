using System.Text.RegularExpressions;

namespace Desk.Api.Analytics;

/// <summary>
/// ADR-0034 §2's runtime analytics configuration, read once at start. Every value comes from a Render env var that Leo
/// sets (#650); nothing is committed, and with nothing set the client analytics are inert.
/// <list type="bullet">
/// <item><c>ANALYTICS_UMAMI_WEBSITE_ID</c>: a UUID, served to the SPA on <c>/health</c>; anything else counts as unset, with a warning.</item>
/// <item><c>ANALYTICS_GA_MEASUREMENT_ID</c> (<c>G-…</c>) and <c>ANALYTICS_GA_API_SECRET</c>: GA is on only when both are set and the id
/// is well-formed. Neither is ever sent to the browser or written to a log.</item>
/// </list>
/// </summary>
public sealed partial class AnalyticsOptions
{
    public const string UmamiWebsiteIdKey = "ANALYTICS_UMAMI_WEBSITE_ID";
    public const string GaMeasurementIdKey = "ANALYTICS_GA_MEASUREMENT_ID";
    public const string GaApiSecretKey = "ANALYTICS_GA_API_SECRET";

    public AnalyticsOptions(IConfiguration config, ILogger<AnalyticsOptions> logger)
    {
        var umami = config[UmamiWebsiteIdKey]?.Trim();
        if (!string.IsNullOrEmpty(umami))
        {
            if (Guid.TryParseExact(umami, "D", out var id))
                UmamiWebsiteId = id.ToString("D");
            else
                logger.LogWarning("{Key} is not a UUID; Umami stays off.", UmamiWebsiteIdKey);
        }

        var measurement = config[GaMeasurementIdKey]?.Trim();
        var secret = config[GaApiSecretKey]?.Trim();
        if (string.IsNullOrEmpty(measurement) && string.IsNullOrEmpty(secret)) return;
        if (string.IsNullOrEmpty(measurement) || string.IsNullOrEmpty(secret))
            logger.LogWarning("GA needs both {Id} and {Secret}; GA stays off.", GaMeasurementIdKey, GaApiSecretKey);
        else if (!MeasurementId().IsMatch(measurement))
            logger.LogWarning("{Id} is not a GA4 measurement id (G-…); GA stays off.", GaMeasurementIdKey);
        else
            (GaMeasurementId, GaApiSecret) = (measurement, secret);
    }

    /// <summary>Lower-case UUID, or null when unset or malformed.</summary>
    public string? UmamiWebsiteId { get; }

    public string? GaMeasurementId { get; }

    /// <summary>The Measurement Protocol API secret: server-side only, never logged.</summary>
    internal string? GaApiSecret { get; }

    public bool GaEnabled => GaMeasurementId is not null;

    /// <summary>The <c>/health</c> field: static, no database.</summary>
    public AnalyticsHealth Health => new(UmamiWebsiteId, GaEnabled);

    [GeneratedRegex("^G-[A-Z0-9]{4,20}$")]
    private static partial Regex MeasurementId();
}

/// <summary>ADR-0034 §2: <c>/health</c>'s <c>analytics</c> object, the shape the SPA reads (#647, <c>AnalyticsConfig</c>).</summary>
public sealed record AnalyticsHealth(string? UmamiWebsiteId, bool GaEnabled);
