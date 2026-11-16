using System.Diagnostics;
using System.Globalization;
using System.Security.Claims;
using System.Security.Cryptography;
using Desk.Api.Analytics;
using Desk.Api.Audit;
using Desk.Api.Limits;
using Desk.Api.Telemetry;
using Desk.Data.App;
using Desk.Data.Auth;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.BearerToken;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Options;

namespace Desk.Api.Auth;

public static class AuthEndpoints
{
    /// <summary>Same message for every failure (unknown email, wrong password, locked, expired, disabled): no account probing.</summary>
    public const string LoginFailedDetail = "Invalid email or password, or the account is locked, disabled or expired.";
    /// <summary>Same message for every refresh failure (bad, expired or logged-out token, disabled, reset or expired account).</summary>
    public const string RefreshFailedDetail = "The session has ended. Sign in again.";

    public static RouteGroupBuilder MapAuthEndpoints(this RouteGroupBuilder api)
    {
        var auth = api.MapGroup("/auth").WithTags("Account");

        auth.MapPost("/login", LoginAsync)
            .AllowAnonymous()
            .WithMetadata(SkipRequestAudit.Instance, LoginFloorMetadata.Instance, SignInEndpoint.Instance)
            .RequireRateLimiting(RateLimiting.LoginPolicy)
            .WithName("Login")
            .WithSummary("Signs in with email and password and returns a bearer access token and a refresh token.")
            .Produces<AccessTokenResponse>()
            .ProducesProblem(StatusCodes.Status401Unauthorized);

        auth.MapPost("/refresh", RefreshAsync)
            .AllowAnonymous()
            .WithName("RefreshToken")
            .WithSummary("Swaps a refresh token for a new access token and refresh token, while the session is still valid.")
            .Produces<AccessTokenResponse>()
            .ProducesProblem(StatusCodes.Status401Unauthorized);

        auth.MapPost("/logout", LogoutAsync)
            .WithName("Logout")
            .WithSummary("Ends this sign-in: its access and refresh tokens stop working on this instance.")
            .Produces(StatusCodes.Status204NoContent);

        api.MapGet("/me", GetMe)
            .WithTags("Account")
            .WithName("GetCurrentUser")
            .WithSummary("Current user, roles, account expiry and the pseudonymous analytics key.")
            .Produces<MeResponse>();

        return api;
    }

    internal static async Task<IResult> LoginAsync(
        LoginRequest request,
        HttpContext http,
        SignInManager<DeskUser> signIn,
        DemoAccounts demo,
        AuditQueue audit,
        TimingGuard guard,
        AppDbContext db,
        SessionStore sessions,
        TimeProvider time,
        SignInTelemetry telemetry,
        DeskMetrics metrics,
        CancellationToken ct)
    {
        var started = Stopwatch.GetTimestamp();
        var email = request.Email?.Trim() ?? "";

        var password = request.Password ?? "";
        var user = email.Length == 0 ? null : await demo.FindOrCreateAsync(email, signIn.UserManager, db, ct);

        // Exactly one PBKDF2 verification per attempt on every path (R105-F2): the decoy here for an unknown email, and
        // DeskSignInManager for the rest (wrong or empty password, locked, disabled, expired, and the attempt that
        // triggers lockout). The DB work still differs per path; LoginFloor pads every 401 to the same time (#230).
        SignInResult result;
        if (user is null)
        {
            guard.Verify(password);
            result = SignInResult.Failed;
        }
        else
        {
            result = await signIn.CheckPasswordSignInAsync(user, password, lockoutOnFailure: true);
        }

        if (!result.Succeeded)
            return Refused(user is null ? SignInOutcome.UnknownAccount
                : result.IsLockedOut ? SignInOutcome.LockedOut
                : result.IsNotAllowed ? SignInOutcome.NotAllowed
                : SignInOutcome.WrongPassword);

        var principal = await signIn.CreateUserPrincipalAsync(user!);
        var identity = (ClaimsIdentity)principal.Identity!;
        // An account with no role is never signed in (#275): a demo account whose role and removal both failed. The
        // claims factory has already read the roles, so this costs no query.
        if (!identity.HasClaim(c => c.Type == identity.RoleClaimType))
            return Refused(SignInOutcome.NotAllowed);
        var now = time.GetUtcNow();
        var sid = NewId();
        var rid = NewId();
        identity.AddClaim(new Claim(AuthSetup.AuthTimeClaim, now.ToString("O", CultureInfo.InvariantCulture)));
        identity.AddClaim(new Claim(AuthSetup.SessionIdClaim, sid));
        identity.AddClaim(new Claim(AuthSetup.RefreshIdClaim, rid));
        await sessions.IssueAsync(sid, rid, now + AuthSetup.AbsoluteExpiry, now, ct);

        audit.Enqueue(AuditKinds.LoginSuccess, user!.Email, "/api/auth/login", StatusCodes.Status200OK, started, time);
        telemetry.Record(http, SignInOutcome.Success, user.Id, "");
        metrics.Login(SignInOutcome.Success);
        // The bearer handler writes the AccessTokenResponse body itself.
        await http.SignInAsync(AuthSetup.Scheme, principal);
        return Results.Empty;

        IResult Refused(SignInOutcome outcome)
        {
            // ADR-0034 §4: the account's own user name when the identifier matched one, else null. The raw attempted
            // identifier is never written anywhere; the sign-in event stores only its key.
            audit.Enqueue(AuditKinds.LoginFailure, user?.UserName, "/api/auth/login", StatusCodes.Status401Unauthorized, started, time);
            telemetry.Record(http, outcome, user?.Id, user is null ? signIn.UserManager.NormalizeEmail(email) : "");
            metrics.Login(outcome);
            return Results.Problem(statusCode: StatusCodes.Status401Unauthorized, title: "Login failed", detail: LoginFailedDetail);
        }
    }

    /// <summary>
    /// Identity's refresh (as <c>MapIdentityApi</c> does it), plus this app's session rules: the token must be
    /// unexpired (8 h idle), the session under 24 h and not logged out, the security stamp unchanged (disable,
    /// password reset), and the account still allowed to sign in (not disabled or expired). The new tokens keep the
    /// original sign-in time and session id, so neither limit can be extended by refreshing. Each refresh token works
    /// once: one that comes back after it was swapped ends the session (#353, <see cref="SessionStore"/>), except the
    /// one swapped last, within the short grace window, which gets a pair for the current token without a new swap.
    /// </summary>
    internal static async Task<IResult> RefreshAsync(
        RefreshRequest request,
        HttpContext http,
        SignInManager<DeskUser> signIn,
        IOptionsMonitor<BearerTokenOptions> bearer,
        SessionRevocations revoked,
        SessionStore sessions,
        ILogger<SessionStore> logger,
        TimeProvider time,
        CancellationToken ct)
    {
        var now = time.GetUtcNow();
        var ticket = string.IsNullOrEmpty(request.RefreshToken) ? null : bearer.Get(AuthSetup.Scheme).RefreshTokenProtector.Unprotect(request.RefreshToken);
        if (ticket?.Properties.ExpiresUtc is not { } expires || now >= expires || !SessionLimits.IsLive(ticket.Principal, now, revoked)
            || await signIn.ValidateSecurityStampAsync(ticket.Principal) is not { } user
            || !await signIn.CanSignInAsync(user))
        {
            return Refused();
        }

        var principal = await signIn.CreateUserPrincipalAsync(user);
        var identity = (ClaimsIdentity)principal.Identity!;
        // As at login (#275): roles are re-read here, so an account whose last role was removed gets no new tokens.
        if (!identity.HasClaim(c => c.Type == identity.RoleClaimType))
            return Refused();

        // Checked last, so an expired or otherwise dead token is just refused: only a live token can be a replay.
        var sid = ticket.Principal.FindFirstValue(AuthSetup.SessionIdClaim)!;
        var end = SessionLimits.ReadAuthTime(ticket.Principal)!.Value + AuthSetup.AbsoluteExpiry;
        // In the database, so a restart or another instance knows the swap and any logout (#354).
        var rotation = await sessions.RotateAsync(sid, ticket.Principal.FindFirstValue(AuthSetup.RefreshIdClaim), NewId(), end, now, ct);
        if (rotation.Replayed)
            logger.LogWarning("A refresh token was used again after it was swapped; the session was ended. UserId={UserId}", user.Id);
        if (rotation.Rid is not { } rid)
            return Refused();

        identity.AddClaim(ticket.Principal.FindFirst(AuthSetup.AuthTimeClaim)!.Clone());
        identity.AddClaim(ticket.Principal.FindFirst(AuthSetup.SessionIdClaim)!.Clone());
        identity.AddClaim(new Claim(AuthSetup.RefreshIdClaim, rid));
        await http.SignInAsync(AuthSetup.Scheme, principal);
        return Results.Empty;

        static IResult Refused() =>
            Results.Problem(statusCode: StatusCodes.Status401Unauthorized, title: "Refresh failed", detail: RefreshFailedDetail);
    }

    private static string NewId() => Convert.ToHexString(RandomNumberGenerator.GetBytes(16));

    internal static async Task<IResult> LogoutAsync(HttpContext http, SessionStore sessions, TimeProvider time)
    {
        // Signed in here means SessionLimits found both claims valid.
        var sid = http.User.FindFirstValue(AuthSetup.SessionIdClaim)!;
        var authTime = SessionLimits.ReadAuthTime(http.User)!.Value;
        // Stored, so the refresh token is refused on every instance and after a restart (#354).
        await sessions.RevokeAsync(sid, authTime + AuthSetup.AbsoluteExpiry, time.GetUtcNow());
        return Results.NoContent();
    }

    internal static IResult GetMe(HttpContext http, AnalyticsKeys keys)
    {
        var user = http.User;
        var roles = user.Claims.Where(c => c.Type == user.Identities.First().RoleClaimType).Select(c => c.Value).Order().ToArray();
        // ADR-0034 §1: the caller's own key, 16 hex characters; null while ANALYTICS_KEY_SECRET is unset.
        var key = user.TryGetAccountId(out var id) && Guid.TryParse(id, out var accountId) && keys.User(accountId) is { } k
            ? AnalyticsKeys.Hex(k)
            : null;
        return Results.Ok(new MeResponse(user.Identity!.Name!, roles, DeskClaimsFactory.ReadExpiry(user)!.Value, key));
    }
}

public sealed record LoginRequest(string? Email, string? Password);

public sealed record RefreshRequest(string? RefreshToken);

/// <param name="AnalyticsKey">ADR-0034 §1: the pseudonymous key (16 lowercase hex characters), or null when it's off.</param>
public sealed record MeResponse(string Email, string[] Roles, DateTimeOffset ExpiresAt, string? AnalyticsKey = null);

/// <summary>Endpoint metadata: the sign-in endpoint, whose rejected (429) attempts the sign-in telemetry samples (ADR-0034 §4).</summary>
public sealed class SignInEndpoint
{
    public static readonly SignInEndpoint Instance = new();
}
