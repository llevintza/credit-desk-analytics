using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Desk.Api.Analytics;
using Desk.Api.Audit;
using Desk.Api.Auth;
using Desk.Data.App;
using Desk.Data.Auth;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

namespace Desk.Api.Admin;

/// <summary>Sign-in counts of one pseudonymous subject key over the window (ADR-0034 §6, #649).</summary>
/// <param name="Key">The full key, 16 hex characters; always shown next to <paramref name="Label"/>.</param>
/// <param name="Known">At least one attempt matched an account (false: an identifier that matched none).</param>
/// <param name="Countries">Distinct ISO 3166-1 alpha-2 codes, sorted; empty when none is known.</param>
public sealed record AccessKeyStats(string Key, string Label, bool Known, int SignIns, int Failures, int Addresses, IReadOnlyList<string> Countries, DateTimeOffset LastSeen);

/// <summary>One alert as the page shows it. <paramref name="Scope"/> is <c>subject</c> or <c>address</c>.</summary>
public sealed record AccessAlertView(
    long Id, string Kind, string Scope, string Key, string Label, DateTimeOffset At, DateTimeOffset LastAt, int Hits, JsonElement Detail, DateTimeOffset? AcknowledgedAt);

/// <summary>One recent sign-in attempt: keys and labels only, never an email or an address.</summary>
public sealed record SignInEventView(long Id, DateTimeOffset At, string? Key, string? Label, string AddressLabel, string Outcome, bool Known, string? Country, string? UaFamily);

/// <summary>
/// The Access monitor page (ADR-0034 §6). <paramref name="Enabled"/> is false while <c>ANALYTICS_KEY_SECRET</c> is unset:
/// nothing is recorded then.
/// </summary>
public sealed record AccessMonitorReport(
    bool Enabled, int Days, DateTimeOffset From, int OpenAlerts,
    IReadOnlyList<AccessKeyStats> Keys, IReadOnlyList<AccessAlertView> Alerts, IReadOnlyList<SignInEventView> Events);

/// <summary>The admin menu badge: open (unacknowledged) alerts.</summary>
public sealed record AccessMonitorSummary(int Open);

/// <summary>One account's key, and its key under <c>ANALYTICS_KEY_SECRET_PREVIOUS</c> after a rotation.</summary>
public sealed record AccountKey(string Email, string Key, string Label, string? PreviousKey, string? PreviousLabel);

/// <summary>
/// Key → account for every account (ADR-0034 §1, §6). <paramref name="Collisions"/> lists any key two accounts share
/// (expected never: 64 bits).
/// </summary>
public sealed record AccountKeyMap(IReadOnlyList<AccountKey> Accounts, IReadOnlyList<string> Collisions, bool HasPrevious);

public sealed record KeyLookupRequest(string? Identifier);

/// <summary>
/// The key an attempt with this identifier stores when it matches no account, and the account's own key when it
/// matches one.
/// </summary>
public sealed record KeyLookupResult(string IdentifierKey, string IdentifierLabel, AccountKey? Account);

/// <summary>
/// Admin "Access monitor" (ADR-0034 §6, #649): per-key sign-in counts, the breach alerts with acknowledge, the menu
/// badge, and the two admin-only, audited ways from a key back to an account: the key → account mapping and an
/// identifier lookup that HMACs a typed email on the server. Read live, <c>no-store</c>. Exempt from portfolio
/// entitlements like <c>/api/admin/usage</c> (ADR-0021 amendment 2026-11-12): no portfolio-owned data.
/// </summary>
public static class AccessMonitorEndpoints
{
    public const string Path = "/admin/access-monitor";
    public const int DefaultDays = 7;
    /// <summary>Rows the page lists at most: keys by last seen, alerts by last fired, events newest first.</summary>
    public const int MaxKeys = 500, MaxAlerts = 500, MaxEvents = 100;
    public const int MaxIdentifierLength = 256;

    public static RouteGroupBuilder MapAccessMonitorEndpoints(this RouteGroupBuilder api)
    {
        var admin = api.MapGroup(Path).WithTags("Access monitor (admin)").RequireAuthorization(AuthSetup.AdminPolicy);
        admin.MapGet("", ReportAsync)
            .WithName("GetAccessMonitor")
            .WithSummary("Sign-in counts per pseudonymous key, the newest alerts and the newest attempts, over the last `days` "
                + $"days ({DefaultDays} by default, at most the sign-in event retention window).")
            .Produces<AccessMonitorReport>()
            .ProducesProblem(StatusCodes.Status400BadRequest);
        admin.MapGet("/summary", SummaryAsync)
            .WithName("GetAccessMonitorSummary")
            .WithSummary("Open (unacknowledged) access alerts, for the admin menu badge.")
            .Produces<AccessMonitorSummary>();
        admin.MapPost("/alerts/{id:long}/acknowledge", AcknowledgeAsync)
            .WithName("AcknowledgeAccessAlert")
            .WithSummary("Marks an access alert as seen. Repeating it changes nothing.")
            .Produces(StatusCodes.Status204NoContent)
            .ProducesProblem(StatusCodes.Status404NotFound);
        admin.MapGet("/accounts", AccountsAsync)
            .WithMetadata(SkipRequestAudit.Instance)
            .WithName("GetAccessMonitorAccounts")
            .WithSummary("Every account's pseudonymous key (and its key under the previous secret), with any collision. Audited.")
            .Produces<AccountKeyMap>()
            .ProducesProblem(StatusCodes.Status409Conflict);
        admin.MapPost("/lookup", LookupAsync)
            .WithMetadata(SkipRequestAudit.Instance)
            .WithName("LookupAccessKey")
            .WithSummary("The keys an email signs in under: the unknown-identifier key, and the account's key if it has one. Audited, never the email.")
            .Produces<KeyLookupResult>()
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status409Conflict);
        return api;
    }

    internal static async Task<IResult> ReportAsync(
        int? days, HttpContext http, AppDbContext db, AnalyticsKeys keys, SignInEventRetention retention, TimeProvider time, CancellationToken ct)
    {
        var maxDays = (int)retention.Window.TotalDays;
        var window = days ?? Math.Min(DefaultDays, maxDays);
        if (window < 1 || window > maxDays)
            return Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: "Invalid days",
                detail: $"days must be a whole number from 1 to {maxDays.ToString(CultureInfo.InvariantCulture)}.");
        var from = time.GetUtcNow().AddDays(-window);

        var keyRows = await db.Database.SqlQuery<KeyRow>($"""
            SELECT subject_key AS "Key", bool_or(known) AS "Known",
                   (count(*) FILTER (WHERE outcome = 0))::int AS "SignIns",
                   (count(*) FILTER (WHERE outcome <> 0))::int AS "Failures",
                   (count(DISTINCT address_key))::int AS "Addresses",
                   coalesce(string_agg(DISTINCT country::text, ',' ORDER BY country::text), '') AS "Countries",
                   max(at) AS "LastSeen"
            FROM app.sign_in_event
            WHERE subject_key IS NOT NULL AND at >= {from}
            GROUP BY subject_key
            ORDER BY max(at) DESC, subject_key
            LIMIT {MaxKeys}
            """).ToListAsync(ct);

        var alerts = await db.AccessAlerts.AsNoTracking().OrderByDescending(a => a.LastAt).ThenByDescending(a => a.Id).Take(MaxAlerts).ToListAsync(ct);
        var open = await db.AccessAlerts.CountAsync(a => a.AcknowledgedAt == null, ct);
        var events = await db.SignInEvents.AsNoTracking().Where(e => e.At >= from)
            .OrderByDescending(e => e.Id).Take(MaxEvents).ToListAsync(ct);

        var report = new AccessMonitorReport(keys.Enabled, window, from, open,
            [.. keyRows.Select(k => new AccessKeyStats(AnalyticsKeys.Hex(k.Key), AnalyticsKeys.Label(k.Key), k.Known, k.SignIns, k.Failures, k.Addresses,
                k.Countries.Length == 0 ? [] : k.Countries.Split(','), k.LastSeen))],
            [.. alerts.Select(View)],
            [.. events.Select(e => new SignInEventView(e.Id, e.At,
                e.SubjectKey is { } s ? AnalyticsKeys.Hex(s) : null, e.SubjectKey is { } l ? AnalyticsKeys.Label(l) : null,
                AddressLabel(e.AddressKey), OutcomeName(e.Outcome), e.Known, e.Country, e.UaFamily))]);
        http.Response.Headers.CacheControl = "no-store";
        if (http.Features.Get<AuditFeature>() is { } audit) audit.Rows = report.Keys.Count + report.Alerts.Count + report.Events.Count;
        return Results.Json(report, DeskJsonContext.Default.AccessMonitorReport);
    }

    internal static async Task<IResult> SummaryAsync(HttpContext http, AppDbContext db, CancellationToken ct)
    {
        var open = await db.AccessAlerts.CountAsync(a => a.AcknowledgedAt == null, ct);
        http.Response.Headers.CacheControl = "no-store";
        return Results.Json(new AccessMonitorSummary(open), DeskJsonContext.Default.AccessMonitorSummary);
    }

    internal static async Task<IResult> AcknowledgeAsync(long id, AppDbContext db, TimeProvider time, CancellationToken ct)
    {
        var now = time.GetUtcNow();
        if (await db.AccessAlerts.Where(a => a.Id == id && a.AcknowledgedAt == null)
                .ExecuteUpdateAsync(s => s.SetProperty(a => a.AcknowledgedAt, now), ct) > 0)
            return Results.NoContent();
        return await db.AccessAlerts.AnyAsync(a => a.Id == id, ct)
            ? Results.NoContent()
            : Results.Problem(statusCode: StatusCodes.Status404NotFound, title: "No such alert", detail: "The alert was purged or never existed.");
    }

    internal static async Task<IResult> AccountsAsync(
        HttpContext http, AppDbContext db, AnalyticsKeys keys, AuditQueue audit, TimeProvider time, CancellationToken ct)
    {
        var started = Stopwatch.GetTimestamp();
        if (!keys.Enabled) return Off(audit, http, started, time);
        // coalesce in SQL: Identity allows a null email, though every account here is created with one.
        var users = await db.Users.AsNoTracking().OrderBy(u => u.Email).Select(u => new { u.Id, Email = u.Email ?? "" }).ToListAsync(ct);
        var accounts = users.Select(u => Account(keys, u.Id, u.Email)).ToList();
        var collisions = accounts.GroupBy(a => a.Key).Where(g => g.Count() > 1).Select(g => g.Key).Order(StringComparer.Ordinal).ToList();
        Audit(audit, http, $"GET /api{Path}/accounts", StatusCodes.Status200OK, started, time, accounts.Count);
        http.Response.Headers.CacheControl = "no-store";
        return Results.Json(new AccountKeyMap(accounts, collisions, keys.HasPrevious), DeskJsonContext.Default.AccountKeyMap);
    }

    internal static async Task<IResult> LookupAsync(
        KeyLookupRequest request, HttpContext http, UserManager<DeskUser> users, AnalyticsKeys keys, AuditQueue audit, TimeProvider time, CancellationToken ct)
    {
        var started = Stopwatch.GetTimestamp();
        var endpoint = $"POST /api{Path}/lookup";
        var identifier = request.Identifier?.Trim() ?? "";
        if (identifier.Length is 0 or > MaxIdentifierLength)
        {
            Audit(audit, http, endpoint, StatusCodes.Status400BadRequest, started, time, null);
            return Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: "Invalid identifier",
                detail: $"identifier must be 1 to {MaxIdentifierLength.ToString(CultureInfo.InvariantCulture)} characters.");
        }
        if (!keys.Enabled) return Off(audit, http, started, time, endpoint);

        // The same form the login stores for an unknown identifier (ADR-0034 §1): trimmed, then Identity's NormalizeEmail.
        var normalised = users.NormalizeEmail(identifier);
        var user = await users.FindByEmailAsync(identifier);
        var key = keys.Identifier(normalised)!.Value;
        var result = new KeyLookupResult(AnalyticsKeys.Hex(key), AnalyticsKeys.Label(key), user is null ? null : Account(keys, user.Id, user.Email!)); // found by its email, so it has one
        Audit(audit, http, endpoint, StatusCodes.Status200OK, started, time, user is null ? 0 : 1);
        http.Response.Headers.CacheControl = "no-store";
        return Results.Json(result, DeskJsonContext.Default.KeyLookupResult);
    }

    internal static AccessAlertView View(AccessAlert a)
    {
        var (scope, key) = a.SubjectKey is { } s ? ("subject", s) : ("address", a.AddressKey!.Value);
        using var detail = JsonDocument.Parse(a.Detail);
        return new AccessAlertView(a.Id, KindName(a.Kind), scope, AnalyticsKeys.Hex(key),
            scope == "subject" ? AnalyticsKeys.Label(key) : AddressLabel(key), a.At, a.LastAt, a.Hits, detail.RootElement.Clone(), a.AcknowledgedAt);
    }

    /// <summary>Addresses get their own prefix, so an address label is never read as an account's.</summary>
    internal static string AddressLabel(long key) => "a-" + AnalyticsKeys.Hex(key)[..6];

    internal static string KindName(AccessAlertKind kind) => kind switch
    {
        AccessAlertKind.AccountFailures => "account_failures",
        AccessAlertKind.AddressFailures => "address_failures",
        AccessAlertKind.SeveralPlaces => "several_places",
        AccessAlertKind.NewUserAgent => "new_user_agent",
        _ => "unknown",
    };

    internal static string OutcomeName(SignInOutcome outcome) => outcome switch
    {
        SignInOutcome.Success => "success",
        SignInOutcome.WrongPassword => "wrong_password",
        SignInOutcome.UnknownAccount => "unknown_account",
        SignInOutcome.LockedOut => "locked_out",
        SignInOutcome.NotAllowed => "not_allowed",
        SignInOutcome.RateLimited => "rate_limited",
        _ => "unknown",
    };

    private static AccountKey Account(AnalyticsKeys keys, Guid id, string email)
    {
        var key = keys.User(id)!.Value;
        var previous = keys.PreviousUser(id);
        return new AccountKey(email, AnalyticsKeys.Hex(key), AnalyticsKeys.Label(key),
            previous is { } p ? AnalyticsKeys.Hex(p) : null, previous is { } q ? AnalyticsKeys.Label(q) : null);
    }

    private static IResult Off(AuditQueue audit, HttpContext http, long started, TimeProvider time, string? endpoint = null)
    {
        Audit(audit, http, endpoint ?? $"GET /api{Path}/accounts", StatusCodes.Status409Conflict, started, time, null);
        return Results.Problem(statusCode: StatusCodes.Status409Conflict, title: "Analytics key is off",
            detail: $"{AnalyticsKeys.SecretKey} is not set, so there are no keys to resolve.");
    }

    // The admin and the endpoint only: never the identifier that was looked up (ADR-0034 §6).
    private static void Audit(AuditQueue audit, HttpContext http, string endpoint, int status, long started, TimeProvider time, int? rows) =>
        audit.Enqueue(AuditKinds.AccessKeyLookup, http.User.Identity!.Name, endpoint, status, started, time, rows);

    private sealed record KeyRow(long Key, bool Known, int SignIns, int Failures, int Addresses, string Countries, DateTimeOffset LastSeen);
}
