using System.Text.Json;

namespace Desk.Mcp.Tests;

/// <summary>
/// #556 <c>list_deals</c> and <c>get_deal</c> end to end. Deal terms are desk-wide reference data; holdings are scoped
/// (ADR-0021's 2026-10-15 amendment), so the stub tests check the held columns and the positions table: a single
/// portfolio sees only its own holdings, and an empty set holds nothing (zero held rows, zero positions).
/// </summary>
[Collection(DeskApiCollection.Name)]
public sealed class DealToolsTests(DeskApiFixture api)
{
    private static List<string> Snake(IEnumerable<string> fields) => [.. fields.Select(ToolArgs.Snake)];

    private static int? Int(JsonElement v) => v.ValueKind == JsonValueKind.Number ? v.GetInt32() : null;

    [Fact]
    public async Task Every_deal_is_listed_with_the_named_columns_and_capped_at_the_limit()
    {
        await using var s = await SignedSession.StartAsync(api);
        var (_, raw) = await s.RawGetAsync(DealTools.ListPath);
        var count = raw.GetProperty("deals").GetArrayLength();
        Assert.True(count > 5);

        var all = await s.Session.JsonAsync("list_deals", """{"limit":500}""");
        Assert.Equal(Snake(DealTools.DealFields), Table.Columns(all));
        Assert.Equal(DeskApiFixture.AsOf.ToString("yyyy-MM-dd"), all.GetProperty("as_of").GetString());
        Assert.Equal(count, all.GetProperty("rows_matched").GetInt32());
        var ids = Table.Column(all, "deal_id").Select(d => d.GetInt32()).ToList();
        Assert.Equal(ids.Order(), ids);
        // Values as the API sent them.
        Assert.Equal(raw.GetProperty("deals")[0].GetProperty("heldMarketValue").GetRawText(), Table.Column(all, "held_market_value")[0].GetRawText());

        var five = await s.Session.JsonAsync("list_deals", """{"limit":5}""");
        Assert.Equal(5, Table.Rows(five).Count);
        Assert.Equal(count, five.GetProperty("rows_matched").GetInt32());
        Assert.Equal("rows", five.GetProperty("truncated_by").GetString());
    }

    [Fact]
    public async Task Sector_status_and_held_only_filter_the_list()
    {
        await using var s = await SignedSession.StartAsync(api);
        var clo = await s.Session.JsonAsync("list_deals", """{"sector":"clo","limit":500}""");
        Assert.NotEmpty(Table.Rows(clo));
        Assert.All(Table.Column(clo, "sector"), v => Assert.Equal("CLO", v.GetString()));
        Assert.Equal(Table.Rows(clo).Count, clo.GetProperty("rows_matched").GetInt32());

        var status = Table.Column(clo, "status")[0].GetString()!;
        var both = await s.Session.JsonAsync("list_deals", $$"""{"sector":"CLO","status":" {{status.ToUpperInvariant()}} ","limit":500}""");
        Assert.NotEmpty(Table.Rows(both));
        Assert.All(Table.Column(both, "status"), v => Assert.Equal(status, v.GetString()));

        var held = await s.Session.JsonAsync("list_deals", """{"held_only":true,"limit":500}""");
        Assert.NotEmpty(Table.Rows(held));
        Assert.All(Table.Column(held, "positions"), v => Assert.True(v.GetInt32() > 0));
        Assert.All(Table.Column(held, "held_market_value"), v => Assert.Equal(JsonValueKind.Number, v.ValueKind));
    }

    [Fact]
    public async Task A_deals_detail_has_its_terms_tranches_surveillance_and_positions()
    {
        await using var s = await SignedSession.StartAsync(api);
        var held = await s.Session.JsonAsync("list_deals", """{"held_only":true,"limit":1}""");
        var dealId = Table.Column(held, "deal_id")[0].GetInt32();
        var positions = Table.Column(held, "positions")[0].GetInt32();

        var deal = await s.Session.JsonAsync("get_deal", $$"""{"deal_id":{{dealId}}}""");
        Assert.Equal(Snake(DealTools.InfoFields), deal.GetProperty("deal").EnumerateObject().Select(p => p.Name));
        Assert.Equal(dealId, deal.GetProperty("deal").GetProperty("deal_id").GetInt32());
        Assert.Equal(Snake(DealTools.TrancheFields), Table.Columns(deal.GetProperty("tranches")));
        Assert.Equal(Snake(DealTools.SurveillanceFields), Table.Columns(deal.GetProperty("surveillance")));
        Assert.Equal(Snake(DealTools.PositionFields), Table.Columns(deal.GetProperty("positions")));
        Assert.NotEmpty(Table.Rows(deal.GetProperty("tranches")));
        Assert.InRange(Table.Rows(deal.GetProperty("surveillance")).Count, 1, 12);
        // The list's position count is the detail's positions.
        Assert.Equal(positions, deal.GetProperty("positions").GetProperty("rows_matched").GetInt32());
        Assert.False(deal.GetProperty("truncated").GetBoolean());

        var (_, raw) = await s.RawGetAsync(DealTools.DetailPath(dealId));
        Assert.Equal(raw.GetProperty("tranches").GetArrayLength(), deal.GetProperty("tranches").GetProperty("rows_matched").GetInt32());
        Assert.Equal(raw.GetProperty("deal").GetProperty("name").GetString(), deal.GetProperty("deal").GetProperty("name").GetString());
    }

    [Fact]
    public async Task The_detail_cuts_each_table_to_the_limit()
    {
        await using var s = await SignedSession.StartAsync(api);
        var list = await s.Session.JsonAsync("list_deals", """{"limit":500}""");
        var many = Table.Rows(list).First(r => Int(r[Table.Columns(list).IndexOf("bond_count")]) > 1);
        var deal = await s.Session.JsonAsync("get_deal", $$"""{"deal_id":{{many[0].GetInt32()}},"limit":1}""");
        Assert.True(deal.GetProperty("truncated").GetBoolean());
        var tranches = deal.GetProperty("tranches");
        Assert.Single(Table.Rows(tranches));
        Assert.Equal("rows", tranches.GetProperty("truncated_by").GetString());
        Assert.True(tranches.GetProperty("rows_matched").GetInt32() > 1);
    }

    [Fact]
    public async Task Under_a_single_portfolio_stub_only_its_holdings_show()
    {
        await using var one = await SignedSession.StartAsync(api, new StubEntitlements(1));
        var held = await one.Session.JsonAsync("list_deals", """{"held_only":true,"limit":500}""");
        Assert.NotEmpty(Table.Rows(held));

        // A deal portfolio 1 holds: every position in its detail is portfolio 1's, as many as the list says.
        var dealId = Table.Column(held, "deal_id")[0].GetInt32();
        var deal = await one.Session.JsonAsync("get_deal", $$"""{"deal_id":{{dealId}},"limit":500}""");
        var positions = deal.GetProperty("positions");
        Assert.NotEmpty(Table.Rows(positions));
        Assert.All(Table.Column(positions, "portfolio_id"), p => Assert.Equal(1, p.GetInt32()));
        Assert.Equal(Table.Column(held, "positions")[0].GetInt32(), positions.GetProperty("rows_matched").GetInt32());

        // With every portfolio, some held deal has more positions than portfolio 1's share.
        await using var all = await SignedSession.StartAsync(api);
        var everyone = await all.Session.JsonAsync("list_deals", """{"held_only":true,"limit":500}""");
        Assert.True(everyone.GetProperty("rows_matched").GetInt32() > held.GetProperty("rows_matched").GetInt32()
            || Table.Column(everyone, "positions").Sum(p => p.GetInt32()) > Table.Column(held, "positions").Sum(p => p.GetInt32()));

        // Asking for other portfolios doesn't widen the scope.
        var other = await one.Session.JsonAsync("list_deals", """{"held_only":true,"portfolios":[2,3]}""");
        Assert.Equal(0, other.GetProperty("rows_matched").GetInt32());
        var otherDeal = await one.Session.JsonAsync("get_deal", $$"""{"deal_id":{{dealId}},"portfolios":[2,3]}""");
        Assert.Empty(Table.Rows(otherDeal.GetProperty("positions")));
    }

    [Fact]
    public async Task Under_an_empty_set_nothing_is_held()
    {
        await using var s = await SignedSession.StartAsync(api, new StubEntitlements());
        var held = await s.Session.JsonAsync("list_deals", """{"held_only":true}""");
        Assert.Empty(Table.Rows(held));
        Assert.Equal(0, held.GetProperty("rows_matched").GetInt32());

        // The deal universe is reference data (ADR-0021's 2026-10-15 amendment): listed, with every held column null.
        var all = await s.Session.JsonAsync("list_deals", """{"limit":500}""");
        Assert.NotEmpty(Table.Rows(all));
        foreach (var column in new[] { "positions", "held_face", "held_market_value" })
            Assert.All(Table.Column(all, column), v => Assert.Equal(JsonValueKind.Null, v.ValueKind));

        var deal = await s.Session.JsonAsync("get_deal", $$"""{"deal_id":{{Table.Column(all, "deal_id")[0].GetInt32()}}}""");
        Assert.NotEmpty(Table.Rows(deal.GetProperty("tranches")));
        Assert.Empty(Table.Rows(deal.GetProperty("positions")));
        Assert.Equal(0, deal.GetProperty("positions").GetProperty("rows_matched").GetInt32());
    }

    [Fact]
    public async Task An_unknown_deal_id_is_a_clean_error()
    {
        await using var s = await SignedSession.StartAsync(api);
        Assert.Contains("The desk API answered 404 No such deal: Deal 987654 does not exist.",
            await s.Session.ErrorAsync("get_deal", """{"deal_id":987654}"""));
    }

    [Theory]
    [InlineData("list_deals", """{"limit":501}""", "limit must be between 1 and 500")]
    [InlineData("list_deals", """{"as_of":"2026/10/06"}""", "as_of must be a date as yyyy-MM-dd")]
    [InlineData("get_deal", """{"deal_id":1,"limit":0}""", "limit must be between 1 and 500")]
    [InlineData("get_deal", """{"deal_id":1,"as_of":"today"}""", "as_of must be a date as yyyy-MM-dd")]
    public async Task Bad_arguments_are_refused_before_any_request(string tool, string args, string expected)
    {
        await using var s = await SignedSession.StartAsync(api);
        Assert.Contains(expected, await s.Session.ErrorAsync(tool, args));
        Assert.Empty(s.Session.Requests.All);
    }

    [Fact]
    public async Task An_unknown_as_of_date_is_the_APIs_clean_400()
    {
        await using var s = await SignedSession.StartAsync(api);
        Assert.Contains("400 Unknown as-of date", await s.Session.ErrorAsync("list_deals", """{"as_of":"1999-01-01"}"""));
        Assert.Contains("400 Unknown as-of date", await s.Session.ErrorAsync("get_deal", """{"deal_id":1,"as_of":"1999-01-01"}"""));
    }
}
