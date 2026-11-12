using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using Desk.Api.Positions;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace Desk.Mcp.Tests;

/// <summary>Grants exactly the portfolios it was built with (ADR-0021 E7 stub provider).</summary>
internal sealed class StubEntitlements(params int[] ids) : IPortfolioEntitlements
{
    public IReadOnlyCollection<int> For(ClaimsPrincipal user, MetaSnapshot meta) => ids;
}

/// <summary>
/// A signed-in MCP session on its own API host: a new viewer account, <c>desk-mcp login</c>, then <c>serve</c>. With
/// <paramref name="Entitlements"/>, the host uses that provider instead of the app's.
/// </summary>
internal sealed record SignedSession(McpSession Session, ConfigHome Home, WebApplicationFactory<global::Program> Host, string Email) : IAsyncDisposable
{
    public static async Task<SignedSession> StartAsync(DeskApiFixture api, IPortfolioEntitlements? entitlements = null)
    {
        var host = api.Host(entitlements is null ? null : s => s.AddSingleton(entitlements));
        var home = new ConfigHome();
        var email = await DeskApiFixture.CreateUserAsync(host, DateTimeOffset.UtcNow);
        Assert.Equal(0, await McpSession.LoginAsync(host, home, email, TextWriter.Null));
        return new SignedSession(await McpSession.StartAsync(host, home), home, host, email);
    }

    /// <summary>GETs <paramref name="path"/> from the API directly, signed in as the same account (the same scope as the tools).</summary>
    public async Task<(System.Net.HttpStatusCode Status, JsonElement Body)> RawGetAsync(string path)
    {
        var ct = TestContext.Current.CancellationToken;
        using var http = Host.CreateClient();
        using var login = await http.PostAsJsonAsync("/api/auth/login", LoginBody(Email, DeskApiFixture.Password), ct);
        login.EnsureSuccessStatusCode();
        var token = (await login.Content.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("accessToken").GetString();
        using var req = new HttpRequestMessage(HttpMethod.Get, path);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var res = await http.SendAsync(req, ct);
        return (res.StatusCode, await res.Content.ReadFromJsonAsync<JsonElement>(ct));
    }

    /// <summary>The login body, built from parameters (the fixture's generated password, never a literal).</summary>
    private static object LoginBody(string email, string password) => new { email, password };

    /// <summary>The requests the tools sent, without the sign-in's token refresh.</summary>
    public IReadOnlyList<string> DataUris => [.. Session.Requests.Uris.Where(u => !u.StartsWith("POST /api/auth/", StringComparison.Ordinal))];

    /// <summary>Also disposes the host, so its connection pools close now rather than at the end of the collection.</summary>
    public async ValueTask DisposeAsync()
    {
        await Session.DisposeAsync();
        Home.Dispose();
        await Host.DisposeAsync();
    }
}

/// <summary>Reads a tool's table result.</summary>
internal static class Table
{
    public static List<string> Columns(JsonElement table) => [.. table.GetProperty("columns").EnumerateArray().Select(c => c.GetString()!)];

    public static List<JsonElement> Rows(JsonElement table) => [.. table.GetProperty("rows").EnumerateArray()];

    /// <summary>The values of <paramref name="column"/> across the rows.</summary>
    public static List<JsonElement> Column(JsonElement table, string column)
    {
        var at = Columns(table).IndexOf(column);
        Assert.True(at >= 0, $"no column {column}");
        return [.. Rows(table).Select(r => r[at])];
    }
}
