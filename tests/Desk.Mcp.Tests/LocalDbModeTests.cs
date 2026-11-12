using System.Net;
using System.Security.Claims;
using System.Text.Json;
using Desk.Api.Positions;
using Desk.Data.App;
using Desk.Data.Auth;
using Desk.Mcp.LocalDb;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using ModelContextProtocol;

namespace Desk.Mcp.Tests;

/// <summary>
/// #558 end to end: <c>desk-mcp serve --db --as &lt;email&gt;</c> over the Testcontainers database (ADR-0031 §3). The
/// account's grants are real <c>app.portfolio_grant</c> rows, read once at start; the results match API mode.
/// </summary>
[Collection(DeskApiCollection.Name)]
public sealed class LocalDbModeTests(DeskApiFixture api)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>A viewer account on the shared database with exactly <paramref name="grants"/>; returns the email.</summary>
    private async Task<string> AccountAsync(params int[] grants)
    {
        var host = api.Host();
        var email = await DeskApiFixture.CreateUserAsync(host, DateTimeOffset.UtcNow);
        await using var scope = host.Services.CreateAsyncScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<DeskUser>>();
        var user = (await users.FindByEmailAsync(email))!;
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        db.PortfolioGrants.AddRange(grants.Select(p => new PortfolioGrant { UserId = user.Id, PortfolioId = p, GrantedAt = DateTimeOffset.UtcNow, GrantedBy = "test" }));
        await db.SaveChangesAsync(Ct);
        return email;
    }

    private Task<LocalDesk> OpenAsync(string email, string? mode = null) =>
        LocalDesk.OpenAsync(new DeskMcpApp(TextWriter.Null, new FakePrompt("", ""), McpSession.LocalEnv(api.ConnectionString, mode), TimeProvider.System)
            .LocalDbConfiguration(), email, TimeProvider.System, new StderrLoggerProvider(TextWriter.Null), Ct);

    private static List<int> Ints(JsonElement table, string column) => [.. Table.Column(table, column).Select(v => v.GetInt32())];

    // ---- entitlements (ADR-0021) from the local account's real grants ----

    [Fact]
    public async Task A_single_portfolio_account_sees_only_its_portfolio()
    {
        const int Granted = 2;
        var email = await AccountAsync(Granted);
        await using var s = await McpSession.StartLocalAsync(api.ConnectionString, email, "grants");

        Assert.Equal([Granted], Ints(await s.JsonAsync("list_portfolios"), "portfolio_id"));

        var positions = await s.JsonAsync("query_positions", """{"columns":["portfolio_id","market_value"],"limit":500}""");
        Assert.NotEmpty(Table.Rows(positions));
        Assert.All(Ints(positions, "portfolio_id"), p => Assert.Equal(Granted, p));

        // Asking for another portfolio by id reads nothing: the requested ids are intersected with the grants.
        var other = await s.JsonAsync("query_positions", """{"portfolios":[1,3],"columns":["portfolio_id"]}""");
        Assert.Equal(0, other.GetProperty("rows_matched").GetInt32());
    }

    [Fact]
    public async Task An_account_without_grants_gets_zero_rows_in_grants_mode()
    {
        var email = await AccountAsync();
        await using var s = await McpSession.StartLocalAsync(api.ConnectionString, email, "grants");

        Assert.Empty(Table.Rows(await s.JsonAsync("list_portfolios")));
        var positions = await s.JsonAsync("query_positions", """{"columns":["portfolio_id"]}""");
        Assert.Empty(Table.Rows(positions));
        Assert.Equal(0, positions.GetProperty("rows_matched").GetInt32());
        Assert.Equal(0, (await s.JsonAsync("get_positions_summary")).GetProperty("rows_matched").GetInt32());
        // A fund needs every one of its portfolios (ADR-0021 amendment): none are granted, so none exists.
        Assert.Contains("404", await s.ErrorAsync("get_fund_performance", """{"fund_id":1}"""));
    }

    [Fact]
    public async Task The_grants_are_read_once_at_start_and_a_later_grant_does_not_apply()
    {
        var email = await AccountAsync();
        await using var desk = await OpenAsync(email, "grants");
        var fixedSet = (FixedEntitlements)desk.Services.GetRequiredService<IPortfolioEntitlements>();
        Assert.DoesNotContain(fixedSet.Account.Claims, c => c.Type == DeskClaimsFactory.PortfolioClaim);

        var host = api.Host();
        await using (var scope = host.Services.CreateAsyncScope())
        {
            var user = (await scope.ServiceProvider.GetRequiredService<UserManager<DeskUser>>().FindByEmailAsync(email))!;
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.PortfolioGrants.Add(new PortfolioGrant { UserId = user.Id, PortfolioId = 1, GrantedAt = DateTimeOffset.UtcNow, GrantedBy = "test" });
            await db.SaveChangesAsync(Ct);
        }
        Assert.Equal(0, (await desk.GetJsonAsync("/api/meta/portfolios", Ct)).GetArrayLength());
    }

    [Fact]
    public void The_request_user_is_ignored_for_the_fixed_account()
    {
        var account = new ClaimsPrincipal(new ClaimsIdentity([new Claim(DeskClaimsFactory.PortfolioClaim, "4")], "local"));
        var admin = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Role, Roles.Admin)], "other"));
        var meta = new MetaSnapshot([], null, [], "v", [new(4, "P4", 1, "F1"), new(5, "P5", 1, "F1")], DateTimeOffset.MaxValue, DateTimeOffset.MaxValue);
        var fixedSet = new FixedEntitlements(new GrantedPortfolios(), account);
        Assert.Equal([4], fixedSet.For(admin, meta));
        Assert.Equal([4], fixedSet.For(new ClaimsPrincipal(), meta));
    }

    // ---- start-up refusals ----

    [Fact]
    public async Task An_unknown_account_is_exit_1_without_echoing_the_email()
    {
        var stderr = new StringWriter();
        var app = new DeskMcpApp(stderr, new FakePrompt("", ""), McpSession.LocalEnv(api.ConnectionString), TimeProvider.System);
        var email = $"nobody-{Guid.NewGuid():N}@example.com";
        Assert.Equal(1, await app.RunAsync(["serve", "--db", "--as", email], Stream.Null, Stream.Null, Ct));
        Assert.Contains("No usable local account for --as", stderr.ToString());
        Assert.DoesNotContain(email, stderr.ToString());
    }

    [Fact]
    public async Task A_disabled_account_is_refused()
    {
        var email = await AccountAsync(1);
        await using (var scope = api.Host().Services.CreateAsyncScope())
        {
            var users = scope.ServiceProvider.GetRequiredService<UserManager<DeskUser>>();
            var user = (await users.FindByEmailAsync(email))!;
            user.IsDisabled = true;
            Assert.True((await users.UpdateAsync(user)).Succeeded);
        }
        var e = await Assert.ThrowsAsync<LocalDeskException>(() => OpenAsync(email));
        Assert.Contains("disabled", e.Message);
    }

    [Fact]
    public async Task An_unknown_entitlements_mode_is_exit_2()
    {
        var stderr = new StringWriter();
        var app = new DeskMcpApp(stderr, new FakePrompt("", ""), McpSession.LocalEnv(api.ConnectionString, "everyone"), TimeProvider.System);
        Assert.Equal(2, await app.RunAsync(["serve", "--db", "--as", "a@example.com"], Stream.Null, Stream.Null, Ct));
        Assert.Contains("ENTITLEMENTS_MODE must be 'all' or 'grants'", stderr.ToString());
    }

    // ---- the in-process host: in memory, reads only, no hosted services ----

    [Fact]
    public async Task The_host_is_the_in_memory_test_server_with_no_desk_hosted_service()
    {
        await using var desk = await OpenAsync(await AccountAsync(1));
        Assert.IsType<TestServer>(desk.Server);
        var hosted = desk.Services.GetServices<IHostedService>().ToList();
        // The web host's own service (GenericWebHostService, which runs the test server) is the only one: no audit
        // writer, purge timer or connection-budget check from Desk.Api.
        var only = Assert.Single(hosted);
        Assert.StartsWith("Microsoft.AspNetCore.", only.GetType().FullName);
        Assert.DoesNotContain(hosted, h => h.GetType().Assembly.GetName().Name!.StartsWith("Desk.", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("PUT", "/api/presets/positions")]
    [InlineData("DELETE", "/api/presets/positions?name=x")]
    [InlineData("POST", "/api/positions/export")]
    [InlineData("POST", "/api/auth/login")]
    [InlineData("POST", "/api/admin/cache/clear")]
    public async Task Only_reads_pass_anything_else_is_405(string method, string path)
    {
        await using var desk = await OpenAsync(await AccountAsync(1));
        using var http = ((TestServer)desk.Server).CreateClient();
        using var res = await http.SendAsync(new HttpRequestMessage(new HttpMethod(method), path) { Content = new StringContent("{}") }, Ct);
        Assert.Equal(HttpStatusCode.MethodNotAllowed, res.StatusCode);
    }

    [Fact]
    public async Task A_route_the_host_does_not_map_is_a_clean_404_tool_error()
    {
        await using var desk = await OpenAsync(await AccountAsync(1));
        var e = await Assert.ThrowsAsync<McpException>(() => desk.GetJsonAsync("/api/admin/usage", Ct));
        Assert.Contains("404", e.Message);
    }

    // ---- equality with API mode (ADR-0031 §3: a second consumer must not drift) ----

    [Fact]
    public async Task Every_tool_answers_the_same_as_API_mode_for_the_same_account()
    {
        // ENTITLEMENTS_MODE unset in both: the API host's default and the local server's (all portfolios).
        await using var viaApi = await SignedSession.StartAsync(api);
        await using var viaDb = await McpSession.StartLocalAsync(api.ConnectionString, viaApi.Email);

        var deals = await viaApi.Session.JsonAsync("list_deals", """{"limit":500}""");
        var dealId = Ints(deals, "deal_id")[0];
        (string Tool, string? Args)[] calls =
        [
            ("get_as_of_dates", null),
            ("list_columns", null),
            ("list_portfolios", null),
            ("query_positions", null),
            ("query_positions", """{"portfolios":[1,2],"columns":["position_id","portfolio_id","market_value","spread_bp"],"sort":[{"column":"market_value","direction":"desc"}],"filters":{"market_value":{"filterType":"number","type":"greaterThan","filter":1000000}},"limit":50}"""),
            ("get_positions_summary", """{"filters":{"rating":{"filterType":"set","values":["AAA","AA"]}}}"""),
            ("get_fund_performance", """{"fund_id":1,"range":"ITD"}"""),
            ("list_insight_sources", null),
            ("get_insight", """{"source":"core","limit":20}"""),
            ("list_deals", """{"limit":50}"""),
            ("get_deal", $$"""{"deal_id":{{dealId}}}"""),
        ];
        foreach (var (tool, args) in calls)
        {
            var a = await viaApi.Session.CallAsync(tool, args);
            var b = await viaDb.CallAsync(tool, args);
            Assert.Equal(a.IsError, b.IsError);
            Assert.Equal(Text(a), Text(b));
        }

        // Errors read the same too.
        Assert.Equal(await viaApi.Session.ErrorAsync("get_deal", """{"deal_id":999999}"""), await viaDb.ErrorAsync("get_deal", """{"deal_id":999999}"""));
        Assert.Equal(await viaApi.Session.ErrorAsync("query_positions", """{"as_of":"1999-01-01"}"""),
            await viaDb.ErrorAsync("query_positions", """{"as_of":"1999-01-01"}"""));
    }

    [Fact]
    public async Task Single_portfolio_scope_matches_API_mode_with_the_same_grant()
    {
        const int Granted = 3;
        var email = await AccountAsync(Granted);
        var host = api.Host(s => s.AddSingleton<IPortfolioEntitlements>(new GrantedPortfolios()));
        var home = new ConfigHome();
        try
        {
            Assert.Equal(0, await McpSession.LoginAsync(host, home, email, TextWriter.Null));
            await using var viaApi = await McpSession.StartAsync(host, home);
            await using var viaDb = await McpSession.StartLocalAsync(api.ConnectionString, email, "grants");
            foreach (var (tool, args) in new (string, string?)[]
            {
                ("list_portfolios", null),
                ("query_positions", """{"columns":["position_id","portfolio_id","market_value"],"limit":500}"""),
                ("list_deals", """{"limit":500}"""),
            })
                Assert.Equal(Text(await viaApi.CallAsync(tool, args)), Text(await viaDb.CallAsync(tool, args)));
        }
        finally
        {
            home.Dispose();
        }
    }

    private static string Text(ModelContextProtocol.Protocol.CallToolResult result) =>
        Assert.IsType<ModelContextProtocol.Protocol.TextContentBlock>(Assert.Single(result.Content)).Text;
}
