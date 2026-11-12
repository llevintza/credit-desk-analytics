namespace Desk.Api.Retention;

/// <summary>
/// The in-memory 24 h slot of one retention purge (ADR-0022): the due check and the claim are one compare-and-swap,
/// so two callers can't both claim the same interval.
/// <para>
/// R652-1 (#654): a claim also needs the purge not to be in flight. Without that, the idle timer's forced claim could
/// start a second purge of the same kind while an on-write purge (the audit writer's, or an admin decision's) still
/// ran, and that first purge's <see cref="Lease.Release"/> could no longer give its slot back, because the forced
/// claim had moved the ticks. A claim made while a purge is in flight, forced or not, returns <c>null</c>: the purge
/// in flight is this interval's purge, and it started moments ago, so the slots stay in phase.
/// </para>
/// </summary>
public sealed class RetentionClaim(TimeProvider time, TimeSpan interval)
{
    private long _lastAttemptTicks = DateTimeOffset.MinValue.UtcTicks;
    private int _inFlight; // 0 or 1

    /// <summary>Whether a purge is due now: a clock read, no database.</summary>
    public bool IsDue => time.GetUtcNow().UtcTicks - Interlocked.Read(ref _lastAttemptTicks) >= interval.Ticks;

    /// <summary>Whether a purge holds a lease right now (diagnostics and tests).</summary>
    public bool InFlight => Volatile.Read(ref _inFlight) == 1;

    /// <summary>
    /// Claims the slot when it's due, or with <paramref name="force"/> even when it isn't; never while a purge is in
    /// flight. Dispose the lease when the purge ends, whatever its outcome.
    /// </summary>
    public Lease? TryClaim(bool force)
    {
        // R662-1 (#648): a claim that isn't forced and isn't due never takes the in-flight flag, not even for a moment.
        // The audit writer asks after every batch; holding the flag then could make the idle timer's forced claim in the
        // same instant find the slot busy and skip it for that wake, putting the slots out of phase.
        if (!force && !IsDue) return null;
        if (Interlocked.CompareExchange(ref _inFlight, 1, 0) != 0) return null;
        var now = time.GetUtcNow();
        var previous = Interlocked.Read(ref _lastAttemptTicks);
        if ((force || now.UtcTicks - previous >= interval.Ticks)
            && Interlocked.CompareExchange(ref _lastAttemptTicks, now.UtcTicks, previous) == previous)
            return new Lease(this, now, previous);
        Volatile.Write(ref _inFlight, 0);
        return null;
    }

    /// <summary>One claimed purge. <see cref="Dispose"/> ends it; <see cref="Release"/> also gives the slot back.</summary>
    public sealed class Lease : IDisposable
    {
        private readonly RetentionClaim _owner;
        private readonly long _previous;
        private int _disposed;

        internal Lease(RetentionClaim owner, DateTimeOffset now, long previous) => (_owner, Now, _previous) = (owner, now, previous);

        /// <summary>The instant of the claim: what the purge's cutoff and budget count from.</summary>
        public DateTimeOffset Now { get; }

        /// <summary>
        /// Gives the slot back (out of budget with work left, or a failure the caller wants retried soon), so the next
        /// caller finds it due. While the lease is held no other claim can move the ticks, so this always applies.
        /// </summary>
        public void Release() => Interlocked.CompareExchange(ref _owner._lastAttemptTicks, _previous, Now.UtcTicks);

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0) Volatile.Write(ref _owner._inFlight, 0);
        }
    }
}
