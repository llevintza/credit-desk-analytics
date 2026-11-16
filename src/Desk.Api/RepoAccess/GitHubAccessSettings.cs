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

    /// <summary>Front-end URLs the callback may send the browser back to. Exact match only (no open redirect).</summary>
    public string[] ReturnUrls { get; init; } = [];

    /// <summary>GitHub itself unless set. Only tests change them, to a fake GitHub on localhost.</summary>
    public string WebBaseUrl { get; init; } = "https://github.com/";
    public string ApiBaseUrl { get; init; } = "https://api.github.com/";

    public Uri WebBase => WithTrailingSlash(WebBaseUrl);
    public Uri ApiBase => WithTrailingSlash(ApiBaseUrl);

    public static GitHubAccessSettings Read(IConfiguration configuration) =>
        configuration.GetSection(Section).Get<GitHubAccessSettings>() ?? new GitHubAccessSettings();

    public void Validate()
    {
        var errors = new List<string>();
        if (string.IsNullOrWhiteSpace(ClientId)) errors.Add("ClientId is empty");
        if (string.IsNullOrWhiteSpace(ClientSecret)) errors.Add("ClientSecret is empty");
        // https except on loopback, as for the GitHub bases: the state cookie is always Secure, so a plain-http
        // callback (easy to set by mistake, since Render terminates TLS) would fail every check as "expired".
        if (!IsHttpsOrLoopback(CallbackUrl)) errors.Add("CallbackUrl must be an absolute https URL (http only on loopback)");
        if (!RepositoryName().IsMatch(Repository)) errors.Add("Repository must be owner/name");
        if (!RepositoryName().IsMatch(IntakeRepository)) errors.Add("IntakeRepository must be owner/name");
        if (ReturnUrls.Length == 0) errors.Add("ReturnUrls is empty");
        if (!IsHttpsOrLoopback(WebBaseUrl)) errors.Add("WebBaseUrl must be an absolute https URL (http only on loopback)");
        if (!IsHttpsOrLoopback(ApiBaseUrl)) errors.Add("ApiBaseUrl must be an absolute https URL (http only on loopback)");
        errors.AddRange(ReturnUrls
            .Where(url => !IsHttpsOrLoopback(url) || url.Contains('#'))
            .Select(url => $"ReturnUrls entry '{url}' must be an absolute https URL (http only on loopback) without a fragment"));

        if (errors.Count > 0)
        {
            throw new InvalidOperationException(
                $"{Section}:Enabled is true, but the section is incomplete: {string.Join("; ", errors)}.");
        }
    }

    private static Uri WithTrailingSlash(string url) => new(url.EndsWith('/') ? url : url + "/");

    private static bool IsHttpsOrLoopback(string value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri)
        && (uri.Scheme == Uri.UriSchemeHttps || (uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback));

    [System.Text.RegularExpressions.GeneratedRegex("^[A-Za-z0-9-]+/[A-Za-z0-9._-]+$")]
    private static partial System.Text.RegularExpressions.Regex RepositoryName();
}
