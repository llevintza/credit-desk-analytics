using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Mvc.Testing;

namespace Desk.Api.Tests;

/// <summary>Mirrors the deploy pipeline's smoke checks (README §14.2), without a database.</summary>
public sealed class SmokeTests(WebApplicationFactory<Program> factory) : IClassFixture<WebApplicationFactory<Program>>
{
    [Fact]
    public async Task Health_is_ok_and_reports_a_version_without_a_database()
    {
        var res = await factory.CreateClient().GetFromJsonAsync<HealthResponse>("/health", TestContext.Current.CancellationToken);
        Assert.Equal("ok", res!.Status);
        Assert.False(string.IsNullOrWhiteSpace(res.Version));
    }

    [Fact]
    public async Task Health_db_is_an_anonymous_probe_not_the_spa()
    {
        // #113: anonymous, so never a 401, and never the SPA's HTML. Up or down depends on whether DATABASE_URL reaches
        // a database here (CI sets one, a laptop may not); LimitsTests pins both answers against a known database.
        var res = await factory.CreateClient().GetAsync("/health/db", TestContext.Current.CancellationToken);
        var expected = res.StatusCode == HttpStatusCode.OK ? "application/json" : "application/problem+json";
        Assert.Contains(res.StatusCode, new[] { HttpStatusCode.OK, HttpStatusCode.ServiceUnavailable });
        Assert.Equal(expected, res.Content.Headers.ContentType?.MediaType);
    }

    [Fact]
    public async Task Api_health_is_the_same_anonymous_body_as_health()
    {
        // #689: the SPA's startup probe on an /api path. Anonymous (never a 401), and byte for byte /health's body.
        var ct = TestContext.Current.CancellationToken;
        var client = factory.CreateClient();
        var alias = await client.GetAsync("/api/health", ct);
        Assert.Equal(HttpStatusCode.OK, alias.StatusCode);
        Assert.Equal("application/json", alias.Content.Headers.ContentType?.MediaType);
        Assert.Equal(await client.GetStringAsync("/health", ct), await alias.Content.ReadAsStringAsync(ct));
    }

    [Fact]
    public async Task Api_requires_authentication()
    {
        var res = await factory.CreateClient().GetAsync("/api/me", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Unauthorized, res.StatusCode);
    }

    [Fact]
    public async Task Unknown_api_route_is_401_not_the_spa()
    {
        // The whole /api group needs a session, so an unknown route doesn't reveal what exists.
        var res = await factory.CreateClient().GetAsync("/api/nope", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Unauthorized, res.StatusCode);
        Assert.Equal("application/problem+json", res.Content.Headers.ContentType?.MediaType);
    }

    [Fact]
    public async Task Client_routes_fall_back_to_the_spa()
    {
        var res = await factory.CreateClient().GetAsync("/positions", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        Assert.Equal("text/html", res.Content.Headers.ContentType?.MediaType);
    }
}
