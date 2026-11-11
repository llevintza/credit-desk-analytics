namespace Desk.Data.Calendar;

/// <summary>
/// The New York Stock Exchange trading calendar: weekdays minus the full-day closures (ADR-0033).
/// Rule-based for the regular holidays, plus a fixed list of unscheduled closures. Early closes (1 pm) are still trading
/// days. Pure (no I/O), so the seeder and the ingest can share it.
/// </summary>
public static class NyseCalendar
{
    /// <summary>Unscheduled full-day closures (national days of mourning, weather, 9/11). Add new ones here as they happen.</summary>
    static readonly HashSet<DateOnly> SpecialClosures =
    [
        new(2001, 9, 11), new(2001, 9, 12), new(2001, 9, 13), new(2001, 9, 14),
        new(2004, 6, 11),                    // national day of mourning
        new(2007, 1, 2),                     // national day of mourning
        new(2012, 10, 29), new(2012, 10, 30), // hurricane closure
        new(2018, 12, 5),                    // national day of mourning
        new(2025, 1, 9),                     // national day of mourning
    ];

    public static bool IsTradingDay(DateOnly d) =>
        d.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday) && !IsHoliday(d) && !SpecialClosures.Contains(d);

    /// <summary>The last trading day strictly before <paramref name="d"/>.</summary>
    public static DateOnly PreviousTradingDay(DateOnly d)
    {
        do d = d.AddDays(-1); while (!IsTradingDay(d));
        return d;
    }

    /// <summary><paramref name="d"/> itself when it is a trading day, else the last trading day before it.</summary>
    public static DateOnly OnOrBefore(DateOnly d) => IsTradingDay(d) ? d : PreviousTradingDay(d);

    /// <summary>The month's last trading day.</summary>
    public static DateOnly LastTradingDayOfMonth(int year, int month) =>
        OnOrBefore(new DateOnly(year, month, DateTime.DaysInMonth(year, month)));

    /// <summary>Trading days from <paramref name="from"/> to <paramref name="to"/>, both inclusive, oldest first.</summary>
    public static IEnumerable<DateOnly> TradingDaysBetween(DateOnly from, DateOnly to)
    {
        for (var d = from; d <= to; d = d.AddDays(1))
            if (IsTradingDay(d)) yield return d;
    }

    /// <summary>The scheduled NYSE holidays (Rule 7.2): weekend holidays move to Friday or Monday, except New Year's Day on a
    /// Saturday, which is not observed (the Friday is the prior year's last trading day).</summary>
    public static bool IsHoliday(DateOnly d)
    {
        var y = d.Year;
        // New Year's Day: Sunday moves to Monday; Saturday is not observed.
        var ny = new DateOnly(y, 1, 1);
        if (d == ny && ny.DayOfWeek != DayOfWeek.Saturday && ny.DayOfWeek != DayOfWeek.Sunday) return true;
        if (ny.DayOfWeek == DayOfWeek.Sunday && d == ny.AddDays(1)) return true;

        if (y >= 1998 && d == NthWeekday(y, 1, DayOfWeek.Monday, 3)) return true; // Martin Luther King Jr. Day
        if (d == NthWeekday(y, 2, DayOfWeek.Monday, 3)) return true;              // Washington's Birthday
        if (d == EasterSunday(y).AddDays(-2)) return true;                         // Good Friday
        if (d == LastWeekday(y, 5, DayOfWeek.Monday)) return true;                 // Memorial Day
        if (y >= 2022 && d == Observed(new DateOnly(y, 6, 19))) return true;       // Juneteenth
        if (d == Observed(new DateOnly(y, 7, 4))) return true;                     // Independence Day
        if (d == NthWeekday(y, 9, DayOfWeek.Monday, 1)) return true;              // Labor Day
        if (d == NthWeekday(y, 11, DayOfWeek.Thursday, 4)) return true;           // Thanksgiving
        return d == Observed(new DateOnly(y, 12, 25));                             // Christmas
    }

    static DateOnly Observed(DateOnly h) => h.DayOfWeek switch
    {
        DayOfWeek.Saturday => h.AddDays(-1),
        DayOfWeek.Sunday => h.AddDays(1),
        _ => h,
    };

    static DateOnly NthWeekday(int year, int month, DayOfWeek day, int n)
    {
        var first = new DateOnly(year, month, 1);
        return first.AddDays(((int)day - (int)first.DayOfWeek + 7) % 7 + 7 * (n - 1));
    }

    static DateOnly LastWeekday(int year, int month, DayOfWeek day)
    {
        var last = new DateOnly(year, month, DateTime.DaysInMonth(year, month));
        return last.AddDays(-(((int)last.DayOfWeek - (int)day + 7) % 7));
    }

    /// <summary>Gregorian Easter Sunday (anonymous Gregorian algorithm, Meeus/Jones/Butcher).</summary>
    public static DateOnly EasterSunday(int y)
    {
        int a = y % 19, b = y / 100, c = y % 100, d = b / 4, e = b % 4, f = (b + 8) / 25, g = (b - f + 1) / 3;
        int h = (19 * a + b - d - g + 15) % 30, i = c / 4, k = c % 4, l = (32 + 2 * e + 2 * i - h - k) % 7;
        int m = (a + 11 * h + 22 * l) / 451, month = (h + l - 7 * m + 114) / 31, day = (h + l - 7 * m + 114) % 31 + 1;
        return new DateOnly(y, month, day);
    }
}
