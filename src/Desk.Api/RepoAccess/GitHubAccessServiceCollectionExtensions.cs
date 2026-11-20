using Desk.Api.Telemetry;

namespace Desk.Api.RepoAccess;

/// <summary>
/// Opt-in wiring for the GitHub-verified repo access check (ADR-0035). With <c>GitHubAccess:Enabled</c> false (the
/// default) nothing is registered and only anonymous 404 stubs are mapped, so local mode needs no GitHub App and no secret.
/// </summary>
public static class GitHubAccessServiceCollectionExtensions
{
    public static WebApplicationBuilder AddGitHubAccess(this WebApplicationBuilder builder)
    {
        var settings = GitHubAccessSettings.Read(builder.Configuration);
        if (!settings.Enabled)
            return builder;

        settings.Validate();
        // The one settings object every consumer reads, so GitHub's default URLs and the credentials live in one place.
        builder.Services.AddSingleton(settings);
        // No traceparent or baggage to GitHub (ADR-0037 §5).
        builder.Services.AddHttpClient<IGitHubClient, GitHubHttpClient>(http => http.Timeout = TimeSpan.FromSeconds(15)).WithoutTraceHeaders();
        // Transient like the typed client it holds: a singleton would capture one HttpClient for the process's
        // life, so its handler would never be recycled and github.com's DNS never refreshed (no captive dependencies).
        builder.Services.AddTransient<IRepoAccessService, RepoAccessService>();
        return builder;
    }

    public static WebApplication MapGitHubAccess(this WebApplication app)
    {
        if (app.Services.GetService<GitHubAccessSettings>() is not null)
            app.MapRepoAccessEndpoints();
        else
            // Off (the default): 404 for both, out of the OpenAPI document. Anonymous, so the auth-required
            // /api group's fallback never turns the miss into a 401 (same pattern as ADR-0029 access requests).
            app.MapMethods($"{RepoAccessEndpoints.BasePath}/{{**rest}}", [HttpMethods.Get, HttpMethods.Head], () => Results.NotFound())
                .AllowAnonymous()
                .WithMetadata(Audit.SkipRequestAudit.Instance)
                .ExcludeFromDescription();

        return app;
    }
}
