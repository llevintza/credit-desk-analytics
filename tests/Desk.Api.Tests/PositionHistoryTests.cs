using System.Net;
using System.Security.Claims;
using System.Text.Json;
using Desk.Api.Positions;
using Desk.Data.Calendar;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Desk.Api.Tests;

/// <summary>
/// #629: <c>GET /api/positions/{id}/history</c> on the seeded database (SEED=42, scale 0.1, as-of 2026-10-06, 22-session daily
/// window 2026-09-04 .. 2026-10-06). Scoped through <see cref="IPortfolioEntitlements"/> in SQL (ADR-0021, root E7).
/// </summary>
[Collection(ApiCollection.Name)]
public sealed class PositionHistoryTests(PostgresApiFactory api)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private const int P1 = 1;
    private const int P2 = 2;
    private static readonly DateOnly WindowStart = new(2026, 9, 4);

    /// <summary>Grants exactly <see cref="Ids"/>; switchable so one host (one cache) serves several grants.</summary>
    private sealed class StubEntitlements(params int[] ids) : IPortfolioEntitlements
    {
        public int[] Ids { get; set; } = ids;
        public IReadOnlyCollection<int> For(ClaimsPrincipal user, MetaSnapshot meta) => Ids;
    }

    private Task<(WebApplicationFactory<Program> Host, HttpClient Client)> HostWithAsync(params int[] portfolios) =>
        HostWithAsync(new StubEntitlements(portfolios));

    private async Task<(WebApplicationFactory<Program> Host, HttpClient Client)> HostWithAsync(StubEntitlements stub)
    {
        var host = api.WithWebHostBuilder(b => b.ConfigureTestServices(s => s.AddSingleton<IPortfolioEntitlements>(stub)));
        var client = PostgresApiFactory.NewClient(host);
        await PostgresApiFactory.LoginAsync(client, (await api.CreateUserAsync()).Email!);
        return (host, client);
    }

    private async Task<T> ScalarAsync<T>(string sql, params (string Name, object Value)[] args)
    {
        await using var conn = new NpgsqlConnection(api.ConnectionString);
        await conn.OpenAsync(Ct);
        await using var cmd = new NpgsqlCommand(sql, conn);
        foreach (var (name, value) in args) cmd.Parameters.AddWithValue(name, value);
        return (T)(await cmd.ExecuteScalarAsync(Ct))!;
    }

    /// <summary>The lowest position id held by <paramref name="portfolio"/> on the as-of date.</summary>
    private Task<long> PositionOfAsync(int portfolio) => ScalarAsync<long>(
        "SELECT min(position_id) FROM core.position_snapshot WHERE as_of_date = @d AND portfolio_id = @p",
        ("d", PostgresApiFactory.AsOf), ("p", portfolio));

    private static async Task<JsonElement> JsonAsync(HttpResponseMessage res)
    {
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        return JsonDocument.Parse(await res.Content.ReadAsStringAsync(Ct)).RootElement.Clone();
    }

    [Fact]
    public async Task An_entitled_position_returns_the_full_daily_window_and_the_month_ends_before_it()
    {
        var (host, client) = await HostWithAsync(P1);
        await using var _ = host;
        var id = await PositionOfAsync(P1);
        var doc = await JsonAsync(await client.GetAsync($"/api/positions/{id}/history", Ct));

        Assert.Equal("2026-10-06", doc.GetProperty("asOf").GetString());
        var position = doc.GetProperty("position");
        Assert.Equal(id, position.GetProperty("positionId").GetInt64());
        Assert.Equal(P1, position.GetProperty("portfolioId").GetInt32());
        Assert.False(string.IsNullOrEmpty(position.GetProperty("cusip").GetString()));
        Assert.Equal(WindowStart.ToString("yyyy-MM-dd"), doc.GetProperty("dailyFrom").GetString());

        var points = doc.GetProperty("points").EnumerateArray().ToList();
        var dates = points.Select(p => DateOnly.Parse(p.GetProperty("asOfDate").GetString()!)).ToList();
        Assert.Equal(dates.Order(), dates); // oldest first
        Assert.Equal(await ScalarAsync<long>("SELECT count(*) FROM core.position_history WHERE position_id = @id", ("id", id)), points.Count);

        // Every NYSE session in the window, and nothing else from the window start on.
        var expected = new List<DateOnly>();
        for (var d = WindowStart; d <= PostgresApiFactory.AsOf; d = d.AddDays(1))
            if (NyseCalendar.IsTradingDay(d)) expected.Add(d);
        Assert.Equal(22, expected.Count);
        Assert.Equal(expected, dates.Where(d => d >= WindowStart));
        Assert.DoesNotContain(new DateOnly(2026, 9, 7), dates); // Labor Day
        Assert.True(dates.Count(d => d < WindowStart) >= 20, "the month-end series precedes the window");

        // The last point is the snapshot's value on the as-of date.
        var mv = await ScalarAsync<decimal>("SELECT market_value FROM core.position_snapshot WHERE as_of_date = @d AND position_id = @id",
            ("d", PostgresApiFactory.AsOf), ("id", id));
        Assert.Equal(mv, points[^1].GetProperty("marketValue").GetDecimal());
    }

    [Fact]
    public async Task A_position_outside_the_grant_is_a_404_like_an_unknown_one()
    {
        var (host, client) = await HostWithAsync(P1);
        await using var _ = host;
        var other = await PositionOfAsync(P2);
        var outOfScope = await client.GetAsync($"/api/positions/{other}/history", Ct);
        var unknown = await client.GetAsync("/api/positions/999999999/history", Ct);
        Assert.Equal(HttpStatusCode.NotFound, outOfScope.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
        Assert.False(outOfScope.Headers.Contains("ETag"));
        // Same body shape apart from the id: an out-of-scope id says nothing an unknown one doesn't.
        using var a = JsonDocument.Parse(await outOfScope.Content.ReadAsStringAsync(Ct));
        using var b = JsonDocument.Parse(await unknown.Content.ReadAsStringAsync(Ct));
        Assert.Equal(b.RootElement.GetProperty("title").GetString(), a.RootElement.GetProperty("title").GetString());
    }

    [Fact]
    public async Task An_empty_grant_sees_no_history_at_all()
    {
        var (host, client) = await HostWithAsync();
        await using var _ = host;
        foreach (var p in new[] { P1, P2 })
            Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"/api/positions/{await PositionOfAsync(p)}/history", Ct)).StatusCode);
    }

    [Fact]
    public async Task The_prior_as_of_date_ends_the_history_there()
    {
        var (host, client) = await HostWithAsync(P1);
        await using var _ = host;
        var id = await PositionOfAsync(P1);
        var prior = NyseCalendar.PreviousTradingDay(PostgresApiFactory.AsOf);
        var doc = await JsonAsync(await client.GetAsync($"/api/positions/{id}/history?asOf={prior:yyyy-MM-dd}", Ct));
        var last = doc.GetProperty("points").EnumerateArray().Last();
        Assert.Equal(prior.ToString("yyyy-MM-dd"), last.GetProperty("asOfDate").GetString());
        Assert.Equal(WindowStart.ToString("yyyy-MM-dd"), doc.GetProperty("dailyFrom").GetString());
    }

    [Fact]
    public async Task An_unknown_as_of_date_is_a_400()
    {
        var (host, client) = await HostWithAsync(P1);
        await using var _ = host;
        var res = await client.GetAsync($"/api/positions/{await PositionOfAsync(P1)}/history?asOf=2026-09-01", Ct);
        Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
    }

    [Fact]
    public async Task A_repeat_read_revalidates_to_304_and_a_different_grant_gets_its_own_answer()
    {
        var stub = new StubEntitlements(P1, P2);
        var (host, client) = await HostWithAsync(stub);
        await using var _ = host;
        var id = await PositionOfAsync(P2);
        var first = await client.GetAsync($"/api/positions/{id}/history", Ct);
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        var etag = first.Headers.ETag!.ToString();

        using var req = new HttpRequestMessage(HttpMethod.Get, $"/api/positions/{id}/history");
        req.Headers.TryAddWithoutValidation("If-None-Match", etag);
        Assert.Equal(HttpStatusCode.NotModified, (await client.SendAsync(req, Ct)).StatusCode);

        // The same host and cache, now granting P1 only: neither the cached P1+P2 entry nor a 304 on its ETag is served.
        stub.Ids = [P1];
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"/api/positions/{id}/history", Ct)).StatusCode);
        using var again = new HttpRequestMessage(HttpMethod.Get, $"/api/positions/{id}/history");
        again.Headers.TryAddWithoutValidation("If-None-Match", etag);
        Assert.Equal(HttpStatusCode.NotFound, (await client.SendAsync(again, Ct)).StatusCode);
    }
}
