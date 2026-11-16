using System.Net;
using System.Text;
using Desk.Api.RepoAccess;

namespace Desk.Api.Tests;

/// <summary>The REST calls behind the access check (ADR-0035), against a stub handler.</summary>
public class GitHubHttpClientTests
{
    private static readonly GitHubAccessSettings Options = new() { ClientId = "client-id", ClientSecret = "client-secret" };

    [Fact]
    public async Task ExchangeCode_posts_the_app_credentials_and_returns_the_token()
    {
        var handler = new StubHandler(_ => Json("""{"access_token":"ghu_x","token_type":"bearer"}"""));

        var token = await Client(handler).ExchangeCodeAsync("the-code", "https://api/cb", CancellationToken.None);

        Assert.Equal("ghu_x", token);
        var request = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal("https://github.com/login/oauth/access_token", request.Uri.ToString());
        Assert.Equal("application/json", request.Accept);
        Assert.Equal(
            "client_id=client-id&client_secret=client-secret&code=the-code&redirect_uri=https%3A%2F%2Fapi%2Fcb",
            request.Body);
    }

    [Fact]
    public async Task ExchangeCode_returns_null_for_a_refused_code()
    {
        var handler = new StubHandler(_ => Json("""{"error":"bad_verification_code"}"""));

        Assert.Null(await Client(handler).ExchangeCodeAsync("old", "cb", CancellationToken.None));
    }

    [Fact]
    public async Task ExchangeCode_returns_null_for_a_JSON_null_body()
    {
        var handler = new StubHandler(_ => Json("null"));

        Assert.Null(await Client(handler).ExchangeCodeAsync("old", "cb", CancellationToken.None));
    }

    [Fact]
    public async Task ExchangeCode_returns_null_when_access_token_is_null()
    {
        var handler = new StubHandler(_ => Json("""{"access_token":null}"""));

        Assert.Null(await Client(handler).ExchangeCodeAsync("old", "cb", CancellationToken.None));
    }

    [Fact]
    public async Task ExchangeCode_throws_when_GitHub_answers_with_an_HTTP_error()
    {
        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.BadGateway));

        await Assert.ThrowsAsync<GitHubException>(() => Client(handler).ExchangeCodeAsync("c", "cb", CancellationToken.None));
    }

    [Fact]
    public async Task GetUser_throws_when_the_body_has_no_login()
    {
        var handler = new StubHandler(_ => Json("""{"id":42}"""));

        await Assert.ThrowsAsync<GitHubException>(() => Client(handler).GetUserAsync("t", CancellationToken.None));
    }

    [Fact]
    public async Task ListAccessRequests_tolerates_null_labels_and_null_label_names()
    {
        var handler = new StubHandler(_ => Json("""
            [
              {"number":9,"state":"OPEN","labels":null},
              {"number":8,"state":"closed","labels":[{"name":null},{"name":"status:granted"}],"closed_at":"2026-11-10T09:30:00Z"}
            ]
            """));

        var issues = await Client(handler).ListAccessRequestsAsync("t", "me/intake", "ada", CancellationToken.None);

        Assert.Equal([9, 8], issues.Select(i => i.Number));
        Assert.True(issues[0].Open);
        Assert.Empty(issues[0].Labels);
        Assert.False(issues[1].Open);
        Assert.Equal(["", "status:granted"], issues[1].Labels);
        Assert.Null(issues[0].ClosedAt);
        Assert.Equal(new DateTimeOffset(2026, 11, 10, 9, 30, 0, TimeSpan.Zero), issues[1].ClosedAt);
    }

    [Fact]
    public async Task ListAccessRequests_treats_a_null_JSON_array_as_empty()
    {
        var handler = new StubHandler(_ => Json("null"));

        Assert.Empty(await Client(handler).ListAccessRequestsAsync("t", "me/intake", "ada", CancellationToken.None));
    }

    [Fact]
    public async Task GetUser_sends_the_user_token_and_reads_login_and_id()
    {
        var handler = new StubHandler(_ => Json("""{"login":"ada","id":42,"name":"Ada"}"""));

        var user = await Client(handler).GetUserAsync("ghu_x", CancellationToken.None);

        Assert.Equal(new GitHubUser("ada", 42), user);
        var request = Assert.Single(handler.Requests);
        Assert.Equal("https://api.github.com/user", request.Uri.ToString());
        Assert.Equal("Bearer ghu_x", request.Authorization);
        Assert.Equal("application/vnd.github+json", request.Accept);
        Assert.Equal(GitHubHttpClient.ApiVersion, request.ApiVersion);
        Assert.StartsWith(GitHubHttpClient.UserAgent, request.UserAgent);
    }

    [Theory]
    [InlineData(HttpStatusCode.OK, true)]
    [InlineData(HttpStatusCode.NotFound, false)]
    public async Task CanSeeRepository_maps_200_and_404(HttpStatusCode status, bool expected)
    {
        var handler = new StubHandler(_ => new HttpResponseMessage(status) { Content = new StringContent("{}") });

        Assert.Equal(expected, await Client(handler).CanSeeRepositoryAsync("t", "labs/repo", CancellationToken.None));
        Assert.Equal("https://api.github.com/repos/labs/repo", handler.Requests[0].Uri.ToString());
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.InternalServerError)]
    public async Task Any_other_answer_throws_GitHubException(HttpStatusCode status)
    {
        var handler = new StubHandler(_ => new HttpResponseMessage(status));

        await Assert.ThrowsAsync<GitHubException>(() => Client(handler).CanSeeRepositoryAsync("t", "o/r", CancellationToken.None));
        await Assert.ThrowsAsync<GitHubException>(() => Client(handler).GetUserAsync("t", CancellationToken.None));
    }

    [Fact]
    public async Task ListAccessRequests_filters_by_creator_and_label_and_drops_pull_requests()
    {
        var handler = new StubHandler(_ => Json("""
            [
              {"number":5,"state":"open","labels":[{"name":"access-request"},{"name":"status:pending"}]},
              {"number":4,"state":"closed","labels":[{"name":"status:granted"}],"pull_request":{"url":"x"}},
              {"number":2,"state":"closed","labels":[{"name":"status:granted"}]}
            ]
            """));

        var issues = await Client(handler).ListAccessRequestsAsync("t", "me/intake", "ada-l", CancellationToken.None);

        Assert.Equal(
            "https://api.github.com/repos/me/intake/issues?creator=ada-l&labels=access-request&state=all&sort=created&direction=desc&per_page=10",
            handler.Requests[0].Uri.ToString());
        Assert.Equal([5, 2], issues.Select(i => i.Number));
        Assert.True(issues[0].Open);
        Assert.False(issues[1].Open);
        Assert.Equal(["access-request", "status:pending"], issues[0].Labels);
    }

    [Fact]
    public async Task An_unreadable_body_is_a_GitHubException_not_a_JsonException()
    {
        var handler = new StubHandler(_ => Json("<html>not json</html>"));

        await Assert.ThrowsAsync<GitHubException>(() => Client(handler).GetUserAsync("t", CancellationToken.None));
        await Assert.ThrowsAsync<GitHubException>(() => Client(handler).ExchangeCodeAsync("c", "cb", CancellationToken.None));
        await Assert.ThrowsAsync<GitHubException>(() =>
            Client(handler).ListAccessRequestsAsync("t", "me/intake", "ada", CancellationToken.None));
    }

    [Fact]
    public async Task RevokeToken_deletes_the_token_as_the_app()
    {
        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.NoContent));

        await Client(handler).RevokeTokenAsync("ghu_x", CancellationToken.None);

        var request = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Delete, request.Method);
        Assert.Equal("https://api.github.com/applications/client-id/token", request.Uri.ToString());
        Assert.Equal($"Basic {Convert.ToBase64String(Encoding.UTF8.GetBytes("client-id:client-secret"))}", request.Authorization);
        Assert.Equal("""{"access_token":"ghu_x"}""", request.Body);
        Assert.Equal(GitHubHttpClient.ApiVersion, request.ApiVersion);
    }

    [Theory]
    [InlineData(HttpStatusCode.NoContent, false)]
    [InlineData(HttpStatusCode.NotFound, false)]
    [InlineData(HttpStatusCode.UnprocessableEntity, true)]
    public async Task RevokeToken_treats_an_already_dead_token_as_done(HttpStatusCode status, bool throws)
    {
        var handler = new StubHandler(_ => new HttpResponseMessage(status));

        var error = await Record.ExceptionAsync(() => Client(handler).RevokeTokenAsync("t", CancellationToken.None));

        Assert.Equal(throws, error is GitHubException);
    }

    [Fact]
    public async Task Configured_base_URLs_replace_GitHub_s_own()
    {
        var handler = new StubHandler(request => request.Method == HttpMethod.Post
            ? Json("""{"access_token":"t"}""")
            : Json("""{"login":"ada","id":1}"""));
        var client = new GitHubHttpClient(new HttpClient(handler), new GitHubAccessSettings
        {
            ClientId = "client-id",
            ClientSecret = "client-secret",
            WebBaseUrl = "http://localhost:9/gh",
            ApiBaseUrl = "http://localhost:9/gh/api/",
        });

        await client.ExchangeCodeAsync("c", "cb", CancellationToken.None);
        await client.GetUserAsync("t", CancellationToken.None);

        Assert.Equal("http://localhost:9/gh/login/oauth/access_token", handler.Requests[0].Uri.ToString());
        Assert.Equal("http://localhost:9/gh/api/user", handler.Requests[1].Uri.ToString());
    }

    [Fact]
    public void No_type_that_carries_the_secret_or_a_user_token_prints_it_from_ToString()
    {
        var settings = new GitHubAccessSettings { ClientId = "client-id", ClientSecret = "s3cr3t-value" };
        Assert.DoesNotContain("s3cr3t-value", settings.ToString(), StringComparison.Ordinal);

        // A record's compiler-generated ToString() lists every property; the token request/response must not be one.
        var carriers = new[] { typeof(GitHubAccessSettings) }
            .Concat(typeof(GitHubHttpClient).GetNestedTypes(System.Reflection.BindingFlags.NonPublic))
            .Where(type => type.GetProperties().Any(p => p.Name.Contains("Token", StringComparison.Ordinal)
                || p.Name.Contains("Secret", StringComparison.Ordinal)))
            .ToList();
        Assert.Equal(3, carriers.Count); // the settings, the token response, the revoke request
        Assert.All(carriers, type => Assert.Null(type.GetMethod("<Clone>$")));
    }

    private static GitHubHttpClient Client(StubHandler handler) => new(new HttpClient(handler), Options);

    private static HttpResponseMessage Json(string body) =>
        new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private sealed record SeenRequest(
        HttpMethod Method, Uri Uri, string? Body, string? Accept, string? Authorization, string? ApiVersion, string UserAgent);

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<SeenRequest> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(new SeenRequest(
                request.Method,
                request.RequestUri!,
                request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken),
                request.Headers.Accept.FirstOrDefault()?.MediaType,
                request.Headers.Authorization?.ToString(),
                request.Headers.TryGetValues("X-GitHub-Api-Version", out var versions) ? versions.Single() : null,
                request.Headers.UserAgent.ToString()));
            return respond(request);
        }
    }
}
