using System.Net;
using System.Text.Json;
using Desk.Api.RepoAccess;
using Desk.Data.Auth;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Desk.Api.Tests;

/// <summary>ADR-0035: start/callback with the flag on and GitHub replaced at the port.</summary>
[Collection(ApiCollection.Name)]
public sealed class RepoAccessEndpointTests(PostgresApiFactory api)
{
    private const string ReturnUrl = "https://web.example/app/";
    private const string CallbackUrl = "https://api.example/api/repo-access/github/callback";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Off_by_default_the_routes_are_404()
    {
        using var client = api.NewClient();
        using var start = await client.GetAsync($"{RepoAccessEndpoints.BasePath}/start?return={Uri.EscapeDataString(ReturnUrl)}", Ct);
        Assert.Equal(HttpStatusCode.NotFound, start.StatusCode);
    }

    [Fact]
    public async Task Start_sets_a_lax_HttpOnly_state_cookie_and_redirects_to_GitHub()
    {
        var gitHub = new FakeGitHub();
        await using var host = EnabledHost(gitHub);
        using var client = Client(host);

        using var response = await client.GetAsync(StartPath(ReturnUrl), Ct);

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        var location = response.Headers.Location!;
        Assert.Equal("https://github.com/login/oauth/authorize", location.GetLeftPart(UriPartial.Path));
        var query = QueryHelpers.ParseQuery(location.Query);
        Assert.Equal("Iv1.test", query["client_id"]);
        Assert.Equal(CallbackUrl, query["redirect_uri"]);

