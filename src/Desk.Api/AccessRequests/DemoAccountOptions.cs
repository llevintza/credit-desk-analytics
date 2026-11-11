using System.Globalization;
using Desk.Api.Positions;

namespace Desk.Api.AccessRequests;

/// <summary>
/// What an approved demo request becomes (ADR-0029 §5, §6; D4), read once at start-up. A value out of range keeps the
/// default and logs a warning (the <c>AUDIT_RETENTION_DAYS</c> shape); it never stops the app.
/// </summary>
public sealed class DemoAccountOptions
{
    public const string DaysConfigKey = "DEMO_ACCOUNT_DAYS";
    public const string MaxConfigKey = "DEMO_ACCOUNTS_MAX";
    public const string PortfoliosConfigKey = "DEMO_PORTFOLIOS";
    public const int DefaultDays = 14;
    public const int MaxDays = 90;
    public const int DefaultMax = 25;
    public const int MaxMax = 100;

    public DemoAccountOptions(IConfiguration config, ILogger<DemoAccountOptions> logger)
    {
        Days = WholeNumber(config, DaysConfigKey, DefaultDays, MaxDays, logger);
        MaxActive = WholeNumber(config, MaxConfigKey, DefaultMax, MaxMax, logger);
        Portfolios = ParsePortfolios(config[PortfoliosConfigKey], logger);
        // EntitlementsMode.Create validates the value at start-up; here only "is it grants" matters.
        GrantsMode = string.Equals((config[EntitlementsMode.ConfigKey] ?? "").Trim(), "grants", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>The account's <c>ExpiresAt</c> is approval time plus this many days.</summary>
    public int Days { get; }

    /// <summary>Active (unexpired, not disabled) demo accounts at which approval is refused with 409.</summary>
    public int MaxActive { get; }

    /// <summary>The new account's portfolio grants (ADR-0021), sorted and de-duplicated; empty when unset.</summary>
    public IReadOnlyList<int> Portfolios { get; }

    /// <summary><c>ENTITLEMENTS_MODE=grants</c>: an approval with no <see cref="Portfolios"/> would see nothing, so it's refused.</summary>
    public bool GrantsMode { get; }

    private static int WholeNumber(IConfiguration config, string key, int fallback, int max, ILogger logger)
    {
        var value = config[key];
        if (string.IsNullOrWhiteSpace(value))
            return fallback;
        if (int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n >= 1 && n <= max)
            return n;
        logger.LogWarning("{Key} must be a whole number from 1 to {Max}; keeping the default of {Default}.", key, max, fallback);
        return fallback;
    }

    /// <summary>
    /// Comma-separated positive portfolio ids. Any bad part drops the whole list (a partial list would grant the wrong
    /// set without anyone noticing): approval then grants nothing, and in grants mode is refused.
    /// </summary>
    internal static int[] ParsePortfolios(string? value, ILogger logger)
    {
        if (string.IsNullOrWhiteSpace(value))
            return [];
        var ids = new SortedSet<int>();
        foreach (var part in value.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            if (!int.TryParse(part, NumberStyles.None, CultureInfo.InvariantCulture, out var id) || id <= 0)
            {
                logger.LogWarning("{Key} must be comma-separated positive portfolio ids; ignoring it, so demo accounts get no grants.", PortfoliosConfigKey);
                return [];
            }
            ids.Add(id);
        }
        return [.. ids];
    }
}
