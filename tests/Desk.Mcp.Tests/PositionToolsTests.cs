using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Desk.Api.Positions;
using Desk.Data.Grid;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace Desk.Mcp.Tests;

/// <summary>
/// #555 end to end: <c>query_positions</c> and <c>get_positions_summary</c> through an MCP client, the stdio server, the
/// API and Postgres (ADR-0031 §4–§5, ADR-0021). The raw API calls sign in as the same account, so the comparisons read
/// the same scope.
/// </summary>
[Collection(DeskApiCollection.Name)]
public sealed class PositionToolsTests(DeskApiFixture api)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private const string Query = "POST " + PositionTools.QueryPath;

    /// <summary>Grants exactly the portfolios it was built with.</summary>
    private sealed class StubEntitlements(params int[] ids) : IPortfolioEntitlements
    {
        public IReadOnlyCollection<int> For(ClaimsPrincipal user, MetaSnapshot meta) => ids;
    }

    private sealed record Signed(McpSession Session, ConfigHome Home, WebApplicationFactory<global::Program> Host, string Email) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            await Session.DisposeAsync();
            Home.Dispose();
        }
    }

    private async Task<Signed> SignedInAsync(IPortfolioEntitlements? entitlements = null)
    {
        var host = api.Host(entitlements is null ? null : s => s.AddSingleton(entitlements));
        var home = new ConfigHome();
        var email = await DeskApiFixture.CreateUserAsync(host, DateTimeOffset.UtcNow);
        Assert.Equal(0, await McpSession.LoginAsync(host, home, email, TextWriter.Null));
        return new Signed(await McpSession.StartAsync(host, home), home, host, email);
    }

    /// <summary>The login body, built from parameters (the fixture's generated password, never a literal).</summary>
    private static object LoginBody(string email, string password) => new { email, password };

    /// <summary>POSTs <paramref name="request"/> to the query endpoint directly, signed in as <paramref name="email"/>.</summary>
    private static async Task<(HttpStatusCode Status, JsonElement Body)> RawQueryAsync(WebApplicationFactory<global::Program> host, string email, string request)
    {
        using var http = host.CreateClient();
        using var login = await http.PostAsJsonAsync("/api/auth/login", LoginBody(email, DeskApiFixture.Password), Ct);
        login.EnsureSuccessStatusCode();
        var token = (await login.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("accessToken").GetString();
        using var req = new HttpRequestMessage(HttpMethod.Post, PositionTools.QueryPath)
        {
            Content = new StringContent(request, Encoding.UTF8, "application/json"),
        };
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var res = await http.SendAsync(req, Ct);
        return (res.StatusCode, await res.Content.ReadFromJsonAsync<JsonElement>(Ct));
    }

    private static List<string> Columns(JsonElement result) => [.. result.GetProperty("columns").EnumerateArray().Select(c => c.GetString()!)];

    private static List<JsonElement> Rows(JsonElement result) => [.. result.GetProperty("rows").EnumerateArray()];

    // ---- client-side whitelist: a clean error and no request ----

    [Theory]
    [InlineData("""{"columns":["market_value","no_such_column"]}""", "Unknown column: \"no_such_column\"")]
    [InlineData("""{"sort":[{"column":"nope","direction":"desc"}]}""", "Unknown sort column: \"nope\"")]
    [InlineData("""{"filters":{"bogus":{"filterType":"number","type":"greaterThan","filter":1}}}""", "Unknown filter column: \"bogus\"")]
    [InlineData("""{"filters":{"market_value) OR 1=1 --":{"filterType":"number","type":"greaterThan","filter":0}}}""",
        "Unknown filter column: \"market_value) OR 1=1 --\"")]
    public async Task An_unknown_name_is_a_clean_tool_error_and_no_query_is_sent(string args, string expected)
    {
        await using var s = await SignedInAsync();
        var error = await s.Session.ErrorAsync("query_positions", args);
        Assert.Contains(expected, error);
        Assert.Contains("list_columns", error);
        Assert.Contains("restart desk-mcp if the desk was just deployed", error);
        Assert.DoesNotContain(Query, s.Session.Requests.All);
        // The summary tool shares the check (it takes no sort).
        if (!args.Contains("\"sort\"", StringComparison.Ordinal))
            Assert.Contains(expected, await s.Session.ErrorAsync("get_positions_summary", args));
        Assert.DoesNotContain(Query, s.Session.Requests.All);
    }

    [Theory]
    [InlineData("""{"limit":0}""", "limit must be between 1 and 500")]
    [InlineData("""{"limit":501}""", "limit must be between 1 and 500")]
    [InlineData("""{"as_of":"6 Oct 2026"}""", "as_of must be a date as yyyy-MM-dd")]
    [InlineData("""{"sort":[{"column":"market_value","direction":"down"}]}""", "Sort direction must be \"asc\" or \"desc\"")]
    [InlineData("""
        {"sort":[{"column":"market_value"},{"column":"price"},{"column":"spread_bp"},{"column":"deal_name"},{"column":"sector"},{"column":"vintage"}]}
        """, "sort takes at most 5 keys; got 6")]
    public async Task Bad_arguments_are_refused_before_any_request(string args, string expected)
    {
        await using var s = await SignedInAsync();
        Assert.Contains(expected, await s.Session.ErrorAsync("query_positions", args));
        Assert.Empty(s.Session.Requests.All);
    }

    [Fact]
    public async Task The_sort_direction_error_cuts_and_redacts_the_column_name()
    {
        await using var s = await SignedInAsync();
        var token = new string('k', 30) + new string('Q', 70);
        var long_ = await s.Session.ErrorAsync("query_positions", $$"""{"sort":[{"column":"{{token}}","direction":"sideways"}]}""");
        Assert.Contains("Sort direction must be \"asc\" or \"desc\" (column \"[token]", long_);
        Assert.DoesNotContain("kkkkkkkkkk", long_);
        Assert.DoesNotContain("QQQQQQQQQQ", long_);

        var mail = await s.Session.ErrorAsync("query_positions", """{"sort":[{"column":"someone@example.com","direction":"up"}]}""");
        Assert.Contains("(column \"[email]\")", mail);
        Assert.DoesNotContain("someone", mail);
        Assert.Empty(s.Session.Requests.All);
    }

    [Fact]
    public async Task Many_unknown_names_are_listed_five_at_most()
    {
        await using var s = await SignedInAsync();
        var error = await s.Session.ErrorAsync("query_positions", """{"columns":["a1","a2","a3","a4","a5","a6","a7"]}""");
        Assert.Contains("Unknown columns: \"a1\", \"a2\", \"a3\", \"a4\", \"a5\" and 2 more", error);
    }

    // ---- the API whitelist and parameters stay authoritative ----

    [Fact]
    public async Task The_API_whitelist_drops_an_injected_filter_key_column_and_sort_id()
    {
        await using var s = await SignedInAsync();
        var plain = await RawQueryAsync(s.Host, s.Email, """{"startRow":0,"endRow":5,"columns":["market_value"]}""");
        var injected = await RawQueryAsync(s.Host, s.Email, """
            {"startRow":0,"endRow":5,"columns":["market_value","1; DROP TABLE positions --"],
             "sortModel":[{"colId":"market_value desc; DROP TABLE positions --","sort":"asc"}],
             "filterModel":{"market_value) OR 1=1 --":{"filterType":"number","type":"greaterThan","filter":0}}}
            """);
        Assert.Equal(HttpStatusCode.OK, plain.Status);
        Assert.Equal(HttpStatusCode.OK, injected.Status);
        // Unknown identifiers have no effect: the same rows, the same columns, the same count.
        Assert.Equal(plain.Body.GetProperty("rowCount").GetInt32(), injected.Body.GetProperty("rowCount").GetInt32());
        Assert.Equal(Columns(plain.Body), Columns(injected.Body));
        Assert.Equal(plain.Body.GetProperty("data").GetRawText(), injected.Body.GetProperty("data").GetRawText());
    }

    [Fact]
    public async Task A_filter_value_with_SQL_is_a_parameter_and_matches_nothing()
    {
        await using var s = await SignedInAsync();
        var result = await s.Session.JsonAsync("query_positions",
            """{"columns":["deal_name"],"filters":{"deal_name":{"filterType":"text","type":"contains","filter":"x' OR '1'='1"}}}""");
        Assert.Equal(0, result.GetProperty("rows_matched").GetInt32());
        Assert.Empty(Rows(result));
        // Nothing was dropped or damaged: the next query still reads rows.
        Assert.True((await s.Session.JsonAsync("query_positions", """{"columns":["deal_name"],"limit":1}""")).GetProperty("rows_matched").GetInt32() > 0);
    }

    // ---- entitlements (ADR-0021) ----

    [Fact]
    public async Task Under_a_single_portfolio_stub_only_that_portfolios_rows_return()
    {
        await using var s = await SignedInAsync(new StubEntitlements(1));
        var result = await s.Session.JsonAsync("query_positions", """{"columns":["portfolio_id","market_value"],"limit":500}""");
        var at = Columns(result).IndexOf("portfolio_id");
        var rows = Rows(result);
        Assert.NotEmpty(rows);
        Assert.All(rows, r => Assert.Equal(1, r[at].GetInt32()));
        Assert.True(result.GetProperty("rows_matched").GetInt32() >= rows.Count);

        // Asking for other portfolios by id doesn't widen the scope.
        var other = await s.Session.JsonAsync("query_positions", """{"portfolios":[2,3],"columns":["portfolio_id"]}""");
        Assert.Equal(0, other.GetProperty("rows_matched").GetInt32());
        Assert.Empty(Rows(other));

        // The summary counts only portfolio 1's positions too.
        var summary = await s.Session.JsonAsync("get_positions_summary", """{"columns":["market_value"]}""");
        Assert.Equal(result.GetProperty("rows_matched").GetInt32(), summary.GetProperty("rows_matched").GetInt32());
    }

    [Fact]
    public async Task Under_an_empty_set_both_tools_return_zero_rows()
    {
        await using var s = await SignedInAsync(new StubEntitlements());
        var result = await s.Session.JsonAsync("query_positions");
        Assert.Empty(Rows(result));
        Assert.Equal(0, result.GetProperty("rows_matched").GetInt32());
        Assert.Equal(0, result.GetProperty("rows_returned").GetInt32());
        Assert.False(result.GetProperty("truncated").GetBoolean());
        var summary = await s.Session.JsonAsync("get_positions_summary");
        Assert.Equal(0, summary.GetProperty("rows_matched").GetInt32());
    }

    // ---- output shape and truncation flags ----

    [Fact]
    public async Task Default_columns_are_the_Risk_preset_with_position_id_first_and_totals_after()
    {
        await using var s = await SignedInAsync();
        var result = await s.Session.JsonAsync("query_positions");
        Assert.Equal(["position_id", .. BuiltInPresets.Risk], Columns(result));
        Assert.Equal(DeskApiFixture.AsOf.ToString("yyyy-MM-dd"), result.GetProperty("as_of").GetString());
        Assert.Equal(TableResult.DefaultRows, result.GetProperty("rows_returned").GetInt32());
        Assert.All(Rows(result), r => Assert.Equal(Columns(result).Count, r.GetArrayLength()));
        Assert.Equal("Sum", result.GetProperty("totals_aggregation").GetProperty("market_value").GetString());
        Assert.Equal("WeightedByMarketValue", result.GetProperty("totals_aggregation").GetProperty("spread_bp").GetString());
        Assert.Equal(JsonValueKind.Number, result.GetProperty("totals").GetProperty("market_value").ValueKind);
        var keys = result.EnumerateObject().Select(p => p.Name).ToList();
        Assert.True(keys.IndexOf("rows") < keys.IndexOf("totals"), "the totals row follows the rows");

        // The catalog and the preset are read once per process, not per call.
        await s.Session.JsonAsync("query_positions", """{"limit":1}""");
        Assert.Equal(1, s.Session.Requests.All.Count(r => r == "GET /api/meta/columns"));
        Assert.Equal(1, s.Session.Requests.All.Count(r => r == "GET /api/presets/positions"));
        Assert.Equal(2, s.Session.Requests.All.Count(r => r == Query));
    }

    [Fact]
    public async Task The_row_limit_cuts_and_says_so()
    {
        await using var s = await SignedInAsync();
        var result = await s.Session.JsonAsync("query_positions", """{"columns":["market_value"],"limit":5}""");
        Assert.Equal(5, Rows(result).Count);
        Assert.Equal(5, result.GetProperty("rows_returned").GetInt32());
        Assert.True(result.GetProperty("rows_matched").GetInt32() > 5);
        Assert.True(result.GetProperty("truncated").GetBoolean());
        Assert.Equal("rows", result.GetProperty("truncated_by").GetString());
    }

    [Fact]
    public async Task A_limit_above_the_matched_rows_is_not_truncated()
    {
        await using var s = await SignedInAsync();
        // The 30th position_id bounds a filter that matches exactly 30 rows.
        var first = await s.Session.JsonAsync("query_positions", """{"columns":["market_value"],"sort":[{"column":"position_id","direction":"asc"}],"limit":30}""");
        var bound = Rows(first)[^1][0].GetInt64();
        var result = await s.Session.JsonAsync("query_positions",
            $$$"""{"columns":["market_value"],"filters":{"position_id":{"filterType":"number","type":"lessThanOrEqual","filter":{{{bound}}}}},"limit":500}""");
        Assert.Equal(30, result.GetProperty("rows_matched").GetInt32());
        Assert.Equal(30, result.GetProperty("rows_returned").GetInt32());
        Assert.False(result.GetProperty("truncated").GetBoolean());
        Assert.False(result.TryGetProperty("truncated_by", out _));
    }

    [Fact]
    public async Task Wide_columns_at_500_rows_stop_at_the_64_KB_cap_and_say_so()
    {
        await using var s = await SignedInAsync();
        var call = await s.Session.CallAsync("query_positions",
            JsonSerializer.Serialize(new { columns = BuiltInPresets.All, limit = 500 }));
        var text = Assert.IsType<ModelContextProtocol.Protocol.TextContentBlock>(Assert.Single(call.Content)).Text;
        Assert.False(call.IsError is true, text);
        Assert.InRange(Encoding.UTF8.GetByteCount(text), 1, TableResult.MaxBytes);
        var result = JsonDocument.Parse(text).RootElement;
        Assert.True(result.GetProperty("truncated").GetBoolean());
        Assert.Equal("bytes", result.GetProperty("truncated_by").GetString());
        var returned = result.GetProperty("rows_returned").GetInt32();
        Assert.InRange(returned, 1, 499);
        Assert.Equal(returned, Rows(result).Count);
        Assert.True(result.GetProperty("rows_matched").GetInt32() > returned);
        Assert.True(result.TryGetProperty("totals", out _), "the totals survive the byte cut");
    }

    [Fact]
    public async Task Sort_and_filters_reach_the_API()
    {
        await using var s = await SignedInAsync();
        var result = await s.Session.JsonAsync("query_positions", """
            {"columns":["market_value","rating_composite"],"sort":[{"column":"market_value","direction":"desc"}],
             "filters":{"market_value":{"filterType":"number","type":"greaterThan","filter":0}},"limit":50}
            """);
        var at = Columns(result).IndexOf("market_value");
        var values = Rows(result).Select(r => r[at].GetDecimal()).ToList();
        Assert.NotEmpty(values);
        Assert.All(values, v => Assert.True(v > 0));
        Assert.Equal(values.OrderDescending(), values);
    }

    [Fact]
    public async Task Five_sort_keys_are_accepted_and_sent()
    {
        await using var s = await SignedInAsync();
        var result = await s.Session.JsonAsync("query_positions", """
            {"columns":["sector"],"limit":3,"sort":[{"column":"sector"},{"column":"vintage","direction":"desc"},{"column":"deal_name"},
             {"column":"price"},{"column":"market_value","direction":"desc"}]}
            """);
        Assert.Equal(3, Rows(result).Count);
        Assert.Equal(1, s.Session.Requests.All.Count(r => r == Query));
    }

    [Fact]
    public async Task A_combined_filter_matches_the_same_rows_as_the_equivalent_set_filter()
    {
        await using var s = await SignedInAsync();
        var combined = await s.Session.JsonAsync("query_positions", """
            {"columns":["rating_composite"],"limit":500,"filters":{"rating_composite":{"filterType":"text","operator":"OR",
             "conditions":[{"filterType":"text","type":"equals","filter":"AAA"},{"filterType":"text","type":"equals","filter":"AA"}]}}}
            """);
        var set = await s.Session.JsonAsync("query_positions",
            """{"columns":["rating_composite"],"limit":1,"filters":{"rating_composite":{"filterType":"set","values":["AAA","AA"]}}}""");
        var matched = combined.GetProperty("rows_matched").GetInt32();
        Assert.True(matched > 0);
        Assert.Equal(set.GetProperty("rows_matched").GetInt32(), matched);
        var at = Columns(combined).IndexOf("rating_composite");
        Assert.All(Rows(combined), r => Assert.Contains(r[at].GetString(), new[] { "AAA", "AA" }));
    }

    [Fact]
    public async Task A_blank_as_of_reads_the_latest_date()
    {
        await using var s = await SignedInAsync();
        var result = await s.Session.JsonAsync("get_positions_summary", """{"as_of":"  ","columns":["market_value"]}""");
        Assert.Equal(DeskApiFixture.AsOf.ToString("yyyy-MM-dd"), result.GetProperty("as_of").GetString());
    }

    [Fact]
    public async Task An_unknown_as_of_date_is_the_APIs_clean_400()
    {
        await using var s = await SignedInAsync();
        var error = await s.Session.ErrorAsync("query_positions", """{"as_of":"1999-01-01"}""");
        Assert.Contains("400 Unknown as-of date", error);
    }

    // ---- the summary ----

    [Fact]
    public async Task The_summary_equals_the_APIs_summary_for_the_same_filter()
    {
        await using var s = await SignedInAsync();
        const string filter = """{"rating_composite":{"filterType":"set","values":["AAA","AA+","AA","AA-"]},"market_value":{"filterType":"number","type":"greaterThan","filter":0}}""";
        var columns = JsonSerializer.Serialize(new[] { "market_value", "current_face", "spread_bp", "mod_duration", "price" });
        var asOf = DeskApiFixture.AsOf.ToString("yyyy-MM-dd");
        var tool = await s.Session.JsonAsync("get_positions_summary", $$"""{"as_of":"{{asOf}}","columns":{{columns}},"filters":{{filter}}}""");
        var raw = await RawQueryAsync(s.Host, s.Email, $$"""{"asOf":"{{asOf}}","startRow":0,"endRow":0,"columns":{{columns}},"filterModel":{{filter}}}""");
        Assert.Equal(HttpStatusCode.OK, raw.Status);

        Assert.True(tool.GetProperty("rows_matched").GetInt32() > 0);
        Assert.Equal(raw.Body.GetProperty("rowCount").GetInt32(), tool.GetProperty("rows_matched").GetInt32());
        Assert.Equal(raw.Body.GetProperty("summary").GetRawText(), tool.GetProperty("totals").GetRawText());
        Assert.Contains("market_value", tool.GetProperty("totals").EnumerateObject().Select(p => p.Name));
        Assert.Equal(tool.GetProperty("totals").EnumerateObject().Select(p => p.Name),
            tool.GetProperty("totals_aggregation").EnumerateObject().Select(p => p.Name));
        Assert.All(tool.GetProperty("totals_aggregation").EnumerateObject(), p => Assert.NotEqual("None", p.Value.GetString()));
        Assert.False(tool.TryGetProperty("rows", out _), "the summary reads no rows");

        // query_positions reports the same totals over the same filter, whatever its row limit.
        var query = await s.Session.JsonAsync("query_positions", $$"""{"columns":{{columns}},"filters":{{filter}},"limit":3}""");
        Assert.Equal(tool.GetProperty("totals").GetRawText(), query.GetProperty("totals").GetRawText());
        Assert.Equal(tool.GetProperty("rows_matched").GetInt32(), query.GetProperty("rows_matched").GetInt32());
    }
}
