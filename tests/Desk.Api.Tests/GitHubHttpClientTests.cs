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

