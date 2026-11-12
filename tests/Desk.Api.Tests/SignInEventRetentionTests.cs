using Desk.Api.Analytics;
using Desk.Api.Audit;
using Desk.Api.Retention;
using Desk.Data.App;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace Desk.Api.Tests;

/// <summary>
/// ADR-0034 §5 (#648): <c>app.sign_in_event</c> keeps 90 days and at most <c>SIGNIN_EVENT_MAX_ROWS</c> rows; the writer
/// purges once a day or after 2,000 written events, and the shared idle timer force-claims it in the same wake.
/// On the shared database: the rows here are far older than any other test's (which sit at the fixture's clock), and
/// every assertion counts only this test's rows, except the cap, which is checked against the whole table.
/// </summary>
[Collection(ApiCollection.Name)]
public sealed class SignInEventRetentionTests(PostgresApiFactory api)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static SignInEventRetention Retention(TimeProvider time, params (string Key, string? Value)[] settings) =>
        new(AnalyticsUnitTests.Config(settings), time, NullLogger<SignInEventRetention>.Instance);

    private static SignInEvent Event(DateTimeOffset at, long subject) =>
        new() { At = at, SubjectKey = subject, AddressKey = 1, Outcome = SignInOutcome.WrongPassword, Known = true, UaFamily = "Other/Other" };

    private async Task InsertAsync(IEnumerable<SignInEvent> rows)
    {
        await using var db = api.NewContext();
        db.SignInEvents.AddRange(rows);
        await db.SaveChangesAsync(Ct);
    }

    private async Task<int> CountAsync(long subject)
    {
        await using var db = api.NewContext();
        return await db.SignInEvents.CountAsync(e => e.SubjectKey == subject, Ct);
    }

    [Theory]
    [InlineData(null, null, 90, 20_000)]
    [InlineData("30", "5000", 30, 5_000)]
    [InlineData("0", "999", 90, 20_000)]
    [InlineData("366", "40001", 90, 20_000)]
    [InlineData("ninety", "-1", 90, 20_000)]
    public void Settings_outside_their_range_keep_the_defaults(string? days, string? max, int expectedDays, int expectedMax)
    {
        var r = Retention(TimeProvider.System, (SignInEventRetention.DaysConfigKey, days), (SignInEventRetention.MaxRowsConfigKey, max));
        Assert.Equal(TimeSpan.FromDays(expectedDays), r.Window);
        Assert.Equal(expectedMax, r.MaxRows);
    }

    [Fact]
    public async Task Rows_past_the_window_go_in_batches_and_newer_rows_stay()
    {
        var subject = Random.Shared.NextInt64();
        var now = PostgresApiFactory.Start.AddYears(-3); // far before every other test's rows
        await InsertAsync(Enumerable.Range(0, 25).Select(i => Event(now.AddDays(-91).AddMinutes(-i), subject)));
        await InsertAsync(Enumerable.Range(0, 5).Select(i => Event(now.AddDays(-89), subject)));

        var r = new SignInEventRetention(AnalyticsUnitTests.Config(), new FakeTimeProvider(now), NullLogger<SignInEventRetention>.Instance) { BatchSize = 10 };
        await using var db = api.NewContext();
        Assert.Equal(25, await r.PurgeAfterWriteAsync(db, Ct)); // the first call after start is due
        Assert.Equal(5, await CountAsync(subject));
        Assert.Null(await r.PurgeAfterWriteAsync(db, Ct)); // then not for 24 h
    }

    [Fact]
    public async Task Above_the_cap_the_oldest_rows_by_id_go()
    {
        // At the lowest cap (1,000) with more than that in the table: the oldest rows by id go, whoever wrote them, in
        // batches; this test's newest 1,000 stay.
        var subject = Random.Shared.NextInt64();
        await InsertAsync(Enumerable.Range(0, SignInEventRetention.MinMaxRows + 10).Select(_ => Event(PostgresApiFactory.Start, subject)));
        await using var db = api.NewContext();
        var total = await db.SignInEvents.CountAsync(Ct);
        var newest = await db.SignInEvents.Where(e => e.SubjectKey == subject).OrderByDescending(e => e.Id).Take(SignInEventRetention.MinMaxRows)
            .Select(e => e.Id).ToListAsync(Ct);

        var r = new SignInEventRetention(AnalyticsUnitTests.Config((SignInEventRetention.MaxRowsConfigKey, "1000")),
            new FakeTimeProvider(PostgresApiFactory.Start), NullLogger<SignInEventRetention>.Instance) { BatchSize = 4 };
        // The purge's count includes the access alerts that share the slot: those other tests left behind past the window
        // (AccessAlertEvaluatorTests writes at two years back) go too, so a run order that puts them first adds them.
        var cutoff = PostgresApiFactory.Start - r.Window;
        var staleAlerts = await db.AccessAlerts.CountAsync(a => a.LastAt < cutoff, Ct);
        Assert.True(await db.AccessAlerts.CountAsync(Ct) - staleAlerts <= r.AlertMaxRows); // so the alert trim deletes nothing more
        Assert.Equal(total - SignInEventRetention.MinMaxRows + staleAlerts, await r.PurgeAfterWriteAsync(db, Ct));

        Assert.Equal(SignInEventRetention.MinMaxRows, await db.SignInEvents.CountAsync(Ct));
        Assert.Equal(SignInEventRetention.MinMaxRows, await db.SignInEvents.CountAsync(e => newest.Contains(e.Id), Ct));
    }

    [Fact]
    public async Task The_writer_purges_early_after_2000_written_events()
    {
        var time = new FakeTimeProvider(PostgresApiFactory.Start.AddYears(-3));
        var r = Retention(time);
        await using var db = api.NewContext();
        Assert.NotNull(await r.PurgeAfterWriteAsync(db, Ct)); // the first purge after start
        Assert.Equal(0, r.WrittenSincePurge);

        r.Written(SignInEventRetention.EarlyPurgeAfterWrites - 1);
        Assert.Null(await r.PurgeAfterWriteAsync(db, Ct)); // not due, and 1,999 writes are not enough
        Assert.False(r.IsDue);
        r.Written(1);
        Assert.NotNull(await r.PurgeAfterWriteAsync(db, Ct)); // 2,000: early
        Assert.Equal(0, r.WrittenSincePurge);
    }

    [Fact]
    public async Task The_audit_writer_saves_sign_in_events_and_counts_them_toward_the_early_purge()
    {
        var subject = Random.Shared.NextInt64();
        var time = new FakeTimeProvider(PostgresApiFactory.Start.AddYears(-3));
        var signIns = Retention(time);
        await using (var db = api.NewContext())
            Assert.NotNull(await signIns.PurgeAfterWriteAsync(db, Ct)); // spend the first, always-due purge

        var services = new ServiceCollection();
        services.AddDbContextFactory<AppDbContext>(o => o.UseNpgsql(api.ConnectionString));
        await using var sp = services.BuildServiceProvider();
        var writer = new AuditWriter(new AuditQueue(), sp, AnalyticsUnitTests.Config(), new AuditRetention(AnalyticsUnitTests.Config(), time, NullLogger<AuditRetention>.Instance),
            NullLogger<AuditWriter>.Instance, signIns, AuditTests.Alerts());

        await writer.WriteAsync([], [.. Enumerable.Range(0, 3).Select(_ => Event(PostgresApiFactory.Start, subject))], Ct);
        Assert.Equal(3, await CountAsync(subject));
        Assert.Equal(3, signIns.WrittenSincePurge);
    }

    [Fact]
    public async Task The_idle_timer_force_claims_the_slot_and_a_slot_in_flight_is_skipped()
    {
        var time = new FakeTimeProvider(PostgresApiFactory.Start.AddYears(-3));
        var r = Retention(time);
        IRetentionSlot slot = r;
        Assert.Equal("Sign-in event", slot.Name);
        Assert.True(slot.IsDue);
        await using var db = api.NewContext();
        var logger = new ListLogger<SignInEventRetention>();
        Assert.True(await slot.PurgeOnTimerAsync(db, releaseOnFailure: true, logger, Ct));
        Assert.False(slot.IsDue);
        Assert.True(await slot.PurgeOnTimerAsync(db, releaseOnFailure: true, logger, Ct)); // forced: not due, still runs
        Assert.Equal(2, logger.Lines.Count);
    }

    [Fact]
    public async Task The_timer_skips_the_slot_while_a_purge_of_it_is_in_flight()
    {
        var r = Retention(new FakeTimeProvider(PostgresApiFactory.Start));
        await using var db = api.NewContext();
        await using var gate = new BlockingDelete();
        await using var blocked = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(api.ConnectionString).AddInterceptors(gate).Options);
        var running = r.PurgeAfterWriteAsync(blocked, Ct); // the writer's purge, held at its first DELETE
        await gate.Reached.Task.WaitAsync(TimeSpan.FromSeconds(20), Ct);
        Assert.False(await ((IRetentionSlot)r).PurgeOnTimerAsync(db, releaseOnFailure: true, NullLogger<SignInEventRetention>.Instance, Ct));
        gate.Release.TrySetResult();
        Assert.NotNull(await running);
    }

    [Fact]
    public async Task A_failed_purge_after_a_write_is_logged_and_the_events_stay_saved()
    {
        var subject = Random.Shared.NextInt64();
        var time = new FakeTimeProvider(PostgresApiFactory.Start);
        var services = new ServiceCollection();
        services.AddDbContextFactory<AppDbContext>(o => o.UseNpgsql(api.ConnectionString).AddInterceptors(new FailingDelete()));
        await using var sp = services.BuildServiceProvider();
        var logger = new ListLogger<AuditWriter>();
        var writer = new AuditWriter(new AuditQueue(), sp, AnalyticsUnitTests.Config(), new AuditRetention(AnalyticsUnitTests.Config(), time, NullLogger<AuditRetention>.Instance),
            logger, Retention(time), AuditTests.Alerts());

        await writer.WriteAsync([], [Event(PostgresApiFactory.Start, subject)], Ct);
        Assert.Equal(1, await CountAsync(subject));
        Assert.Contains(logger.Lines, l => l.Text.StartsWith("Sign-in event retention purge failed", StringComparison.Ordinal));
    }

    /// <summary>Fails every DELETE on app.sign_in_event: the purge, never the insert.</summary>
    private sealed class FailingDelete : Microsoft.EntityFrameworkCore.Diagnostics.DbCommandInterceptor
    {
        public override ValueTask<Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int>> NonQueryExecutingAsync(
            System.Data.Common.DbCommand command, Microsoft.EntityFrameworkCore.Diagnostics.CommandEventData eventData,
            Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int> result, CancellationToken ct = default) =>
            command.CommandText.Contains("DELETE FROM app.sign_in_event", StringComparison.Ordinal)
                ? throw new InvalidOperationException("delete refused")
                : base.NonQueryExecutingAsync(command, eventData, result, ct);
    }

    /// <summary>Holds the first DELETE on app.sign_in_event until <see cref="Release"/> is set.</summary>
    private sealed class BlockingDelete : Microsoft.EntityFrameworkCore.Diagnostics.DbCommandInterceptor, IAsyncDisposable
    {
        public TaskCompletionSource Reached { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async ValueTask<Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int>> NonQueryExecutingAsync(
            System.Data.Common.DbCommand command, Microsoft.EntityFrameworkCore.Diagnostics.CommandEventData eventData,
            Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int> result, CancellationToken ct = default)
        {
            if (command.CommandText.Contains("DELETE FROM app.sign_in_event", StringComparison.Ordinal))
            {
                Reached.TrySetResult();
                await Release.Task.WaitAsync(ct);
            }
            return result;
        }

        public ValueTask DisposeAsync()
        {
            Release.TrySetResult();
            return ValueTask.CompletedTask;
        }
    }

    [Fact]
    public async Task A_failed_timer_purge_gives_the_slot_and_the_write_count_back()
    {
        var time = new FakeTimeProvider(PostgresApiFactory.Start);
        var r = Retention(time);
        r.Written(42);
        await using var dead = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
            .UseNpgsql("Host=127.0.0.1;Port=1;Database=none;Username=none;Timeout=1").Options);
        await Assert.ThrowsAnyAsync<Exception>(() => ((IRetentionSlot)r).PurgeOnTimerAsync(dead, releaseOnFailure: true, NullLogger<SignInEventRetention>.Instance, Ct));
        Assert.True(r.IsDue);
        Assert.Equal(42, r.WrittenSincePurge);
    }
}
