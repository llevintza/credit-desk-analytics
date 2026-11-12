using Desk.Data.Calendar;
using Npgsql;

namespace Desk.Seeder;

/// <summary>The latest as-of date in <c>market.public_series</c> and how many series have a value on it.</summary>
public sealed record IngestedSeriesState(DateOnly AsOf, int SeriesCount);

/// <summary>
/// Reads the ingested public series the seeder bootstraps from (ADR-0030 D12, #545). The seeder only reads them: the
/// ingest owns the rolling dates and the rows (<see cref="Loader.IngestedTables"/>). With no ingested rows, the seeder
/// keeps today's behaviour, so local dev and CI are unchanged.
/// </summary>
public static class IngestedSeries
{
    /// <summary>The latest ingested as-of date and its series count, or null when <c>market.public_series</c> is empty.</summary>
    public static async Task<IngestedSeriesState?> LatestAsync(NpgsqlConnection conn, CancellationToken ct)
    {
        await using var cmd = new NpgsqlCommand("""
            SELECT as_of_date, count(*)::int FROM market.public_series
            WHERE as_of_date = (SELECT max(as_of_date) FROM market.public_series)
            GROUP BY as_of_date
            """, conn);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        return await r.ReadAsync(ct) ? new IngestedSeriesState(r.GetFieldValue<DateOnly>(0), r.GetInt32(1)) : null;
    }

    /// <summary>
    /// The as-of date to seed at. An explicit <c>--as-of</c> always wins. A defaulted as-of moves to the latest ingested
    /// date when that date is an NYSE session no later than the default; otherwise (no ingested rows, a closed day, a
    /// future date) the default stands. <paramref name="note"/> is the line to print, or null when nothing was ingested.
    /// </summary>
    public static DateOnly ResolveAsOf(SeedOptions options, IngestedSeriesState? latest, out string? note)
    {
        note = null;
        if (latest is null) return options.AsOf;
        var ingested = $"latest ingested as-of {latest.AsOf:yyyy-MM-dd} ({latest.SeriesCount} series)";
        if (!options.AsOfDefaulted)
        {
            note = $"SEED_BOOTSTRAP=--as-of {options.AsOf:yyyy-MM-dd} given; {ingested} not used";
            return options.AsOf;
        }
        if (!NyseCalendar.IsTradingDay(latest.AsOf))
        {
            note = $"SEED_BOOTSTRAP=default as-of {options.AsOf:yyyy-MM-dd}; {ingested} is not an NYSE session";
            return options.AsOf;
        }
        if (latest.AsOf > options.AsOf)
        {
            note = $"SEED_BOOTSTRAP=default as-of {options.AsOf:yyyy-MM-dd}; {ingested} is after the last completed session";
            return options.AsOf;
        }
        note = $"SEED_BOOTSTRAP=ingested as-of {latest.AsOf:yyyy-MM-dd} ({latest.SeriesCount} series)";
        return latest.AsOf;
    }
}
