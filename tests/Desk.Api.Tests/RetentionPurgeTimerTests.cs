using System.Data.Common;
using Desk.Api.AccessRequests;
using Desk.Api.Audit;
using Desk.Api.Retention;
using Desk.Data.App;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;

namespace Desk.Api.Tests;

/// <summary>
/// #654: the neutral <see cref="RetentionPurgeTimer"/> takes any list of <see cref="IRetentionSlot"/>s (so #648's third
/// slot is one registration), keeps #639's one idle wake a day for all of them, and R652-1's in-flight guard
/// (<see cref="RetentionClaim"/>) stops a forced claim from starting a second purge of a kind already running. No
/// database: the slots here are fakes, and the real purges run against a closed port.
/// </summary>
public sealed class RetentionPurgeTimerTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static readonly DateTimeOffset Start = new(2026, 11, 11, 12, 0, 0, TimeSpan.Zero);
    private const string DeadConnection = "Host=127.0.0.1;Port=1;Database=none;Username=none;Timeout=1";

    /// <summary>A slot on a real <see cref="RetentionClaim"/> whose purge only records the context it was given.</summary>
    private sealed class FakeSlot(string name, TimeProvider time, bool fail = false) : IRetentionSlot
    {
        public RetentionClaim Claim { get; } = new(time, TimeSpan.FromHours(24));
        public List<AppDbContext> Runs { get; } = [];
        public string Name => name;
        public bool IsDue => Claim.IsDue;

        public Task<bool> PurgeOnTimerAsync(AppDbContext db, bool releaseOnFailure, ILogger logger, CancellationToken ct)
        {
            if (Claim.TryClaim(force: true) is not { } lease) return Task.FromResult(false);
            using (lease)
            {
                Runs.Add(db);
                if (fail)
                {
                    if (releaseOnFailure) lease.Release();
                    throw new InvalidOperationException($"{name} broke");
                }
                logger.LogInformation("Purged {Name} (timer).", name);
                return Task.FromResult(true);
            }
        }
    }

    /// <summary>A context factory on a closed port that counts the contexts it creates: one per database wake.</summary>
    private sealed class CountingFactory : IDbContextFactory<AppDbContext>
    {
        private int _created;
        public int Created => Volatile.Read(ref _created);

        public AppDbContext CreateDbContext()
        {
            Interlocked.Increment(ref _created);
            return new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(DeadConnection).Options);
        }
    }

    private static ServiceProvider Services(CountingFactory factory)
    {
        var services = new ServiceCollection();
        services.AddSingleton<IDbContextFactory<AppDbContext>>(factory);
        return services.BuildServiceProvider();
    }

    [Fact]
    public async Task A_check_with_no_slot_due_creates_no_context_and_a_due_slot_runs_every_slot_on_one_context()
    {
        var time = new FakeTimeProvider(Start);
        FakeSlot a = new("A", time), b = new("B", time), c = new("C", time);
        var factory = new CountingFactory();
        await using var sp = Services(factory);
        var logger = new AuditPurgeTimerTests.CapturingLogger();
        using var timer = AuditPurgeTimerTests.Timer(sp, [a, b, c], time, logger);

        await timer.CheckAsync(Ct); // all three due at first
        Assert.Equal(1, factory.Created);
        Assert.Equal(["Purged A (timer).", "Purged B (timer).", "Purged C (timer)."], logger.Lines.Select(l => l.Text));
        Assert.Same(a.Runs[0], c.Runs[0]); // one context for the whole wake

        time.Advance(TimeSpan.FromHours(23));
        await timer.CheckAsync(Ct); // none due: clock reads only
        Assert.Equal(1, factory.Created);
        Assert.Equal(2, timer.Checks);
    }

    [Fact]
    public async Task Three_slots_share_one_wake_a_day_even_when_a_write_claimed_one_slot_an_hour_early()
    {
        // #654, R652-3: the shape #648 needs. Slot C is used by an on-write purge at hour 0; A and B are first due at
        // the hour-1 check. Independent slots would wake an idle database at hours 1, 24 (C), 25 (A, B), 48, 49, ...;
        // the one timer force-claims C with A and B at hour 1, so every day has one wake.
        var time = new FakeTimeProvider(Start);
        FakeSlot a = new("A", time), b = new("B", time), c = new("C", time);
        c.Claim.TryClaim(force: false)!.Dispose(); // the write, at hour 0
        var factory = new CountingFactory();
        await using var sp = Services(factory);
        var logger = new AuditPurgeTimerTests.CapturingLogger();
        using var timer = AuditPurgeTimerTests.Timer(sp, [a, b, c], time, logger);
        await timer.StartAsync(Ct);

        var wakes = new List<int>();
        for (var hour = 1; hour <= 49; hour++)
        {
            var created = factory.Created;
            await AuditPurgeTimerTests.TickAsync(timer, time);
            if (factory.Created > created) wakes.Add(hour);
        }
        await timer.StopAsync(Ct);

        Assert.Equal([1, 25, 49], wakes);
        Assert.All(new[] { a, b, c }, s => Assert.Equal(3, s.Runs.Count));
    }

    [Fact]
    public async Task One_failing_slot_counts_its_own_failures_and_never_stops_the_others()
    {
        var time = new FakeTimeProvider(Start);
        FakeSlot a = new("A", time, fail: true), b = new("B", time);
        await using var sp = Services(new CountingFactory());
        var logger = new AuditPurgeTimerTests.CapturingLogger();
        using var timer = AuditPurgeTimerTests.Timer(sp, [a, b], time, logger);

        await timer.CheckAsync(Ct);
        await timer.CheckAsync(Ct); // A released its slot (a quick retry); B's is used, but it's force-claimed with A

        Assert.Equal(["A retention purge failed (1 in a row); retrying at the next check, or after 24 h once 2 quick retries are used.",
            "Purged B (timer).",
            "A retention purge failed (2 in a row); retrying at the next check, or after 24 h once 2 quick retries are used.",
            "Purged B (timer)."], logger.Lines.Select(l => l.Text));
    }

    [Fact]
    public async Task A_slot_with_a_purge_in_flight_is_skipped_by_the_timer_without_a_warning()
    {
        var time = new FakeTimeProvider(Start);
        FakeSlot a = new("A", time), b = new("B", time);
        await using var sp = Services(new CountingFactory());
        var logger = new AuditPurgeTimerTests.CapturingLogger();
        using var timer = AuditPurgeTimerTests.Timer(sp, [a, b], time, logger);

        using (a.Claim.TryClaim(force: false)) // an on-write purge of A is running
        {
            Assert.True(a.Claim.InFlight);
            await timer.CheckAsync(Ct); // B is due: the wake runs, but A's forced claim is refused
        }

        Assert.Empty(a.Runs);
        Assert.Single(b.Runs);
        Assert.Equal(["Purged B (timer)."], logger.Lines.Select(l => l.Text));
        Assert.False(a.Claim.InFlight);
    }

    [Fact]
    public void A_forced_claim_is_refused_while_a_purge_is_in_flight_so_the_first_purge_can_still_release()
    {
        // R652-1: before #654, the forced claim moved the ticks under the running purge, and that purge's Release
        // compare-and-swap then no longer matched.
        var time = new FakeTimeProvider(Start);
        var claim = new RetentionClaim(time, TimeSpan.FromHours(24));

        var first = claim.TryClaim(force: false);
        Assert.NotNull(first);
        Assert.False(claim.IsDue);
        time.Advance(TimeSpan.FromMinutes(5));
        Assert.Null(claim.TryClaim(force: true));
        Assert.Null(claim.TryClaim(force: false));

        first.Release(); // the first purge fails and gives its slot back
        Assert.True(claim.IsDue);
        first.Dispose();
        first.Dispose(); // idempotent: a second dispose can't end someone else's purge
        Assert.False(claim.InFlight);

        using var second = claim.TryClaim(force: false);
        Assert.NotNull(second);
        Assert.True(claim.InFlight);
        Assert.Null(claim.TryClaim(force: true));
    }

    [Fact]
    public void A_claim_that_is_not_due_leaves_nothing_in_flight()
    {
        var time = new FakeTimeProvider(Start);
        var claim = new RetentionClaim(time, TimeSpan.FromHours(24));
        claim.TryClaim(force: false)!.Dispose();

        Assert.Null(claim.TryClaim(force: false)); // used for the next 24 h
        Assert.False(claim.InFlight);
        using var forced = claim.TryClaim(force: true); // the timer's forced claim still works
        Assert.NotNull(forced);
    }

    [Fact]
    public async Task A_claim_that_is_neither_forced_nor_due_never_blocks_a_forced_one()
    {
        // R662-1 / A-662-1: the audit writer asks (not forced) after every batch. Before the early return, that ask took
        // the in-flight flag for a moment, and a forced claim by the idle timer in that moment got null and skipped the
        // slot for the wake. Now a not-due ask never touches the flag, so every forced claim here wins.
        var time = new FakeTimeProvider(Start);
        var claim = new RetentionClaim(time, TimeSpan.FromHours(24));
        claim.TryClaim(force: false)!.Dispose(); // claimed: not due for 24 h

        using var stop = new CancellationTokenSource();
        var askers = Enumerable.Range(0, 3).Select(_ => Task.Run(() =>
        {
            var granted = 0;
            while (!stop.IsCancellationRequested)
                if (claim.TryClaim(force: false) is { } lease) { granted++; lease.Dispose(); }
            return granted;
        }, Ct)).ToArray();

        var refused = 0;
        for (var i = 0; i < 20_000; i++)
        {
            if (claim.TryClaim(force: true) is { } lease) lease.Dispose();
            else refused++;
        }
        await stop.CancelAsync();
        var asked = await Task.WhenAll(askers);

        Assert.Equal(0, refused);
        Assert.All(asked, granted => Assert.Equal(0, granted)); // never due, so never granted
        Assert.False(claim.InFlight);
    }

    /// <summary>Holds every connection open attempt until <see cref="Open"/> is set; the open then fails (closed port).</summary>
    private sealed class GateInterceptor : DbConnectionInterceptor
    {
        private int _opening;
        public int Opening => Volatile.Read(ref _opening);
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Open { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async ValueTask<InterceptionResult> ConnectionOpeningAsync(DbConnection connection, ConnectionEventData eventData,
            InterceptionResult result, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _opening);
            Entered.TrySetResult();
            await Open.Task.WaitAsync(cancellationToken);
            return result;
        }
    }

    private static AppDbContext Gated(GateInterceptor gate) =>
        new(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(DeadConnection).AddInterceptors(gate).Options);

    public static TheoryData<string> Kinds => ["audit", "access requests"];

    [Theory]
    [MemberData(nameof(Kinds))]
    public async Task The_timer_never_starts_a_second_purge_of_a_kind_already_in_flight_and_the_first_can_still_release(string kind)
    {
        var time = new FakeTimeProvider(Start);
        AuditRetention audit = AuditTests.Retention(time: time);
        AccessRequestRetention requests = AccessRequestRetentionTests.Retention(time);
        IRetentionSlot slot = kind == "audit" ? audit : requests;
        Func<bool> inFlight = kind == "audit" ? () => audit.InFlight : () => requests.InFlight;
        var gate = new GateInterceptor();

        // An on-write purge (budgeted, releasing on failure, as the timer's quick retries do) is stuck opening its connection.
        await using var firstDb = Gated(gate);
        Task first = kind == "audit"
            ? audit.PurgeIfDueAsync(firstDb, AuditRetention.PurgeBudget, releaseOnFailure: true, Ct)
            : requests.PurgeIfDueAsync(firstDb, AccessRequestRetention.PurgeBudget, releaseOnFailure: true, Ct);
        await gate.Entered.Task.WaitAsync(TimeSpan.FromSeconds(30), Ct);
        Assert.True(inFlight());

        // The timer's forced claim of the same kind, a minute later: refused, and it never reaches the database.
        time.Advance(TimeSpan.FromMinutes(1));
        await using (var timerDb = Gated(gate))
            Assert.False(await slot.PurgeOnTimerAsync(timerDb, releaseOnFailure: true, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance, Ct));
        Assert.Equal(1, gate.Opening);

        // The first purge fails; its Release still matches, so the slot is due again for a quick retry.
        gate.Open.SetResult();
        await Assert.ThrowsAnyAsync<Exception>(() => first);
        Assert.False(inFlight());
        Assert.True(slot.IsDue);
    }
}
