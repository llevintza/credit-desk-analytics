using Dapper;
using Desk.Data.Calendar;
using Desk.Data.Sources;

namespace Desk.Data.History;

/// <summary>The position a history belongs to, from the wide snapshot on the as-of date.</summary>
public sealed record PositionHistoryHeader(long PositionId, int PortfolioId, string Portfolio, string Cusip, string DealName, string? Class);

/// <summary>One narrow <c>core.position_history</c> row (README §5.2): a daily session or a month-end.</summary>
public sealed record PositionHistoryPoint(
    DateOnly AsOfDate, decimal MarketValue, decimal Face, double Price, double SpreadBp, decimal Dv01, decimal Cs01, double Wal, decimal PnlMtd);

/// <summary>
/// A position's narrow history up to the as-of date, oldest first. <paramref name="DailyFrom"/> is the first date of the
/// continuous daily-session run that ends at the latest point (#629); points before it are the month-end series.
/// </summary>
public sealed record PositionHistory(DateOnly AsOf, PositionHistoryHeader Position, DateOnly? DailyFrom, PositionHistoryPoint[] Points);

/// <summary>
/// Reads <c>core.position_history</c> for one position (#629). Portfolio-owned: the position must belong to one of the
/// caller's portfolios on the as-of date, checked in SQL (<c>portfolio_id = ANY(@portfolios)</c>, ADR-0021), or nothing
/// is returned. One seek each on the snapshot and history primary keys.
/// </summary>
public sealed class PositionHistoryRepository(IDataSourceRegistry sources)
{
    public const string Sql = """
        SELECT s.position_id AS PositionId, s.portfolio_id AS PortfolioId, p.name AS Portfolio, s.cusip::text AS Cusip,
               s.deal_name AS DealName, s.class AS Class
        FROM core.position_snapshot s JOIN core.portfolio p ON p.portfolio_id = s.portfolio_id
        WHERE s.as_of_date = @snapshotAsOf AND s.position_id = @positionId AND s.portfolio_id = ANY(@portfolios);

        SELECT h.as_of_date AS AsOfDate, h.market_value AS MarketValue, h.face AS Face, h.price AS Price, h.spread_bp AS SpreadBp,
               h.dv01 AS Dv01, h.cs01 AS Cs01, h.wal AS Wal, h.pnl_mtd AS PnlMtd
        FROM core.position_history h
        WHERE h.position_id = @positionId AND h.as_of_date <= @asOf
          AND EXISTS (SELECT 1 FROM core.position_snapshot s
                      WHERE s.as_of_date = @snapshotAsOf AND s.position_id = h.position_id AND s.portfolio_id = ANY(@portfolios))
        ORDER BY h.as_of_date;
        """;

    /// <param name="snapshotAsOf">The wide snapshot date the position and its entitlement are read on: <paramref name="asOf"/>
    /// itself, or for an older session of the daily window the latest wide date (#661). The points stop at <paramref name="asOf"/>.</param>
    /// <returns>Null when the position does not exist on that snapshot date or is outside <paramref name="portfolios"/>.</returns>
    public async Task<PositionHistory?> GetAsync(long positionId, DateOnly asOf, int[] portfolios, CancellationToken ct, DateOnly? snapshotAsOf = null)
    {
        await using var conn = await sources.OpenAsync(ConnectionStrings.Core, ct);
        await using var multi = await conn.QueryMultipleAsync(new CommandDefinition(Sql,
            new { positionId, asOf, portfolios, snapshotAsOf = snapshotAsOf ?? asOf }, cancellationToken: ct));
        var header = await multi.ReadSingleOrDefaultAsync<PositionHistoryHeader>();
        PositionHistoryPoint[] points = [.. await multi.ReadAsync<PositionHistoryPoint>()];
        return header is null ? null : new PositionHistory(asOf, header, DailyFrom(points), points);
    }

    /// <summary>
    /// The first date of the run of points, ending at the latest one, in which each point is the NYSE session right
    /// after the one before it (<see cref="NyseCalendar"/>): the daily window. A month-end a few days before the window
    /// is not the previous session, so it stays out. Null for fewer than two points in that run.
    /// </summary>
    public static DateOnly? DailyFrom(IReadOnlyList<PositionHistoryPoint> pointsOldestFirst)
    {
        if (pointsOldestFirst.Count < 2) return null;
        var i = pointsOldestFirst.Count - 1;
        while (i > 0 && NyseCalendar.PreviousTradingDay(pointsOldestFirst[i].AsOfDate) == pointsOldestFirst[i - 1].AsOfDate) i--;
        return i == pointsOldestFirst.Count - 1 ? null : pointsOldestFirst[i].AsOfDate;
    }
}
