using System.Text.Json;

namespace Desk.Mcp.Tests;

/// <summary>
/// #556 <c>get_fund_performance</c> end to end, with ADR-0021's all-or-nothing fund gate under stub providers: the
/// whole fund entitled sees it, part of it or none gets "No such fund", as an unknown id does.
/// </summary>
[Collection(DeskApiCollection.Name)]
public sealed class FundToolsTests(DeskApiFixture api)
{
    private const string Tool = "get_fund_performance";

    /// <summary>fund id → its portfolio ids, read through list_portfolios with every portfolio entitled.</summary>
    private async Task<Dictionary<int, int[]>> FundsAsync()
    {
        await using var s = await SignedSession.StartAsync(api);
        var table = await s.Session.JsonAsync("list_portfolios");
        return Table.Rows(table)
            .GroupBy(r => r[2].GetInt32(), r => r[0].GetInt32())
            .ToDictionary(g => g.Key, g => g.Order().ToArray());
    }

    private static string Args(int fund, string? more = null) => $$"""{"fund_id":{{fund}}{{more}}}""";

    [Fact]
    public async Task With_every_portfolio_entitled_it_returns_one_row_per_month_end()
    {
        var funds = await FundsAsync();
        var fund = funds.Keys.Min();
        await using var s = await SignedSession.StartAsync(api);
        var result = await s.Session.JsonAsync(Tool, Args(fund, ""","range":"itd" """));

        Assert.Equal(["month_end", "balance", "irr"], Table.Columns(result));
        Assert.Equal(fund, result.GetProperty("fund_id").GetInt32());
        Assert.False(string.IsNullOrEmpty(result.GetProperty("fund_name").GetString()));
        Assert.Equal("ITD", result.GetProperty("range").GetString());
        Assert.Equal("money0", result.GetProperty("formats").GetProperty("balance").GetString());
        Assert.Equal("pct2", result.GetProperty("formats").GetProperty("irr").GetString());
        var months = Table.Column(result, "month_end").Select(m => DateOnly.Parse(m.GetString()!)).ToList();
        Assert.True(months.Count > 3);
        Assert.Equal(months.Order(), months);
        Assert.All(months, m => Assert.Equal(DateTime.DaysInMonth(m.Year, m.Month), m.Day));
        Assert.Equal(months[0].ToString("yyyy-MM-dd"), result.GetProperty("from").GetString());
        Assert.All(Table.Column(result, "balance"), b => Assert.True(b.GetDecimal() > 0));
        Assert.Equal(months.Count, result.GetProperty("rows_matched").GetInt32());
        Assert.False(result.GetProperty("truncated").GetBoolean());

        // The same numbers as the API, month by month.
        var (status, raw) = await s.RawGetAsync($"{FundTools.PerformancePath(fund)}?range=ITD");
        Assert.Equal(System.Net.HttpStatusCode.OK, status);
        Assert.Equal(raw.GetProperty("rows")[0].GetProperty("values").GetRawText(),
            JsonSerializer.Serialize(Table.Column(result, "balance")));
        Assert.Equal([$"GET {FundTools.PerformancePath(fund)}?range=ITD"], s.DataUris);
    }

    [Fact]
    public async Task Default_is_YTD_and_from_and_to_imply_CUSTOM_by_month()
    {
        var fund = (await FundsAsync()).Keys.Min();
        await using var s = await SignedSession.StartAsync(api);
        Assert.Equal("YTD", (await s.Session.JsonAsync(Tool, Args(fund))).GetProperty("range").GetString());

        var itd = Table.Column(await s.Session.JsonAsync(Tool, Args(fund, ""","range":"ITD" """)), "month_end").Select(m => m.GetString()!).ToList();
        var wanted = itd.Skip(1).Take(3).ToList();
        var custom = await s.Session.JsonAsync(Tool, Args(fund, $$""","from":"{{wanted[0][..7]}}","to":"{{wanted[2]}}" """));
        Assert.Equal("CUSTOM", custom.GetProperty("range").GetString());
        Assert.Equal(wanted, Table.Column(custom, "month_end").Select(m => m.GetString()!));
        Assert.Contains($"GET {FundTools.PerformancePath(fund)}?range=CUSTOM&from={wanted[0][..7]}-01&to={wanted[2]}", s.Session.Requests.Uris);

        // Before the fund's first month: zero rows, not an error.
        var before = await s.Session.JsonAsync(Tool, Args(fund, ""","from":"1990-01","to":"1990-03" """));
        Assert.Empty(Table.Rows(before));
        Assert.Equal(0, before.GetProperty("rows_matched").GetInt32());
    }

    [Fact]
    public async Task The_fund_is_visible_only_with_every_one_of_its_portfolios()
    {
        var funds = await FundsAsync();
        var (fund, portfolios) = funds.First(f => f.Value.Length >= 2);
        var other = funds.Keys.First(f => f != fund);

        await using (var whole = await SignedSession.StartAsync(api, new StubEntitlements(portfolios)))
        {
            Assert.NotEmpty(Table.Rows(await whole.Session.JsonAsync(Tool, Args(fund, ""","range":"ITD" """))));
            // Another fund, none of whose portfolios is entitled.
            Assert.Contains("404 No such fund", await whole.Session.ErrorAsync(Tool, Args(other)));
        }

        // A single portfolio of the fund is not the whole fund.
        await using var part = await SignedSession.StartAsync(api, new StubEntitlements(portfolios[0]));
        var error = await part.Session.ErrorAsync(Tool, Args(fund, ""","range":"ITD" """));
        Assert.Contains("404 No such fund", error);
        Assert.Contains($"Fund {fund} is not available", error);
    }

    [Fact]
    public async Task An_empty_set_is_refused_every_fund()
    {
        var funds = await FundsAsync();
        await using var s = await SignedSession.StartAsync(api, new StubEntitlements());
        foreach (var fund in funds.Keys)
            Assert.Contains("404 No such fund", await s.Session.ErrorAsync(Tool, Args(fund)));
    }

    [Fact]
    public async Task An_unknown_fund_id_is_a_clean_error()
    {
        await using var s = await SignedSession.StartAsync(api);
        var error = await s.Session.ErrorAsync(Tool, Args(987654));
        Assert.Contains("The desk API answered 404 No such fund: Fund 987654 is not available.", error);
    }

    [Theory]
    [InlineData(""","range":"5Y" """, "range must be one of QTD, YTD, 1Y, ITD, CUSTOM")]
    [InlineData(""","range":"YTD","from":"2026-01" """, "from and to go with range CUSTOM, not YTD")]
    [InlineData(""","range":"CUSTOM","from":"2026-01" """, "range CUSTOM needs both from and to (missing to)")]
    [InlineData(""","to":"2026-01" """, "range CUSTOM needs both from and to (missing from)")]
    [InlineData(""","from":"2026-05","to":"2026-01" """, "from must not be after to")]
    [InlineData(""","from":"June","to":"2026-07" """, "from must be a month as yyyy-MM")]
    [InlineData(""","from":"2026-06","to":"2026/07" """, "to must be a month as yyyy-MM")]
    public async Task Bad_arguments_are_refused_before_any_request(string more, string expected)
    {
        await using var s = await SignedSession.StartAsync(api);
        Assert.Contains(expected, await s.Session.ErrorAsync(Tool, Args(1, more)));
        Assert.Empty(s.Session.Requests.All);
    }
}
