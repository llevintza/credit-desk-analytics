using Desk.Data.Catalog;
using Desk.Data.Grid;

namespace Desk.Data.Tests;

/// <summary>#661 (ADR-0033 Amendment 2): the relation that serves an older session of the daily window.</summary>
public sealed class SessionHistoryTests
{
    private static readonly DateOnly Latest = new(2026, 10, 6);

    [Fact]
    public void Window_sessions_are_the_run_of_consecutive_sessions_ending_at_the_latest_wide_date()
    {
        // 2026-09-04 (Fri), Labor Day 09-07, 09-08 .. ; a month-end row (08-31) before the window is not a session run.
        DateOnly[] history = [new(2026, 8, 31), new(2026, 9, 3), new(2026, 9, 4), new(2026, 9, 8), new(2026, 9, 9), new(2026, 10, 7)];
        var run = SessionHistory.WindowSessions(history, new DateOnly(2026, 9, 9));
        Assert.Equal([new(2026, 9, 9), new(2026, 9, 8), new(2026, 9, 4), new(2026, 9, 3)], run);
    }

    [Fact]
    public void A_gap_ends_the_window_and_a_missing_latest_row_gives_none()
    {
        DateOnly[] history = [new(2026, 9, 30), new(2026, 10, 2), new(2026, 10, 5), new(2026, 10, 6)];
        Assert.Equal([new(2026, 10, 6), new(2026, 10, 5), new(2026, 10, 2)], SessionHistory.WindowSessions(history, Latest));
        Assert.Empty(SessionHistory.WindowSessions(history, new DateOnly(2026, 10, 7)));
        Assert.Empty(SessionHistory.WindowSessions([], Latest));
    }

    [Fact]
    public void The_base_skips_holidays_for_the_previous_session()
    {
        var b = SessionBase.For(new DateOnly(2026, 9, 8), Latest);
        Assert.Equal(new DateOnly(2026, 9, 4), b.PreviousSession);
        Assert.Equal(Latest, b.WideAsOf);
        Assert.Equal([new("hist_base", (object)Latest), new("hist_prev", (object)new DateOnly(2026, 9, 4))], SessionHistory.Parameters(b));
    }

    [Fact]
    public void The_relation_projects_every_catalog_column_and_nulls_the_latest_only_ones()
    {
        var sql = SessionHistory.Relation("as_of");
        foreach (var c in ColumnCatalog.PositionSnapshot)
            Assert.Contains($" AS \"{c.Name}\"", sql);
        Assert.Contains("NULL::double precision AS \"oas_bp\"", sql);
        Assert.Contains("h.market_value AS \"market_value\"", sql);
        Assert.Contains("s.\"deal_name\" AS \"deal_name\"", sql);
        Assert.Contains("h.as_of_date = @as_of", sql);
        Assert.Contains("s.as_of_date = @hist_base", sql);
        Assert.Contains("h1.as_of_date = @hist_prev", sql);
        Assert.Contains(" AS weight_f8", sql);
        Assert.Contains(" AS face_weight_f8", sql);
    }

    [Fact]
    public void Every_catalog_column_has_a_history_class_matching_its_expression()
    {
        foreach (var c in ColumnCatalog.PositionSnapshot)
        {
            if (SessionHistory.Expressions.TryGetValue(c.Name, out var e))
                Assert.Equal(e.History, c.History);
            else
                Assert.Equal(ColumnHistory.Latest, c.History);
        }
        Assert.Equal(ColumnHistory.Daily, ColumnCatalog.PositionSnapshot.Single(c => c.Name == "market_value").History);
        Assert.Equal(ColumnHistory.Static, ColumnCatalog.PositionSnapshot.Single(c => c.Name == "cusip").History);
        // Every Risk-preset column that varies by day is either daily or explicitly latest-only; identity is static.
        Assert.All(BuiltInPresets.Risk.Take(5), n => Assert.Equal(ColumnHistory.Static, ColumnCatalog.PositionSnapshot.Single(c => c.Name == n).History));
    }

    [Theory]
    [InlineData("SELECT sum(market_value) FROM core.position_snapshot WHERE as_of_date = @asOf", " AS position_snapshot WHERE")]
    [InlineData("FROM core.position_snapshot p JOIN core.deal d USING (deal_id)", " AS p JOIN core.deal")]
    [InlineData("FROM core.position_snapshot s JOIN core.portfolio p ON", " AS s JOIN core.portfolio")]
    [InlineData("FROM core.position_snapshot\n            WHERE as_of_date = @asOf", " AS position_snapshot\n            WHERE")]
    [InlineData("FROM core.position_snapshot AS p JOIN core.deal d USING (deal_id)", ") AS p JOIN core.deal")]
    [InlineData("FROM core.position_snapshot as s\n WHERE s.as_of_date = @asOf", ") AS s\n WHERE")]
    public void Rewrite_points_a_fixed_query_at_the_relation_and_keeps_its_alias(string sql, string expected)
    {
        var rewritten = SessionHistory.Rewrite(sql, "asOf");
        Assert.DoesNotContain("core.position_snapshot p", rewritten);
        Assert.Contains(expected, rewritten);
        // R666-1: an explicit AS before the alias is not read as a missing alias (") AS position_snapshot AS p").
        Assert.DoesNotContain(") AS position_snapshot AS", rewritten, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("h.as_of_date = @asOf", rewritten);
        Assert.StartsWith(sql[..sql.IndexOf("core.", StringComparison.Ordinal)], rewritten);
    }

    [Fact]
    public void Every_insight_and_deal_query_gets_exactly_one_relation_and_no_snapshot_left_over()
    {
        // R666-4: Rewrite pins every reference to the session, so a second one (a prior-day self-join) would silently read
        // the same session twice. Each fixed query names the snapshot once; a query that needs two must not use Rewrite.
        var relation = SessionHistory.Relation("asOf");
        var queries = Insights.InsightCatalog.All.Select(s => s.Sql).Concat([Deals.DealRepository.ListSql, Deals.DealRepository.CoreSql]).ToList();
        Assert.NotEmpty(queries);
        foreach (var sql in queries)
        {
            var rewritten = SessionHistory.Rewrite(sql, "asOf");
            Assert.Equal(1, rewritten.Split(relation).Length - 1);
            Assert.DoesNotContain("core.position_snapshot", rewritten.Replace(relation, ""), StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public void A_second_snapshot_reference_is_rewritten_too_which_is_why_queries_name_it_once()
    {
        var sql = "FROM core.position_snapshot a JOIN core.position_snapshot b ON b.position_id = a.position_id";
        var rewritten = SessionHistory.Rewrite(sql, "asOf");
        Assert.Equal(2, rewritten.Split(SessionHistory.Relation("asOf")).Length - 1);
    }

    [Fact]
    public void The_grid_reads_the_relation_only_for_an_older_session()
    {
        var cols = ColumnCatalog.PositionSnapshot;
        var mv = cols.Single(c => c.Name == "market_value");
        var q = new GridQuery(Latest, [1], 0, 100, [mv], [new GridSort(mv, true)], [], []);
        Assert.Contains("FROM core.position_snapshot WHERE", GridSqlBuilder.Build(q, cols).Sql);

        var older = q with { AsOf = new DateOnly(2026, 9, 8), History = SessionBase.For(new DateOnly(2026, 9, 8), Latest) };
        var page = GridSqlBuilder.Build(older, cols);
        Assert.Contains(") AS position_snapshot WHERE", page.Sql);
        Assert.Contains(page.Parameters, p => p.Key == "hist_base" && (DateOnly)p.Value == Latest);
        var summary = GridSqlBuilder.BuildSummary(older, cols);
        Assert.Contains(") AS position_snapshot WHERE", summary.Sql);
        Assert.Contains(summary.Parameters, p => p.Key == "hist_prev");
        var export = GridSqlBuilder.BuildExport(older, cols);
        Assert.Equal(2, export.Sql.Split(") AS position_snapshot WHERE").Length - 1);
        Assert.Contains(export.Parameters, p => p.Key == "hist_base");

        Assert.NotEqual(q.CanonicalKey, (q with { History = older.History }).CanonicalKey);
        Assert.NotEqual(q.SummaryKey, (q with { History = older.History }).SummaryKey);
    }
}
