using System.Collections.Concurrent;

namespace Desk.Api.Limits;

/// <summary>
/// Who may start an export (README §7.2, #127). An export holds a database permit and a pooled connection for the
/// whole stream, so there is one per user and at most <see cref="LimitsOptions.ExportSlots"/> across all users,
/// below the shared database permits: exports can never take every connection from interactive reads.
/// Both are taken without waiting; the caller answers 429 and releases with <see cref="End"/> in a finally.
/// </summary>
public sealed class ExportGate(LimitsOptions limits)
{
    public enum Result { Started, UserBusy, Full }

    private readonly ConcurrentDictionary<string, byte> _users = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _slots = new(limits.ExportSlots, limits.ExportSlots);

    public Result TryBegin(string user)
    {
        if (!_users.TryAdd(user, 0))
            return Result.UserBusy;
        if (_slots.Wait(0))
            return Result.Started;
        _users.TryRemove(user, out _);
        return Result.Full;
    }

    public void End(string user)
    {
        if (_users.TryRemove(user, out _))
            _slots.Release();
    }

    /// <summary>Exports running now (diagnostics and tests).</summary>
    public int Running => limits.ExportSlots - _slots.CurrentCount;

    public bool IsRunning(string user) => _users.ContainsKey(user);
}

/// <summary>
/// Marks an endpoint as an export: <see cref="ExportGate"/> caps it, so the per-user concurrency limiter skips it.
/// Matched on the routed endpoint, not the path string, so every spelling routing accepts is treated alike.
/// </summary>
public sealed class ExportEndpoint
{
    public static readonly ExportEndpoint Instance = new();

    private ExportEndpoint() { }
}

/// <summary>
/// Marks the insights source read (README §6 P3, #357): it gets its own per-user concurrency partition
/// (<see cref="LimitsOptions.InsightsConcurrency"/>, <see cref="LimitsOptions.InsightsQueue"/>) instead of the
/// one-in-flight one, so the board's five sources load in parallel. Matched on the routed endpoint, like
/// <see cref="ExportEndpoint"/>.
/// </summary>
public sealed class InsightsSourceEndpoint
{
    public static readonly InsightsSourceEndpoint Instance = new();

    private InsightsSourceEndpoint() { }
}

/// <summary>
/// Marks the intraday mark stream (README §6 P6, ADR-0015): its own per-user partition and a global cap on open streams
/// instead of a database permit (<see cref="RateLimiting"/>). Matched on the routed endpoint, like <see cref="ExportEndpoint"/>.
/// </summary>
public sealed class MarkStreamEndpoint
{
    public static readonly MarkStreamEndpoint Instance = new();

    private MarkStreamEndpoint() { }
}

/// <summary>
/// Marks an /api endpoint that never touches the database, so the shared <c>database</c> partition
/// (<c>RATE_LIMIT_GLOBAL_CONCURRENCY</c> permits) skips it: the GA relay (ADR-0034 §2) and the GitHub repo access
/// check (ADR-0035), whose callback waits on several GitHub round trips. Holding a permit through those would queue
/// or 429 the grid, meta and insights reads for as long as GitHub is slow. Matched on the routed endpoint, like
/// <see cref="ExportEndpoint"/>.
/// </summary>
public sealed class NoDatabaseEndpoint
{
    public static readonly NoDatabaseEndpoint Instance = new();

    private NoDatabaseEndpoint() { }
}
