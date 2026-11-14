using System.Security.Cryptography;
using System.Text;
using Desk.Api.Audit;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Net.Http.Headers;

namespace Desk.Api.RepoAccess;

/// <summary>
/// The GitHub sign-in round trip behind the repo badge (ADR-0035). Both routes are reached by top-level navigation
/// from the front end, never by fetch, so they need no CORS. Mapped only when <c>GitHubAccess:Enabled=true</c>,
/// outside the auth-required <c>/api</c> group so visitors without an app account can use the login-page badge.
/// </summary>
public static class RepoAccessEndpoints
{
    public const string BasePath = "/api/repo-access/github";
    public const string StateCookie = "desk_gh_state";
    public static readonly TimeSpan StateLifetime = TimeSpan.FromMinutes(10);

    public static RouteGroupBuilder MapRepoAccessEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup(BasePath)
            .WithTags("Repo access")
            .AllowAnonymous()
            .WithMetadata(SkipRequestAudit.Instance)
            .AddEndpointFilter(async (context, next) =>
            {
                var headers = context.HttpContext.Response.Headers;
                headers[HeaderNames.CacheControl] = "no-store";
                // The callback URL carries the OAuth code; keep it out of any Referer.
                headers["Referrer-Policy"] = "no-referrer";
                return await next(context);
            });

        group.MapGet("/start", Start)
            .WithName("StartRepoAccessCheck")
            .WithSummary("Start the GitHub access check")
            .WithDescription("Redirects to GitHub's authorization page for the repo access GitHub App. `return` must be one of the configured front-end URLs.")
            .Produces(StatusCodes.Status302Found)
            .ProducesProblem(StatusCodes.Status400BadRequest);

        group.MapGet("/callback", Callback)
            .WithName("RepoAccessCallback")
            .WithSummary("Finish the GitHub access check")
            .WithDescription("GitHub redirects here. Redirects back to the front end with the result in the URL fragment: gh_access, gh_login, gh_id and gh_issue, or gh_error.")
            .Produces(StatusCodes.Status302Found)
            .ProducesProblem(StatusCodes.Status400BadRequest);

        return group;
    }

    private static Results<RedirectHttpResult, ProblemHttpResult> Start(
        string? @return, HttpContext context, GitHubAccessSettings settings)
    {
        var index = Array.IndexOf(settings.ReturnUrls, @return);
        if (index < 0)
        {
            return TypedResults.Problem(
                title: "Unknown return URL",
                detail: "The return URL is not one of the front-end URLs this API serves.",
                statusCode: StatusCodes.Status400BadRequest);
        }

        // The nonce goes to GitHub as `state` and stays here in an HttpOnly cookie on the API's own origin. A Lax
        // cookie is sent on GitHub's top-level redirect back, and a callback without it is refused (login CSRF).
        var nonce = WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));
        context.Response.Cookies.Append(StateCookie, $"{nonce}.{index}", StateCookieOptions(StateLifetime));

        var authorize = QueryHelpers.AddQueryString(new Uri(settings.WebBase, "login/oauth/authorize").ToString(), new Dictionary<string, string?>
        {
            ["client_id"] = settings.ClientId,
            ["redirect_uri"] = settings.CallbackUrl,
            ["state"] = nonce,
        });
        return TypedResults.Redirect(authorize);
    }

    private static async Task<Results<RedirectHttpResult, ProblemHttpResult>> Callback(
        string? code,
        string? state,
        string? error,
        HttpContext context,
        GitHubAccessSettings settings,
        IRepoAccessService access,
        ILoggerFactory loggers,
        CancellationToken cancellationToken)
    {
        var cookie = context.Request.Cookies[StateCookie];
        context.Response.Cookies.Append(StateCookie, "", StateCookieOptions(TimeSpan.Zero));

        if (!TryReadState(cookie, settings, out var nonce, out var returnUrl) || !SameNonce(nonce, state))
        {
            return TypedResults.Problem(
                title: "GitHub sign-in expired",
                detail: "The GitHub check expired or was started in another browser. Start it again from the app.",
                statusCode: StatusCodes.Status400BadRequest);
        }

        if (error is not null || string.IsNullOrEmpty(code))
            return Back(returnUrl, new() { ["gh_error"] = error == "access_denied" ? "denied" : "failed" });

        RepoAccessVerdict? verdict;
        try
        {
            verdict = await access.CheckAsync(code, settings.CallbackUrl, cancellationToken);
        }
        catch (Exception exception) when (exception is GitHubException or HttpRequestException
            || (exception is TaskCanceledException && !cancellationToken.IsCancellationRequested))
        {
            loggers.CreateLogger(typeof(RepoAccessEndpoints)).LogWarning(exception, "The GitHub access check failed.");
            verdict = null;
        }

        if (verdict is null)
            return Back(returnUrl, new() { ["gh_error"] = "failed" });

        var fragment = new Dictionary<string, string?>
        {
            ["gh_access"] = verdict.State.ToString().ToLowerInvariant(),
            ["gh_login"] = verdict.Login,
            ["gh_id"] = verdict.Id.ToString(System.Globalization.CultureInfo.InvariantCulture),
        };
        if (verdict.IssueNumber is { } issue)
            fragment["gh_issue"] = issue.ToString(System.Globalization.CultureInfo.InvariantCulture);

        return Back(returnUrl, fragment);
    }

    private static RedirectHttpResult Back(string returnUrl, Dictionary<string, string?> fragment)
    {
        var parts = fragment.Select(p => $"{Uri.EscapeDataString(p.Key)}={Uri.EscapeDataString(p.Value ?? "")}");
        return TypedResults.Redirect($"{returnUrl}#{string.Join('&', parts)}");
    }

    private static bool TryReadState(string? cookie, GitHubAccessSettings settings, out string nonce, out string returnUrl)
    {
        nonce = "";
        returnUrl = "";
        if (cookie?.Split('.') is not [var cookieNonce, var indexText]
            || !int.TryParse(indexText, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var index)
            || index >= settings.ReturnUrls.Length)
        {
            return false;
        }

        nonce = cookieNonce;
        returnUrl = settings.ReturnUrls[index];
        return true;
    }

    private static bool SameNonce(string expected, string? actual) =>
        actual is not null
        && expected.Length > 0
        && CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(expected), Encoding.UTF8.GetBytes(actual));

    private static CookieOptions StateCookieOptions(TimeSpan maxAge) => new()
    {
        HttpOnly = true,
        Secure = true,
        SameSite = Microsoft.AspNetCore.Http.SameSiteMode.Lax,
        Path = BasePath,
        MaxAge = maxAge,
        IsEssential = true,
    };
}
