using Desk.Data.App;
using Desk.Data.Auth;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

namespace Desk.Data.Tests;

/// <summary>
/// ADR-0029 §4, #542: what the access-request retention purge deletes, and when. Each class goes exactly at its
/// boundary (a row exactly the window old is kept); only accounts marked <c>is_demo</c> are ever deleted, with their
/// presets, grants, Identity rows and the sessions past their limit, in one transaction; accounts from the CLI are
/// never touched, whatever their expiry or role. The purge is table-wide, so every test runs at its own instant, far
/// from the others, and asserts only its own rows.
/// </summary>
public sealed class AccessRequestPurgeTests(MigratedDatabase database) : IClassFixture<MigratedDatabase>
{
    private static readonly TimeSpan Window = TimeSpan.FromDays(30);
    private static readonly TimeSpan Second = TimeSpan.FromSeconds(1);
    private const long Lock = 0x5DE5_0542;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string Mark() => $"p{Guid.NewGuid():N}"[..12];

    private async Task<long> RequestAsync(string mark, string status, DateTimeOffset createdAt, DateTimeOffset? decidedAt = null, Guid? account = null)
    {
        await using var db = database.NewContext();
        var row = new AccessRequest
        {
            Email = $"{mark}-{Guid.NewGuid():N}@example.com",
            DisplayName = "A Visitor",
            Status = status,
            CreatedAt = createdAt,
            DecidedAt = decidedAt,
            AccountId = account,
        };
        db.AccessRequests.Add(row);
        await db.SaveChangesAsync(Ct);
        return row.Id;
    }

    /// <summary>An account written the way Identity writes one, with a role, a claim, a token, a grant and a preset.</summary>
    private async Task<Guid> AccountAsync(string mark, DateTimeOffset expiresAt, bool demo, string role = Roles.Viewer)
    {
        var id = Guid.NewGuid();
        var email = $"{mark}-{id:N}@example.com";
        await using var db = database.NewContext();
        db.Users.Add(new DeskUser
        {
            Id = id,
            UserName = email,
            NormalizedUserName = email.ToUpperInvariant(),
            Email = email,
            NormalizedEmail = email.ToUpperInvariant(),
            SecurityStamp = Guid.NewGuid().ToString("N"),
            ExpiresAt = expiresAt,
            IsDemo = demo,
        });
        db.UserRoles.Add(new IdentityUserRole<Guid> { UserId = id, RoleId = role == Roles.Admin ? Roles.AdminId : Roles.ViewerId });
        db.UserClaims.Add(new IdentityUserClaim<Guid> { UserId = id, ClaimType = "test", ClaimValue = mark });
        db.UserTokens.Add(new IdentityUserToken<Guid> { UserId = id, LoginProvider = "test", Name = "t", Value = mark });
        db.PortfolioGrants.Add(new PortfolioGrant { UserId = id, PortfolioId = 1, GrantedAt = expiresAt, GrantedBy = "test" });
        db.Presets.Add(new Preset { UserId = id, Page = "positions", Name = mark, State = "{}", UpdatedAt = expiresAt });
        await db.SaveChangesAsync(Ct);
        return id;
    }

    private async Task<HashSet<long>> RequestsAsync(params long[] ids)
    {
        await using var db = database.NewContext();
        return [.. await db.AccessRequests.AsNoTracking().Where(r => ids.Contains(r.Id)).Select(r => r.Id).ToListAsync(Ct)];
    }

    private async Task<HashSet<Guid>> AccountsAsync(params Guid[] ids)
    {
        await using var db = database.NewContext();
        return [.. await db.Users.AsNoTracking().Where(u => ids.Contains(u.Id)).Select(u => u.Id).ToListAsync(Ct)];
    }

    private async Task<int> PurgeRequestsAsync(DateTimeOffset now, int batchSize = AccessRequestPurge.DefaultBatchSize)
    {
        await using var db = database.NewContext();
        int total = 0, deleted;
        do total += deleted = await AccessRequestPurge.RequestBatchAsync(db, now, Window, batchSize, Lock, Ct);
        while (deleted >= batchSize);
        return total;
    }

    private async Task<AccessRequestPurgeResult> PurgeAccountsAsync(DateTimeOffset now, int batchSize = AccessRequestPurge.DefaultBatchSize)
    {
        await using var db = database.NewContext();
        var total = AccessRequestPurgeResult.None;
        AccessRequestPurgeResult batch;
        do total = total.Add(batch = await AccessRequestPurge.DemoAccountBatchAsync(db, now, Window, batchSize, Lock, Ct));
        while (batch.Accounts >= batchSize);
        return total;
    }

    [Fact]
    public async Task Each_request_class_goes_exactly_at_its_boundary()
    {
        var now = new DateTimeOffset(2030, 1, 15, 12, 0, 0, TimeSpan.Zero);
        var edge = now - Window;
        var old = edge - TimeSpan.FromDays(60);
        var mark = Mark();
        // A non-demo account: its approved request goes with the account's expiry, the account itself stays.
        var expired = await AccountAsync(mark, edge - Second, demo: false);
        var atEdge = await AccountAsync(mark, edge, demo: false);

        var keep = new[]
        {
            await RequestAsync(mark, AccessRequestStatus.Pending, edge),
            await RequestAsync(mark, AccessRequestStatus.Rejected, old, decidedAt: edge),
            await RequestAsync(mark, AccessRequestStatus.Approved, old, decidedAt: old, account: atEdge),
            await RequestAsync(mark, AccessRequestStatus.Approved, old, decidedAt: edge),             // account deleted by hand
        };
        var purge = new[]
        {
            await RequestAsync(mark, AccessRequestStatus.Pending, edge - Second),
            await RequestAsync(mark, AccessRequestStatus.Rejected, old, decidedAt: edge - Second),
            await RequestAsync(mark, AccessRequestStatus.Rejected, edge - Second),                    // no decided_at: from created_at
            await RequestAsync(mark, AccessRequestStatus.Approved, old, decidedAt: old, account: expired),
            await RequestAsync(mark, AccessRequestStatus.Approved, old, decidedAt: edge - Second),    // account deleted by hand
        };

        Assert.True(await PurgeRequestsAsync(now) >= purge.Length);

        Assert.Equal([.. keep], await RequestsAsync([.. keep, .. purge]));
        Assert.Equal([expired, atEdge], await AccountsAsync(expired, atEdge)); // request deletes never delete an account
    }

    [Fact]
    public async Task Only_demo_accounts_go_at_their_boundary_with_their_rows_and_CLI_accounts_are_never_touched()
    {
        var now = new DateTimeOffset(2031, 6, 1, 12, 0, 0, TimeSpan.Zero);
        var edge = now - Window;
        var mark = Mark();
        var expiredDemo = await AccountAsync(mark, edge - Second, demo: true);
        var demoAtEdge = await AccountAsync(mark, edge, demo: true);
        // The risk the issue names: a viewer (and an admin) from the CLI with a long-past expiry. Never deleted.
        var cliViewer = await AccountAsync(mark, edge - TimeSpan.FromDays(3650), demo: false);
        var cliAdmin = await AccountAsync(mark, edge - TimeSpan.FromDays(3650), demo: false, role: Roles.Admin);
        var approved = await RequestAsync(mark, AccessRequestStatus.Approved, edge - TimeSpan.FromDays(20), edge - TimeSpan.FromDays(20), expiredDemo);
        var keptRequest = await RequestAsync(mark, AccessRequestStatus.Approved, edge - TimeSpan.FromDays(20), edge - TimeSpan.FromDays(20), demoAtEdge);
        await using (var db = database.NewContext())
        {
            db.AuthSessions.Add(new AuthSession { Sid = $"{mark}old".PadRight(32, '0'), RotatedAt = edge - TimeSpan.FromDays(2), ExpiresAt = edge - TimeSpan.FromDays(1) });
            db.AuthSessions.Add(new AuthSession { Sid = $"{mark}live".PadRight(32, '0'), RotatedAt = now, ExpiresAt = now.AddHours(24) });
            await db.SaveChangesAsync(Ct);
        }

        var result = await PurgeAccountsAsync(now);

        Assert.True(result.Accounts >= 1);
        Assert.Equal([demoAtEdge, cliViewer, cliAdmin], await AccountsAsync(expiredDemo, demoAtEdge, cliViewer, cliAdmin));
        Assert.Equal([keptRequest], await RequestsAsync(approved, keptRequest));
        await using var check = database.NewContext();
        // Everything the deleted account owned went with it; the others keep theirs.
        Assert.False(await check.UserRoles.AnyAsync(r => r.UserId == expiredDemo, Ct));
        Assert.False(await check.UserClaims.AnyAsync(c => c.UserId == expiredDemo, Ct));
        Assert.False(await check.UserTokens.AnyAsync(t => t.UserId == expiredDemo, Ct));
        Assert.False(await check.PortfolioGrants.AnyAsync(g => g.UserId == expiredDemo, Ct));
        Assert.False(await check.Presets.AnyAsync(p => p.UserId == expiredDemo, Ct));
        foreach (var kept in new[] { demoAtEdge, cliViewer, cliAdmin })
        {
            Assert.True(await check.PortfolioGrants.AnyAsync(g => g.UserId == kept, Ct));
            Assert.True(await check.Presets.AnyAsync(p => p.UserId == kept, Ct));
            Assert.True(await check.UserRoles.AnyAsync(r => r.UserId == kept, Ct));
        }
        var sessions = await check.AuthSessions.AsNoTracking().Where(s => s.Sid.StartsWith(mark)).Select(s => s.Sid).ToListAsync(Ct);
        Assert.Equal([$"{mark}live".PadRight(32, '0')], sessions);
    }

    [Fact]
    public async Task A_demo_batch_with_nothing_due_deletes_nothing()
    {
        var now = new DateTimeOffset(2020, 1, 1, 0, 0, 0, TimeSpan.Zero); // before every other test's rows
        await using var db = database.NewContext();
        Assert.Equal(AccessRequestPurgeResult.None, await AccessRequestPurge.DemoAccountBatchAsync(db, now, Window, 10, Lock, Ct));
        Assert.Equal(0, await AccessRequestPurge.RequestBatchAsync(db, now, Window, 10, Lock, Ct));
    }

    [Fact]
    public async Task Batches_commit_independently_and_stop_at_the_batch_size()
    {
        var now = new DateTimeOffset(2032, 3, 1, 12, 0, 0, TimeSpan.Zero);
        var due = now - Window - TimeSpan.FromDays(1);
        var mark = Mark();
        // Clear what other tests left behind, so the batches below hold only this test's rows.
        await PurgeAccountsAsync(now);
        await PurgeRequestsAsync(now);
        var accounts = new List<Guid>();
        for (var i = 0; i < 3; i++) accounts.Add(await AccountAsync(mark, due.AddMinutes(i), demo: true));
        var requests = new List<long>();
        for (var i = 0; i < 3; i++) requests.Add(await RequestAsync(mark, AccessRequestStatus.Pending, due));

        await using (var db = database.NewContext())
        {
            // One batch of two accounts, committed: the oldest expiry first.
            Assert.Equal(2, (await AccessRequestPurge.DemoAccountBatchAsync(db, now, Window, 2, Lock, Ct)).Accounts);
            // A batch that fails before its commit (cancelled) leaves the committed one in place and deletes nothing more.
            using var cancelled = new CancellationTokenSource();
            await cancelled.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => AccessRequestPurge.DemoAccountBatchAsync(db, now, Window, 2, Lock, cancelled.Token));
        }
        Assert.Equal([accounts[2]], await AccountsAsync([.. accounts]));

        await using (var db = database.NewContext())
            Assert.Equal(2, await AccessRequestPurge.RequestBatchAsync(db, now, Window, 2, Lock, Ct));
        Assert.Single(await RequestsAsync([.. requests]));

        Assert.Equal(1, (await PurgeAccountsAsync(now, 2)).Accounts);
        Assert.Equal(1, await PurgeRequestsAsync(now, 2));
        Assert.Empty(await AccountsAsync([.. accounts]));
        Assert.Empty(await RequestsAsync([.. requests]));
    }
}
