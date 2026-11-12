using System.Diagnostics;
using System.Text.RegularExpressions;
using Desk.Data.Catalog;
using Desk.Data.Grid;

namespace Desk.Api.Positions;

/// <summary>Reference data: the catalog (and its whitelist), as-of dates, data version, portfolios.</summary>
/// <param name="ExpiresAt">When this snapshot is re-read (see <see cref="MetaCache"/>).</param>
/// <param name="BatchEndsAt">The next 06:30 New York batch: cached responses never outlive it.</param>
public sealed record MetaSnapshot(
    IReadOnlyList<ColumnDef> Catalog,
    GridQueryNormalizer? Normalizer,
    IReadOnlyList<DateOnly> AsOfDates,
    string DataVersion,
    IReadOnlyList<PortfolioInfo> UnscopedPortfolios,
    DateTimeOffset ExpiresAt,
    DateTimeOffset BatchEndsAt)
{
    /// <summary>False until the seeder has loaded the catalog and at least one as-of date.</summary>
    public bool HasData => Normalizer is not null && AsOfDates.Count > 0;

    /// <summary>
    /// The as-of dates with a wide snapshot, newest first (#661). Every other date in <see cref="AsOfDates"/> is an older
    /// session of the daily window. Null (as in a hand-built snapshot) means every date is wide.
    /// </summary>
    public IReadOnlyList<DateOnly>? WideAsOfDates { get; init; }

    /// <summary>Null for a wide date; for an older session of the window, what its reads stand on (#661).</summary>
    public SessionBase? HistoryFor(DateOnly asOf) =>
        WideAsOfDates is not { Count: > 0 } wide || wide.Contains(asOf) || !AsOfDates.Contains(asOf) ? null : SessionBase.For(asOf, wide[0]);

    /// <summary>
    /// When a cached response for <paramref name="asOf"/> expires. A wide date's data changes with the overnight batch,
    /// so it ends there; an older session is immutable (#661), so it stays until the memory cap evicts it. Its keys and
    /// ETags carry <see cref="CacheTag"/>, so a reseed or a new latest date never serves it again.
    /// </summary>
    public DateTimeOffset ExpiresFor(DateOnly asOf) => HistoryFor(asOf) is null ? BatchEndsAt : DateTimeOffset.MaxValue;

    /// <summary>Empty for a wide date; the base wide date for an older session, for cache keys and ETags.</summary>
    public string CacheTag(DateOnly asOf) => HistoryFor(asOf) is { } b ? $"@{b.WideAsOf:yyyy-MM-dd}" : "";
}

/// <summary>
/// Loads <see cref="MetaSnapshot"/> cache-first (README §7.2). It's re-read every <see cref="Revalidate"/> while
/// requests come in, so a reseed (new data version) changes every cache key and ETag within minutes without a
/// restart, and every <see cref="RetryEmpty"/> while the database isn't seeded yet. Concurrent requests share one
/// load. The four reads run one after another: the request that loads holds one database permit, so it may hold
/// only one connection at a time (#127); in parallel, a cold load took four connections under one permit.
/// </summary>
public sealed partial class MetaCache(MetaRepository repo, TimeProvider time, ILogger<MetaCache>? logger = null)
{
    private readonly ILogger _logger = logger ?? Microsoft.Extensions.Logging.Abstractions.NullLogger<MetaCache>.Instance;

    public static readonly TimeSpan Revalidate = TimeSpan.FromMinutes(10);
    public static readonly TimeSpan RetryEmpty = TimeSpan.FromSeconds(30);

    private readonly SemaphoreSlim _gate = new(1, 1);
    // Read without the gate on the fast path; volatile so a reader never sees a stale reference.
    private volatile MetaSnapshot? _current;

    public async ValueTask<MetaSnapshot> GetAsync(CancellationToken ct) => (await GetWithStatusAsync(ct)).Snapshot;

    /// <returns>The snapshot, and how long it took to load from the database when this call loaded it (else null).</returns>
    public async ValueTask<(MetaSnapshot Snapshot, double? LoadMs)> GetWithStatusAsync(CancellationToken ct)
    {
        if (Fresh() is { } fresh)
            return (fresh, null);

        await _gate.WaitAsync(ct);
        try
        {
            if (Fresh() is { } loaded)
                return (loaded, null);

            var started = Stopwatch.GetTimestamp();
            var columns = await repo.CatalogAsync(ct);
            var calendar = await repo.AsOfCalendarAsync(ct);
            var version = await repo.DataVersionAsync(ct);
            var portfolios = await repo.PortfoliosAsync(ct);

            var now = time.GetUtcNow();
            var batchEnd = BatchClock.NextBatchAfter(now);
            // The catalog's names become quoted SQL identifiers: anything but snake_case means the table was tampered
            // with, so the grid stays unavailable instead of building SQL from it (#130 N2).
            var unsafeNames = columns.Where(c => !SafeName().IsMatch(c.Name)).Select(c => c.Name).ToList();
            if (unsafeNames.Count > 0)
                _logger.LogError("Column catalog has {Count} names that aren't snake_case identifiers; the grid is unavailable until it's fixed", unsafeNames.Count);
            var normalizer = unsafeNames.Count == 0 && columns.Any(c => c.Name == GridQueryNormalizer.RowIdColumn) ? new GridQueryNormalizer(columns) : null;
            var snapshot = new MetaSnapshot(columns, normalizer, calendar.All, version, portfolios, now, batchEnd) { WideAsOfDates = calendar.Wide };
            _current = snapshot with { ExpiresAt = Min(now + (snapshot.HasData ? Revalidate : RetryEmpty), batchEnd) };
            return (_current, Stopwatch.GetElapsedTime(started).TotalMilliseconds);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Drops the snapshot so the next request reloads it (admin cache clear, tests).</summary>
    public void Invalidate() => _current = null;

    private MetaSnapshot? Fresh() => _current is { } s && time.GetUtcNow() < s.ExpiresAt ? s : null;

    private static DateTimeOffset Min(DateTimeOffset a, DateTimeOffset b) => a < b ? a : b;

    [GeneratedRegex(@"^[a-z_][a-z0-9_]*\z")] // \z, not $: $ also matches before a trailing newline
    private static partial Regex SafeName();
}
