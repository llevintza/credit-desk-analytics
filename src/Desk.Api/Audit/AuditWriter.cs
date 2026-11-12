using Desk.Api.Analytics;
using Desk.Data.App;
using Microsoft.EntityFrameworkCore;

namespace Desk.Api.Audit;

/// <summary>
/// Drains <see cref="AuditQueue"/> into <c>app.audit</c> and <c>app.sign_in_event</c> (ADR-0034 §4) in batches, on its own
/// context from the pooled factory.
/// A failed insert is logged and the batch dropped: audit data is best-effort and must never back up into requests.
/// The factory is resolved on the first write, not at startup: the app must boot without a database.
/// Writes are coalesced: after the first entry arrives the writer waits <c>AUDIT_FLUSH_SECONDS</c> (default 30) or
/// until a full batch, so an active session costs one insert per interval, not one per request.
/// After an insert, the writer runs the <see cref="AuditRetention"/> purge when it is due (first write after start, then
/// once every 24 h), and the <see cref="SignInEventRetention"/> purge when sign-in events were written and it is due.
/// Then the <see cref="AccessAlertEvaluator"/> runs the breach heuristics on the saved events (ADR-0034 §6, #649): on
/// write, bounded per batch, and a failure there never drops the batch, which is already saved.
/// R668-4 (#669): both are required, like <see cref="AuditRetention"/>. A host that forgets
/// <c>AddRetentionSlot&lt;SignInEventRetention&gt;()</c> or the evaluator fails to start instead of silently never purging
/// sign-in events or never running the breach heuristics.
/// </summary>
public sealed class AuditWriter(AuditQueue queue, IServiceProvider services, IConfiguration config, AuditRetention retention, ILogger<AuditWriter> logger,
    SignInEventRetention signInRetention, AccessAlertEvaluator alerts) : BackgroundService
{
    public const int MaxBatch = 500;
    public const string FlushConfigKey = "AUDIT_FLUSH_SECONDS";

    internal TimeSpan FlushInterval { get; } =
        TimeSpan.FromSeconds(int.TryParse(config[FlushConfigKey], out var s) && s >= 0 ? s : 30);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var batch = new List<AuditEntry>(MaxBatch);
        var signIns = new List<SignInEvent>();
        try
        {
            while (await queue.Reader.WaitToReadAsync(stoppingToken))
            {
                if (queue.Reader.Count < MaxBatch)
                    await Task.Delay(FlushInterval, stoppingToken);
                Drain(batch, signIns);
                await WriteAsync(batch, signIns, stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Shutting down: flush what is already queued, briefly, then stop.
            Drain(batch, signIns);
            using var flush = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await WriteAsync(batch, signIns, flush.Token);
        }
    }

    private void Drain(List<AuditEntry> batch, List<SignInEvent> signIns)
    {
        while (batch.Count + signIns.Count < MaxBatch && queue.Reader.TryRead(out var item))
        {
            if (item.Audit is { } entry) batch.Add(entry);
            if (item.SignIn is { } signIn) signIns.Add(signIn);
        }
    }

    internal Task WriteAsync(List<AuditEntry> batch, CancellationToken ct) => WriteAsync(batch, [], ct);

    internal async Task WriteAsync(List<AuditEntry> batch, List<SignInEvent> signIns, CancellationToken ct)
    {
        if (batch.Count == 0 && signIns.Count == 0) return;
        try
        {
            var contexts = services.GetRequiredService<IDbContextFactory<AppDbContext>>();
            await using var db = await contexts.CreateDbContextAsync(ct);
            db.Audit.AddRange(batch);
            db.SignInEvents.AddRange(signIns);
            await db.SaveChangesAsync(ct);
            await PurgeAsync(db, ct);
            if (signIns.Count > 0)
            {
                signInRetention.Written(signIns.Count);
                await PurgeSignInsAsync(signInRetention, db, ct);
            }
            if (signIns.Count > 0 || alerts.PendingKeys > 0)
                await EvaluateAlertsAsync(alerts, db, signIns, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Dropped {Count} audit entries and {SignIns} sign-in events: the write failed.", batch.Count, signIns.Count);
        }
        catch (OperationCanceledException)
        {
            logger.LogWarning("Dropped {Count} audit entries and {SignIns} sign-in events: shutting down.", batch.Count, signIns.Count);
        }
        finally
        {
            batch.Clear();
            signIns.Clear();
        }
    }

    internal async Task PurgeAsync(AppDbContext db, CancellationToken ct)
    {
        try
        {
            if (await retention.PurgeIfDueAsync(db, ct) is { } deleted)
                logger.LogInformation("Purged {Count} audit entries older than {Days} days.", deleted, retention.Window.TotalDays);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Shutting down; the batch is already saved, and the next start purges.
        }
        catch (Exception ex)
        {
            // The batch is already saved; a failed purge is retried next interval.
            logger.LogWarning(ex, "Audit retention purge failed.");
        }
    }

    private async Task EvaluateAlertsAsync(AccessAlertEvaluator evaluator, AppDbContext db, List<SignInEvent> saved, CancellationToken ct)
    {
        try
        {
            if (await evaluator.EvaluateAsync(db, saved, ct) is > 0 and var fired)
                logger.LogInformation("Raised or repeated {Count} access alerts.", fired);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Shutting down; the events are saved, and their keys are evaluated again only if they sign in again.
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Access alert evaluation failed; the sign-in events are saved.");
        }
    }

    private async Task PurgeSignInsAsync(SignInEventRetention signIns, AppDbContext db, CancellationToken ct)
    {
        try
        {
            if (await signIns.PurgeAfterWriteAsync(db, ct) is { } deleted)
                logger.LogInformation("Purged {Count} sign-in events (older than {Days} days or over {Max} rows).", deleted, signIns.Window.TotalDays, signIns.MaxRows);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Shutting down; the events are saved, and the next write or the idle timer purges.
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Sign-in event retention purge failed.");
        }
    }
}
