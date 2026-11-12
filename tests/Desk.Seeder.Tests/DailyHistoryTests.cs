using System.Globalization;
using System.Text;
using Desk.Data.Calendar;
using Desk.Data.Catalog;
using Desk.Seeder.Generation;

namespace Desk.Seeder.Tests;

/// <summary>#629: narrow daily <c>core.position_history</c> for a trailing window of NYSE sessions. Pure, no database.</summary>
public sealed class DailyHistoryTests
{
    private static Tables Build(DateOnly asOf, int sessions = Tables.DefaultHistorySessions, int seed = 42, double scale = 0.05) =>
        new(seed, scale, asOf, Universe.Generate(seed, scale, asOf), sessions);

    /// <summary>Every NYSE session in [<paramref name="from"/>, <paramref name="to"/>], newest first, by walking calendar days.</summary>
    private static List<DateOnly> SessionsBetween(DateOnly from, DateOnly to)
    {
        var list = new List<DateOnly>();
        for (var d = to; d >= from; d = d.AddDays(-1))
            if (NyseCalendar.IsTradingDay(d)) list.Add(d);
        return list;
    }

    [Fact]
    public void Default_window_is_22_sessions()
    {
        Assert.Equal(22, Tables.DefaultHistorySessions);
        var t = Build(new DateOnly(2026, 11, 10));
        Assert.Equal(22, t.HistorySessionDates.Count);
        // Leo's measured window at as-of 2026-11-10 (#629): 2026-10-12 .. 2026-11-10.
        Assert.Equal(new DateOnly(2026, 11, 10), t.HistorySessionDates[0]);
        Assert.Equal(new DateOnly(2026, 10, 12), t.HistorySessionDates[^1]);
    }

    [Theory]
    [InlineData(2026, 11, 30, 22)] // spans Thanksgiving (11-26) and two weekends
    [InlineData(2026, 12, 31, 22)] // spans Christmas (12-25)
    [InlineData(2027, 1, 4, 5)]    // spans New Year's Day and a year boundary
    [InlineData(2026, 11, 10, 42)] // two months, spans 2026-09-30 (a seeded month-end)
    public void Every_session_in_the_window_has_one_row_per_position_and_closed_days_have_none(int y, int m, int d, int sessions)
    {
        var asOf = new DateOnly(y, m, d);
        var t = Build(asOf, sessions);
        var daily = t.DailyHistoryRows().ToList();
        var dates = daily.Select(r => (DateOnly)r[0]!).Distinct().OrderByDescending(x => x).ToList();

        var expected = SessionsBetween(t.HistorySessionDates[^1], asOf);
        Assert.Equal(sessions, expected.Count);
        Assert.Equal(expected, dates);
        Assert.Equal(expected, t.HistorySessionDates);
        Assert.All(dates, x => Assert.True(NyseCalendar.IsTradingDay(x), $"{x} is not an NYSE session"));

        var positions = t.Positions.Select(p => p.PositionId).ToHashSet();
        foreach (var g in daily.GroupBy(r => (DateOnly)r[0]!))
        {
            var ids = g.Select(r => (long)r[1]!).ToList();
            Assert.Equal(ids.Count, ids.Distinct().Count());
            Assert.True(positions.SetEquals(ids), $"{g.Key}: not every position has a row");
        }

        // Weekends and holidays inside the window have no daily row.
        for (var x = t.HistorySessionDates[^1]; x <= asOf; x = x.AddDays(1))
            if (!NyseCalendar.IsTradingDay(x)) Assert.DoesNotContain(x, dates);
    }

    [Fact]
    public void Thanksgiving_and_the_weekend_are_skipped()
    {
        var dates = Build(new DateOnly(2026, 11, 30), 5).HistorySessionDates;
        Assert.Equal([new(2026, 11, 30), new(2026, 11, 27), new(2026, 11, 25), new(2026, 11, 24), new(2026, 11, 23)], dates);
    }

    [Fact]
    public void Window_boundaries_are_the_as_of_and_the_nth_session_back()
    {
        var asOf = new DateOnly(2026, 11, 10);
        var t = Build(asOf, 5);
        var all = t.PositionHistoryRows().Select(r => (DateOnly)r[0]!).ToHashSet();
        Assert.Contains(asOf, all);
        Assert.Contains(new DateOnly(2026, 11, 4), all);
        // The session before the window and the day after the as-of are not seeded (11-03 is no month-end).
        Assert.DoesNotContain(new DateOnly(2026, 11, 3), all);
        Assert.DoesNotContain(new DateOnly(2026, 11, 11), all);
        Assert.Equal(5, t.DailyHistoryRows().Select(r => (DateOnly)r[0]!).Distinct().Count());
    }

    [Fact]
    public void One_session_is_the_as_of_only_and_zero_sessions_keeps_the_month_end_series()
    {
        var asOf = new DateOnly(2026, 11, 10);
        var one = Build(asOf, 1);
        Assert.Equal([asOf], one.HistorySessionDates);
        Assert.All(one.DailyHistoryRows(), r => Assert.Equal(asOf, (DateOnly)r[0]!));
        Assert.Equal(one.Positions.Count, one.DailyHistoryRows().Count());

        var none = Build(asOf, 0);
        Assert.Empty(none.HistorySessionDates);
        Assert.Empty(none.DailyHistoryRows());
        Assert.Equal(Rows(none.MonthEndHistoryRows()), Rows(none.PositionHistoryRows()));
        Assert.Equal(24 * none.Positions.Count, none.PositionHistoryRows().Count());
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(Tables.MaxHistorySessions + 1)]
    public void Out_of_range_windows_are_refused(int sessions) =>
        Assert.Throws<ArgumentOutOfRangeException>(() => Build(new DateOnly(2026, 11, 10), sessions));

    [Fact]
    public void A_session_that_is_also_a_month_end_keeps_one_row_the_daily_one()
    {
        // 2026-09-30 (Wednesday) is a calendar month-end and an NYSE session inside a 42-session window.
        var t = Build(new DateOnly(2026, 11, 10), 42);
        var monthEnd = new DateOnly(2026, 9, 30);
        var rows = t.PositionHistoryRows().ToList();
        Assert.Equal(rows.Count, rows.Select(r => ((long)r[1]!, (DateOnly)r[0]!)).Distinct().Count()); // the primary key holds
        var onMonthEnd = rows.Where(r => (DateOnly)r[0]! == monthEnd).ToList();
        Assert.Equal(t.Positions.Count, onMonthEnd.Count);
        Assert.Equal(Rows(t.DailyHistoryRows().Where(r => (DateOnly)r[0]! == monthEnd)), Rows(onMonthEnd));
    }

    [Theory]
    [InlineData(22)] // window 2026-10-12 .. 2026-11-10 spans Saturday 2026-10-31
    [InlineData(42)] // window 2026-09-14 .. 2026-11-10 spans 2026-09-30 (a session) and 2026-10-31
    public void The_window_replaces_the_month_end_series_over_its_span(int sessions)
    {
        var t = Build(new DateOnly(2026, 11, 10), sessions);
        var start = t.HistorySessionDates[^1];
        var dates = t.PositionHistoryRows().Select(r => (DateOnly)r[0]!).Distinct().ToList();
        // From the window start on, every date is a session of the window: no weekend month-end breaks the run.
        Assert.Equal(t.HistorySessionDates.Order(), dates.Where(d => d >= start).Order());
        Assert.DoesNotContain(new DateOnly(2026, 10, 31), dates);
        // Before it, the month-end series is untouched.
        var before = t.MonthEndHistoryRows().Where(r => (DateOnly)r[0]! < start).ToList();
        Assert.Equal(Rows(before), Rows(t.PositionHistoryRows().Where(r => (DateOnly)r[0]! < start)));
        Assert.Equal(before.Count + sessions * t.Positions.Count, t.PositionHistoryRows().Count());
    }

    [Fact]
    public void As_of_and_prior_day_rows_match_the_wide_snapshot()
    {
        var t = Build(new DateOnly(2026, 11, 10));
        var names = ColumnCatalog.PositionSnapshot.Select(c => c.Name).ToList();
        int I(string n) => names.IndexOf(n);
        var daily = t.DailyHistoryRows().ToLookup(r => (DateOnly)r[0]!);
        foreach (var date in new[] { t.AsOf, t.PriorBusinessDay })
        {
            var snap = t.PositionSnapshotRows(date).ToDictionary(r => (long)r[I("position_id")]!);
            var hist = daily[date].ToList();
            Assert.Equal(snap.Count, hist.Count);
            foreach (var h in hist)
            {
                var s = snap[(long)h[1]!];
                Assert.Equal(s[I("market_value")], h[2]);
                Assert.Equal(s[I("current_face")], h[3]);
                Assert.Equal(s[I("price")], h[4]);
                Assert.Equal(s[I("spread_bp")], h[5]);
                Assert.Equal(s[I("dv01")], h[6]);
                Assert.Equal(s[I("cs01")], h[7]);
                Assert.Equal(s[I("wal")], h[8]);
                Assert.Equal(s[I("pnl_total_mtd")], h[9]);
            }
        }
    }

    [Fact]
    public void Snapshot_values_are_the_same_whether_or_not_the_snapshot_was_generated_first()
    {
        var asOf = new DateOnly(2026, 11, 10);
        var cold = Build(asOf, 5);
        var warm = Build(asOf, 5);
        _ = warm.PositionSnapshotRows(warm.AsOf).ToList();
        _ = warm.PositionSnapshotRows(warm.PriorBusinessDay).ToList();
        Assert.Equal(Rows(cold.DailyHistoryRows()), Rows(warm.DailyHistoryRows()));
    }

    [Fact]
    public void Values_are_a_plausible_continuous_series()
    {
        var t = Build(new DateOnly(2026, 11, 10), 42, scale: 0.2);
        foreach (var series in t.DailyHistoryRows().GroupBy(r => (long)r[1]!))
        {
            var rows = series.OrderBy(r => (DateOnly)r[0]!).ToList();
            Assert.Equal(42, rows.Count);
            Assert.Single(rows.Select(r => (decimal)r[3]!).Distinct()); // face is the current face over the window
            for (var i = 0; i < rows.Count; i++)
            {
                var r = rows[i];
                Assert.IsType<decimal>(r[2]); Assert.IsType<decimal>(r[3]); Assert.IsType<decimal>(r[6]);
                Assert.IsType<decimal>(r[7]); Assert.IsType<decimal>(r[9]);
                var price = (double)r[4]!;
                var spread = (double)r[5]!;
                var wal = (double)r[8]!;
                Assert.False(double.IsNaN(price) || double.IsNaN(spread) || double.IsNaN(wal), $"NaN on {r[0]}");
                Assert.InRange(price, 1, 110);
                Assert.True(spread >= 10 || i >= rows.Count - 2, $"spread {spread} on {r[0]}");
                Assert.True((decimal)r[2]! >= 0, $"market_value {r[2]}");
                // mv = face × price, up to the stored price's 4-dp rounding (0.00005 points of face) and the cent.
                Assert.InRange(Math.Abs((decimal)r[3]! * (decimal)price / 100m - (decimal)r[2]!), 0m, (decimal)r[3]! * 0.0000005m + 0.01m);
                if (i == 0) continue;
                // No jumps: a session's price move stays within a few points (the walk's daily sd is well under one).
                Assert.InRange(Math.Abs(price - (double)rows[i - 1][4]!), 0, 15);
                Assert.True(wal <= (double)rows[i - 1][8]! + 1e-9, "WAL shortens as time passes");
            }
        }
    }

    [Fact]
    public void Month_to_date_pnl_unwinds_within_a_month()
    {
        // Within a month, pnl_mtd(older) = pnl_mtd(newer) − (mv newer − mv older) − carry: consecutive sessions agree
        // to within one session's carry, so the series is continuous rather than independent draws.
        var t = Build(new DateOnly(2026, 11, 10), 22);
        var byPos = t.DailyHistoryRows().GroupBy(r => (long)r[1]!);
        var checkedPairs = 0;
        foreach (var series in byPos)
        {
            var rows = series.OrderByDescending(r => (DateOnly)r[0]!).ToList();
            for (var i = 2; i < rows.Count; i++)
            {
                var newer = rows[i - 1];
                var older = rows[i];
                if (((DateOnly)newer[0]!).Month != ((DateOnly)older[0]!).Month) continue;
                var mvNewer = (decimal)newer[2]!;
                var gap = (decimal)newer[9]! - (mvNewer - (decimal)older[2]!) - (decimal)older[9]!;
                Assert.InRange(gap, 0m, Math.Abs(mvNewer) * 0.2m / 252m + 0.01m);
                checkedPairs++;
            }
        }
        Assert.True(checkedPairs > 0);
    }

    [Fact]
    public void Daily_history_is_deterministic_and_seed_dependent()
    {
        var asOf = new DateOnly(2026, 11, 10);
        Assert.Equal(Rows(Build(asOf, 10).DailyHistoryRows()), Rows(Build(asOf, 10).DailyHistoryRows()));
        Assert.NotEqual(Rows(Build(asOf, 10).DailyHistoryRows()), Rows(Build(asOf, 10, seed: 7).DailyHistoryRows()));
    }

    [Fact]
    public void Month_end_series_does_not_change_with_the_window()
    {
        var asOf = new DateOnly(2026, 11, 10);
        Assert.Equal(Rows(Build(asOf, 0).MonthEndHistoryRows()), Rows(Build(asOf, 42).MonthEndHistoryRows()));
    }

    private static string Rows(IEnumerable<object?[]> rows)
    {
        var sb = new StringBuilder();
        foreach (var r in rows) sb.AppendJoin('|', r.Select(v => Convert.ToString(v, CultureInfo.InvariantCulture))).Append('\n');
        return sb.ToString();
    }
}
