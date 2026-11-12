using Dapper;
using Desk.Data.App;
using Desk.Data.Catalog;
using Desk.Data.Sources;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Desk.Data.Grid;

public sealed record PortfolioInfo(int PortfolioId, string Name, int FundId, string FundName);

/// <summary>The as-of dates (#661): <paramref name="All"/> are selectable; <paramref name="Wide"/> have a wide snapshot. Newest first.</summary>
public sealed record AsOfCalendar(IReadOnlyList<DateOnly> All, IReadOnlyList<DateOnly> Wide);

/// <summary>Reference data that changes only with a reseed: the column catalog, as-of dates, portfolios, data version.</summary>
public sealed class MetaRepository(IDbContextFactory<AppDbContext> contexts, IDataSourceRegistry sources, ILogger<MetaRepository>? logger = null)
{
    private readonly ILogger _logger = logger ?? NullLogger<MetaRepository>.Instance;

    /// <summary>The column catalog from <c>app.column_catalog</c> (README §5.3: the catalog is data), in display order.</summary>
    public async Task<IReadOnlyList<ColumnDef>> CatalogAsync(CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(ct);
        var rows = await db.ColumnCatalog.AsNoTracking()
            .OrderBy(c => c.Ordinal)
            .Select(c => new { c.Name, c.Group, c.Kind, c.Aggregation, c.Header, c.History })
            .ToListAsync(ct);
        var unknown = rows.Count(r => !Known(r.Aggregation));
        if (unknown > 0)
            _logger.LogWarning("Column catalog has {Count} aggregations this build doesn't know; their totals are |MV|-weighted until it's updated", unknown);
        return rows.Select(r => new ColumnDef(r.Name, r.Group, Enum.Parse<ColumnKind>(r.Kind), ParseAggregation(r.Aggregation), r.Header,
            ParseHistory(r.History))).ToArray();
    }

    /// <summary>
    /// A catalog row's aggregation. A name this build doesn't know (a newer seed or data migration that ran before this
    /// app version was replaced, README §14.4) falls back to the |MV|-weighted average instead of failing every meta
    /// load (#459). Only exact enum names count: numbers and other casings are unknown too.
    /// </summary>
    internal static Aggregation ParseAggregation(string value) =>
        Known(value) ? Enum.Parse<Aggregation>(value) : Aggregation.WeightedByMarketValue;

    /// <summary>
    /// A catalog row's history class (#661). Anything this build doesn't know reads as <see cref="ColumnHistory.Latest"/>:
    /// a column is shown as unavailable on an older session rather than risk a wrong number.
    /// </summary>
    internal static ColumnHistory ParseHistory(string? value) => value switch
    {
        nameof(ColumnHistory.Daily) => ColumnHistory.Daily,
        nameof(ColumnHistory.Static) => ColumnHistory.Static,
        _ => ColumnHistory.Latest,
    };

    private static bool Known(string value) => Enum.GetNames<Aggregation>().Contains(value, StringComparer.Ordinal);

    /// <summary>Identifies the loaded data: changes on every reseed, so ETags from an older load never match.</summary>
    public async Task<string> DataVersionAsync(CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(ct);
        var latest = await db.SeedMetadata.AsNoTracking()
            .OrderByDescending(m => m.CompletedAt)
            .Select(m => new { m.Id, m.Version })
            .FirstOrDefaultAsync(ct);
        return latest is null ? "empty" : $"{latest.Version}.{latest.Id}";
    }

    /// <summary>Every as-of date, newest first: the wide snapshot's dates and the daily window's sessions (#661).</summary>
    public async Task<IReadOnlyList<DateOnly>> AsOfDatesAsync(CancellationToken ct) => (await AsOfCalendarAsync(ct)).All;

    /// <summary>
    /// The SQL behind <see cref="AsOfCalendarAsync"/>: the wide snapshot's dates, then one position's history dates (a
    /// primary-key range read of about 46 rows, not a scan of the history table). Every position has a row on every
    /// session of the window (the seeder writes them all, the daily roll appends whole sessions), so one position's
    /// dates are the window's.
    /// </summary>
    public const string AsOfSql = """
        SELECT DISTINCT as_of_date FROM core.position_snapshot ORDER BY as_of_date DESC;
        SELECT h.as_of_date FROM core.position_history h
        WHERE h.position_id = (SELECT min(position_id) FROM core.position_snapshot
                               WHERE as_of_date = (SELECT max(as_of_date) FROM core.position_snapshot))
        ORDER BY h.as_of_date DESC;
        """;

    /// <summary>
    /// The wide snapshot's dates and every NYSE session of the trailing daily window ending at the latest one, each
    /// newest first. A session that isn't wide reads <see cref="SessionHistory.Relation"/>.
    /// </summary>
    public async Task<AsOfCalendar> AsOfCalendarAsync(CancellationToken ct)
    {
        await using var conn = await sources.OpenAsync(ConnectionStrings.Core, ct);
        await using var multi = await conn.QueryMultipleAsync(new CommandDefinition(AsOfSql, cancellationToken: ct));
        DateOnly[] wide = [.. await multi.ReadAsync<DateOnly>()];
        var history = await multi.ReadAsync<DateOnly>();
        if (wide.Length == 0) return new AsOfCalendar([], []);
        DateOnly[] all = [.. wide.Union(SessionHistory.WindowSessions(history, wide[0])).OrderDescending()];
        return new AsOfCalendar(all, wide);
    }

    public async Task<IReadOnlyList<PortfolioInfo>> PortfoliosAsync(CancellationToken ct)
    {
        await using var conn = await sources.OpenAsync(ConnectionStrings.Core, ct);
        var rows = await conn.QueryAsync<PortfolioInfo>(new CommandDefinition(
            """
            SELECT p.portfolio_id AS PortfolioId, p.name AS Name, f.fund_id AS FundId, f.name AS FundName
            FROM core.portfolio p JOIN core.fund f ON f.fund_id = p.fund_id
            ORDER BY p.portfolio_id
            """, cancellationToken: ct));
        return rows.ToArray();
    }
}
