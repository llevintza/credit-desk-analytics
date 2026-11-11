using System.Linq.Expressions;
using Desk.Data.Auth;
using Microsoft.EntityFrameworkCore;

namespace Desk.Data.App;

/// <summary>What one purge pass deleted (ADR-0029 §4, #542).</summary>
/// <param name="Requests">Access requests deleted, including those that went with their demo account.</param>
/// <param name="Accounts">Demo accounts deleted, with their sessions, grants, presets and Identity rows.</param>
public sealed record AccessRequestPurgeResult(int Requests, int Accounts)
{
    public static readonly AccessRequestPurgeResult None = new(0, 0);

    public AccessRequestPurgeResult Add(AccessRequestPurgeResult other) => new(Requests + other.Requests, Accounts + other.Accounts);
}

/// <summary>
/// The access-request retention deletes (ADR-0029 §4, #542). Everything is "older than the window": a row exactly
/// <c>window</c> old is kept (the ADR-0022 rule).
/// <list type="bullet">
/// <item>pending requests, from <c>created_at</c>;</item>
/// <item>rejected requests, from <c>decided_at</c> (or <c>created_at</c> if it has none);</item>
/// <item>approved requests, from their account's <c>expires_at</c>; if the account is gone already (deleted by hand),
/// from <c>decided_at</c>, which is always sooner than the expiry the privacy notice promises;</item>
/// <item><b>demo</b> accounts (<see cref="DeskUser.IsDemo"/>), from <c>expires_at</c>. The key is the demo marker,
/// never the role: an account from <c>Desk.UserAdmin</c> or <c>DEMO_ACCOUNTS_JSON</c> is never deleted here,
/// whatever its expiry.</item>
/// </list>
/// Each batch is its own transaction, so a failure keeps the batches before it. Every batch takes
/// <paramref name="lockKey"/> as a transaction advisory lock first, the key the admin decisions hold, so a purge
/// can't delete a request between an approval reading it and saving it.
/// </summary>
public static class AccessRequestPurge
{
    /// <summary>Rows (or accounts) per batch. The table is capped at a few hundred rows, so one batch is the usual case.</summary>
    public const int DefaultBatchSize = 500;

    /// <summary>
    /// Deletes one batch of demo accounts expired for longer than <paramref name="window"/>, together with their
    /// approved requests, in one transaction. Their presets, grants and Identity rows (roles, claims, logins, tokens)
    /// go by the foreign keys' <c>ON DELETE CASCADE</c>. Sessions carry no user id (ADR-0024); a session lasts at most
    /// 24 h and sign-in is refused after expiry, so every session such an account ever had is past its limit, and the
    /// batch deletes all sessions past their limit with it.
    /// </summary>
    public static async Task<AccessRequestPurgeResult> DemoAccountBatchAsync(
        AppDbContext db, DateTimeOffset now, TimeSpan window, int batchSize, long lockKey, CancellationToken ct)
    {
        var cutoff = now - window;
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await db.Database.ExecuteSqlAsync($"SELECT pg_advisory_xact_lock({lockKey})", ct);
        var ids = await db.Users.AsNoTracking().Where(u => u.IsDemo && u.ExpiresAt < cutoff)
            .OrderBy(u => u.ExpiresAt).ThenBy(u => u.Id).Select(u => u.Id).Take(batchSize).ToListAsync(ct);
        if (ids.Count == 0)
        {
            await tx.CommitAsync(ct);
            return AccessRequestPurgeResult.None;
        }

        var requests = await db.AccessRequests.Where(r => r.AccountId != null && ids.Contains(r.AccountId.Value)).ExecuteDeleteAsync(ct);
        await db.AuthSessions.Where(s => s.ExpiresAt <= now).ExecuteDeleteAsync(ct);
        // The marker and the expiry again in the delete itself: nothing that isn't a long-expired demo account can go.
        var accounts = await db.Users.Where(u => ids.Contains(u.Id) && u.IsDemo && u.ExpiresAt < cutoff).ExecuteDeleteAsync(ct);
        await tx.CommitAsync(ct);
        return new AccessRequestPurgeResult(requests, accounts);
    }

    /// <summary>Deletes one batch of requests past retention (oldest id first) in its own transaction; returns how many.</summary>
    public static async Task<int> RequestBatchAsync(
        AppDbContext db, DateTimeOffset now, TimeSpan window, int batchSize, long lockKey, CancellationToken ct)
    {
        var due = Due(db, now - window);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await db.Database.ExecuteSqlAsync($"SELECT pg_advisory_xact_lock({lockKey})", ct);
        var ids = await db.AccessRequests.AsNoTracking().Where(due).OrderBy(r => r.Id).Select(r => r.Id).Take(batchSize).ToListAsync(ct);
        var deleted = ids.Count == 0 ? 0 : await db.AccessRequests.Where(due).Where(r => ids.Contains(r.Id)).ExecuteDeleteAsync(ct);
        await tx.CommitAsync(ct);
        return deleted;
    }

    /// <summary>The requests past retention at <paramref name="cutoff"/> (now minus the window).</summary>
    internal static Expression<Func<AccessRequest, bool>> Due(AppDbContext db, DateTimeOffset cutoff) => r =>
        (r.Status == AccessRequestStatus.Pending && r.CreatedAt < cutoff)
        || (r.Status == AccessRequestStatus.Rejected && (r.DecidedAt ?? r.CreatedAt) < cutoff)
        || (r.Status == AccessRequestStatus.Approved && (r.AccountId == null
            ? (r.DecidedAt ?? r.CreatedAt) < cutoff
            : db.Users.Any(u => u.Id == r.AccountId && u.ExpiresAt < cutoff)));
}
