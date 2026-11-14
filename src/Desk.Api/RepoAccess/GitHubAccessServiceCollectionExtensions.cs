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
        builder.Services.AddSingleton(settings);
        builder.Services.AddSingleton(new GitHubClientOptions(settings.ClientId, settings.ClientSecret)
        {
            WebBase = settings.WebBase,
            ApiBase = settings.ApiBase,
        });
        builder.Services.AddHttpClient<IGitHubClient, GitHubHttpClient>(http => http.Timeout = TimeSpan.FromSeconds(15));
        builder.Services.AddSingleton(new RepoAccessOptions(settings.Repository, settings.IntakeRepository));
        builder.Services.AddSingleton<IRepoAccessService, RepoAccessService>();
        return builder;
    }

