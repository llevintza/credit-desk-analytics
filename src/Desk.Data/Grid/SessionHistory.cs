using System.Text;
using System.Text.RegularExpressions;
using Desk.Data.Calendar;
using Desk.Data.Catalog;

namespace Desk.Data.Grid;

/// <summary>
/// An as-of date that is a session of the daily window but not one of the wide snapshot's dates (#661): its static
/// columns come from <paramref name="WideAsOf"/> (the latest wide date), its 1-day changes from
/// <paramref name="PreviousSession"/>.
/// </summary>
public sealed record SessionBase(DateOnly WideAsOf, DateOnly PreviousSession)
{
    public static SessionBase For(DateOnly asOf, DateOnly latestWide) => new(latestWide, NyseCalendar.PreviousTradingDay(asOf));
}

/// <summary>
/// Every NYSE session of the trailing daily window is an as-of date (#661, ADR-0033 Amendment 2). The two latest
/// sessions are wide rows in <c>core.position_snapshot</c>; the older ones are the narrow <c>core.position_history</c>
/// rows #630 already stores, with no new storage. For an older session, <see cref="Relation"/> stands in for the
/// snapshot: one row per position with every catalog column, so the grid builder, the insights and the deal queries
/// run unchanged on it.
/// <list type="bullet">
/// <item><see cref="ColumnHistory.Daily"/>: the stored narrow values, and what derives from them exactly (durations
/// from DV01/CS01 over MV, 1-day changes against the previous session's row, book value and unrealized P&amp;L from the
/// held face and the fixed cost basis, % of portfolio MV over the portfolio's rows that session).</item>
/// <item><see cref="ColumnHistory.Static"/>: identity, terms, ratings and desk flags from the latest wide date.</item>
/// <item>Everything else is NULL and flagged <see cref="ColumnHistory.Latest"/> in <c>app.column_catalog</c>: the UI
/// shows it as unavailable, never as another date's number.</item>
/// </list>
/// Aliases: <c>s</c> the latest wide snapshot row, <c>h</c> the session's history row, <c>h1</c> the previous session's.
/// </summary>
public static partial class SessionHistory
{
    public const string BaseParameter = "hist_base";
    public const string PreviousParameter = "hist_prev";

    private const string BookValue = "round(h.face * s.book_price::numeric / 100, 2)";

    private static readonly string[] StaticColumns =
    [
        "position_id", "portfolio_id", "fund_id", "bond_id", "deal_id", "cusip", "deal_name", "class", "sector", "sub_sector",
        "vintage", "rating_composite", "currency", "face", "factor", "book_price", "rating_sp", "rating_moodys", "rating_fitch",
        "attachment_pct", "detachment_pct", "watchlist_flag", "restricted_flag", "comment_count", "analyst",
    ];

    /// <summary>The SQL for each column an older session can show, over the aliases above. Not listed: NULL.</summary>
    public static readonly IReadOnlyDictionary<string, (ColumnHistory History, string Sql)> Expressions = BuildExpressions();

    private static Dictionary<string, (ColumnHistory, string)> BuildExpressions()
    {
        var e = StaticColumns.ToDictionary(c => c, c => (ColumnHistory.Static, $"s.{GridSqlBuilder.Quote(c)}"), StringComparer.Ordinal);
        void Daily(string name, string sql) => e[name] = (ColumnHistory.Daily, sql);
        Daily("as_of_date", "h.as_of_date");
        Daily("current_face", "h.face");
        Daily("market_value", "h.market_value");
        Daily("book_value", BookValue);
        Daily("unrealized_pnl", $"h.market_value - {BookValue}");
        // A share of its own portfolio that session, before any grid filter (as the wide snapshot stores it).
        Daily("pct_of_portfolio_mv", "round(h.market_value / NULLIF(sum(h.market_value) OVER (PARTITION BY s.portfolio_id), 0), 6)::float8");
        Daily("price", "h.price");
        Daily("price_chg_1d", "h.price - h1.price");
        Daily("spread_bp", "h.spread_bp");
        Daily("spread_chg_1d_bp", "h.spread_bp - h1.spread_bp");
        // DV01 = MV x duration / 10,000 and CS01 = MV x spread duration / 10,000, so each duration is exact to the cent.
        Daily("mod_duration", "(h.dv01 * 10000 / NULLIF(h.market_value, 0))::float8");
        Daily("dv01", "h.dv01");
        Daily("spread_duration", "(h.cs01 * 10000 / NULLIF(h.market_value, 0))::float8");
        Daily("cs01", "h.cs01");
        Daily("wal", "h.wal");
        Daily("pnl_total_mtd", "h.pnl_mtd");
        return e;
    }

    /// <summary>
    /// A parenthesised SELECT with every catalog column (and the two stored weights) for the session in
    /// <c>@<paramref name="asOfParameter"/></c>, plus <c>@hist_base</c> and <c>@hist_prev</c> (<see cref="Parameters"/>).
    /// No alias: the caller names it. Its text is fixed per parameter name; no client input reaches it.
    /// </summary>
    public static string Relation(string asOfParameter)
    {
        var sql = new StringBuilder("(SELECT ");
        foreach (var c in ColumnCatalog.PositionSnapshot)
        {
            var expr = c.History != ColumnHistory.Latest && Expressions.TryGetValue(c.Name, out var x) ? x.Sql : $"NULL::{c.SqlType}";
            sql.Append(expr).Append(" AS ").Append(GridSqlBuilder.Quote(c.Name)).Append(", ");
        }
        sql.Append("abs(h.market_value)::float8 AS ").Append(GridSqlBuilder.WeightF8Column)
           .Append(", abs(h.face)::float8 AS ").Append(GridSqlBuilder.FaceWeightF8Column)
           .Append(" FROM core.position_snapshot s")
           .Append(" JOIN core.position_history h ON h.position_id = s.position_id AND h.as_of_date = @").Append(asOfParameter)
           .Append(" LEFT JOIN core.position_history h1 ON h1.position_id = s.position_id AND h1.as_of_date = @").Append(PreviousParameter)
           .Append(" WHERE s.as_of_date = @").Append(BaseParameter).Append(')');
        return sql.ToString();
    }

    public static IEnumerable<KeyValuePair<string, object>> Parameters(SessionBase b) =>
    [
        new(BaseParameter, b.WideAsOf),
        new(PreviousParameter, b.PreviousSession),
    ];

    /// <summary>
    /// Points a fixed query over <c>core.position_snapshot</c> (an insight or a deal read) at <see cref="Relation"/>.
    /// An alias that follows the table name, with or without <c>AS</c>, is kept; without one the relation is named
    /// <c>position_snapshot</c>. One reference per query: every reference is pinned to the same session, so a self-join
    /// (say, against the prior day) would read that session twice. <c>SessionHistoryTests</c> holds every caller to one.
    /// </summary>
    public static string Rewrite(string sql, string asOfParameter)
    {
        var relation = Relation(asOfParameter);
        return SnapshotTable().Replace(sql, m =>
            $"{relation} AS {(m.Groups["alias"].Success ? m.Groups["alias"].Value : "position_snapshot")}");
    }

    /// <summary><c>core.position_snapshot</c> and its alias, if one follows after an optional <c>AS</c> (a keyword is not an alias).</summary>
    [GeneratedRegex(@"core\.position_snapshot(?!\w)(?:[ \t]+(?:AS[ \t]+)?(?!(?:WHERE|JOIN|LEFT|INNER|GROUP|ORDER|ON|USING|LIMIT|CROSS|UNION|AS)\b)(?<alias>[A-Za-z_]\w*))?",
        RegexOptions.IgnoreCase)]
    private static partial Regex SnapshotTable();

    /// <summary>
    /// The window's sessions from one position's history rows, newest first: the run of consecutive NYSE sessions
    /// (<see cref="NyseCalendar"/>) that ends at <paramref name="latestWide"/>. Month-end rows before the window, which
    /// are not the previous session, end the run. Empty when the latest wide date has no history row.
    /// </summary>
    public static IReadOnlyList<DateOnly> WindowSessions(IEnumerable<DateOnly> historyDates, DateOnly latestWide)
    {
        var dates = historyDates.Where(d => d <= latestWide).OrderDescending().ToList();
        var run = new List<DateOnly>();
        if (dates.Count == 0 || dates[0] != latestWide) return run;
        run.Add(dates[0]);
        for (var i = 1; i < dates.Count && NyseCalendar.PreviousTradingDay(run[^1]) == dates[i]; i++)
            run.Add(dates[i]);
        return run;
    }
}
