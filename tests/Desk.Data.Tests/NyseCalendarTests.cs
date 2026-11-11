using Desk.Data.Calendar;

namespace Desk.Data.Tests;

/// <summary>ADR-0033: the NYSE trading calendar, checked against the exchange's published holiday schedules.</summary>
public sealed class NyseCalendarTests
{
    private static DateOnly D(int y, int m, int d) => new(y, m, d);

    public static TheoryData<int, DateOnly[]> PublishedHolidays => new()
    {
        { 2024, [D(2024, 1, 1), D(2024, 1, 15), D(2024, 2, 19), D(2024, 3, 29), D(2024, 5, 27), D(2024, 6, 19), D(2024, 7, 4), D(2024, 9, 2), D(2024, 11, 28), D(2024, 12, 25)] },
        { 2025, [D(2025, 1, 1), D(2025, 1, 20), D(2025, 2, 17), D(2025, 4, 18), D(2025, 5, 26), D(2025, 6, 19), D(2025, 7, 4), D(2025, 9, 1), D(2025, 11, 27), D(2025, 12, 25)] },
        { 2026, [D(2026, 1, 1), D(2026, 1, 19), D(2026, 2, 16), D(2026, 4, 3), D(2026, 5, 25), D(2026, 6, 19), D(2026, 7, 3), D(2026, 9, 7), D(2026, 11, 26), D(2026, 12, 25)] },
        // 2027: Juneteenth (Sat) -> Fri 18 Jun, Independence Day (Sun) -> Mon 5 Jul, Christmas (Sat) -> Fri 24 Dec.
        { 2027, [D(2027, 1, 1), D(2027, 1, 18), D(2027, 2, 15), D(2027, 3, 26), D(2027, 5, 31), D(2027, 6, 18), D(2027, 7, 5), D(2027, 9, 6), D(2027, 11, 25), D(2027, 12, 24)] },
    };

    [Theory]
    [MemberData(nameof(PublishedHolidays))]
    public void Weekday_holidays_match_the_published_schedule(int year, DateOnly[] expected)
    {
        var holidays = Enumerable.Range(0, DateTime.IsLeapYear(year) ? 366 : 365)
            .Select(i => D(year, 1, 1).AddDays(i))
            .Where(d => d.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday) && NyseCalendar.IsHoliday(d));
        Assert.Equal(expected, holidays);
    }

    [Theory]
    [InlineData(2024, 252)]
    [InlineData(2025, 250)] // includes the 9 Jan national day of mourning
    [InlineData(2026, 251)]
    public void Trading_day_counts_per_year(int year, int expected) =>
        Assert.Equal(expected, NyseCalendar.TradingDaysBetween(D(year, 1, 1), D(year, 12, 31)).Count());

    [Fact]
    public void New_years_day_on_a_saturday_is_not_observed_and_on_a_sunday_moves_to_monday()
    {
        Assert.True(NyseCalendar.IsTradingDay(D(2021, 12, 31)));  // 1 Jan 2022 is a Saturday
        Assert.False(NyseCalendar.IsHoliday(D(2022, 1, 1)));
        Assert.True(NyseCalendar.IsHoliday(D(2023, 1, 2)));       // 1 Jan 2023 is a Sunday
        Assert.False(NyseCalendar.IsHoliday(D(2023, 1, 1)));
    }

    [Fact]
    public void Martin_luther_king_day_is_a_holiday_only_from_1998()
    {
        Assert.True(NyseCalendar.IsTradingDay(D(1997, 1, 20)));   // third Monday of January 1997: the NYSE was open
        Assert.True(NyseCalendar.IsHoliday(D(1998, 1, 19)));
    }

    [Fact]
    public void Juneteenth_is_a_holiday_only_from_2022()
    {
        Assert.False(NyseCalendar.IsHoliday(D(2021, 6, 18)));
        Assert.True(NyseCalendar.IsHoliday(D(2022, 6, 20)));      // 19 Jun 2022 is a Sunday
    }

    [Fact]
    public void Special_closures_and_weekends_are_not_trading_days()
    {
        Assert.False(NyseCalendar.IsTradingDay(D(2025, 1, 9)));
        Assert.False(NyseCalendar.IsTradingDay(D(2012, 10, 29)));
        Assert.False(NyseCalendar.IsTradingDay(D(2026, 11, 7)));
        Assert.True(NyseCalendar.IsTradingDay(D(2026, 10, 12)));  // Columbus Day: bond market shut, NYSE open
        Assert.True(NyseCalendar.IsTradingDay(D(2026, 11, 11)));  // Veterans Day: NYSE open
    }

    [Theory]
    [InlineData(2024, 3, 31)]
    [InlineData(2025, 4, 20)]
    [InlineData(2026, 4, 5)]
    [InlineData(2027, 3, 28)]
    [InlineData(2038, 4, 25)]
    public void Easter_sunday(int y, int m, int d) => Assert.Equal(D(y, m, d), NyseCalendar.EasterSunday(y));

    [Fact]
    public void Previous_and_on_or_before_skip_weekends_and_holidays()
    {
        Assert.Equal(D(2026, 11, 25), NyseCalendar.PreviousTradingDay(D(2026, 11, 27))); // over Thanksgiving
        Assert.Equal(D(2026, 11, 6), NyseCalendar.PreviousTradingDay(D(2026, 11, 9)));   // over the weekend
        Assert.Equal(D(2026, 11, 9), NyseCalendar.OnOrBefore(D(2026, 11, 9)));
        Assert.Equal(D(2026, 7, 2), NyseCalendar.OnOrBefore(D(2026, 7, 5)));             // Sun, Sat, observed Fri 3 Jul
        Assert.Equal(D(2026, 12, 31), NyseCalendar.LastTradingDayOfMonth(2026, 12));
        Assert.Equal(D(2026, 10, 30), NyseCalendar.LastTradingDayOfMonth(2026, 10));    // 31 Oct is a Saturday
    }

    [Fact]
    public void Sessions_from_the_first_seed_through_9_november_2026()
    {
        var sessions = NyseCalendar.TradingDaysBetween(D(2026, 10, 6), D(2026, 11, 9)).ToList();
        Assert.Equal(25, sessions.Count);
        Assert.Equal(D(2026, 10, 6), sessions[0]);
        Assert.Equal(D(2026, 11, 9), sessions[^1]);
        Assert.Empty(NyseCalendar.TradingDaysBetween(D(2026, 11, 7), D(2026, 11, 8)));
    }
}
