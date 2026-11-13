namespace Desk.Api.RepoAccess;

/// <summary>
/// The GitHub App's OAuth credentials (ADR-0035). The secret comes only from the host's environment
/// (<c>GitHubAccess__ClientSecret</c> on Render), never from a file in git. The base URLs are GitHub's own unless
/// configured: end-to-end tests may point them at a fake GitHub on loopback.
/// </summary>
public sealed record GitHubClientOptions(string ClientId, string ClientSecret)
{
    public Uri WebBase { get; init; } = new("https://github.com/");
    public Uri ApiBase { get; init; } = new("https://api.github.com/");
}
