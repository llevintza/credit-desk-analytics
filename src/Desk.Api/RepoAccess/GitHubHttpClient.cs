using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Desk.Api.RepoAccess;

/// <summary>
/// <see cref="IGitHubClient"/> over GitHub's REST API (ADR-0035). Absolute URLs, because the code exchange lives on
/// github.com and the REST API on api.github.com.
/// </summary>
public sealed class GitHubHttpClient(HttpClient http, GitHubClientOptions options) : IGitHubClient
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

