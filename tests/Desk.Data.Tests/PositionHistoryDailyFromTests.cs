using Desk.Data.History;

namespace Desk.Data.Tests;

/// <summary>#629: where the daily-session window starts in a position's history (pure, no database).</summary>
public sealed class PositionHistoryDailyFromTests
{
    private static PositionHistoryPoint[] Points(params string[] dates) =>
        [.. dates.Select(d => new PositionHistoryPoint(DateOnly.Parse(d), 1m, 1m, 100, 100, 0m, 0m, 1, 0m))];

    [Fact]
    public void Month_ends_then_daily_sessions_start_the_window_at_the_first_session()
    {
        var p = Points("2026-07-31", "2026-08-31", "2026-09-30", "2026-10-09", "2026-10-12", "2026-10-13", "2026-10-14");
        Assert.Equal(new DateOnly(2026, 10, 9), PositionHistoryRepository.DailyFrom(p));
    }

    [Fact]
    public void A_month_end_right_before_the_first_session_joins_the_window()
    {
        // 2026-09-30 (Wed) then 2026-10-01: one day apart, so the run includes the month-end.
        var p = Points("2026-08-31", "2026-09-30", "2026-10-01", "2026-10-02");
        Assert.Equal(new DateOnly(2026, 9, 30), PositionHistoryRepository.DailyFrom(p));
    }

    [Fact]
    public void A_month_end_a_few_sessions_before_the_window_stays_out()
    {
        // The API fixture's case: 2026-08-31 (Monday) is a month-end; the window starts on Friday 2026-09-04.
        var p = Points("2026-07-31", "2026-08-31", "2026-09-04", "2026-09-08", "2026-09-09");
        Assert.Equal(new DateOnly(2026, 9, 4), PositionHistoryRepository.DailyFrom(p));
    }

    [Fact]
    public void A_holiday_inside_the_window_does_not_break_it()
    {
        // Labor Day 2026-09-07: Friday 09-04 is the session before Tuesday 09-08.
        Assert.Equal(new DateOnly(2026, 9, 3), PositionHistoryRepository.DailyFrom(Points("2026-09-03", "2026-09-04", "2026-09-08")));
    }

    [Fact]
    public void An_unscheduled_closure_inside_the_window_does_not_break_it()
    {
        // Hurricane Sandy: Friday 2012-10-26, closed Monday and Tuesday, open Wednesday 2012-10-31.
        var p = Points("2012-09-28", "2012-10-25", "2012-10-26", "2012-10-31");
        Assert.Equal(new DateOnly(2012, 10, 25), PositionHistoryRepository.DailyFrom(p));
    }

    [Fact]
    public void A_missing_session_ends_the_window()
    {
        var p = Points("2026-10-01", "2026-10-07", "2026-10-08");
        Assert.Equal(new DateOnly(2026, 10, 7), PositionHistoryRepository.DailyFrom(p));
    }

    [Theory]
    [InlineData()]
    [InlineData("2026-10-06")]
    [InlineData("2026-08-31", "2026-09-30")] // month-ends only
    public void No_daily_run_is_null(params string[] dates) =>
        Assert.Null(PositionHistoryRepository.DailyFrom(Points(dates)));

    [Fact]
    public void All_daily_starts_at_the_first_point() =>
        Assert.Equal(new DateOnly(2026, 11, 4), PositionHistoryRepository.DailyFrom(Points("2026-11-04", "2026-11-05", "2026-11-06")));
}
