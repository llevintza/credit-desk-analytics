using Npgsql;

namespace Desk.Seeder.Tests;

/// <summary>Unit tests for the reseed peak estimate and the disk-full message (#109).</summary>
public sealed class SeedPeakTests
{
    const long Mb = 1024 * 1024;

    [Fact]
    public void A_full_scale_1_reseed_is_over_the_default_cap()
    {
        // Measured: a committed scale-1.0 book is ~271 MB and a --force peaked at 533.8 MB (README §5.4); the default
        // 22-session daily history adds 60 MB of new data (#629): 271 + 274 + 60.
        var peak = SeedRunner.PeakEstimateMegabytes(271 * Mb, 1.0m);
        Assert.Equal(605, peak);
        Assert.True(peak > SeedOptions.DefaultCapMegabytes);
    }

    [Fact]
    public void A_first_seed_into_an_empty_database_fits_the_default_cap() =>
        Assert.True(SeedRunner.PeakEstimateMegabytes(8 * Mb, 1.0m) <= SeedOptions.DefaultCapMegabytes);

    [Fact]
    public void Peak_scales_the_new_data_half() =>
        Assert.Equal(10 + 34, SeedRunner.PeakEstimateMegabytes(10 * Mb, 0.1m)); // 33.4 MiB of new data rounds up

    [Fact]
    public void Peak_rounds_up_to_the_next_MiB()
    {
        // R217-07: floor division under-stated a fail-closed guard by up to 1 MiB.
        Assert.Equal(2, SeedRunner.PeakEstimateMegabytes(Mb + 1, 0.001m)); // 1 MiB + 1 B + ~0.33 MiB
        Assert.Equal(1, SeedRunner.PeakEstimateMegabytes(Mb - 400_000, 0.001m)); // 0.62 MiB + ~0.33 MiB: still within 1 MiB
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(5, 25)]
    [InlineData(22, 60)]
    [InlineData(23, 63)]
    [InlineData(24, 65)]
    [InlineData(42, 139)]
    public void History_size_is_the_measured_value_at_each_measured_window(int sessions, double mb) =>
        Assert.Equal(mb, SeedRunner.HistoryMegabytesAtScale1(sessions), 6);

    [Fact]
    public void History_size_interpolates_between_and_extrapolates_above_the_measured_windows()
    {
        Assert.Equal(5.0, SeedRunner.HistoryMegabytesAtScale1(1), 6);
        Assert.Equal(25 + 35.0 * 12 / 17, SeedRunner.HistoryMegabytesAtScale1(17), 6);
        Assert.Equal(139 + 4.2 * 18, SeedRunner.HistoryMegabytesAtScale1(60), 6);
        for (var n = 1; n <= 260; n++)
            Assert.True(SeedRunner.HistoryMegabytesAtScale1(n) > SeedRunner.HistoryMegabytesAtScale1(n - 1), $"not increasing at {n}");
        Assert.Throws<ArgumentOutOfRangeException>(() => SeedRunner.HistoryMegabytesAtScale1(-1));
    }

    [Fact]
    public void The_default_window_keeps_the_next_production_reseed_under_the_700_MB_cap()
    {
        // #629 measured a scale-1.0 book with the default window at 343 MB. The next reseed of it must stay ≤ 700 MB, and
        // with Neon's ~270 MB of change history under 1 GB (1024 MiB).
        var peak = SeedRunner.PeakEstimateMegabytes(343 * Mb, 1.0m);
        Assert.Equal(677, peak);
        Assert.True(peak <= 700);
        Assert.True(peak + 270 < 1024);
        // Two months (42 sessions, 422 MB) would not fit.
        Assert.True(SeedRunner.PeakEstimateMegabytes(422 * Mb, 1.0m, 42) > 700);
        // The window is part of the estimate: no history is the old book-only estimate.
        Assert.Equal(271 + 274, SeedRunner.PeakEstimateMegabytes(271 * Mb, 1.0m, 0));
    }

    [Fact]
    public void Production_after_the_window_warns_about_the_next_reseed_just_under_the_cap()
    {
        // #640, measured on production after #666: DB_SIZE_MB=342 (floored) and SEED_PEAK_EST_MB=677 against a 700 MB cap.
        var peak = SeedRunner.PeakEstimateMegabytes(342 * Mb + Mb / 2, 1.0m);
        Assert.Equal(677, peak);
        var warning = SeedRunner.HeadroomWarning(peak, 700, "the next reseed");
        Assert.NotNull(warning);
        Assert.StartsWith("::warning::", warning, StringComparison.Ordinal);
        Assert.Contains("the next reseed peaks at about 677 MB, 23 MB under the 700 MB cap", warning, StringComparison.Ordinal);
        Assert.Contains("--history-sessions", warning, StringComparison.Ordinal);
        Assert.Contains("--cap-mb", warning, StringComparison.Ordinal);
        // A-672-1: raising the cap has a ceiling on Neon Free, so the warning names it.
        Assert.Contains("at most ~750 MB on Neon Free", warning, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(665, 700, true)]  // exactly 95%: the edge warns
    [InlineData(664, 700, false)] // just under 95%
    [InlineData(700, 700, true)]  // at the cap, still allowed
    [InlineData(605, 700, false)] // well under: 86%
    [InlineData(44, 700, false)]  // a small local book
    [InlineData(0, 700, false)]
    public void Headroom_warning_starts_at_95_percent_of_the_cap(long peak, long cap, bool warns) =>
        Assert.Equal(warns, SeedRunner.HeadroomWarning(peak, cap, "this reseed") is not null);

    [Fact]
    public void Headroom_warning_over_the_cap_says_the_reseed_would_be_refused()
    {
        var warning = SeedRunner.HeadroomWarning(720, 700, "the next reseed");
        Assert.Contains("over the 700 MB cap by 20 MB, so it would be refused", warning, StringComparison.Ordinal);
    }

    [Fact]
    public void Disk_full_maps_to_an_actionable_message()
    {
        var msg = SeedRunner.DescribeError(new PostgresException("could not extend file", "ERROR", "ERROR", "53100"));
        Assert.Contains("ran out of disk space", msg, StringComparison.Ordinal);
        Assert.Contains("53100", msg, StringComparison.Ordinal);
        Assert.Contains("SEED_PEAK_EST_MB", msg, StringComparison.Ordinal);
        Assert.Contains("rolled back", msg, StringComparison.Ordinal);
    }

    [Fact]
    public void Disk_full_is_found_behind_a_wrapper()
    {
        var wrapped = new InvalidOperationException("load failed", new PostgresException("no space", "ERROR", "ERROR", "53100"));
        Assert.Contains("ran out of disk space", SeedRunner.DescribeError(wrapped), StringComparison.Ordinal);
    }

    [Fact]
    public void Other_postgres_errors_keep_the_generic_message()
    {
        var msg = SeedRunner.DescribeError(new PostgresException("duplicate key", "ERROR", "ERROR", "23505"));
        Assert.Equal("ERROR: PostgresException: 23505: duplicate key", msg);
    }

    [Fact]
    public void Non_database_errors_keep_the_generic_message() =>
        Assert.Equal("ERROR: TimeoutException: slow", SeedRunner.DescribeError(new TimeoutException("slow")));
}
