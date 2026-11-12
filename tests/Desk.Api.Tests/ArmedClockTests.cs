namespace Desk.Api.Tests;

/// <summary>
/// <see cref="ArmedClock.TimerDueAsync"/> releases only for the timer the test waits on (#641): a pending one-shot
/// timer at that instant, each one claimed by a single wait. No database; the clock alone.
/// </summary>
public sealed class ArmedClockTests
{
    private static readonly DateTimeOffset Start = new(2026, 10, 6, 12, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Due = Start.AddSeconds(1);
    private static readonly TimeSpan OneSecond = TimeSpan.FromSeconds(1);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task<bool> ReleasedAsync(Task wait) =>
        await Task.WhenAny(wait, Task.Delay(TimeSpan.FromMilliseconds(200), Ct)) == wait;

    private static void Noop(object? _) { }

    [Fact]
    public async Task A_periodic_timer_at_the_same_instant_does_not_release_the_wait()
    {
        var clock = new ArmedClock(Start);
        using var periodic = new PeriodicTimer(OneSecond, clock); // a RetentionPurgeTimer-style tick, also due at Start + 1 s
        var wait = clock.TimerDueAsync(Due, Ct);
        Assert.False(await ReleasedAsync(wait));

        var delay = Task.Delay(OneSecond, clock, Ct); // the wait the test is after
        await wait;
        clock.Advance(OneSecond);
        await delay;
    }

    [Fact]
    public async Task A_timer_that_already_fired_at_that_instant_does_not_release_a_later_wait()
    {
        var clock = new ArmedClock(Start);
        var earlier = Task.Delay(OneSecond, clock, Ct);
        await clock.TimerDueAsync(Due, Ct); // claims it
        var fired = clock.CreateTimer(Noop, null, OneSecond, Timeout.InfiniteTimeSpan);
        clock.Advance(OneSecond);
        await earlier;

        // Both timers due at Start + 1 s have fired; neither is the one a new wait for that instant is after.
        Assert.False(await ReleasedAsync(clock.TimerDueAsync(Due, Ct)));
        fired.Dispose();
    }

    [Fact]
    public async Task A_disposed_or_moved_timer_does_not_release_the_wait()
    {
        var clock = new ArmedClock(Start);
        using (var cancelled = CancellationTokenSource.CreateLinkedTokenSource(Ct))
        {
            var abandoned = Task.Delay(OneSecond, clock, cancelled.Token);
            await cancelled.CancelAsync(); // disposes its timer
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => abandoned);
        }
        await using (clock.CreateTimer(Noop, null, OneSecond, Timeout.InfiniteTimeSpan)) { } // DisposeAsync
        using var moved = clock.CreateTimer(Noop, null, OneSecond, Timeout.InfiniteTimeSpan);
        Assert.True(moved.Change(TimeSpan.FromSeconds(2), Timeout.InfiniteTimeSpan));

        Assert.False(await ReleasedAsync(clock.TimerDueAsync(Due, Ct)));
        await clock.TimerDueAsync(Start.AddSeconds(2), Ct); // the moved timer counts at its new instant
    }

    [Fact]
    public async Task Each_pending_timer_releases_one_wait_and_a_second_timer_releases_the_next()
    {
        var clock = new ArmedClock(Start);
        using var first = clock.CreateTimer(Noop, null, OneSecond, Timeout.InfiniteTimeSpan);
        await clock.TimerDueAsync(Due, Ct); // created before the wait: released at once

        var next = clock.TimerDueAsync(Due, Ct);
        Assert.False(await ReleasedAsync(next)); // the first timer is already claimed

        using var second = clock.CreateTimer(Noop, null, OneSecond, Timeout.InfiniteTimeSpan);
        await next; // created after the wait: released on arm
    }

    [Fact]
    public async Task A_cancelled_wait_does_not_claim_a_later_timer()
    {
        var clock = new ArmedClock(Start);
        using (var cancelled = CancellationTokenSource.CreateLinkedTokenSource(Ct))
        {
            var dead = clock.TimerDueAsync(Due, cancelled.Token);
            await cancelled.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => dead);
        }

        // R655-1: the timer goes to _pending, so the next wait for that instant gets it, not the abandoned one.
        using var timer = clock.CreateTimer(Noop, null, OneSecond, Timeout.InfiniteTimeSpan);
        Assert.True(await ReleasedAsync(clock.TimerDueAsync(Due, Ct)));
    }

    [Fact]
    public async Task Change_after_dispose_does_not_arm_the_timer()
    {
        var clock = new ArmedClock(Start);
        var timer = clock.CreateTimer(Noop, null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        timer.Dispose();

        // R655-2: the inner timer refuses the change, so the wrapper must not count itself as pending either.
        Assert.False(timer.Change(OneSecond, Timeout.InfiniteTimeSpan));
        Assert.False(await ReleasedAsync(clock.TimerDueAsync(Due, Ct)));
    }

    [Fact]
    public async Task An_idle_timer_is_not_armed_until_changed()
    {
        var clock = new ArmedClock(Start);
        using var idle = clock.CreateTimer(Noop, null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        var wait = clock.TimerDueAsync(Due, Ct);
        Assert.False(await ReleasedAsync(wait));
        idle.Change(OneSecond, Timeout.InfiniteTimeSpan);
        await wait;
    }
}
