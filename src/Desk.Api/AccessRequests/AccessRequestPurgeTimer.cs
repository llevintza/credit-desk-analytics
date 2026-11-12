using System.Globalization;
using Desk.Data.App;
using Microsoft.EntityFrameworkCore;

namespace Desk.Api.AccessRequests;

/// <summary>
/// The idle timer for <see cref="AccessRequestRetention"/> (ADR-0029 §4, the ADR-0022 #193 amendment): every
/// <c>AUDIT_PURGE_CHECK_MINUTES</c> (default 60, shared with the audit timer) it checks whether the purge is due and
/// runs it, so requests and demo accounts past retention go while nobody writes. A check is a clock read: the
/// database is touched only when a purge is due (at most once per <see cref="AccessRequestRetention.PurgeInterval"/>,
/// sooner only to retry a failure), and never at start. A failure is logged and retried at the next check at most
/// <see cref="MaxQuickRetries"/> times in a row, then the next day. Nothing here stops the host.
/// Registered whether or not <c>ACCESS_REQUESTS_ENABLED</c> is on: a request stored while it was on is still purged.
/// </summary>
public sealed class AccessRequestPurgeTimer : BackgroundService
{
    /// <summary>The audit timer's setting (<c>AuditPurgeTimer.CheckConfigKey</c>); one knob for both purge checks.</summary>
    public const string CheckConfigKey = "AUDIT_PURGE_CHECK_MINUTES";
    public const int DefaultCheckMinutes = 60;
    public const int MaxCheckMinutes = 1_440;
    internal const int MaxQuickRetries = 2;

    private readonly IServiceProvider _services;
    private readonly AccessRequestRetention _retention;
    private readonly ILogger<AccessRequestPurgeTimer> _logger;
    private readonly PeriodicTimer _timer;
    private int _failures;
    private int _checks;

    public AccessRequestPurgeTimer(
        IServiceProvider services, IConfiguration config, AccessRequestRetention retention, TimeProvider time, ILogger<AccessRequestPurgeTimer> logger)
    {
        (_services, _retention, _logger) = (services, retention, logger);
        CheckEvery = TimeSpan.FromMinutes(CheckMinutes(config));
        _timer = new PeriodicTimer(CheckEvery, time);
    }

    internal TimeSpan CheckEvery { get; }

    /// <summary>Checks finished since start-up, whatever their outcome (tests).</summary>
    internal int Checks => Volatile.Read(ref _checks);

    // The audit timer already warns about a bad value; this one keeps the default quietly.
    private static int CheckMinutes(IConfiguration config) =>
        int.TryParse(config[CheckConfigKey], NumberStyles.None, CultureInfo.InvariantCulture, out var m) && m is >= 1 and <= MaxCheckMinutes
            ? m
            : DefaultCheckMinutes;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            while (await _timer.WaitForNextTickAsync(stoppingToken))
                await CheckAsync(stoppingToken);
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
            // Creating a pooled context opens no connection: a check that isn't due never reaches the database.
            var contexts = _services.GetRequiredService<IDbContextFactory<AppDbContext>>();
            await using var db = await contexts.CreateDbContextAsync(ct);
            if (await _retention.PurgeIfDueAsync(db, TimeSpan.MaxValue, releaseOnFailure: _failures < MaxQuickRetries, ct) is { } purged)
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
        finally
        {
            Interlocked.Increment(ref _checks);
        }
    }
}
