using System.Globalization;
using Desk.Data.App;
using Microsoft.EntityFrameworkCore;

namespace Desk.Api.Retention;

/// <summary>
/// The one idle retention purge timer (ADR-0022's #193 and 2026-11-11 amendments, ADR-0029 §4, #639, #654): every
/// <c>AUDIT_PURGE_CHECK_MINUTES</c> (default 60) it checks whether any registered <see cref="IRetentionSlot"/> is due
/// (today the audit purge and the access-request purge), so rows past retention go while nobody writes.
/// <list type="bullet">
/// <item>A check is one clock read per slot. Nothing touches the database, not even a context is created, unless a
/// slot is due; never at start.</item>
/// <item>When any slot is due, every slot runs in the same wake, and the ones that weren't due are claimed anyway. The
/// 24 h slots stay in phase, so an idle instance wakes the database at most once a day for all purges (#639, A-632-1).</item>
/// <item>A check also runs when something nudges the timer (<see cref="RetentionNudge"/>), such as an anonymous
/// access-request submit, instead of that request purging inline (#639, A-632-2).</item>
/// <item>A failure is logged and retried at the next check at most <see cref="MaxQuickRetries"/> times in a row, then
/// the next day; each slot counts its own failures and one failing never stops the others. Nothing here stops the host.</item>
/// </list>
/// Neutral and always on (#654): the audit purge doesn't depend on any feature area, and a slot is purged whether or
/// not its feature is switched on (a request stored while <c>ACCESS_REQUESTS_ENABLED</c> was on still goes).
/// </summary>
public sealed class RetentionPurgeTimer : BackgroundService
{
    public const string CheckConfigKey = "AUDIT_PURGE_CHECK_MINUTES";
    public const int DefaultCheckMinutes = 60;
    public const int MaxCheckMinutes = 1_440;
    /// <summary>Failed purges retried at the next check before the timer waits out the 24 h slot instead.</summary>
    internal const int MaxQuickRetries = 2;

    private readonly IServiceProvider _services;
    private readonly IRetentionSlot[] _slots;
    private readonly int[] _failures; // in a row, per slot; only the timer loop touches these
    private readonly RetentionNudge _nudge;
    private readonly ILogger<RetentionPurgeTimer> _logger;
    // Created with the service, not in ExecuteAsync, which .NET 10 starts on a background thread: a clock tick
    // can't slip in before the timer exists.
    private readonly PeriodicTimer _timer;
    private int _checks;

    public RetentionPurgeTimer(IServiceProvider services, IConfiguration config, IEnumerable<IRetentionSlot> slots,
        RetentionNudge nudge, TimeProvider time, ILogger<RetentionPurgeTimer> logger)
    {
        (_services, _nudge, _logger) = (services, nudge, logger);
        _slots = [.. slots];
        _failures = new int[_slots.Length];
        CheckEvery = TimeSpan.FromMinutes(CheckMinutes(config, logger));
        _timer = new PeriodicTimer(CheckEvery, time);
    }

    internal TimeSpan CheckEvery { get; }

    /// <summary>The registered slots, in the order each check runs them.</summary>
    internal IReadOnlyList<IRetentionSlot> Slots => _slots;

    /// <summary>Checks finished since start-up, whatever their outcome (diagnostics and tests).</summary>
    internal int Checks => Volatile.Read(ref _checks);

    // A typo or 0 must not turn the timer off or into a tight loop: anything that isn't a whole number of minutes
    // from 1 to a day keeps the default (the LimitsOptions rule), with a warning.
    private static int CheckMinutes(IConfiguration config, ILogger logger)
    {
        var value = config[CheckConfigKey];
        if (int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var m) && m is >= 1 and <= MaxCheckMinutes) return m;
        if (!string.IsNullOrWhiteSpace(value))
            logger.LogWarning("{Key} must be a whole number of minutes from 1 to {Max}; keeping the default of {Default}.",
                CheckConfigKey, MaxCheckMinutes, DefaultCheckMinutes);
        return DefaultCheckMinutes;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            // A check runs on each tick, and on a nudge (#639, A-632-2): the nudger never waits on the purge. Each
            // wait is kept until it completes, so neither piles up.
            Task<bool>? tick = null, nudge = null;
            while (true)
            {
                tick ??= _timer.WaitForNextTickAsync(stoppingToken).AsTask();
                nudge ??= _nudge.Reader.WaitToReadAsync(stoppingToken).AsTask();
                if (await Task.WhenAny(tick, nudge) == tick)
                {
                    if (!await tick) break; // the service was disposed
                    tick = null;
                }
                else
                {
                    await nudge;
                    nudge = null;
                    while (_nudge.Reader.TryRead(out _)) { } // nudges that came meanwhile share this check
                }
                await CheckAsync(stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Shutting down; committed batches stay deleted.
        }
    }

    public override void Dispose()
    {
        _timer.Dispose();
        base.Dispose();
    }

    internal async Task CheckAsync(CancellationToken ct)
    {
        try
        {
            ct.ThrowIfCancellationRequested();
            // Clock reads only: a check with no slot due creates no context and never reaches the database.
            if (!Array.Exists(_slots, s => s.IsDue)) return;
            var contexts = _services.GetRequiredService<IDbContextFactory<AppDbContext>>();
            await using var db = await contexts.CreateDbContextAsync(ct);
            for (var i = 0; i < _slots.Length; i++)
                await PurgeAsync(i, db, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            // Only resolving the context can fail here (each purge catches its own); no slot was claimed.
            _logger.LogWarning(ex, "Retention purge failed before it started; retrying at the next check.");
        }
        finally
        {
            Interlocked.Increment(ref _checks);
        }
    }

    private async Task PurgeAsync(int i, AppDbContext db, CancellationToken ct)
    {
        var slot = _slots[i];
        try
        {
            if (await slot.PurgeOnTimerAsync(db, releaseOnFailure: _failures[i] < MaxQuickRetries, _logger, ct))
                _failures[i] = 0;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _failures[i]++;
            _logger.LogWarning(ex, "{Slot} retention purge failed ({Failures} in a row); retrying at the next check, or after 24 h once {Max} quick retries are used.",
                slot.Name, _failures[i], MaxQuickRetries);
        }
    }
}
