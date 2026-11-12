using System.Globalization;

namespace Desk.Api.Analytics;

/// <summary>
/// ADR-0034 §6's heuristic thresholds (#649), read once at start. Each is a whole number in its range; anything else
/// keeps the default and logs a warning (the README §13.2 convention).
/// </summary>
public sealed class AccessAlertOptions
{
    public const string AccountFailuresKey = "ACCESS_ALERT_ACCOUNT_FAILURES";
    public const string AccountWindowKey = "ACCESS_ALERT_ACCOUNT_WINDOW_MINUTES";
    public const string AddressFailuresKey = "ACCESS_ALERT_ADDRESS_FAILURES";
    public const string AddressWindowKey = "ACCESS_ALERT_ADDRESS_WINDOW_MINUTES";
    public const string AddressAccountsKey = "ACCESS_ALERT_ADDRESS_ACCOUNTS";
    public const string TravelHoursKey = "ACCESS_ALERT_TRAVEL_HOURS";
    public const string TravelAddressesKey = "ACCESS_ALERT_TRAVEL_ADDRESSES";
    public const string NewUaKey = "ACCESS_ALERT_NEW_UA";
    public const string KeysPerBatchKey = "ACCESS_ALERT_KEYS_PER_BATCH";

    public AccessAlertOptions(IConfiguration config, ILogger<AccessAlertOptions> logger)
    {
        AccountFailures = Setting(config, logger, AccountFailuresKey, 5, 2, 100);
        AccountWindow = TimeSpan.FromMinutes(Setting(config, logger, AccountWindowKey, 15, 1, 1_440));
        AddressFailures = Setting(config, logger, AddressFailuresKey, 10, 2, 1_000);
        AddressWindow = TimeSpan.FromMinutes(Setting(config, logger, AddressWindowKey, 60, 1, 1_440));
        AddressAccounts = Setting(config, logger, AddressAccountsKey, 3, 2, 100);
        TravelWindow = TimeSpan.FromHours(Setting(config, logger, TravelHoursKey, 12, 1, 168));
        TravelAddresses = Setting(config, logger, TravelAddressesKey, 3, 1, 100);
        KeysPerBatch = Setting(config, logger, KeysPerBatchKey, 32, 1, 256);
        NewUserAgent = Flag(config, logger, NewUaKey, true);
    }

    /// <summary>H1: this many failures for one subject key inside <see cref="AccountWindow"/>.</summary>
    public int AccountFailures { get; }
    public TimeSpan AccountWindow { get; }
    /// <summary>H2: this many failures from one address inside <see cref="AddressWindow"/>…</summary>
    public int AddressFailures { get; }
    public TimeSpan AddressWindow { get; }
    /// <summary>…or failures for this many distinct subjects from it.</summary>
    public int AddressAccounts { get; }
    /// <summary>H3: successful sign-ins of one key inside this window from more than one country…</summary>
    public TimeSpan TravelWindow { get; }
    /// <summary>…or, where no country is known, from more than this many addresses.</summary>
    public int TravelAddresses { get; }
    /// <summary>H4 on or off.</summary>
    public bool NewUserAgent { get; }
    /// <summary>At most this many distinct keys are evaluated per written batch; the rest wait for the next one.</summary>
    public int KeysPerBatch { get; }

    internal static int Setting(IConfiguration config, ILogger logger, string key, int fallback, int min, int max)
    {
        var value = config[key];
        if (string.IsNullOrWhiteSpace(value)) return fallback;
        if (int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var v) && v >= min && v <= max) return v;
        logger.LogWarning("{Key} must be a whole number from {Min} to {Max}; keeping the default of {Default}.", key, min, max, fallback);
        return fallback;
    }

    private static bool Flag(IConfiguration config, ILogger logger, string key, bool fallback)
    {
        var value = config[key];
        if (string.IsNullOrWhiteSpace(value)) return fallback;
        if (bool.TryParse(value.Trim(), out var v)) return v;
        logger.LogWarning("{Key} must be true or false; keeping the default of {Default}.", key, fallback);
        return fallback;
    }
}
