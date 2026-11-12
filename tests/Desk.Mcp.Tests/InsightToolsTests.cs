using System.Text.Json;

namespace Desk.Mcp.Tests;

/// <summary>
/// #556 <c>list_insight_sources</c> and <c>get_insight</c> end to end: the grids and their grains, scoping under stub
/// providers (ADR-0021: an empty set is zero rows everywhere), clean errors, the row cap per grid, and one request in
/// flight at a time (inside the API's 5-in-flight insights partition).
/// </summary>
[Collection(DeskApiCollection.Name)]
public sealed class InsightToolsTests(DeskApiFixture api)
{
    private static List<JsonElement> Grids(JsonElement result) => [.. result.GetProperty("grids").EnumerateArray()];

    [Fact]
    public async Task The_sources_and_every_grids_grain_are_listed_without_a_request()
    {
        await using var s = await SignedSession.StartAsync(api);
        var result = await s.Session.JsonAsync("list_insight_sources");
        Assert.Equal(["source", "grid", "title", "grain"], Table.Columns(result));
        Assert.Equal(20, Table.Rows(result).Count);
        Assert.Equal(["core", "market", "surveillance", "pricing", "reference"],
            result.GetProperty("sources").EnumerateObject().Select(p => p.Name));
        Assert.Contains("top_issuers_mv", Table.Column(result, "grid").Select(g => g.GetString()));
        Assert.Empty(s.Session.Requests.All);
    }

    [Fact]
    public async Task A_source_returns_every_grid_with_its_grain_formats_and_the_APIs_rows()
    {
        await using var s = await SignedSession.StartAsync(api);
        var result = await s.Session.JsonAsync("get_insight", """{"source":" Core "}""");
        Assert.Equal("core", result.GetProperty("source").GetString());
        Assert.Equal(DeskApiFixture.AsOf.ToString("yyyy-MM-dd"), result.GetProperty("as_of").GetString());
        Assert.False(result.GetProperty("truncated").GetBoolean());
        var grids = Grids(result);
        Assert.Equal(InsightTools.Grids.Where(g => g.Source == "core").Select(g => g.Id), grids.Select(g => g.GetProperty("id").GetString()));

        var (_, raw) = await s.RawGetAsync("/api/insights/core");
        foreach (var (grid, rawGrid) in grids.Zip(raw.GetProperty("grids").EnumerateArray()))
        {
            var id = grid.GetProperty("id").GetString();
            Assert.Equal(InsightTools.Grids.Single(g => g.Id == id).Grain, grid.GetProperty("grain").GetString());
            Assert.Equal(rawGrid.GetProperty("title").GetString(), grid.GetProperty("title").GetString());
            Assert.Equal(rawGrid.GetProperty("columns").GetRawText(), grid.GetProperty("columns").GetRawText());
            Assert.Equal(rawGrid.GetProperty("rows").GetRawText(), grid.GetProperty("rows").GetRawText());
            Assert.Equal(rawGrid.GetProperty("format").GetRawText(), grid.GetProperty("formats").GetRawText());
            Assert.True(grid.GetProperty("rows_returned").GetInt32() > 0, id);
        }
    }

    [Fact]
    public async Task A_blank_grid_reads_every_grid_of_the_source()
    {
        await using var s = await SignedSession.StartAsync(api);
        var result = await s.Session.JsonAsync("get_insight", """{"source":"pricing","grid":"  "}""");
        Assert.Equal(3, Grids(result).Count);
        Assert.Equal(["GET /api/insights/pricing"], s.DataUris);
    }

    [Fact]
    public async Task One_grid_by_id_with_as_of_and_portfolios_reaches_the_API()
    {
        await using var s = await SignedSession.StartAsync(api);
        var asOf = DeskApiFixture.AsOf.ToString("yyyy-MM-dd");
        var result = await s.Session.JsonAsync("get_insight", $$"""{"source":"reference","grid":"servicer_exposure","as_of":"{{asOf}}","portfolios":[1,2]}""");
        var grid = Assert.Single(Grids(result));
        Assert.Equal("servicer_exposure", grid.GetProperty("id").GetString());
        Assert.InRange(grid.GetProperty("rows_returned").GetInt32(), 1, 5);
        Assert.Equal([$"GET /api/insights/reference?asOf={asOf}&portfolioIds=1%2C2&grid=servicer_exposure"], s.DataUris);
    }

    [Fact]
    public async Task Under_a_single_portfolio_stub_only_its_book_is_aggregated()
    {
        await using var all = await SignedSession.StartAsync(api);
        var everyone = Grids(await all.Session.JsonAsync("get_insight", """{"source":"core","grid":"pnl_attribution_portfolio"}"""))[0];
        Assert.True(Table.Rows(everyone).Count > 1);

        await using var one = await SignedSession.StartAsync(api, new StubEntitlements(1));
        var mine = Grids(await one.Session.JsonAsync("get_insight", """{"source":"core","grid":"pnl_attribution_portfolio"}"""))[0];
        var row = Assert.Single(Table.Rows(mine));
        Assert.Contains(Table.Rows(everyone), r => r.GetRawText() == row.GetRawText());

        // Asking for other portfolios doesn't widen the scope: zero rows in every grid.
        var other = await one.Session.JsonAsync("get_insight", """{"source":"core","portfolios":[2,3]}""");
        Assert.All(Grids(other), g => Assert.Equal(0, g.GetProperty("rows_matched").GetInt32()));
    }

    [Fact]
    public async Task Under_an_empty_set_every_grid_of_every_source_has_zero_rows()
    {
        await using var s = await SignedSession.StartAsync(api, new StubEntitlements());
        foreach (var (source, _) in InsightTools.Sources)
        {
            var result = await s.Session.JsonAsync("get_insight", $$"""{"source":"{{source}}"}""");
            var grids = Grids(result);
            Assert.Equal(InsightTools.Grids.Count(g => g.Source == source), grids.Count);
            Assert.All(grids, g =>
            {
                Assert.Empty(Table.Rows(g));
                Assert.Equal(0, g.GetProperty("rows_matched").GetInt32());
                Assert.NotEmpty(Table.Columns(g));
            });
        }
    }

    [Theory]
    [InlineData("""{"source":"lab"}""", "Unknown source \"lab\". Use one of: core, market, surveillance, pricing, reference.")]
    [InlineData("""{"source":"core","grid":"curve_moves"}""", "Source core has no grid \"curve_moves\". Its grids: mv_sector_rating,")]
    [InlineData("""{"source":"core","limit":0}""", "limit must be between 1 and 500")]
    [InlineData("""{"source":"core","as_of":"yesterday"}""", "as_of must be a date as yyyy-MM-dd")]
    [InlineData("""{"source":"someone@example.com"}""", "Unknown source \"[email]\"")]
    [InlineData("""{"source":null}""", "Unknown source \"\". Use one of:")]
    public async Task Bad_arguments_are_clean_errors_before_any_request(string args, string expected)
    {
        await using var s = await SignedSession.StartAsync(api);
        var error = await s.Session.ErrorAsync("get_insight", args);
        Assert.Contains(expected, error);
        Assert.DoesNotContain("someone", error);
        Assert.Empty(s.Session.Requests.All);
    }

    /// <summary>A-633-2: the grid list is compiled in, so an unknown source or grid says to update desk-mcp, with no request.</summary>
    [Theory]
    [InlineData("""{"source":"lab"}""")]
    [InlineData("""{"source":"core","grid":"curve_moves"}""")]
    public async Task An_unknown_source_or_grid_suggests_updating_desk_mcp(string args)
    {
        await using var s = await SignedSession.StartAsync(api);
        var error = await s.Session.ErrorAsync("get_insight", args);
        Assert.Contains("update desk-mcp", error);
        Assert.EndsWith(InsightTools.UpdateHint, error);
        Assert.Empty(s.Session.Requests.All);
    }

    [Fact]
    public async Task An_unknown_as_of_date_is_the_APIs_clean_400()
    {
        await using var s = await SignedSession.StartAsync(api);
        Assert.Contains("400 Unknown as-of date", await s.Session.ErrorAsync("get_insight", """{"source":"market","as_of":"1999-01-01"}"""));
    }

    [Fact]
    public async Task The_row_limit_cuts_each_grid_and_says_so()
    {
        await using var s = await SignedSession.StartAsync(api);
        var result = await s.Session.JsonAsync("get_insight", """{"source":"core","limit":2}""");
        Assert.True(result.GetProperty("truncated").GetBoolean());
        var grids = Grids(result);
        Assert.All(grids, g => Assert.InRange(Table.Rows(g).Count, 0, 2));
        var cut = grids.Where(g => g.GetProperty("rows_matched").GetInt32() > 2).ToList();
        Assert.NotEmpty(cut);
        Assert.All(cut, g =>
        {
            Assert.True(g.GetProperty("truncated").GetBoolean());
            Assert.Equal("rows", g.GetProperty("truncated_by").GetString());
            Assert.Equal(2, g.GetProperty("rows_returned").GetInt32());
        });
    }

    [Fact]
    public async Task Concurrent_calls_send_one_request_at_a_time()
    {
        await using var s = await SignedSession.StartAsync(api);
        await s.Session.JsonAsync("get_as_of_dates"); // signs in (refresh) before the burst
        s.Session.Requests.Hold = TimeSpan.FromMilliseconds(40);
        var calls = InsightTools.Sources.Select(src => s.Session.JsonAsync("get_insight", $$"""{"source":"{{src.Source}}"}"""))
            .Concat(InsightTools.Sources.Select(src => s.Session.JsonAsync("get_insight", $$"""{"source":"{{src.Source}}","limit":3}""")))
            .ToList();
        var results = await Task.WhenAll(calls);
        Assert.Equal(10, results.Length);
        Assert.Equal(1, s.Session.Requests.MaxInFlight);
        Assert.Equal(10, s.Session.Requests.All.Count(r => r.StartsWith("GET /api/insights/", StringComparison.Ordinal)));
    }
}
