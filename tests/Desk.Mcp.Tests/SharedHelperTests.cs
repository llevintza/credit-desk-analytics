using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Desk.Data.Deals;
using Desk.Data.Insights;
using ModelContextProtocol;

namespace Desk.Mcp.Tests;

/// <summary>#556 helpers without a server: argument checks, the multi-table byte cap, and the drift checks that keep the
/// MCP side's fixed lists (insight grids, deal fields) equal to the API's.</summary>
public sealed class SharedHelperTests
{
    // ---- ToolArgs ----

    [Theory]
    [InlineData(null, null)]
    [InlineData("  ", null)]
    [InlineData(" 2026-10-06 ", "2026-10-06")]
    public void AsOf_is_blank_or_a_date(string? input, string? expected) =>
        Assert.Equal(expected, ToolArgs.Date(ToolArgs.AsOf(input)));

    [Theory]
    [InlineData("06/10/2026")]
    [InlineData("2026-13-01")]
    public void AsOf_refuses_anything_else(string input) =>
        Assert.Contains("as_of must be a date as yyyy-MM-dd", Assert.Throws<McpException>(() => ToolArgs.AsOf(input)).Message);

    [Theory]
    [InlineData(null, 100)]
    [InlineData(1, 1)]
    [InlineData(500, 500)]
    public void Limit_defaults_to_100_and_allows_1_to_500(int? input, int expected) => Assert.Equal(expected, ToolArgs.Limit(input));

    [Theory]
    [InlineData(0)]
    [InlineData(501)]
    [InlineData(-3)]
    public void Limit_refuses_outside_1_to_500(int input) =>
        Assert.Contains("limit must be between 1 and 500", Assert.Throws<McpException>(() => ToolArgs.Limit(input)).Message);

    [Fact]
    public void Path_escapes_values_and_skips_empty_ones()
    {
        Assert.Equal("/api/x", ToolArgs.Path("/api/x", ("a", null), ("b", "")));
        Assert.Equal("/api/x?asOf=2026-10-06&grid=a%20b%26c%3Dd", ToolArgs.Path("/api/x", ("asOf", "2026-10-06"), ("none", null), ("grid", "a b&c=d")));
        Assert.Equal("/api/x?portfolioIds=3%2C7", ToolArgs.Path("/api/x", ("portfolioIds", ToolArgs.Ids([3, 7]))));
    }

    [Fact]
    public void No_or_empty_ids_mean_every_entitled_portfolio()
    {
        Assert.Null(ToolArgs.Ids(null));
        Assert.Null(ToolArgs.Ids([]));
        Assert.Equal("12", ToolArgs.Ids([12]));
    }

    [Theory]
    [InlineData("dealId", "deal_id")]
    [InlineData("DealId", "deal_id")]
    [InlineData("heldMarketValue", "held_market_value")]
    [InlineData("dq90Plus", "dq90_plus")]
    [InlineData("class", "class")]
    public void Snake_turns_camel_case_into_snake_case(string input, string expected) => Assert.Equal(expected, ToolArgs.Snake(input));

    [Fact]
    public void Table_and_Object_keep_the_named_fields_in_order_with_nulls_for_missing_ones()
    {
        var items = JsonDocument.Parse("""[{"b":2,"a":1,"secret":"x"},{"a":3}]""").RootElement.EnumerateArray();
        var (columns, rows) = ToolArgs.Table(items, ["a", "b"]);
        Assert.Equal(["a", "b"], columns);
        Assert.Equal("[1,2]", rows[0].ToJsonString());
        Assert.Equal("[3,null]", rows[1].ToJsonString());
        var (empty, none) = ToolArgs.Table([], ["dealId"]);
        Assert.Equal(["deal_id"], empty);
        Assert.Empty(none);

        var o = ToolArgs.Object(JsonDocument.Parse("""{"dealId":5,"secret":"x"}""").RootElement, ["dealId", "subSector"]);
        Assert.Equal("""{"deal_id":5,"sub_sector":null}""", o.ToJsonString());
    }

    [Theory]
    [InlineData("Balance", "balance")]
    [InlineData("IRR", "irr")]
    [InlineData(" Net flows ", "net_flows")]
    public void A_fund_measure_label_becomes_a_column_name(string label, string expected) => Assert.Equal(expected, FundTools.Key(label));

    [Fact]
    public void A_grid_the_API_added_after_this_release_says_its_grain_is_not_described()
    {
        var grid = JsonDocument.Parse("""{"id":"new_grid","title":"New","columns":["A"],"rows":[["x"]],"format":{"A":"text"}}""").RootElement;
        var section = InsightTools.Section("core", grid, 10);
        Assert.Equal("Not described by this desk-mcp version.", section.Extra!["grain"]!.GetValue<string>());
        Assert.Equal(InsightTools.Grids[0].Grain,
            InsightTools.Section("core", JsonDocument.Parse("""{"id":"mv_sector_rating","title":"t","columns":[],"rows":[],"format":{}}""").RootElement, 10)
                .Extra!["grain"]!.GetValue<string>());
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData(" ", true)]
    [InlineData("clo", true)]
    [InlineData(" CLO ", true)]
    [InlineData("RMBS", false)]
    public void A_deal_filter_matches_case_insensitively_and_blank_keeps_every_deal(string? wanted, bool expected) =>
        Assert.Equal(expected, DealTools.Matches(JsonDocument.Parse("""{"sector":"CLO"}""").RootElement, "sector", wanted));

    [Fact]
    public void A_deal_without_the_filtered_field_does_not_match() =>
        Assert.False(DealTools.Matches(JsonDocument.Parse("""{"name":"x"}""").RootElement, "sector", "CLO"));

    // ---- TableResult.BuildSections ----

    private static List<JsonArray> Rows(int n, int width = 1) =>
        [.. Enumerable.Range(0, n).Select(i => new JsonArray([JsonValue.Create(i), JsonValue.Create(new string('v', width))]))];

    private static JsonObject Assemble(IReadOnlyList<JsonObject> tables) => new() { ["tables"] = new JsonArray([.. tables]) };

    private static List<JsonElement> Tables(string text) => [.. JsonDocument.Parse(text).RootElement.GetProperty("tables").EnumerateArray()];

    [Fact]
    public void Sections_that_fit_are_whole_and_not_truncated()
    {
        var text = TableResult.BuildSections(
            [new TableSection(["n", "v"], Rows(3), 100, new JsonObject { ["id"] = "a" }), new TableSection(["n", "v"], Rows(0), 100)], Assemble);
        var root = JsonDocument.Parse(text).RootElement;
        Assert.False(root.GetProperty("truncated").GetBoolean());
        var t = Tables(text);
        Assert.Equal("a", t[0].GetProperty("id").GetString());
        Assert.Equal(["id", "columns", "rows", "rows_returned", "rows_matched", "truncated"], t[0].EnumerateObject().Select(p => p.Name));
        Assert.Equal(3, t[0].GetProperty("rows_returned").GetInt32());
        Assert.Equal(0, t[1].GetProperty("rows_returned").GetInt32());
        Assert.Equal(["n", "v"], t[1].GetProperty("columns").EnumerateArray().Select(c => c.GetString()));
    }

    [Fact]
    public void Each_section_is_cut_to_its_own_row_limit()
    {
        var text = TableResult.BuildSections([new TableSection(["n", "v"], Rows(5), 2), new TableSection(["n", "v"], Rows(2), 2)], Assemble);
        Assert.True(JsonDocument.Parse(text).RootElement.GetProperty("truncated").GetBoolean());
        var t = Tables(text);
        Assert.Equal(2, t[0].GetProperty("rows_returned").GetInt32());
        Assert.Equal(5, t[0].GetProperty("rows_matched").GetInt32());
        Assert.Equal("rows", t[0].GetProperty("truncated_by").GetString());
        Assert.False(t[1].GetProperty("truncated").GetBoolean());
    }

    [Fact]
    public void Matched_counts_from_the_endpoint_set_the_row_flag()
    {
        var text = TableResult.BuildSections([new TableSection(["n", "v"], Rows(2), 100, Matched: 40)], Assemble);
        var t = Tables(text)[0];
        Assert.Equal(40, t.GetProperty("rows_matched").GetInt32());
        Assert.Equal("rows", t.GetProperty("truncated_by").GetString());
    }

    [Fact]
    public void Over_the_byte_cap_the_big_section_gives_way_and_the_small_one_stays_whole()
    {
        const int cap = 4_000;
        var text = TableResult.BuildSections([new TableSection(["n", "v"], Rows(3, 20), 500), new TableSection(["n", "v"], Rows(200, 50), 500)],
            Assemble, cap);
        Assert.InRange(Encoding.UTF8.GetByteCount(text), 1, cap);
        Assert.True(JsonDocument.Parse(text).RootElement.GetProperty("truncated").GetBoolean());
        var t = Tables(text);
        Assert.Equal(3, t[0].GetProperty("rows_returned").GetInt32());
        Assert.False(t[0].GetProperty("truncated").GetBoolean());
        var returned = t[1].GetProperty("rows_returned").GetInt32();
        Assert.InRange(returned, 3, 199);
        Assert.Equal(returned, t[1].GetProperty("rows").GetArrayLength());
        Assert.Equal(200, t[1].GetProperty("rows_matched").GetInt32());
        Assert.Equal("bytes", t[1].GetProperty("truncated_by").GetString());
        // The largest cut that fits: a row of the big table is ~60 bytes, so less than two rows' worth is left over.
        Assert.True(Encoding.UTF8.GetByteCount(text) > cap - 120);
    }

    [Fact]
    public void When_even_no_rows_overflow_every_section_is_empty_and_flagged()
    {
        var text = TableResult.BuildSections([new TableSection(["n", "v"], Rows(10, 10), 100, new JsonObject { ["pad"] = new string('p', 500) })],
            Assemble, 100);
        var t = Tables(text)[0];
        Assert.Equal(0, t.GetProperty("rows_returned").GetInt32());
        Assert.Equal("bytes", t.GetProperty("truncated_by").GetString());
    }

    [Fact]
    public void No_sections_is_an_untruncated_result()
    {
        var root = JsonDocument.Parse(TableResult.BuildSections([], Assemble)).RootElement;
        Assert.False(root.GetProperty("truncated").GetBoolean());
        Assert.Empty(root.GetProperty("tables").EnumerateArray());
    }

    // ---- drift: the MCP side's fixed lists against the API's ----

    [Fact]
    public void The_insight_grids_match_the_APIs_catalog_in_order()
    {
        Assert.Equal(InsightCatalog.Sources, InsightTools.Sources.Select(s => s.Source));
        Assert.Equal(InsightCatalog.All.Select(g => (g.Source, g.Id, g.Title)), InsightTools.Grids.Select(g => (g.Source, g.Id, g.Title)));
        Assert.All(InsightTools.Grids, g => Assert.False(string.IsNullOrWhiteSpace(g.Grain)));
        Assert.All(InsightTools.Sources, s => Assert.False(string.IsNullOrWhiteSpace(s.Reads)));
    }

    public static TheoryData<string, string[]> DealRecords => new()
    {
        { nameof(DealRow), [.. DealTools.DealFields] },
        { nameof(DealInfo), [.. DealTools.InfoFields] },
        { nameof(Tranche), [.. DealTools.TrancheFields] },
        { nameof(RemitMonth), [.. DealTools.SurveillanceFields] },
        { nameof(DealPosition), [.. DealTools.PositionFields] },
    };

    [Theory]
    [MemberData(nameof(DealRecords))]
    public void The_deal_fields_are_every_field_of_the_APIs_record(string record, string[] fields)
    {
        var type = typeof(DealRow).Assembly.GetType($"Desk.Data.Deals.{record}")!;
        // The API serializes with the web defaults: camelCase property names, in declaration order.
        var expected = type.GetConstructors().Single().GetParameters().Select(p => JsonNamingPolicy.CamelCase.ConvertName(p.Name!));
        Assert.Equal(expected, fields);
    }
}
