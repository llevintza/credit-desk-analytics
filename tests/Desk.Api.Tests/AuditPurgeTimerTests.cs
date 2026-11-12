using Desk.Api.AccessRequests;
using Desk.Api.Audit;
using Desk.Api.Retention;
using Desk.Data.App;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;

namespace Desk.Api.Tests;

/// <summary>
/// #193: the audit retention purge also runs on a timer, so idle periods drain old rows. Since #639 that timer is the
/// one idle purge timer, <see cref="RetentionPurgeTimer"/>, shared with the access-request purge. These tests need
/// no database; the backlog and idle-period tests are in <see cref="AuditRetentionTests"/> (Testcontainers).
/// </summary>
public sealed class AuditPurgeTimerTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>The timer with today's two slots in the app's order: audit, then access requests.</summary>
    internal static RetentionPurgeTimer Timer(IServiceProvider services, AuditRetention retention, TimeProvider time,
        ILogger<RetentionPurgeTimer> logger, string? checkMinutes = null) =>
        Timer(services, [retention, AccessRequestRetentionTests.Retention(time)], time, logger, checkMinutes);

    /// <summary>The timer on any slot list, as the app's DI builds it.</summary>
    internal static RetentionPurgeTimer Timer(IServiceProvider services, IEnumerable<IRetentionSlot> slots, TimeProvider time,
        ILogger<RetentionPurgeTimer> logger, string? checkMinutes = null, RetentionNudge? nudge = null) => new(services,
        new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { [RetentionPurgeTimer.CheckConfigKey] = checkMinutes }).Build(),
        slots, nudge ?? new RetentionNudge(), time, logger);

    /// <summary>A pooled factory pointed at a closed port: every query fails fast.</summary>
    private static ServiceProvider DeadDatabase()
    {
        var services = new ServiceCollection();
        services.AddPooledDbContextFactory<AppDbContext>(o => o.UseNpgsql("Host=127.0.0.1;Port=1;Database=none;Username=none;Timeout=1"));
        return services.BuildServiceProvider();
    }

    [Theory]
    [InlineData(null, 60, false)]
    [InlineData("", 60, false)]
    [InlineData("0", 60, true)]
    [InlineData("-5", 60, true)]
    [InlineData("hourly", 60, true)]
    [InlineData("1441", 60, true)]
    [InlineData("1", 1, false)]
    [InlineData("15", 15, false)]
    [InlineData("1440", 1440, false)]
    public void The_check_interval_defaults_to_60_minutes_and_ignores_junk(string? value, int expectedMinutes, bool warned)
    {
        var logger = new CapturingLogger();
        using var timer = Timer(new ServiceCollection().BuildServiceProvider(), AuditTests.Retention(), TimeProvider.System, logger, value);

        Assert.Equal(TimeSpan.FromMinutes(expectedMinutes), timer.CheckEvery);
        Assert.Equal(warned, logger.Lines.Any(l => l.Level == LogLevel.Warning && l.Text.Contains(RetentionPurgeTimer.CheckConfigKey)));
    }

    [Fact]
    public async Task A_failed_purge_is_retried_at_the_next_tick_at_most_twice_then_the_next_day()
    {
        await using var sp = DeadDatabase();
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 10, 8, 12, 0, 0, TimeSpan.Zero));
        var logger = new CapturingLogger();
        using var timer = Timer(sp, AuditTests.Retention(time: time), time, logger);

        await timer.StartAsync(Ct);
        Assert.Empty(logger.Lines); // nothing at start: a cold start never touches the database

        // The first tick is due and the database is down; the next two ticks retry it (MaxQuickRetries = 2).
        for (var attempt = 1; attempt <= 1 + RetentionPurgeTimer.MaxQuickRetries; attempt++)
        {
            await TickAsync(timer, time);
            Assert.Equal(attempt, logger.Failures);
        }

        // The third failure keeps the 24 h slot: the next 23 hourly checks don't try again.
        for (var h = 1; h < 24; h++) await TickAsync(timer, time);
        Assert.Equal(3, logger.Failures);

        await TickAsync(timer, time); // 24 h after the third failure: the daily retry
        Assert.Equal(4, logger.Failures);

        await timer.StopAsync(Ct);
        Assert.True(timer.ExecuteTask!.IsCompletedSuccessfully); // the failures never escaped to the host
        Assert.All(logger.Lines, l => Assert.Equal(LogLevel.Warning, l.Level));
    }

    /// <summary>Advances one check interval and waits until the timer has run that check.</summary>
    internal static async Task TickAsync(RetentionPurgeTimer timer, FakeTimeProvider time)
    {
        var checks = timer.Checks;
        time.Advance(timer.CheckEvery);
        await WaitForAsync(() => timer.Checks == checks + 1);
    }

    [Fact]
    public async Task A_cancelled_check_is_quiet()
    {
        await using var sp = DeadDatabase();
        var logger = new CapturingLogger();
        using var timer = Timer(sp, AuditTests.Retention(), TimeProvider.System, logger);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => timer.CheckAsync(new CancellationToken(canceled: true)));
        Assert.Empty(logger.Lines);
    }

    [Fact]
    public async Task Disposing_the_service_ends_the_timer_loop_cleanly()
    {
        var logger = new CapturingLogger();
        var time = new FakeTimeProvider();
        // No database registered: a tick fails and is logged, which shows the loop is running.
        var timer = Timer(new ServiceCollection().BuildServiceProvider(), AuditTests.Retention(time: time), time, logger);

        await timer.StartAsync(Ct);
        time.Advance(timer.CheckEvery);
        await WaitForAsync(() => logger.Failures == 1, logger);
        timer.Dispose(); // the host disposes the service: the loop ends instead of waiting for another tick
        await timer.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(10), Ct);

        Assert.True(timer.ExecuteTask.IsCompletedSuccessfully);
        Assert.Equal(1, logger.Failures);
    }

    internal static async Task WaitForAsync(Func<bool> condition, object? state = null)
    {
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (!condition() && DateTime.UtcNow < deadline) await Task.Delay(20, Ct);
        Assert.True(condition(), $"timed out: {state}");
    }

    internal sealed class CapturingLogger : ILogger<RetentionPurgeTimer>
    {
        public override string ToString() { lock (Lines) return string.Join(" | ", Lines); }

        public List<(LogLevel Level, string Text)> Lines { get; } = [];

        /// <summary>Audit purge failures, and checks that failed before either purge started.</summary>
        public int Failures
        {
            get { lock (Lines) return Lines.Count(l => l.Text.StartsWith("Audit retention purge failed") || l.Text.StartsWith("Retention purge failed")); }
        }

        public List<(LogLevel Level, string Text)> Audit
        {
            get { lock (Lines) return [.. Lines.Where(l => l.Text.Contains("audit entries"))]; }
        }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lock (Lines) Lines.Add((logLevel, formatter(state, exception)));
        }
    }
}
