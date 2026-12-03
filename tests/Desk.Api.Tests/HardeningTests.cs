using System.Data.Common;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Desk.Api.Hardening;
using Desk.Data.Auth;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;

namespace Desk.Api.Tests;

/// <summary>README §7.3 headers and ProblemDetails, and #94: Swagger UI and OpenAPI are admin-only.</summary>
[Collection(ApiCollection.Name)]
public sealed class HardeningTests(PostgresApiFactory api)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("/health")]
    [InlineData("/api/me")]
    [InlineData("/positions")]
    public async Task Every_response_carries_the_security_headers(string path)
    {
        var res = await api.NewClient().GetAsync(path, Ct);
        Assert.Equal(SecurityHeaders.AppCsp, res.Headers.GetValues("Content-Security-Policy").Single());
        Assert.DoesNotContain("unsafe-eval", SecurityHeaders.AppCsp);
        Assert.Contains("script-src 'self';", SecurityHeaders.AppCsp);
        // ADR-0034 §3: exactly one host besides the origin, Umami's collection API; no Google host anywhere.
        Assert.Contains("connect-src 'self' https://gateway.umami.is;", SecurityHeaders.AppCsp);
        Assert.DoesNotContain("google", SecurityHeaders.AppCsp);
        Assert.Equal("nosniff", res.Headers.GetValues("X-Content-Type-Options").Single());
        Assert.Equal("DENY", res.Headers.GetValues("X-Frame-Options").Single());
        Assert.Equal("same-origin", res.Headers.GetValues("Referrer-Policy").Single());
        Assert.Equal(SecurityHeaders.PermissionsPolicy, res.Headers.GetValues("Permissions-Policy").Single());
    }

    [Fact]
    public async Task The_rum_collector_origin_joins_connect_src_only_when_configured()
    {
        // #697: the collector URL comes from RUM_COLLECTOR_URL; only its origin reaches the policy.
        await using var host = api.WithSettings((SecurityHeaders.RumCollectorKey, "https://Collector.Example.test/collect/app-key?x=1"));
        var res = await PostgresApiFactory.NewClient(host).GetAsync("/positions", Ct);
        var csp = res.Headers.GetValues("Content-Security-Policy").Single();
        Assert.Contains("connect-src 'self' https://gateway.umami.is https://collector.example.test;", csp);
        Assert.DoesNotContain("app-key", csp);
        Assert.Equal(SecurityHeaders.AppCspFor("https://collector.example.test"), csp);
        Assert.Contains("script-src 'self';", csp); // a collector is never a script source

        // Swagger keeps its own policy, with no collector.
        var swagger = await PostgresApiFactory.NewClient(host).GetAsync("/swagger", Ct);
        Assert.DoesNotContain("collector", swagger.Headers.GetValues("Content-Security-Policy").Single());
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("", null)]
    [InlineData("   ", null)]
    [InlineData("not a url", null)]
    [InlineData("/collect", null)]
    [InlineData("http://collector.example.test/collect", null)]        // plain http off loopback
    [InlineData("ftp://collector.example.test/", null)]
    [InlineData("https://user:pw@collector.example.test/collect", null)] // credentials
    [InlineData("https://collector.example.test; script-src *", null)]   // no directive smuggled in
    [InlineData(" https://collector.example.test/collect/k ", "https://collector.example.test")]
    [InlineData("https://collector.example.test:8443/c", "https://collector.example.test:8443")]
    [InlineData("http://localhost:4319/collect", "http://localhost:4319")]
    [InlineData("http://127.0.0.1:4319/collect", "http://127.0.0.1:4319")]
    public void The_collector_origin_is_https_or_loopback_and_scheme_host_port_only(string? raw, string? expected)
    {
        Assert.Equal(expected, SecurityHeaders.CollectorOrigin(raw));
        var csp = SecurityHeaders.AppCspFor(SecurityHeaders.CollectorOrigin(raw));
        if (expected is null)
            Assert.Equal(SecurityHeaders.AppCsp, csp);
        else
            Assert.Contains($"connect-src 'self' https://gateway.umami.is {expected};", csp);
        Assert.DoesNotContain("script-src *", csp);
    }

    [Fact]
    public async Task Hsts_is_sent_over_https_outside_development()
    {
        // HSTS skips localhost by design; use a real-looking host.
        var client = api.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://desk.example.test") });
        var res = await client.GetAsync("/health", Ct);
        // #66: a year, not ASP.NET Core's 30-day default. No includeSubDomains: the host is a shared platform domain.
        Assert.Equal("max-age=31536000", res.Headers.GetValues("Strict-Transport-Security").Single());
    }

    [Fact]
    public async Task Unknown_api_route_is_404_problem_details_for_a_session_and_401_without()
    {
        Assert.Equal(HttpStatusCode.Unauthorized, (await api.NewClient().GetAsync("/api/nope", Ct)).StatusCode);

        var (client, _, _) = await api.SignedInAsync();
        var res = await client.GetAsync("/api/nope", Ct);
        Assert.Equal(HttpStatusCode.NotFound, res.StatusCode);
        Assert.Equal("application/problem+json", res.Content.Headers.ContentType?.MediaType);
    }

    [Fact]
    public async Task Unhandled_errors_are_problem_details_without_a_stack_trace()
    {
        await using var host = api.WithWebHostBuilder(b => b.ConfigureTestServices(s =>
            s.AddSingleton<IInterceptor>(new ThrowingReads())));
        var res = await PostgresApiFactory.PostLoginAsync(PostgresApiFactory.NewClient(host), "someone@example.com");
        Assert.Equal(HttpStatusCode.InternalServerError, res.StatusCode);
        var body = await res.Content.ReadAsStringAsync(Ct);
        Assert.Equal("application/problem+json", res.Content.Headers.ContentType?.MediaType);
        Assert.DoesNotContain("ThrowingReads", body);
        Assert.DoesNotContain("   at ", body);
    }

    [Fact]
    public async Task OpenApi_needs_an_admin_and_the_swagger_ui_shell_needs_no_session()
    {
        var anonymous = api.NewClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("/openapi/v1.json", Ct)).StatusCode);
        // A page navigation carries no bearer token (ADR-0024): the stock UI shell loads, the document doesn't.
        var shell = await anonymous.GetAsync("/swagger/index.html", Ct);
        Assert.Equal(HttpStatusCode.OK, shell.StatusCode);
        Assert.Contains("swagger-ui", await shell.Content.ReadAsStringAsync(Ct), StringComparison.OrdinalIgnoreCase);

        var (viewer, _, _) = await api.SignedInAsync(Roles.Viewer);
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.GetAsync("/openapi/v1.json", Ct)).StatusCode);

        var (admin, _, _) = await api.SignedInAsync(Roles.Admin);
        Assert.Equal(HttpStatusCode.OK, (await admin.GetAsync("/openapi/v1.json", Ct)).StatusCode);
    }

    [Fact]
    public async Task Swagger_ui_has_its_own_csp_and_signs_requests_from_the_tab_session_without_eval()
    {
        var client = api.NewClient();
        var ui = await client.GetAsync("/swagger/index.html", Ct);
        Assert.Equal(SecurityHeaders.SwaggerCsp, ui.Headers.GetValues("Content-Security-Policy").Single());
        Assert.DoesNotContain("unsafe-eval", SecurityHeaders.SwaggerCsp);
        var html = await ui.Content.ReadAsStringAsync(Ct);
        Assert.Contains(SwaggerSetup.AuthScriptPath, html);
        Assert.DoesNotContain("<script>", html); // no inline scripts: the CSP would block them

        var script = await client.GetAsync(SwaggerSetup.AuthScriptPath, Ct);
        Assert.Equal(HttpStatusCode.OK, script.StatusCode);
        Assert.Equal("text/javascript", script.Content.Headers.ContentType?.MediaType);
        var js = await script.Content.ReadAsStringAsync(Ct);
        Assert.Contains("'Authorization', 'Bearer '", js);
        Assert.Contains("/api/auth/refresh", js);
        Assert.Contains($"'{SwaggerSetup.RefreshTokenKey}'", js);
        Assert.Contains("sessionStorage", js);
        // The access token lasts 5 minutes: the script renews it before then instead of keeping the first one.
        Assert.Contains("Date.now() < expires", js);
        Assert.Contains("t.expiresIn", js);
    }

    [Fact]
    public async Task Swagger_redirects_to_index_html()
    {
        var res = await api.NewClient().GetAsync("/swagger", Ct);
        Assert.Equal(HttpStatusCode.MovedPermanently, res.StatusCode);
        Assert.EndsWith("swagger/index.html", res.Headers.Location!.OriginalString);
    }

    [Fact]
    public async Task OpenApi_document_lists_every_api_endpoint_and_no_fallbacks()
    {
        var (admin, _, _) = await api.SignedInAsync(Roles.Admin);
        using var doc = JsonDocument.Parse(await admin.GetStringAsync("/openapi/v1.json", Ct));
        var paths = doc.RootElement.GetProperty("paths").EnumerateObject().Select(p => p.Name).Order().ToArray();
        Assert.Equal(
        [
            "/api/access-requests", "/api/admin/access-monitor", "/api/admin/access-monitor/accounts", "/api/admin/access-monitor/alerts/{id}/acknowledge", "/api/admin/access-monitor/lookup", "/api/admin/access-monitor/summary",
            "/api/admin/access-requests", "/api/admin/access-requests/summary", "/api/admin/access-requests/{id}", "/api/admin/access-requests/{id}/approve", "/api/admin/access-requests/{id}/reject",
            "/api/admin/cache/clear", "/api/admin/usage", "/api/analytics/ga", "/api/auth/login", "/api/auth/logout", "/api/auth/refresh", "/api/deals", "/api/deals/{dealId}", "/api/funds/{fundId}/performance", "/api/health", "/api/insights/{source}", "/api/marks/stream", "/api/marks/totals", "/api/me",
            "/api/meta/as-of", "/api/meta/columns", "/api/meta/portfolios",
            "/api/positions/export", "/api/positions/query", "/api/positions/{positionId}/history", "/api/presets/{page}", "/health", "/health/db",
        ], paths);
        Assert.Equal("Credit Desk Analytics API", doc.RootElement.GetProperty("info").GetProperty("title").GetString());
        // Behind the TLS proxy a generated server would be http://; relative (none) keeps "Try it out" on https.
        if (doc.RootElement.TryGetProperty("servers", out var servers))
            Assert.All(servers.EnumerateArray(), sv => Assert.False(Uri.TryCreate(sv.GetProperty("url").GetString(), UriKind.Absolute, out _)));
        foreach (var op in doc.RootElement.GetProperty("paths").EnumerateObject().SelectMany(p => p.Value.EnumerateObject()))
        {
            Assert.True(op.Value.TryGetProperty("operationId", out _), $"{op.Name} needs WithName");
            Assert.True(op.Value.TryGetProperty("summary", out _), $"{op.Name} needs WithSummary");
            Assert.True(op.Value.TryGetProperty("tags", out _), $"{op.Name} needs WithTags");
        }
    }

    [Fact]
    public async Task Health_reports_maintenance_off_by_default_and_the_build_version()
    {
        var health = await api.NewClient().GetFromJsonAsync<HealthResponse>("/health", Ct);
        Assert.False(health!.Maintenance);
        Assert.Equal("dev", health.Version);

        await using var host = api.WithSettings(("APP_VERSION", "0123abc"));
        Assert.Equal("0123abc", (await PostgresApiFactory.NewClient(host).GetFromJsonAsync<HealthResponse>("/health", Ct))!.Version);
    }

    private sealed class ThrowingReads : DbCommandInterceptor
    {
        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("ThrowingReads");
    }
}
