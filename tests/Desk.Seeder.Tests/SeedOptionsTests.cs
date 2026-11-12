namespace Desk.Seeder.Tests;

public sealed class SeedOptionsTests
{
    /// <summary>A Wednesday: the wall clock never decides a test's date or which branches run (#226).</summary>
    private static readonly TimeProvider Clock = new FixedClock(new DateTimeOffset(2026, 10, 7, 12, 0, 0, TimeSpan.Zero));

    private static SeedOptions Parse(string[] args) => SeedOptions.Parse(args, Clock);

    [Fact]
    public void Parse_requires_a_mode()
    {
        var ex = Assert.Throws<ArgumentException>(() => Parse([]));
        Assert.Contains("--if-changed", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Parse_defaults_with_if_changed()
    {
        var o = Parse(["--if-changed"]);
        Assert.Equal(42, o.Seed);
        Assert.Equal(1.0m, o.Scale);
        Assert.True(o.IfChanged);
        Assert.False(o.Force);
        Assert.False(o.SizeReportOnly);
        Assert.Equal(400, o.MaxMegabytes);
        Assert.Equal(512, o.CapMegabytes);
        Assert.Equal(new DateOnly(2026, 10, 6), o.AsOf);
        Assert.True(o.AsOfDefaulted);
        Assert.Equal(22, o.HistorySessions);
    }

    [Theory]
    [InlineData("0", 0)]
    [InlineData("5", 5)]
    [InlineData("260", 260)]
    public void Parse_history_sessions(string value, int expected) =>
        Assert.Equal(expected, Parse(["--force", "--history-sessions", value]).HistorySessions);

    [Theory]
    [InlineData("-1")]
    [InlineData("261")]
    public void Parse_refuses_an_out_of_range_history_window(string value)
    {
        var ex = Assert.Throws<ArgumentException>(() => Parse(["--force", "--history-sessions", value]));
        Assert.Contains("--history-sessions must be in [0, 260]", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Parse_all_flags()
    {
        var o = Parse(["--seed", "7", "--scale", "0.1", "--if-changed", "--size-report", "--max-mb", "50", "--as-of", "2026-10-06"]);
        Assert.Equal(7, o.Seed);
        Assert.Equal(0.1m, o.Scale);
        Assert.True(o.IfChanged);
        Assert.True(o.SizeReportOnly);
        Assert.Equal(50, o.MaxMegabytes);
        Assert.Equal(new DateOnly(2026, 10, 6), o.AsOf);
    }

    [Fact]
    public void Parse_force()
    {
        var o = Parse(["--force", "--scale", "2"]);
        Assert.True(o.Force);
        Assert.Equal(2m, o.Scale);
    }

    [Fact]
    public void Parse_as_of_rejects_bad_date()
    {
        var ex = Assert.Throws<FormatException>(() => Parse(["--if-changed", "--as-of", "10/06/2026"]));
        Assert.Contains("--as-of", ex.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("-1")]
    [InlineData("2.1")]
    public void Parse_rejects_scale_outside_range(string scale)
    {
        var ex = Assert.Throws<ArgumentException>(() => Parse(["--if-changed", "--scale", scale]));
        Assert.Contains("--scale", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Parse_rejects_if_changed_with_force()
    {
        var ex = Assert.Throws<ArgumentException>(() => Parse(["--if-changed", "--force"]));
        Assert.Contains("mutually exclusive", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Parse_rejects_unknown_option()
    {
        var ex = Assert.Throws<ArgumentException>(() => Parse(["--drop"]));
        Assert.Contains("--drop", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Parse_rejects_flag_missing_value()
    {
        var ex = Assert.Throws<ArgumentException>(() => Parse(["--seed"]));
        Assert.Contains("needs a value", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Parse_cap_mb_is_separate_from_max_mb()
    {
        var o = Parse(["--force", "--cap-mb", "1024", "--max-mb", "300"]);
        Assert.Equal(1024, o.CapMegabytes);
        Assert.Equal(300, o.MaxMegabytes);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("-1")]
    public void Parse_rejects_non_positive_cap_mb(string cap)
    {
        var ex = Assert.Throws<ArgumentException>(() => Parse(["--force", "--cap-mb", cap]));
        Assert.Contains("--cap-mb", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Parse_cap_mb_overflow_is_an_overflow_exception() =>
        Assert.Throws<OverflowException>(() => Parse(["--force", "--cap-mb", "99999999999999999999"]));

    [Fact]
    public void Parse_cap_mb_needs_a_number() =>
        Assert.Throws<FormatException>(() => Parse(["--force", "--cap-mb", "lots"]));

    [Theory]
    [InlineData("2026-10-05T00:00:00Z", "2026-10-02")] // Monday: back over the weekend to Friday
    [InlineData("2026-10-04T23:59:59Z", "2026-10-02")] // Sunday
    [InlineData("2026-10-03T12:00:00Z", "2026-10-02")] // Saturday
    [InlineData("2026-10-06T00:00:00Z", "2026-10-05")] // Tuesday
    [InlineData("2026-10-10T00:30:00+02:00", "2026-10-08")] // Friday 22:30 UTC: the UTC date counts, not the offset's
    [InlineData("2026-11-10T15:00:00Z", "2026-11-09")] // Tuesday: Monday's close
    [InlineData("2026-11-27T12:00:00Z", "2026-11-25")] // Friday after Thanksgiving: back over the holiday (ADR-0033)
    [InlineData("2026-07-06T12:00:00Z", "2026-07-02")] // Monday: over the weekend and the observed 3 Jul holiday
    public void Default_as_of_is_the_last_business_day_before_the_injected_clock(string now, string expected)
    {
        var clock = new FixedClock(DateTimeOffset.Parse(now, System.Globalization.CultureInfo.InvariantCulture));
        Assert.Equal(DateOnly.Parse(expected, System.Globalization.CultureInfo.InvariantCulture), SeedOptions.Parse(["--if-changed"], clock).AsOf);
        Assert.Equal(DateOnly.Parse(expected, System.Globalization.CultureInfo.InvariantCulture), SeedOptions.DefaultAsOf(clock));
    }

    [Fact]
    public void An_explicit_as_of_wins_over_the_clock()
    {
        var o = Parse(["--if-changed", "--as-of", "2026-09-30"]);
        Assert.Equal(new DateOnly(2026, 9, 30), o.AsOf);
        // An explicit date also wins over the latest ingested as-of date (ADR-0030 D12, #545).
        Assert.False(o.AsOfDefaulted);
    }

    [Theory]
    [InlineData("2026-11-26")] // Thanksgiving
    [InlineData("2026-11-07")] // Saturday
    public void An_as_of_that_is_not_an_nyse_session_is_refused(string date)
    {
        var ex = Assert.Throws<ArgumentException>(() => Parse(["--force", "--as-of", date]));
        Assert.Contains("not an NYSE trading day", ex.Message, StringComparison.Ordinal);
    }

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
