using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using Desk.Api.Positions;
using Desk.Data.Calendar;
using Desk.Data.Grid;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Desk.Api.Tests;

/// <summary>
/// #661 (ADR-0033 Amendment 2): every NYSE session of the trailing daily window is an as-of date. The fixture's window
/// is 22 sessions, 2026-09-04 .. 2026-10-06 (SEED=42, scale 0.1); 2026-09-07 is Labor Day, so 2026-09-08 is the
/// session after a holiday. 2026-10-06 and 2026-10-05 are the wide dates; the rest read the narrow history.
/// </summary>
[Collection(ApiCollection.Name)]
public sealed class SessionWindowTests(PostgresApiFactory api)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private const int P1 = 1;
    private static readonly DateOnly Oldest = new(2026, 9, 4);
    private static readonly DateOnly AfterHoliday = new(2026, 9, 8);
    private static readonly DateOnly Latest = PostgresApiFactory.AsOf;
    public static readonly TheoryData<string> WindowDates = new("2026-09-04", "2026-09-08", "2026-10-06");

    private sealed class StubEntitlements(params int[] ids) : IPortfolioEntitlements
    {
        public IReadOnlyCollection<int> For(ClaimsPrincipal user, MetaSnapshot meta) => ids;
    }

    private async Task<(WebApplicationFactory<Program> Host, HttpClient Client)> HostWithAsync(params int[] portfolios)
    {
        var host = api.WithWebHostBuilder(b => b.ConfigureTestServices(s => s.AddSingleton<IPortfolioEntitlements>(new StubEntitlements(portfolios))));
        var client = PostgresApiFactory.NewClient(host);
        await PostgresApiFactory.LoginAsync(client, (await api.CreateUserAsync()).Email!);
        return (host, client);
    }

    private async Task<HttpClient> ClientAsync()
    {
        var client = PostgresApiFactory.NewClient(api);
        await PostgresApiFactory.LoginAsync(client, (await api.CreateUserAsync()).Email!);
        return client;
    }

    private static async Task<JsonElement> JsonAsync(HttpResponseMessage res)
    {
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        return JsonDocument.Parse(await res.Content.ReadAsStringAsync(Ct)).RootElement.Clone();
    }

    /// <summary>A column of a columnar block by name (the API may add the row id column in front).</summary>
    private static List<JsonElement> Col(JsonElement doc, string name)
    {
        var i = doc.GetProperty("columns").EnumerateArray().Select(c => c.GetString()).ToList().IndexOf(name);
        Assert.True(i >= 0, $"column {name} missing");
        return [.. doc.GetProperty("data")[i].EnumerateArray()];
    }

    private static Task<HttpResponseMessage> QueryAsync(HttpClient client, object body) =>
        client.PostAsync("/api/positions/query", JsonContent.Create(body), Ct);

    private async Task<T> ScalarAsync<T>(string sql, params (string Name, object Value)[] args)
    {
        await using var conn = new NpgsqlConnection(api.ConnectionString);
        await conn.OpenAsync(Ct);
        await using var cmd = new NpgsqlCommand(sql, conn);
        foreach (var (name, value) in args) cmd.Parameters.AddWithValue(name, value);
        return (T)(await cmd.ExecuteScalarAsync(Ct))!;
    }

    private Task<long> PositionCountAsync() => ScalarAsync<long>(
        "SELECT count(*) FROM core.position_snapshot WHERE as_of_date = @d", ("d", Latest));

    [Fact]
    public async Task The_as_of_list_is_every_session_of_the_window_newest_first()
    {
        var doc = await JsonAsync(await (await ClientAsync()).GetAsync("/api/meta/as-of", Ct));
        var dates = doc.GetProperty("dates").EnumerateArray().Select(d => DateOnly.Parse(d.GetString()!)).ToList();

        Assert.Equal(22, dates.Count);
        Assert.Equal(Latest, dates[0]);
        Assert.Equal(Oldest, dates[^1]);
        Assert.Equal(dates.OrderDescending(), dates);
        Assert.All(dates, d => Assert.True(NyseCalendar.IsTradingDay(d), $"{d} is not an NYSE session"));
        for (var i = 1; i < dates.Count; i++)
            Assert.Equal(NyseCalendar.PreviousTradingDay(dates[i - 1]), dates[i]); // no gaps
        Assert.DoesNotContain(new DateOnly(2026, 9, 7), dates); // Labor Day
        Assert.DoesNotContain(new DateOnly(2026, 8, 31), dates); // a month-end row before the window is not listed
        Assert.Equal(Latest.ToString("yyyy-MM-dd"), doc.GetProperty("latest").GetString());
        Assert.Equal(["2026-10-06", "2026-10-05"], doc.GetProperty("wide").EnumerateArray().Select(d => d.GetString()));
    }

    [Theory]
    [InlineData("2026-09-07")] // Labor Day
    [InlineData("2026-09-05")] // a Saturday
    [InlineData("2026-08-31")] // a month-end in the history, before the window
    public async Task A_date_outside_the_window_is_refused_everywhere(string date)
    {
        var client = await ClientAsync();
        Assert.Equal(HttpStatusCode.BadRequest, (await QueryAsync(client, new { asOf = date, columns = new[] { "market_value" } })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync($"/api/insights/core?asOf={date}", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync($"/api/deals?asOf={date}", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync($"/api/deals/1?asOf={date}", Ct)).StatusCode);
    }

    [Theory]
    [MemberData(nameof(WindowDates))]
    public async Task The_grid_returns_every_position_with_its_own_values_and_totals(string date)
    {
        var client = await ClientAsync();
        var asOf = DateOnly.Parse(date);
        var doc = await JsonAsync(await QueryAsync(client, new
        {
            asOf = date,
            columns = new[] { "position_id", "deal_name", "market_value", "price", "spread_bp", "mod_duration", "pct_of_portfolio_mv", "oas_bp" },
            sortModel = new[] { new { colId = "position_id", sort = "asc" } },
        }));

        Assert.Equal(await PositionCountAsync(), doc.GetProperty("rowCount").GetInt64());
        var firstId = Col(doc, "position_id")[0].GetInt64();
        Assert.False(string.IsNullOrEmpty(Col(doc, "deal_name")[0].GetString()));
        // Market value and price are the session's own history row (the wide row on a wide date).
        Assert.Equal(await ScalarAsync<decimal>("SELECT market_value FROM core.position_history WHERE position_id = @id AND as_of_date = @d",
            ("id", firstId), ("d", asOf)), Col(doc, "market_value")[0].GetDecimal());
        Assert.Equal(await ScalarAsync<double>("SELECT price FROM core.position_history WHERE position_id = @id AND as_of_date = @d",
            ("id", firstId), ("d", asOf)), Col(doc, "price")[0].GetDouble(), 6);
        Assert.Equal(await ScalarAsync<decimal>("SELECT sum(market_value) FROM core.position_history WHERE as_of_date = @d", ("d", asOf)),
            doc.GetProperty("summary").GetProperty("market_value").GetDecimal());
        Assert.True(Col(doc, "mod_duration")[0].GetDouble() > 0); // duration from DV01 / MV
        Assert.True(Col(doc, "pct_of_portfolio_mv")[0].GetDouble() is > 0 and <= 1);

        // OAS is kept for the wide dates only: on an older session it is NULL (shown as unavailable), never a wrong number.
        var oas = Col(doc, "oas_bp");
        if (asOf == Latest)
            Assert.Contains(oas, v => v.ValueKind == JsonValueKind.Number);
        else
            Assert.All(oas, v => Assert.Equal(JsonValueKind.Null, v.ValueKind));
    }

    [Fact]
    public async Task An_older_session_derives_durations_and_changes_exactly_from_the_stored_rows()
    {
        var client = await ClientAsync();
        var doc = await JsonAsync(await QueryAsync(client, new
        {
            asOf = AfterHoliday.ToString("yyyy-MM-dd"),
            columns = new[] { "position_id", "price", "price_chg_1d", "spread_chg_1d_bp", "dv01", "mod_duration", "unrealized_pnl", "market_value", "book_value" },
            sortModel = new[] { new { colId = "position_id", sort = "asc" } },
        }));
        double D(string c) => Col(doc, c)[0].GetDouble();
        decimal M(string c) => Col(doc, c)[0].GetDecimal();
        var id = Col(doc, "position_id")[0].GetInt64();
        // The session before 2026-09-08 is 2026-09-04 (Labor Day skipped).
        var previous = await ScalarAsync<double>("SELECT price FROM core.position_history WHERE position_id = @id AND as_of_date = @d",
            ("id", id), ("d", Oldest));
        Assert.Equal(D("price") - previous, D("price_chg_1d"), 6);
        Assert.Equal(JsonValueKind.Number, Col(doc, "spread_chg_1d_bp")[0].ValueKind);
        Assert.Equal((double)(M("dv01") * 10_000 / M("market_value")), D("mod_duration"), 9);
        Assert.Equal(M("market_value") - M("book_value"), M("unrealized_pnl"));

        // The oldest session has no previous session in the history: its 1-day change is unavailable, not zero.
        var oldest = await JsonAsync(await QueryAsync(client, new { asOf = Oldest.ToString("yyyy-MM-dd"), columns = new[] { "price_chg_1d" } }));
        Assert.All(Col(oldest, "price_chg_1d"), v => Assert.Equal(JsonValueKind.Null, v.ValueKind));
    }

    [Fact]
    public async Task Filters_sorting_and_grouping_columns_work_on_an_older_session()
    {
        var client = await ClientAsync();
        var doc = await JsonAsync(await QueryAsync(client, new
        {
            asOf = AfterHoliday.ToString("yyyy-MM-dd"),
            columns = new[] { "sector", "market_value" },
            sortModel = new[] { new { colId = "market_value", sort = "desc" } },
            filterModel = new Dictionary<string, object> { ["sector"] = new { filterType = "set", values = new[] { "CLO" } } },
        }));
        var sectors = Col(doc, "sector").Select(v => v.GetString()).ToList();
        Assert.NotEmpty(sectors);
        Assert.All(sectors, s => Assert.Equal("CLO", s));
        var mv = Col(doc, "market_value").Select(v => v.GetDecimal()).ToList();
        Assert.Equal(mv.OrderDescending(), mv);
    }

    [Fact]
    public async Task On_an_older_session_a_single_portfolio_stub_sees_only_its_portfolio_and_an_empty_stub_sees_nothing()
    {
        var date = AfterHoliday.ToString("yyyy-MM-dd");
        var (one, oneClient) = await HostWithAsync(P1);
        await using (one)
        {
            var doc = await JsonAsync(await QueryAsync(oneClient, new { asOf = date, columns = new[] { "portfolio_id", "market_value" }, endRow = 2000 }));
            var expected = await ScalarAsync<long>(
                "SELECT count(*) FROM core.position_snapshot WHERE as_of_date = @d AND portfolio_id = @p", ("d", Latest), ("p", P1));
            Assert.Equal(expected, doc.GetProperty("rowCount").GetInt64());
            Assert.All(Col(doc, "portfolio_id"), v => Assert.Equal(P1, v.GetInt32()));

            var deals = await JsonAsync(await oneClient.GetAsync($"/api/deals?asOf={date}", Ct));
            var held = deals.GetProperty("deals").EnumerateArray().Where(d => d.GetProperty("positions").ValueKind == JsonValueKind.Number).ToList();
            Assert.NotEmpty(held);
            Assert.Equal(expected, held.Sum(d => d.GetProperty("positions").GetInt32()));

            var insights = await JsonAsync(await oneClient.GetAsync($"/api/insights/core?asOf={date}", Ct));
            Assert.Contains(insights.GetProperty("grids").EnumerateArray(), g => g.GetProperty("rows").GetArrayLength() > 0);
        }

        var (none, noneClient) = await HostWithAsync();
        await using (none)
        {
            var doc = await JsonAsync(await QueryAsync(noneClient, new { asOf = date, columns = new[] { "portfolio_id" } }));
            Assert.Equal(0, doc.GetProperty("rowCount").GetInt32());
            var deals = await JsonAsync(await noneClient.GetAsync($"/api/deals?asOf={date}", Ct));
            Assert.All(deals.GetProperty("deals").EnumerateArray(), d => Assert.Equal(JsonValueKind.Null, d.GetProperty("positions").ValueKind));
            var insights = await JsonAsync(await noneClient.GetAsync($"/api/insights/core?asOf={date}", Ct));
            Assert.All(insights.GetProperty("grids").EnumerateArray(), g => Assert.Equal(0, g.GetProperty("rows").GetArrayLength()));
        }
    }

    [Theory]
    [MemberData(nameof(WindowDates))]
    public async Task Insights_and_deals_answer_for_every_listed_date(string date)
    {
        var client = await ClientAsync();
        foreach (var source in new[] { "core", "market", "surveillance", "pricing", "reference" })
        {
            var doc = await JsonAsync(await client.GetAsync($"/api/insights/{source}?asOf={date}", Ct));
            Assert.Equal(date, doc.GetProperty("asOf").GetString());
        }
        var deals = await JsonAsync(await client.GetAsync($"/api/deals?asOf={date}", Ct));
        var heldMv = deals.GetProperty("deals").EnumerateArray()
            .Where(d => d.GetProperty("heldMarketValue").ValueKind == JsonValueKind.Number)
            .Sum(d => d.GetProperty("heldMarketValue").GetDecimal());
        Assert.Equal(await ScalarAsync<decimal>("SELECT sum(market_value) FROM core.position_history WHERE as_of_date = @d", ("d", DateOnly.Parse(date))), heldMv);

        var dealId = deals.GetProperty("deals").EnumerateArray().First(d => d.GetProperty("positions").ValueKind == JsonValueKind.Number).GetProperty("dealId").GetInt32();
        var detail = await JsonAsync(await client.GetAsync($"/api/deals/{dealId}?asOf={date}", Ct));
        Assert.NotEmpty(detail.GetProperty("positions").EnumerateArray());
    }

    [Fact]
    public async Task The_position_history_answers_on_an_older_session_up_to_that_date()
    {
        var (host, client) = await HostWithAsync(P1);
        await using var _ = host;
        var id = await ScalarAsync<long>("SELECT min(position_id) FROM core.position_snapshot WHERE as_of_date = @d AND portfolio_id = @p",
            ("d", Latest), ("p", P1));
        var doc = await JsonAsync(await client.GetAsync($"/api/positions/{id}/history?asOf=2026-09-08", Ct));
        var dates = doc.GetProperty("points").EnumerateArray().Select(p => DateOnly.Parse(p.GetProperty("asOfDate").GetString()!)).ToList();
        Assert.Equal(AfterHoliday, dates[^1]);
        Assert.Equal(Oldest.ToString("yyyy-MM-dd"), doc.GetProperty("dailyFrom").GetString());

        var other = await ScalarAsync<long>("SELECT min(position_id) FROM core.position_snapshot WHERE as_of_date = @d AND portfolio_id <> @p",
            ("d", Latest), ("p", P1));
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"/api/positions/{other}/history?asOf=2026-09-08", Ct)).StatusCode);
    }

    [Fact]
    public async Task The_catalog_flags_what_an_older_session_can_show()
    {
        var columns = (await JsonAsync(await (await ClientAsync()).GetAsync("/api/meta/columns", Ct))).EnumerateArray()
            .ToDictionary(c => c.GetProperty("name").GetString()!, c => c.GetProperty("history").GetString());
        Assert.Equal("Daily", columns["market_value"]);
        Assert.Equal("Daily", columns["mod_duration"]);
        Assert.Equal("Static", columns["deal_name"]);
        Assert.Equal("Latest", columns["oas_bp"]);
        Assert.Equal("Latest", columns[Desk.Data.Catalog.ColumnCatalog.ScenarioColumn(100, 50)]);
    }

    [Fact]
    public async Task An_older_session_is_cached_with_its_base_date_in_the_ETag()
    {
        var client = await ClientAsync();
        var body = new { asOf = "2026-09-09", columns = new[] { "market_value" } };
        var first = await QueryAsync(client, body);
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        var second = await QueryAsync(client, body);
        Assert.Equal("HIT", second.Headers.GetValues("X-Cache").Single());

        var deals = await client.GetAsync("/api/deals?asOf=2026-09-09", Ct);
        Assert.Equal(HttpStatusCode.OK, deals.StatusCode);
        Assert.Equal("HIT", (await client.GetAsync("/api/deals?asOf=2026-09-09", Ct)).Headers.GetValues("X-Cache").Single());
    }
}
