using System.Diagnostics;
using System.Text.Json;
using Desk.Data.History;

namespace Desk.Api.Positions;

/// <summary>
/// #629: one position's narrow history (README §5.2): the daily NYSE-session window ending at the as-of date and the
/// month-end series before it. Portfolio-owned, so the position must be in the caller's scope (ADR-0021), checked in SQL;
/// an unknown or out-of-scope id is the same 404. Cache-first until the next batch, like the other reads (README §7.2).
/// </summary>
public static class PositionHistoryEndpoints
{
    public static RouteGroupBuilder MapPositionHistoryEndpoints(this RouteGroupBuilder api)
    {
        api.MapGet("/positions/{positionId:long}/history", GetAsync)
            .WithTags("Positions")
            .WithName("GetPositionHistory")
            .WithSummary("One position's narrow history up to the as-of date, oldest first: market value, face, price, spread, DV01, CS01, "
                + "WAL and MTD P&L per date. dailyFrom marks where the daily NYSE-session window starts; earlier points are month-ends. "
                + "404 when the position does not exist on that date or is outside the caller's portfolios.")
            .Produces<PositionHistory>()
            .Produces(StatusCodes.Status304NotModified)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable);
        return api;
    }

    internal static async Task<IResult> GetAsync(
        long positionId, DateOnly? asOf, HttpContext http,
        MetaCache metaCache, IPortfolioEntitlements entitlements, PositionHistoryRepository history, PositionsCache cache, CancellationToken ct)
    {
        var started = Stopwatch.GetTimestamp();
        var meta = await metaCache.GetAsync(ct);
        if (!meta.HasData)
            return Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable, title: "No data loaded",
                detail: "The database has not been seeded yet.");
        var date = asOf ?? meta.AsOfDates[0];
        if (!meta.AsOfDates.Contains(date))
            return Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: "Unknown as-of date",
                detail: $"No data for {date:yyyy-MM-dd}. See GET /api/meta/as-of.");
        int[] portfolios = [.. entitlements.For(http.User, meta).Distinct().Order()];

        var etag = $"W/\"position-history:{positionId}:{PositionsEndpoints.Hash($"{date:yyyy-MM-dd}{meta.CacheTag(date)}:{meta.DataVersion}:{string.Join(',', portfolios)}")}\"";
        if (CachedResponse.TryHit(http, cache, etag, "application/json", started) is { } hit)
            return hit;

        var dbStarted = Stopwatch.GetTimestamp();
        // An older session of the daily window (#661): the position and its entitlement are read on the latest wide date.
        var result = await history.GetAsync(positionId, date, portfolios, ct, meta.HistoryFor(date)?.WideAsOf);
        var dbMs = Stopwatch.GetElapsedTime(dbStarted).TotalMilliseconds;
        if (result is null)
        {
            http.Response.Headers.Remove("ETag"); // nothing to revalidate
            return Results.Problem(statusCode: StatusCodes.Status404NotFound, title: "No such position",
                detail: $"Position {positionId} does not exist on {date:yyyy-MM-dd}.");
        }

        var serStarted = Stopwatch.GetTimestamp();
        var bytes = JsonSerializer.SerializeToUtf8Bytes(result, DeskJsonContext.Default.PositionHistory);
        return CachedResponse.Store(http, cache, etag, bytes, "application/json", meta.ExpiresFor(date), dbMs,
            Stopwatch.GetElapsedTime(serStarted).TotalMilliseconds, started, result.Points.Length);
    }
}
