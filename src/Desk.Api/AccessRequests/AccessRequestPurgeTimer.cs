using System.Globalization;
using Desk.Api.Audit;
using Desk.Data.App;
using Microsoft.EntityFrameworkCore;

namespace Desk.Api.AccessRequests;

/// <summary>
/// The one idle purge timer (ADR-0022's #193 amendment, ADR-0029 §4, #639): every <c>AUDIT_PURGE_CHECK_MINUTES</c>
/// (default 60) it checks whether the <see cref="AuditRetention"/> or the <see cref="AccessRequestRetention"/> purge is
/// due, so audit rows, requests and demo accounts past retention go while nobody writes.
/// <list type="bullet">
/// <item>A check is two clock reads. Nothing touches the database, not even a context is created, unless a slot is
/// due; never at start.</item>
/// <item>When either is due, both run in the same wake, and the one that wasn't due is claimed anyway. The two 24 h
/// slots stay in phase, so an idle instance wakes the database at most once a day for both purges (#639, A-632-1).</item>
/// <item>A check also runs when an anonymous access-request submit nudges the timer
/// (<see cref="AccessRequestRetention.Nudge"/>), instead of the submit purging inline (#639, A-632-2).</item>
/// <item>A failure is logged and retried at the next check at most <see cref="MaxQuickRetries"/> times in a row, then
/// the next day; each purge counts its own failures and one failing never stops the other. Nothing here stops the host.</item>
/// </list>
/// Registered whether or not <c>ACCESS_REQUESTS_ENABLED</c> is on: a request stored while it was on is still purged.
/// </summary>
public sealed class AccessRequestPurgeTimer : BackgroundService
{
    public const string CheckConfigKey = "AUDIT_PURGE_CHECK_MINUTES";
    public const int DefaultCheckMinutes = 60;
    public const int MaxCheckMinutes = 1_440;
    /// <summary>Failed purges retried at the next check before the timer waits out the 24 h slot instead.</summary>
    internal const int MaxQuickRetries = 2;

    private readonly IServiceProvider _services;
    private readonly AuditRetention _audit;
    private readonly AccessRequestRetention _retention;
    private readonly ILogger<AccessRequestPurgeTimer> _logger;
    // Created with the service, not in ExecuteAsync, which .NET 10 starts on a background thread: a clock tick
    // can't slip in before the timer exists.
    private readonly PeriodicTimer _timer;
    private int _auditFailures; // in a row; only the timer loop touches these
    private int _failures;
    private int _checks;

    public AccessRequestPurgeTimer(IServiceProvider services, IConfiguration config, AuditRetention audit,
        AccessRequestRetention retention, TimeProvider time, ILogger<AccessRequestPurgeTimer> logger)
    {
        (_services, _audit, _retention, _logger) = (services, audit, retention, logger);
        CheckEvery = TimeSpan.FromMinutes(CheckMinutes(config, logger));
        _timer = new PeriodicTimer(CheckEvery, time);
    }

    internal TimeSpan CheckEvery { get; }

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
            // A check runs on each tick, and when a submit nudges (#639, A-632-2): the submit's answer never waits on
            // the purge. Each wait is kept until it completes, so neither piles up.
            Task<bool>? tick = null, nudge = null;
            while (true)
            {
                tick ??= _timer.WaitForNextTickAsync(stoppingToken).AsTask();
                nudge ??= _retention.Nudges.WaitToReadAsync(stoppingToken).AsTask();
                if (await Task.WhenAny(tick, nudge) == tick)
                {
                    if (!await tick) break; // the service was disposed
                    tick = null;
                }
                else
                {
                    await nudge;
                    nudge = null;
                    while (_retention.Nudges.TryRead(out _)) { } // nudges that came meanwhile share this check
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
            // Clock reads only: a check with neither slot due creates no context and never reaches the database.
            if (!_audit.IsDue && !_retention.IsDue) return;
            var contexts = _services.GetRequiredService<IDbContextFactory<AppDbContext>>();
            await using var db = await contexts.CreateDbContextAsync(ct);
            await AuditAsync(db, ct);
            await AccessRequestsAsync(db, ct);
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

    private async Task AuditAsync(AppDbContext db, CancellationToken ct)
    {
        try
        {
            if (await _audit.PurgeIfDueAsync(db, TimeSpan.MaxValue, releaseOnFailure: _auditFailures < MaxQuickRetries, force: true, ct) is { } deleted)
            {
                _auditFailures = 0;
                _logger.LogInformation("Purged {Count} audit entries older than {Days} days (timer).", deleted, _audit.Window.TotalDays);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _auditFailures++;
            _logger.LogWarning(ex, "Audit retention purge failed ({Failures} in a row); retrying at the next check, or after 24 h once {Max} quick retries are used.",
                _auditFailures, MaxQuickRetries);
        }
    }

    private async Task AccessRequestsAsync(AppDbContext db, CancellationToken ct)
    {
        try
        {
            if (await _retention.PurgeIfDueAsync(db, TimeSpan.MaxValue, releaseOnFailure: _failures < MaxQuickRetries, force: true, ct) is { } purged)
            {
                _failures = 0;
                _retention.Log(_logger, purged, "timer");
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _failures++;
            _logger.LogWarning(ex, "Access-request retention purge failed ({Failures} in a row); retrying at the next check, or after 24 h once {Max} quick retries are used.",
                _failures, MaxQuickRetries);
        }
    }
}
