using System.Text;
using Desk.Data.Catalog;

namespace Desk.Data.Grid;

/// <summary>The SQL for one grid block: the page and the summary in one batch, plus its parameters.</summary>
public sealed record GridSql(string Sql, IReadOnlyList<KeyValuePair<string, object>> Parameters);

/// <summary>
/// Emits SQL for a whitelisted <see cref="GridQuery"/>. Sorting uses Postgres' default NULL placement (last when
/// ascending, first when descending), which lets one btree index serve both directions (ADR-0008). Identifiers come only from the catalog (and are quoted);
/// every value is a parameter (AGENTS.md SQL safety). The text depends only on the query's shape, never on its
/// values, so Postgres sees a small set of statements.
/// </summary>
public static class GridSqlBuilder
{
    public const string Table = "core.position_snapshot";

    /// <summary>
    /// What the query reads: the wide snapshot, or for an older session of the daily window the relation that stands
    /// in for it (#661, <see cref="SessionHistory"/>), named like the table so every clause below reads the same.
    /// </summary>
    internal static string Source(GridQuery q) =>
        q.History is null ? Table : SessionHistory.Relation("as_of") + " AS position_snapshot";
    public const string WeightColumn = "market_value";

    /// <summary>
    /// Weighted averages weigh by the size of a position, <c>ABS(market_value)</c> (#131, README §8 and §6 P1). A signed weight is
    /// right only while every position is long: a short (or any negative value) would cancel longs in the denominator
    /// and could flip its sign, giving a meaningless average instead of <c>null</c>. Zero weights still count for
    /// nothing, and no weight at all gives <c>null</c>.
    /// </summary>
    internal const string WeightExpression = "abs(" + WeightColumn + ")::float8";

    /// <summary>
    /// The weight as float8, stored once per row: a generated column holding <see cref="WeightExpression"/>
    /// (migration SnapshotWeightColumn). Writing <c>market_value::float8</c> inside each weighted average repeats the
    /// numeric→float8 cast per aggregate per row: for the "All" preset (174 aggregates) that was 2.4 s of a 2.43 s
    /// summary. A <c>CROSS JOIN LATERAL (… OFFSET 0)</c> cast it once per row (96 ms), but its nested loop also kept
    /// every aggregate in the leader. Over the stored column the summary is a plain aggregate, which Postgres splits
    /// across parallel workers (#241, ADR-0006). Never a catalog column, so no request can name it.
    /// </summary>
    internal const string WeightF8Column = "weight_f8";

    /// <summary>
    /// Prices (<see cref="Aggregation.WeightedByCurrentFace"/>) weigh by the size of the holding in par, <c>ABS(current_face)</c>
    /// (#459): an |MV|-weighted price is Σp²f / Σpf, not the par-weighted price a desk quotes. The same NULL, zero and
    /// sign rules as <see cref="WeightExpression"/>.
    /// </summary>
    public const string FaceWeightColumn = "current_face";

    internal const string FaceWeightExpression = "abs(" + FaceWeightColumn + ")::float8";

    /// <summary>
    /// <see cref="FaceWeightExpression"/> stored once per row, like <see cref="WeightF8Column"/> (migration
    /// SnapshotFaceWeightColumn), so the summary stays a plain aggregate that runs in parallel workers (#241).
    /// Never a catalog column, so no request can name it.
    /// </summary>
    internal const string FaceWeightF8Column = "face_weight_f8";

    /// <param name="includeSummary">
    /// False when the caller already holds this filter's totals (they don't depend on paging or sort): the batch is
    /// then the indexed page read alone, without the full-filter aggregate scan.
    /// </param>
    public static GridSql Build(GridQuery q, IEnumerable<ColumnDef> catalog, bool includeSummary = true)
    {
        var p = PageParameters(q);
        var where = Where(q, catalog, p);

        var sql = new StringBuilder();
        sql.Append("SELECT ").AppendJoin(", ", q.Columns.Select(c => Quote(c.Name)))
           .Append(" FROM ").Append(Source(q)).Append(" WHERE ").Append(where)
           .Append(" ORDER BY ").AppendJoin(", ", q.Sort.Select(s => $"{Quote(s.Column.Name)} {(s.Descending ? "DESC" : "ASC")}"))
           .Append(" OFFSET @offset ROWS FETCH NEXT @limit ROWS ONLY;");
        if (!includeSummary)
            return new GridSql(sql.ToString(), p);

        // Totals over ALL filtered rows (the pinned summary row), in the same round trip.
        AppendSummary(sql.Append('\n'), q, where);
        return new GridSql(sql.ToString(), p);
    }

    /// <summary>
    /// The summary statement alone (the second result of <see cref="Build"/>), for a first view that reads its page
    /// and its totals on two connections at once (#241). The same text and parameter names; no paging values.
    /// </summary>
    public static GridSql BuildSummary(GridQuery q, IEnumerable<ColumnDef> catalog)
    {
        var p = PageParameters(q); // the filter parameters are numbered after these, as in Build
        var where = Where(q, catalog, p);
        p.RemoveAll(x => x.Key is "offset" or "limit");
        return new GridSql(AppendSummary(new StringBuilder(), q, where).ToString(), p);
    }

    private static List<KeyValuePair<string, object>> PageParameters(GridQuery q) =>
    [
        new("as_of", q.AsOf),
        new("portfolios", q.PortfolioIds),
        new("offset", q.Offset),
        new("limit", q.Limit),
        .. HistoryParameters(q),
    ];

    private static IEnumerable<KeyValuePair<string, object>> HistoryParameters(GridQuery q) =>
        q.History is { } b ? SessionHistory.Parameters(b) : [];

    private static StringBuilder AppendSummary(StringBuilder sql, GridQuery q, string where)
    {
        sql.Append("SELECT COUNT(*)::int AS row_count");
        foreach (var c in q.Columns.Where(c => c.Aggregation != Aggregation.None))
            sql.Append(", ").Append(Aggregate(c)).Append(" AS ").Append(Quote(c.Name));
        return sql.Append(" FROM ").Append(Source(q)).Append(" WHERE ").Append(where).Append(';');
    }

    /// <summary>The page query alone, for CSV export (no OFFSET window beyond the cap, no summary).</summary>
    public static GridSql BuildExport(GridQuery q, IEnumerable<ColumnDef> catalog)
    {
        var p = new List<KeyValuePair<string, object>>
        {
            new("as_of", q.AsOf),
            new("portfolios", q.PortfolioIds),
            new("limit", q.Limit),
        };
        p.AddRange(HistoryParameters(q));
        var where = Where(q, catalog, p);
        var sql = new StringBuilder();
        // First the matching rows, counted only up to one past the cap (no sort, so it stops there): the caller knows
        // whether the export is truncated before it writes a byte (#277). Then the rows themselves.
        sql.Append("SELECT count(*) FROM (SELECT 1 FROM ").Append(Source(q)).Append(" WHERE ").Append(where)
           .Append(" LIMIT @limit + 1) AS capped; ");
        sql.Append("SELECT ").AppendJoin(", ", q.Columns.Select(c => Quote(c.Name)))
           .Append(" FROM ").Append(Source(q)).Append(" WHERE ").Append(where)
           .Append(" ORDER BY ").AppendJoin(", ", q.Sort.Select(s => $"{Quote(s.Column.Name)} {(s.Descending ? "DESC" : "ASC")}"))
           .Append(" LIMIT @limit;");
        return new GridSql(sql.ToString(), p);
    }

    /// <summary>
    /// The intraday overlay's totals (README §6 P6): the <paramref name="marked"/> columns' weighted averages over every
    /// row the query's filter matches, each weighted like the grid's Total row (<see cref="Aggregate"/>: prices by
    /// |current face|, the rest by |market value|), with each marked bond's value replaced by its intraday mark.
    /// The marks arrive as three parallel array parameters (bond id, price, spread), joined on <c>bond_id</c>; their
    /// aliases start with <c>mk_</c>, so no catalog column in the shared filter can resolve to them. The filter itself
    /// still runs on the overnight values, like the grid's (only the displayed values are overlaid). The weights stay
    /// the overnight ones: the overlay moves quotes, not holdings or valuations.
    /// </summary>
    public static GridSql BuildMarkTotals(GridQuery q, IEnumerable<ColumnDef> catalog, IReadOnlyList<ColumnDef> marked,
        int[] bondIds, double[] prices, double?[] spreads)
    {
        var p = new List<KeyValuePair<string, object>>
        {
            new("as_of", q.AsOf),
            new("portfolios", q.PortfolioIds),
            new("mk_bond", bondIds),
            new("mk_price", prices),
            new("mk_spread", spreads),
        };
        var where = Where(q, catalog, p);
        var sql = new StringBuilder("SELECT COUNT(*)::int AS row_count");
        foreach (var c in marked)
        {
            var value = $"COALESCE(m.{MarkAlias(c)}, {Quote(c.Name)})";
            var weight = c.Aggregation == Aggregation.WeightedByCurrentFace ? FaceWeightF8Column : WeightF8Column;
            sql.Append(", SUM(").Append(value).Append(" * ").Append(weight).Append(") / NULLIF(SUM(").Append(weight)
               .Append(") FILTER (WHERE ").Append(value).Append(" IS NOT NULL), 0) AS ").Append(Quote(c.Name));
        }
        sql.Append(" FROM ").Append(Table)
           .Append(" LEFT JOIN unnest(@mk_bond::int[], @mk_price::float8[], @mk_spread::float8[]) AS m(mk_bond, mk_price, mk_spread) ON m.mk_bond = bond_id")
           .Append(" WHERE ").Append(where).Append(';');
        return new GridSql(sql.ToString(), p);
    }

    /// <summary>The overlay columns: a fixed pair, so the aliases never come from a request.</summary>
    private static string MarkAlias(ColumnDef c) => c.Name switch
    {
        "price" => "mk_price",
        "spread_bp" => "mk_spread",
        _ => throw new ArgumentException($"'{c.Name}' is not a marked column.", nameof(c)),
    };

    /// <summary>
    /// SUM for additive measures; a |current face|-weighted average for prices (<see cref="FaceWeightF8Column"/>);
    /// |market value|-weighted otherwise (<see cref="WeightF8Column"/>). Rows where the measure is NULL don't count
    /// toward the weight, and zero or no weight gives NULL, never NaN (README §8).
    /// </summary>
    internal static string Aggregate(ColumnDef c) => c.Aggregation switch
    {
        Aggregation.Sum => $"SUM({Quote(c.Name)})",
        Aggregation.WeightedByCurrentFace => Weighted(c, FaceWeightF8Column),
        _ => Weighted(c, WeightF8Column),
    };

    private static string Weighted(ColumnDef c, string weight) =>
        $"SUM({Quote(c.Name)} * {weight}) / NULLIF(SUM({weight}) FILTER (WHERE {Quote(c.Name)} IS NOT NULL), 0)";

    private static string Where(GridQuery q, IEnumerable<ColumnDef> catalog, List<KeyValuePair<string, object>> p)
    {
        var clauses = new List<string> { "as_of_date = @as_of", "portfolio_id = ANY(@portfolios)" };
        foreach (var f in q.Filters)
        {
            var parts = f.Conditions.Select(c => Condition(f.Column, c, p)).ToList();
            clauses.Add(parts.Count == 1 ? parts[0] : $"({string.Join(f.Or ? " OR " : " AND ", parts)})");
        }

        if (q.QuickTokens.Count > 0)
        {
            // Quick filter: every token must appear in one of the text columns (like AG Grid's client-side quick filter).
            var haystack = $"concat_ws(' ', {string.Join(", ", catalog.Where(c => c.Kind == ColumnKind.Text).Select(c => Quote(c.Name)))})";
            foreach (var token in q.QuickTokens)
                clauses.Add($"{haystack} ILIKE {Like(Add(p, $"%{EscapeLike(token)}%"))}");
        }
        return string.Join(" AND ", clauses);
    }

    private static string Condition(ColumnDef col, GridCondition c, List<KeyValuePair<string, object>> p)
    {
        var name = Quote(col.Name);
        return (c.Kind, c.Op) switch
        {
            (_, FilterOp.Blank) => $"{name} IS NULL",
            (_, FilterOp.NotBlank) => $"{name} IS NOT NULL",
            (FilterKind.Set, _) => SetCondition(col, c.Values!, p),

            (FilterKind.Text, FilterOp.Contains) => $"{name} ILIKE {Like(Add(p, $"%{EscapeLike((string)c.Value!)}%"))}",
            (FilterKind.Text, FilterOp.NotContains) => $"({name} IS NULL OR {name} NOT ILIKE {Like(Add(p, $"%{EscapeLike((string)c.Value!)}%"))})",
            (FilterKind.Text, FilterOp.StartsWith) => $"{name} ILIKE {Like(Add(p, $"{EscapeLike((string)c.Value!)}%"))}",
            (FilterKind.Text, FilterOp.EndsWith) => $"{name} ILIKE {Like(Add(p, $"%{EscapeLike((string)c.Value!)}"))}",
            (FilterKind.Text, FilterOp.Equals) => $"{name} ILIKE {Like(Add(p, EscapeLike((string)c.Value!)))}",
            (FilterKind.Text, _) => $"({name} IS NULL OR {name} NOT ILIKE {Like(Add(p, EscapeLike((string)c.Value!)))})",

            // Number and date filters share comparison operators; AG Grid's inRange is exclusive at both ends.
            (_, FilterOp.Equals) => $"{name} = {Add(p, c.Value!)}",
            (_, FilterOp.NotEqual) => $"({name} IS NULL OR {name} <> {Add(p, c.Value!)})",
            (_, FilterOp.LessThan) => $"{name} < {Add(p, c.Value!)}",
            (_, FilterOp.LessThanOrEqual) => $"{name} <= {Add(p, c.Value!)}",
            (_, FilterOp.GreaterThan) => $"{name} > {Add(p, c.Value!)}",
            (_, FilterOp.GreaterThanOrEqual) => $"{name} >= {Add(p, c.Value!)}",
            _ => $"({name} > {Add(p, c.Value!)} AND {name} < {Add(p, c.ValueTo!)})",
        };
    }

    private static string SetCondition(ColumnDef col, IReadOnlyList<string?> values, List<KeyValuePair<string, object>> p)
    {
        var name = Quote(col.Name);
        var nonNull = values.OfType<string>().ToArray();
        var includeBlanks = nonNull.Length < values.Count;
        // Non-text columns compare on their text form, which is what AG Grid's set filter lists.
        var target = col.Kind == ColumnKind.Text ? name : $"{name}::text";
        var parts = new List<string>();
        if (nonNull.Length > 0) parts.Add($"{target} = ANY({Add(p, nonNull)})");
        if (includeBlanks) parts.Add($"{name} IS NULL");
        return parts.Count switch
        {
            0 => "FALSE", // nothing selected: AG Grid shows no rows
            1 => parts[0],
            _ => $"({parts[0]} OR {parts[1]})",
        };
    }

    private static string Add(List<KeyValuePair<string, object>> p, object value)
    {
        var name = $"p{p.Count}";
        p.Add(new(name, value));
        return "@" + name;
    }

    /// <summary>
    /// Catalog names are snake_case already (the API's meta cache refuses any other on load); quoting keeps reserved words
    /// (e.g. <c>class</c>) safe, and an embedded quote is doubled so no name can end the identifier early.
    /// </summary>
    internal static string Quote(string identifier) => "\"" + identifier.Replace("\"", "\"\"") + "\"";

    /// <summary>
    /// A LIKE pattern parameter with its escape character stated, not left to the server's default (#130 N1), so
    /// <see cref="EscapeLike"/>'s backslashes always mean "literal".
    /// </summary>
    private static string Like(string parameter) => parameter + " ESCAPE '\\'";

    /// <summary>LIKE wildcards in user text match literally (the escape character is backslash, see <see cref="Like"/>).</summary>
    internal static string EscapeLike(string s) => s.Replace(@"\", @"\\").Replace("%", @"\%").Replace("_", @"\_");
}
