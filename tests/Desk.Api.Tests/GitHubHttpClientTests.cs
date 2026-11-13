using System.Net;
using System.Text;
using Desk.Api.RepoAccess;

namespace Desk.Api.Tests;

/// <summary>The REST calls behind the access check (ADR-0035), against a stub handler.</summary>
public class GitHubHttpClientTests
{
    private static readonly GitHubClientOptions Options = new("client-id", "client-secret");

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

