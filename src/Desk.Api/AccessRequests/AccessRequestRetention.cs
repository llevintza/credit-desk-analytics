using Desk.Api.Retention;
using Desk.Data.App;

namespace Desk.Api.AccessRequests;

/// <summary>
/// Retention for demo access requests and demo accounts (ADR-0029 §4, D6, #542) on the ADR-0022 pattern: a purge is
/// due at most once per <see cref="PurgeInterval"/> per process. It runs right after an admin decision
/// (<see cref="PurgeAfterWriteAsync"/>, while the database is awake anyway), and as a slot on the shared idle
/// <see cref="RetentionPurgeTimer"/>, whose checks touch the database only when a purge is due. An anonymous
/// access-request submit nudges that timer (<see cref="RetentionNudge"/>), so the submit never waits on the purge
/// (#639). Never at start-up.
/// The slot is a <see cref="RetentionClaim"/>: two callers can't both purge, and no claim, not even the timer's forced
/// one, starts a second purge while one is in flight (R652-1).
/// </summary>
/// <remarks>
/// What goes, and when, is <see cref="AccessRequestPurge"/>: pending and rejected requests after the window, approved
/// ones the window after their account expires, and accounts marked <c>is_demo</c> the window after they expire, with
/// their sessions, grants and presets. Accounts from <c>Desk.UserAdmin</c> or <c>DEMO_ACCOUNTS_JSON</c> are never touched.
/// </remarks>
public sealed class AccessRequestRetention : IRetentionSlot
{
    public const string DaysConfigKey = "ACCESS_REQUEST_RETENTION_DAYS";
    public const int DefaultDays = 30;
    public const int MaxDays = 365;
    public static readonly TimeSpan PurgeInterval = TimeSpan.FromHours(24);
    /// <summary>Batches after a write stop after this long; the slot is released so the next write carries on.</summary>
    public static readonly TimeSpan PurgeBudget = TimeSpan.FromSeconds(5);
    public const string LogCategory = "Desk.Api.AccessRequests.Retention";

    private readonly TimeProvider _time;
    private readonly RetentionClaim _claim;

    public AccessRequestRetention(IConfiguration config, TimeProvider time, ILogger<AccessRequestRetention> logger)
    {
        _time = time;
        _claim = new RetentionClaim(time, PurgeInterval);
        var value = config[DaysConfigKey];
        var days = DefaultDays;
        if (!string.IsNullOrWhiteSpace(value))
        {
            if (int.TryParse(value, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var d)
                && d is >= 1 and <= MaxDays)
                days = d;
            else
                logger.LogWarning("{Key} must be a whole number of days from 1 to {Max}; keeping the default of {Default}.",
                    DaysConfigKey, MaxDays, DefaultDays);
        }
        Window = TimeSpan.FromDays(days);
    }

    /// <summary>Requests and demo accounts are purged this long after the instant their class counts from.</summary>
    public TimeSpan Window { get; }

    internal int BatchSize { get; init; } = AccessRequestPurge.DefaultBatchSize;

    /// <summary>
    /// When a purge is due, deletes expired demo accounts (with their requests), then requests past retention, in
    /// batches that each commit; otherwise returns <c>null</c> without touching the database. The slot is claimed
    /// before the first batch, so a failure is retried next interval (or, with <paramref name="releaseOnFailure"/>,
    /// at the next check); batches that committed stay deleted. Out of <paramref name="budget"/> with work left, the
    /// slot is released so the next caller carries on.
    /// </summary>
    internal Task<AccessRequestPurgeResult?> PurgeIfDueAsync(AppDbContext db, TimeSpan budget, bool releaseOnFailure, CancellationToken ct) =>
        PurgeIfDueAsync(db, budget, releaseOnFailure, force: false, ct);

    /// <summary>
    /// As above; with <paramref name="force"/> the slot is claimed even when it isn't due, so the idle timer can run
    /// this purge in the same wake as the other retention slots and keep them in phase (#639). Even forced, it returns
    /// <c>null</c> while another access-request purge is in flight (R652-1, <see cref="RetentionClaim"/>).
    /// </summary>
    internal async Task<AccessRequestPurgeResult?> PurgeIfDueAsync(AppDbContext db, TimeSpan budget, bool releaseOnFailure, bool force, CancellationToken ct)
    {
        if (_claim.TryClaim(force) is not { } lease) return null;
        using (lease)
        {
            var now = lease.Now;
            var total = AccessRequestPurgeResult.None;
            // Accounts first, so an approved request goes in the same transaction as its account; then the other requests.
            // A full batch means there may be more of that class.
            bool accountsLeft = true, requestsLeft = true;
            try
            {
                while (_time.GetUtcNow() - now < budget)
                {
                    if (accountsLeft)
                    {
                        var batch = await AccessRequestPurge.DemoAccountBatchAsync(db, now, Window, BatchSize, AccessRequestAdminEndpoints.DecisionLock, ct);
                        total = total.Add(batch);
                        accountsLeft = batch.Accounts >= BatchSize;
                        continue;
                    }
                    var requests = await AccessRequestPurge.RequestBatchAsync(db, now, Window, BatchSize, AccessRequestAdminEndpoints.DecisionLock, ct);
                    total = total.Add(new AccessRequestPurgeResult(requests, 0));
                    requestsLeft = requests >= BatchSize;
                    if (!requestsLeft) break;
                }
            }
            catch when (releaseOnFailure)
            {
                lease.Release();
                throw;
            }

            if (accountsLeft || requestsLeft) lease.Release(); // out of budget with work left: the next caller carries on
            return total;
        }
    }

    /// <summary>
    /// The write-triggered purge (ADR-0022): called by the admin decision endpoints once their own transaction is
    /// done. A failure is logged and never changes the caller's response; it keeps the slot, so it's retried the
    /// next interval (or sooner by the timer's quick retries), not on every request.
    /// </summary>
    internal async Task PurgeAfterWriteAsync(AppDbContext db, ILoggerFactory loggers, CancellationToken ct)
    {
        try
        {
            if (await PurgeIfDueAsync(db, PurgeBudget, releaseOnFailure: false, ct) is { } purged)
                Log(loggers.CreateLogger(LogCategory), purged, "write");
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            loggers.CreateLogger(LogCategory).LogWarning(ex, "Access-request retention purge failed (after a write); retrying at the next interval.");
        }
        catch (OperationCanceledException)
        {
            // The caller went away; committed batches stay deleted and the slot is retried the next interval.
        }
    }

    internal void Log(ILogger logger, AccessRequestPurgeResult purged, string trigger) =>
        logger.LogInformation("Purged {Requests} access requests and {Accounts} demo accounts past {Days} days of retention ({Trigger}).",
            purged.Requests, purged.Accounts, Window.TotalDays, trigger);

    /// <summary>Whether a purge is due now: a clock read, no database (#639: the idle timer checks before it opens a context).</summary>
    public bool IsDue => _claim.IsDue;

    /// <summary>Whether an access-request purge is running right now (tests).</summary>
    internal bool InFlight => _claim.InFlight;

    string IRetentionSlot.Name => "Access-request";

    async Task<bool> IRetentionSlot.PurgeOnTimerAsync(AppDbContext db, bool releaseOnFailure, ILogger logger, CancellationToken ct)
    {
        if (await PurgeIfDueAsync(db, TimeSpan.MaxValue, releaseOnFailure, force: true, ct) is not { } purged) return false;
        Log(logger, purged, "timer");
        return true;
    }
}
