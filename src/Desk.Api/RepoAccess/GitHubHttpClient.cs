using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Desk.Api.RepoAccess;

/// <summary>
/// The few GitHub calls the access check makes with the visitor's GitHub App user token (ADR-0035).
/// Every call throws <see cref="GitHubException"/> for an unexpected answer.
/// </summary>
public interface IGitHubClient
{
    /// <summary>Exchanges the OAuth code for a user token; null when GitHub refuses the code.</summary>
    Task<string?> ExchangeCodeAsync(string code, string redirectUri, CancellationToken cancellationToken);

    Task<GitHubUser> GetUserAsync(string userToken, CancellationToken cancellationToken);

    /// <summary>
    /// True when the user token can see the repo (200), false for GitHub's 404. A GitHub App user token sees only
    /// repos that both the user and the app can access, and the app is installed on the private repo alone.
    /// </summary>
    Task<bool> CanSeeRepositoryAsync(string userToken, string repository, CancellationToken cancellationToken);

    /// <summary>The user's <c>access-request</c> issues in the public intake repo, newest first, pull requests left out.</summary>
    Task<IReadOnlyList<AccessRequestIssue>> ListAccessRequestsAsync(
        string userToken, string intakeRepository, string login, CancellationToken cancellationToken);

    /// <summary>Revokes the user token at GitHub so it is dead as soon as the check is done.</summary>
    Task RevokeTokenAsync(string userToken, CancellationToken cancellationToken);
}

/// <summary>
/// <see cref="IGitHubClient"/> over GitHub's REST API (ADR-0035). Absolute URLs, because the code exchange lives on
/// github.com and the REST API on api.github.com.
/// </summary>
public sealed class GitHubHttpClient(HttpClient http, GitHubAccessSettings options) : IGitHubClient
{
    public const string UserAgent = "credit-desk-analytics";
    public const string ApiVersion = "2022-11-28";

    public async Task<string?> ExchangeCodeAsync(string code, string redirectUri, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(options.WebBase, "login/oauth/access_token"))
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["client_id"] = options.ClientId,
                ["client_secret"] = options.ClientSecret,
                ["code"] = code,
                ["redirect_uri"] = redirectUri,
            }),
        };
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Headers.UserAgent.ParseAdd(UserAgent);

        using var response = await http.SendAsync(request, cancellationToken);
        if (!response.IsSuccessStatusCode)
            throw new GitHubException($"The code exchange answered {(int)response.StatusCode}.");

        // A refused code is a 200 with an `error` field (bad_verification_code), not an HTTP error.
        var body = await ReadAsync<TokenResponse>(response, "the code exchange", cancellationToken);
        return string.IsNullOrEmpty(body?.AccessToken) ? null : body.AccessToken;
    }

    public async Task<GitHubUser> GetUserAsync(string userToken, CancellationToken cancellationToken)
    {
        using var response = await SendAsync("user", userToken, cancellationToken);
        EnsureSuccess(response, "/user");
        var user = await ReadAsync<UserResponse>(response, "/user", cancellationToken);
        if (user is not { Login.Length: > 0 })
            throw new GitHubException("/user answered without a login.");

        return new GitHubUser(user.Login, user.Id);
    }

    public async Task<bool> CanSeeRepositoryAsync(string userToken, string repository, CancellationToken cancellationToken)
    {
        using var response = await SendAsync($"repos/{repository}", userToken, cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
            return false;

        EnsureSuccess(response, "the repository");
        return true;
    }

    public async Task<IReadOnlyList<AccessRequestIssue>> ListAccessRequestsAsync(
        string userToken, string intakeRepository, string login, CancellationToken cancellationToken)
    {
        // Plain REST, not the Search API: its own limit is 30 requests a minute (ADR-0035). Newest first.
        var path = $"repos/{intakeRepository}/issues?creator={Uri.EscapeDataString(login)}"
            + "&labels=access-request&state=all&sort=created&direction=desc&per_page=10";
        using var response = await SendAsync(path, userToken, cancellationToken);
        EnsureSuccess(response, "the intake issues");
        var issues = await ReadAsync<List<IssueResponse>>(response, "the intake issues", cancellationToken) ?? [];

        return issues
            .Where(issue => issue.PullRequest is null)
            .Select(issue => new AccessRequestIssue(
                issue.Number,
                string.Equals(issue.State, "open", StringComparison.OrdinalIgnoreCase),
                issue.Labels?.Select(label => label.Name ?? "").ToList() ?? [],
                issue.ClosedAt))
            .ToList();
    }

    public async Task RevokeTokenAsync(string userToken, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(
            HttpMethod.Delete, new Uri(options.ApiBase, $"applications/{Uri.EscapeDataString(options.ClientId)}/token"))
        {
            Content = JsonContent.Create(new RevokeRequest(userToken)),
        };
        var credentials = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{options.ClientId}:{options.ClientSecret}"));
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic", credentials);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        request.Headers.UserAgent.ParseAdd(UserAgent);
        request.Headers.Add("X-GitHub-Api-Version", ApiVersion);

        using var response = await http.SendAsync(request, cancellationToken);
        if (response.StatusCode != HttpStatusCode.NotFound)
            EnsureSuccess(response, "the token revocation");
    }

    private async Task<HttpResponseMessage> SendAsync(string path, string userToken, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(options.ApiBase, path));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", userToken);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        request.Headers.UserAgent.ParseAdd(UserAgent);
        request.Headers.Add("X-GitHub-Api-Version", ApiVersion);
        return await http.SendAsync(request, cancellationToken);
    }

    private static void EnsureSuccess(HttpResponseMessage response, string what)
    {
        if (!response.IsSuccessStatusCode)
            throw new GitHubException($"GitHub answered {(int)response.StatusCode} for {what}.");
    }

    private static async Task<T?> ReadAsync<T>(HttpResponseMessage response, string what, CancellationToken cancellationToken)
    {
        try
        {
            return await response.Content.ReadFromJsonAsync<T>(cancellationToken);
        }
        catch (Exception exception) when (exception is JsonException or NotSupportedException)
        {
            throw new GitHubException($"GitHub answered unreadable JSON for {what}.");
        }
    }

    // Classes, not records: a record's generated ToString() prints every property, so any log line, exception message
    // or debugger display that formats one would write the user token. The test pins that no nested type is a record.
    private sealed class RevokeRequest(string accessToken)
    {
        [JsonPropertyName("access_token")]
        public string AccessToken { get; } = accessToken;
    }

    private sealed class TokenResponse
    {
        [JsonPropertyName("access_token")]
        public string? AccessToken { get; init; }
    }

    private sealed record UserResponse(
        [property: JsonPropertyName("login")] string? Login,
        [property: JsonPropertyName("id")] long Id);

    private sealed record IssueResponse(
        [property: JsonPropertyName("number")] int Number,
        [property: JsonPropertyName("state")] string? State,
        [property: JsonPropertyName("labels")] List<LabelResponse>? Labels,
        [property: JsonPropertyName("pull_request")] object? PullRequest,
        [property: JsonPropertyName("closed_at")] DateTimeOffset? ClosedAt);

    private sealed record LabelResponse([property: JsonPropertyName("name")] string? Name);
}
