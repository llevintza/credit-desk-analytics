using System.Diagnostics;
using Desk.Api.Audit;
using Desk.Api.Auth;
using Desk.Api.Telemetry;
using Desk.Data.App;
using Desk.Data.Auth;
using Desk.Data.Sources;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

namespace Desk.Api.AccessRequests;

/// <summary>One demo access request as the admin view shows it (ADR-0029 §1).</summary>
public sealed record AccessRequestView(
    long Id,
    string Email,
    string? Name,
    string? Purpose,
    string Status,
    DateTimeOffset CreatedAt,
    DateTimeOffset? DecidedAt,
    string? DecidedBy,
    Guid? AccountId);

/// <summary>The admin page's header counter (#541): active demo accounts and <c>DEMO_ACCOUNTS_MAX</c>.</summary>
/// <param name="Active">Demo accounts that are neither expired nor disabled: the count approval's cap check reads.</param>
/// <param name="Max">The cap, <c>DEMO_ACCOUNTS_MAX</c>.</param>
public sealed record AccessRequestSummary(int Active, int Max);

/// <summary>
/// The approval's answer. <see cref="Password"/> is the generated password, present only in the response that created
/// the account (shown once, ADR-0029 D2 (i)); a repeated approval returns <c>null</c>. Not a record, so no generated
/// <c>ToString</c> can print the password.
/// </summary>
public sealed class AccessRequestApproval(AccessRequestView request, DateTimeOffset? expiresAt, IReadOnlyList<int> portfolios, string? generated)
{
    public AccessRequestView Request { get; } = request;

    /// <summary>The account's expiry; null if the account linked to an earlier approval no longer exists.</summary>
    public DateTimeOffset? ExpiresAt { get; } = expiresAt;

    /// <summary>The account's portfolio grants (ADR-0021).</summary>
    public IReadOnlyList<int> Portfolios { get; } = portfolios;

    /// <summary>Shown once: only in the response that created the account; never stored, logged or audited.</summary>
    public string? Password => generated;

    public override string ToString() => $"AccessRequestApproval {Request.Id}";
}

/// <summary>
/// The admin side of the demo access-request queue (ADR-0029 §1, #540): list, approve (provision a demo
/// <c>viewer</c> with an expiry through <see cref="AccountProvisioner"/>, the path <c>Desk.UserAdmin add</c> uses),
/// reject and delete. Admin only, read live, never cached (<c>no-store</c>: the rows hold personal data, and the
/// approval a password).
/// </summary>
/// <remarks>
/// Behind the same <c>ACCESS_REQUESTS_ENABLED</c> switch as the form (ADR-0029 §2): off, none of them is mapped (the
/// <c>/api</c> fallback answers 404) and nothing named access-requests is in the OpenAPI document. Approve, reject and delete write their own audit row (the action and
/// the request id in the endpoint, the admin as the user, never the requester's email or a password) and serialise on
/// one advisory lock, so two approvals can't both pass the cap or both create an account.
/// </remarks>
public static class AccessRequestAdminEndpoints
{
    public const string Path = "/admin/access-requests";
    public const string LogCategory = "Desk.Api.AccessRequests.Admin";
    /// <summary>The newest rows the list returns. The pending cap is 200 and the purge (#542) keeps the rest small.</summary>
    public const int MaxListRows = 500;

    /// <summary>Serialises approve, reject and delete across requests and instances; held to the end of the transaction.</summary>
    internal const long DecisionLock = 0x5DE5_0540;

    public static RouteGroupBuilder MapAccessRequestAdminEndpoints(this RouteGroupBuilder api, AccessRequestOptions options)
    {
        if (!options.Enabled)
            return api;

        var admin = api.MapGroup(Path).WithTags("Access requests (admin)").RequireAuthorization(AuthSetup.AdminPolicy);

        admin.MapGet("", ListAsync)
            .WithName("ListAccessRequests")
            .WithSummary($"Demo access requests, newest first (at most {MaxListRows}); `status` = pending, approved or rejected, all when omitted. Live, never cached.")
            .Produces<AccessRequestView[]>()
            .ProducesProblem(StatusCodes.Status400BadRequest);

        admin.MapGet("/summary", SummaryAsync)
            .WithName("GetAccessRequestsSummary")
            .WithSummary($"Active demo accounts (not expired, not disabled) and the cap ({DemoAccountOptions.MaxConfigKey}) approval checks. Live, never cached.")
            .Produces<AccessRequestSummary>();

        admin.MapPost("/{id:long}/approve", ApproveAsync)
            .WithMetadata(SkipRequestAudit.Instance)
            .WithName("ApproveAccessRequest")
            .WithSummary("Creates a demo viewer account for a pending request (expiry DEMO_ACCOUNT_DAYS, grants DEMO_PORTFOLIOS) and "
                + "returns its password once (no-store). Repeating it creates nothing and returns no password.")
            .Produces<AccessRequestApproval>()
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);

        admin.MapPost("/{id:long}/reject", RejectAsync)
            .WithMetadata(SkipRequestAudit.Instance)
            .WithName("RejectAccessRequest")
            .WithSummary("Rejects a pending request. Repeating it changes nothing; an approved request can't be rejected (409).")
            .Produces<AccessRequestView>()
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);

        admin.MapDelete("/{id:long}", DeleteAsync)
            .WithMetadata(SkipRequestAudit.Instance)
            .WithName("DeleteAccessRequest")
            .WithSummary("Erases a request (deletion on request, ADR-0029 §4). An approved request's account stays; remove it with Desk.UserAdmin.")
            .Produces(StatusCodes.Status204NoContent)
            .ProducesProblem(StatusCodes.Status404NotFound);

        return api;
    }

    internal static async Task<IResult> ListAsync(string? status, HttpContext http, AppDbContext db, CancellationToken ct)
    {
        if (status is not null && !AccessRequestStatus.All.Contains(status))
            return Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: "Invalid status",
                detail: $"status must be one of {string.Join(", ", AccessRequestStatus.All)}, or omitted for all.");

        var query = db.AccessRequests.AsNoTracking();
        if (status is not null)
            query = query.Where(r => r.Status == status);
        var rows = await query.OrderByDescending(r => r.CreatedAt).ThenByDescending(r => r.Id).Take(MaxListRows)
            .Select(r => new AccessRequestView(r.Id, r.Email, r.DisplayName, r.Purpose, r.Status, r.CreatedAt, r.DecidedAt, r.DecidedBy, r.AccountId))
            .ToArrayAsync(ct);

        NoStore(http);
        if (http.Features.Get<AuditFeature>() is { } audit) audit.Rows = rows.Length;
        return TypedResults.Ok(rows);
    }

    /// <summary>The admin page's header counter (#541): the same count approval's cap check reads.</summary>
    internal static async Task<IResult> SummaryAsync(HttpContext http, AppDbContext db, DemoAccountOptions demo, TimeProvider time, CancellationToken ct)
    {
        var active = await ActiveDemoAccountsAsync(db, time.GetUtcNow(), ct);
        NoStore(http);
        return TypedResults.Ok(new AccessRequestSummary(active, demo.MaxActive));
    }

    /// <summary>Demo accounts that can sign in: not expired, not disabled (ADR-0029 §5).</summary>
    private static Task<int> ActiveDemoAccountsAsync(AppDbContext db, DateTimeOffset now, CancellationToken ct) =>
        db.Users.AsNoTracking().CountAsync(u => u.IsDemo && !u.IsDisabled && u.ExpiresAt > now, ct);

    internal static async Task<IResult> ApproveAsync(
        long id,
        HttpContext http,
        AppDbContext db,
        UserManager<DeskUser> users,
        IDataSourceRegistry sources,
        DemoAccountOptions demo,
        AuditQueue audit,
        AccessRequestRetention retention,
        TimeProvider time,
        ILoggerFactory loggers,
        DeskMetrics metrics,
        CancellationToken ct)
    {
        var result = await ApproveCoreAsync(id, http, db, users, sources, demo, audit, time, loggers, metrics, ct);
        await retention.PurgeAfterWriteAsync(db, loggers, ct);
        return result;
    }

    private static async Task<IResult> ApproveCoreAsync(
        long id,
        HttpContext http,
        AppDbContext db,
        UserManager<DeskUser> users,
        IDataSourceRegistry sources,
        DemoAccountOptions demo,
        AuditQueue audit,
        TimeProvider time,
        ILoggerFactory loggers,
        DeskMetrics metrics,
        CancellationToken ct)
    {
        var started = Stopwatch.GetTimestamp();
        var log = loggers.CreateLogger(LogCategory);
        var admin = http.User.Identity!.Name;
        var now = time.GetUtcNow();
        var endpoint = $"POST /api{Path}/{id}/approve";

        IResult Done(IResult result, int status, string outcome)
        {
            audit.Enqueue(AuditKinds.AccessRequestDecision, admin, endpoint, status, started, time);
            log.LogInformation("Access request {RequestId} approve: {Outcome}", id, outcome);
            metrics.AccessRequest(AccessRequestAction.Approve, outcome);
            return result;
        }

        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await db.Database.ExecuteSqlAsync($"SELECT pg_advisory_xact_lock({DecisionLock})", ct);
        var request = await db.AccessRequests.SingleOrDefaultAsync(r => r.Id == id, ct);
        if (request is null)
            return Done(NotFound(id), StatusCodes.Status404NotFound, "not_found");

        if (request.Status == AccessRequestStatus.Approved)
        {
            // Idempotent: the account exists already; its password was shown once and is gone.
            var account = request.AccountId is { } accountId
                ? await db.Users.AsNoTracking().Where(u => u.Id == accountId).Select(u => new { u.ExpiresAt }).SingleOrDefaultAsync(ct)
                : null;
            var grants = request.AccountId is { } grantee
                ? await db.PortfolioGrants.AsNoTracking().Where(g => g.UserId == grantee).OrderBy(g => g.PortfolioId).Select(g => g.PortfolioId).ToArrayAsync(ct)
                : [];
            await tx.CommitAsync(ct);
            NoStore(http);
            return Done(TypedResults.Ok(new AccessRequestApproval(View(request), account?.ExpiresAt, grants, null)), StatusCodes.Status200OK, "already_approved");
        }
        if (request.Status == AccessRequestStatus.Rejected)
            return Done(Conflict("Already rejected", "This request was rejected. The visitor can send a new one."), StatusCodes.Status409Conflict, "rejected");

        if (demo.GrantsMode && demo.Portfolios.Count == 0)
            return Done(Conflict("No demo portfolios",
                $"ENTITLEMENTS_MODE is grants and {DemoAccountOptions.PortfoliosConfigKey} is empty: the account would see nothing. Set it first."),
                StatusCodes.Status409Conflict, "no_demo_portfolios");

        // No FK from grants to portfolios: a mistyped id would be granted silently and the viewer see less (R627-3).
        var unknown = await PortfolioIdCheck.UnknownIdsAsync(sources, demo.Portfolios, ct);
        if (unknown.Length > 0)
            return Done(Conflict("Unknown demo portfolios",
                $"{DemoAccountOptions.PortfoliosConfigKey} names portfolio ids that don't exist: {string.Join(", ", unknown)}. Fix it first; nothing was granted."),
                StatusCodes.Status409Conflict, "unknown_portfolios");

        var active = await ActiveDemoAccountsAsync(db, now, ct);
        if (active >= demo.MaxActive)
            return Done(Conflict("Too many demo accounts",
                $"{active} demo accounts are active, at the cap of {demo.MaxActive} ({DemoAccountOptions.MaxConfigKey}). Wait for one to expire or disable one."),
                StatusCodes.Status409Conflict, "cap");

        ProvisionResult result;
        try
        {
            result = await AccountProvisioner.CreateAsync(users, db,
                new NewAccount(request.Email, Roles.Viewer, now.AddDays(demo.Days), demo.Portfolios, GrantedBy(admin), IsDemo: true), now, ct);
        }
        catch (InvalidOperationException)
        {
            // Identity refused the role after the create: the transaction rolls back on dispose. The route skips the
            // middleware's audit row, so record the failed attempt here; the exception handler still answers 500.
            Done(Results.StatusCode(StatusCodes.Status500InternalServerError), StatusCodes.Status500InternalServerError, "role_failed");
            throw;
        }
        if (result.Outcome == ProvisionOutcome.EmailTaken)
            return Done(Conflict("Account exists", "This email already has an account; it was left unchanged."), StatusCodes.Status409Conflict, "email_taken");
        if (result.Outcome == ProvisionOutcome.Refused)
            return Done(Conflict("Account not created", result.Error), StatusCodes.Status409Conflict, "refused");

        request.Status = AccessRequestStatus.Approved;
        request.DecidedAt = now;
        request.DecidedBy = admin;
        request.AccountId = result.User!.Id;
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);

        NoStore(http);
        return Done(TypedResults.Ok(new AccessRequestApproval(View(request), result.User.ExpiresAt, demo.Portfolios, result.Password)),
            StatusCodes.Status200OK, "approved");
    }

    internal static async Task<IResult> RejectAsync(
        long id, HttpContext http, AppDbContext db, AuditQueue audit, AccessRequestRetention retention, TimeProvider time, ILoggerFactory loggers,
        DeskMetrics metrics, CancellationToken ct)
    {
        var result = await RejectCoreAsync(id, http, db, audit, time, loggers, metrics, ct);
        await retention.PurgeAfterWriteAsync(db, loggers, ct);
        return result;
    }

    private static async Task<IResult> RejectCoreAsync(
        long id, HttpContext http, AppDbContext db, AuditQueue audit, TimeProvider time, ILoggerFactory loggers, DeskMetrics metrics,
        CancellationToken ct)
    {
        var started = Stopwatch.GetTimestamp();
        var admin = http.User.Identity!.Name;
        var endpoint = $"POST /api{Path}/{id}/reject";
        IResult Done(IResult result, int status, string outcome)
        {
            audit.Enqueue(AuditKinds.AccessRequestDecision, admin, endpoint, status, started, time);
            loggers.CreateLogger(LogCategory).LogInformation("Access request {RequestId} reject: {Outcome}", id, outcome);
            metrics.AccessRequest(AccessRequestAction.Reject, outcome);
            return result;
        }

        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await db.Database.ExecuteSqlAsync($"SELECT pg_advisory_xact_lock({DecisionLock})", ct);
        var request = await db.AccessRequests.SingleOrDefaultAsync(r => r.Id == id, ct);
        if (request is null)
            return Done(NotFound(id), StatusCodes.Status404NotFound, "not_found");
        if (request.Status == AccessRequestStatus.Approved)
            return Done(Conflict("Already approved", "This request was approved and has an account. Disable the account with Desk.UserAdmin instead."),
                StatusCodes.Status409Conflict, "approved");

        var outcome = "already_rejected";
        if (request.Status == AccessRequestStatus.Pending)
        {
            request.Status = AccessRequestStatus.Rejected;
            request.DecidedAt = time.GetUtcNow();
            request.DecidedBy = admin;
            await db.SaveChangesAsync(ct);
            outcome = "rejected";
        }
        await tx.CommitAsync(ct);
        NoStore(http);
        return Done(TypedResults.Ok(View(request)), StatusCodes.Status200OK, outcome);
    }

    internal static async Task<IResult> DeleteAsync(
        long id, HttpContext http, AppDbContext db, AuditQueue audit, AccessRequestRetention retention, TimeProvider time, ILoggerFactory loggers, CancellationToken ct)
    {
        var started = Stopwatch.GetTimestamp();
        int deleted;
        await using (var tx = await db.Database.BeginTransactionAsync(ct))
        {
            await db.Database.ExecuteSqlAsync($"SELECT pg_advisory_xact_lock({DecisionLock})", ct);
            deleted = await db.AccessRequests.Where(r => r.Id == id).ExecuteDeleteAsync(ct);
            await tx.CommitAsync(ct);
        }
        await retention.PurgeAfterWriteAsync(db, loggers, ct);

        var status = deleted == 1 ? StatusCodes.Status204NoContent : StatusCodes.Status404NotFound;
        audit.Enqueue(AuditKinds.AccessRequestDecision, http.User.Identity!.Name, $"DELETE /api{Path}/{id}", status, started, time);
        loggers.CreateLogger(LogCategory).LogInformation("Access request {RequestId} delete: {Outcome}", id, deleted == 1 ? "deleted" : "not_found");
        return deleted == 1 ? Results.NoContent() : NotFound(id);
    }

    /// <summary>The grants' <c>granted_by</c>: who approved, within the column's 256 characters.</summary>
    internal static string GrantedBy(string? admin)
    {
        var by = $"access-request approval by {admin}";
        return by.Length <= 256 ? by : by[..256];
    }

    private static AccessRequestView View(AccessRequest r) =>
        new(r.Id, r.Email, r.DisplayName, r.Purpose, r.Status, r.CreatedAt, r.DecidedAt, r.DecidedBy, r.AccountId);

    private static void NoStore(HttpContext http)
    {
        http.Response.Headers.CacheControl = "no-store";
        http.Response.Headers.Pragma = "no-cache";
    }

    private static IResult NotFound(long id) =>
        Results.Problem(statusCode: StatusCodes.Status404NotFound, title: "No such request", detail: $"There is no access request {id}.");

    private static IResult Conflict(string title, string? detail) =>
        Results.Problem(statusCode: StatusCodes.Status409Conflict, title: title, detail: detail);
}
