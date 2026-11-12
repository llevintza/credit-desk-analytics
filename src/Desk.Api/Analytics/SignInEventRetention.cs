using System.Globalization;
using Desk.Api.Retention;
using Desk.Data.App;
using Microsoft.EntityFrameworkCore;

namespace Desk.Api.Analytics;

/// <summary>
/// Retention and the size cap of <c>app.sign_in_event</c> (ADR-0034 §5, ADR-0022 mechanism, #648):
/// <list type="bullet">
/// <item>Rows older than <c>SIGNIN_EVENT_RETENTION_DAYS</c> (90, 1–365) go first, oldest first; then, above
/// <c>SIGNIN_EVENT_MAX_ROWS</c> (20,000, 1,000–40,000), the oldest rows by id. Each batch is its own statement and commit.</item>
/// <item><b>After a write:</b> the audit writer runs it when it's due: once per 24 h, or early once
/// <see cref="EarlyPurgeAfterWrites"/> events have been written since the last purge, so a spray can't grow the table
/// past the cap plus that many rows (22,000 ≈ 4.87 MB, ADR-0034 §C).</item>
/// <item><b>When idle:</b> one more slot on the shared <see cref="RetentionPurgeTimer"/> (#654): a clock-only
/// <see cref="IsDue"/>, force-claimed in the same wake as the other slots, never a timer or a daily wake of its own.</item>
/// </list>
/// <item><c>app.access_alert</c> (#649) shares the slot: alerts whose <c>last_at</c> is older than the same window go,
/// then, above <c>ACCESS_ALERT_MAX_ROWS</c> (2,000, 100–5,000), the oldest acknowledged alerts and then the oldest open
/// ones. <see cref="AccessAlertEvaluator"/> also trims to the cap as soon as it adds an alert.</item>
/// Any setting that isn't a whole number in its range keeps the default, with a warning.
/// </summary>
public sealed class SignInEventRetention : IRetentionSlot
{
    public const string DaysConfigKey = "SIGNIN_EVENT_RETENTION_DAYS";
    public const string MaxRowsConfigKey = "SIGNIN_EVENT_MAX_ROWS";
    public const int DefaultDays = 90, MinDays = 1, MaxDays = 365;
    public const int DefaultMaxRows = 20_000, MinMaxRows = 1_000, MaxMaxRows = 40_000;
    public const int EarlyPurgeAfterWrites = 2_000;
    public const string AlertMaxRowsConfigKey = "ACCESS_ALERT_MAX_ROWS";
    public const int DefaultAlertMaxRows = 2_000, MinAlertMaxRows = 100, MaxAlertMaxRows = 5_000;
    public static readonly TimeSpan PurgeInterval = TimeSpan.FromHours(24);
    /// <summary>Rows per DELETE: the whole table at its cap fits in two, each far under the 10 s command timeout.</summary>
    public const int DefaultBatchSize = 10_000;

    private readonly RetentionClaim _claim;
    private long _writtenSinceClaim;

    public SignInEventRetention(IConfiguration config, TimeProvider time, ILogger<SignInEventRetention> logger)
    {
        _claim = new RetentionClaim(time, PurgeInterval);
        Window = TimeSpan.FromDays(Setting(config, logger, DaysConfigKey, DefaultDays, MinDays, MaxDays));
        MaxRows = Setting(config, logger, MaxRowsConfigKey, DefaultMaxRows, MinMaxRows, MaxMaxRows);
        AlertMaxRows = Setting(config, logger, AlertMaxRowsConfigKey, DefaultAlertMaxRows, MinAlertMaxRows, MaxAlertMaxRows);
    }

    /// <summary>The newest this many access alerts are kept (ADR-0034 §6).</summary>
    public int AlertMaxRows { get; }

    /// <summary>Rows with <c>at</c> older than now minus this window are purged.</summary>
    public TimeSpan Window { get; }

    /// <summary>The newest this many rows are kept, whatever their age.</summary>
    public int MaxRows { get; }

    internal int BatchSize { get; init; } = DefaultBatchSize;

    /// <summary>Whether a purge is due now: a clock read, no database (the idle timer's check).</summary>
    public bool IsDue => _claim.IsDue;

    /// <summary>Events written since the last claimed purge (tests).</summary>
    internal long WrittenSincePurge => Interlocked.Read(ref _writtenSinceClaim);

    /// <summary>Counts events the writer has just saved toward the early purge.</summary>
    public void Written(int count) => Interlocked.Add(ref _writtenSinceClaim, count);

    /// <summary>
    /// The writer's purge: when due (24 h, or <see cref="EarlyPurgeAfterWrites"/> writes since the last one), purges and
    /// returns how many rows went; otherwise null without touching the database.
    /// </summary>
    public Task<int?> PurgeAfterWriteAsync(AppDbContext db, CancellationToken ct) =>
        PurgeAsync(db, force: WrittenSincePurge >= EarlyPurgeAfterWrites, releaseOnFailure: false, ct);

    internal async Task<int?> PurgeAsync(AppDbContext db, bool force, bool releaseOnFailure, CancellationToken ct)
    {
        if (_claim.TryClaim(force) is not { } lease) return null;
        using (lease)
        {
            var written = Interlocked.Exchange(ref _writtenSinceClaim, 0);
            try
            {
                var cutoff = lease.Now - Window;
                return await ByAgeAsync(db, cutoff, ct) + await ByCapAsync(db, ct)
                    + await db.AccessAlerts.Where(a => a.LastAt < cutoff).ExecuteDeleteAsync(ct)
                    + await AccessAlertEvaluator.TrimAsync(db, AlertMaxRows, ct);
            }
            catch when (releaseOnFailure)
            {
                lease.Release();
                Interlocked.Add(ref _writtenSinceClaim, written);
                throw;
            }
        }
    }

    // A time range on ix_sign_in_event_at per batch, as AuditRetention does (ADR-0022): ties at the edge make a batch a
    // few rows larger, never smaller.
    private async Task<int> ByAgeAsync(AppDbContext db, DateTimeOffset cutoff, CancellationToken ct)
    {
        var total = 0;
        DateTimeOffset? edge;
        do
        {
            edge = await db.SignInEvents.Where(e => e.At < cutoff).OrderBy(e => e.At).Skip(BatchSize - 1)
                .Select(e => (DateTimeOffset?)e.At).FirstOrDefaultAsync(ct);
            total += edge is { } at
                ? await db.SignInEvents.Where(e => e.At <= at).ExecuteDeleteAsync(ct)
                : await db.SignInEvents.Where(e => e.At < cutoff).ExecuteDeleteAsync(ct);
        }
        while (edge is not null);
        return total;
    }

    // Above the cap, the oldest rows by id (the primary key), a batch at a time.
    private async Task<int> ByCapAsync(AppDbContext db, CancellationToken ct)
    {
        var total = 0;
        while (true)
        {
            var excess = await db.SignInEvents.CountAsync(ct) - MaxRows;
            if (excess <= 0) return total;
            var edge = await db.SignInEvents.OrderBy(e => e.Id).Skip(Math.Min(excess, BatchSize) - 1)
                .Select(e => e.Id).FirstAsync(ct);
            total += await db.SignInEvents.Where(e => e.Id <= edge).ExecuteDeleteAsync(ct);
        }
    }

    string IRetentionSlot.Name => "Sign-in event";

    async Task<bool> IRetentionSlot.PurgeOnTimerAsync(AppDbContext db, bool releaseOnFailure, ILogger logger, CancellationToken ct)
    {
        if (await PurgeAsync(db, force: true, releaseOnFailure, ct) is not { } deleted) return false;
        logger.LogInformation("Purged {Count} sign-in events and access alerts (older than {Days} days or over {Max} and {AlertMax} rows; timer).", deleted, Window.TotalDays, MaxRows, AlertMaxRows);
        return true;
    }

    private static int Setting(IConfiguration config, ILogger logger, string key, int fallback, int min, int max)
    {
        var value = config[key];
        if (string.IsNullOrWhiteSpace(value)) return fallback;
        if (int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var v) && v >= min && v <= max) return v;
        logger.LogWarning("{Key} must be a whole number from {Min} to {Max}; keeping the default of {Default}.", key, min, max, fallback);
        return fallback;
    }
}
