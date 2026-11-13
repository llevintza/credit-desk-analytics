namespace Desk.Api.RepoAccess;

/// <summary>
/// The <c>GitHubAccess</c> section (ADR-0035), read once at startup and validated there, so a half-configured deploy
/// fails before it listens instead of on a visitor's click.
/// </summary>
public sealed partial class GitHubAccessSettings
{
    public const string Section = "GitHubAccess";

    public bool Enabled { get; init; }

    public string ClientId { get; init; } = "";
    public string ClientSecret { get; init; } = "";

    /// <summary>
    /// The callback exactly as registered on the GitHub App. Configured, not derived from the request, because
    /// Render's proxy terminates TLS and the API sees http.
    /// </summary>
    public string CallbackUrl { get; init; } = "";

    public string Repository { get; init; } = "";
    public string IntakeRepository { get; init; } = "";

