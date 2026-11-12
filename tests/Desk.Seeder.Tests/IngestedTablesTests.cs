using System.Security.Cryptography;
using System.Text;
using Desk.Data.App;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Testcontainers.PostgreSql;

namespace Desk.Seeder.Tests;

/// <summary>#545 (ADR-0030 D12): the seeder's TRUNCATE boundary and its determinism with empty ingested series.</summary>
public sealed class IngestedTablesTests(SeededDatabase db) : IClassFixture<SeededDatabase>
{
    /// <summary>SHA-256 prefix of every seeded table's rows (text form, "C" collation order) after the fixture's seed:
    /// SEED=42, scale 0.1, as-of 2026-10-06. Measured on main at 80df0ed (SeedVersion 1.2.0) before #545 as
    /// 61105C8933BCAEE7. #661 (SeedVersion 1.3.0) adds one seeded column, app.column_catalog.history; with that column
    /// left out the same hash still reads 61105C8933BCAEE7 (measured locally; the query is in the #661 PR body), so every
    /// other seeded byte is unchanged.</summary>
    internal const string MainContentHash = "746EB888B0AD09A7";

    [Fact]
    public async Task With_empty_public_series_the_seeded_content_is_byte_identical_to_main()
    {
        Assert.Equal(MainContentHash, await ContentHashAsync(db.ConnectionString, TestContext.Current.CancellationToken));
    }

    // Pinned on purpose: adding, removing or moving a table changes what a reseed wipes (#545). Update these lists only
    // in a reviewed change, together with Loader.cs.
    private static readonly string[] PinnedSeeded =
    [
        "pricing.internal_mark", "pricing.vendor_mark", "surveillance.deal_remit", "market.spread_index", "market.rate_curve",
        "core.fund_flow", "core.fund_performance", "core.trade", "core.position_history", "core.position_snapshot",
        "core.bond", "core.deal", "core.portfolio", "core.fund",
        "reference.sector", "reference.rating_scale", "reference.trustee", "reference.servicer", "reference.issuer",
        "app.column_catalog",
    ];

    private static readonly string[] PinnedIngested = ["market.public_series", "market.series_catalog", "app.ingest_run"];

    [Fact]
    public void The_truncate_list_and_the_ingested_tables_are_pinned()
    {
        Assert.Equal(PinnedSeeded, Loader.SeededTables);
        Assert.Equal(PinnedIngested, Loader.IngestedTables);
    }

    [Fact]
    public void The_three_lists_are_disjoint_and_the_ingested_tables_are_never_truncated()
    {
        var all = Loader.SeededTables.Concat(Loader.IngestedTables).Concat(Loader.UntouchedTables).ToList();
        Assert.Equal(all.Count, all.Distinct(StringComparer.Ordinal).Count());
        Assert.Empty(Loader.SeededTables.Intersect(Loader.IngestedTables));
    }

    [Fact]
    public async Task Every_table_in_the_migrated_database_is_classified()
    {
        // A new migration that adds a table without classifying it fails here: the seeder would neither truncate nor
        // protect it on purpose.
        var actual = await TablesAsync(db.ConnectionString, TestContext.Current.CancellationToken);
        var classified = Loader.SeededTables.Concat(Loader.IngestedTables).Concat(Loader.UntouchedTables).ToHashSet(StringComparer.Ordinal);
        Assert.Empty(actual.Except(classified));
        Assert.Empty(classified.Except(actual));
    }

    [Fact]
    public void The_classification_check_reports_an_unclassified_table()
    {
        var classified = Loader.SeededTables.Concat(Loader.IngestedTables).Concat(Loader.UntouchedTables).ToHashSet(StringComparer.Ordinal);
        string[] withNew = [.. classified, "market.new_series"];
        Assert.Equal(["market.new_series"], withNew.Except(classified));
    }

    internal static async Task<HashSet<string>> TablesAsync(string connectionString, CancellationToken ct)
    {
        await using var conn = new NpgsqlConnection(connectionString);
        await conn.OpenAsync(ct);
        await using var cmd = new NpgsqlCommand("""
            SELECT table_schema || '.' || table_name FROM information_schema.tables
            WHERE table_type = 'BASE TABLE' AND table_schema NOT IN ('pg_catalog', 'information_schema')
            """, conn);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        var set = new HashSet<string>(StringComparer.Ordinal);
        while (await r.ReadAsync(ct)) set.Add(r.GetString(0));
        return set;
    }

    internal static async Task<string> ContentHashAsync(string connectionString, CancellationToken ct)
    {
        await using var conn = new NpgsqlConnection(connectionString);
        await conn.OpenAsync(ct);
        var sb = new StringBuilder();
        foreach (var table in Loader.SeededTables)
        {
            await using var cmd = new NpgsqlCommand(
                $"SELECT count(*), md5(coalesce(string_agg(t::text, E'\\n' ORDER BY t::text COLLATE \"C\"), '')) FROM {Loader.QuoteTable(table)} t", conn);
            await using var r = await cmd.ExecuteReaderAsync(ct);
            await r.ReadAsync(ct);
            sb.Append(table).Append('=').Append(r.GetInt64(0)).Append(':').Append(r.GetString(1)).Append('\n');
        }
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString())))[..16];
    }
}

/// <summary>#545 (ADR-0030 D12): a reseed on a database with ingested rows. Its own container, because it writes the
/// ingested tables and reseeds at another as-of date.</summary>
public sealed class IngestedTablesReseedTests : IAsyncLifetime
{
    private readonly PostgreSqlContainer _pg = new PostgreSqlBuilder(Desk.TestSupport.PostgresImage.Ref).Build();
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static readonly DateOnly IngestedAsOf = new(2026, 10, 5);

    public async ValueTask InitializeAsync()
    {
        await _pg.StartAsync();
        await using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
            .UseNpgsql(_pg.GetConnectionString(), n => n.MigrationsHistoryTable("__ef_migrations_history", AppDbContext.Schema)).Options);
        await db.Database.MigrateAsync(Ct);
    }

    public async ValueTask DisposeAsync() => await _pg.DisposeAsync();

    [Fact]
    public async Task A_forced_reseed_leaves_the_ingested_rows_untouched_and_bootstraps_at_the_latest_ingested_date()
    {
        var cs = _pg.GetConnectionString();
        await ExecAsync(cs, """
            INSERT INTO market.series_catalog
                (series_id, source, description, unit, attribution, licence, terms_url, terms_checked_on, publication_lag_days)
            VALUES ('test-par-10y', 'test-source', 'a test par yield', 'percent', 'Source: test', 'public domain', 'https://example.org/terms', '2026-11-11', 0),
                   ('test-overnight', 'test-source', 'a test overnight rate', 'percent', 'Source: test', 'public domain', 'https://example.org/terms', '2026-11-11', 1);
            INSERT INTO market.public_series (series_id, as_of_date, value, source, fetched_at)
            VALUES ('test-par-10y', '2026-10-02', 4.11, 'test-source', '2026-10-05T09:40:00Z'),
                   ('test-par-10y', '2026-10-05', 4.13, 'test-source', '2026-10-06T09:40:00Z'),
                   ('test-overnight', '2026-10-05', 4.31, 'test-source', '2026-10-06T09:40:00Z');
            INSERT INTO app.ingest_run (started_at, finished_at, as_of_date, status, rows_by_table, db_size_mb, git_sha)
            VALUES ('2026-10-06T09:40:00Z', '2026-10-06T09:42:00Z', '2026-10-05', 'succeeded', '{"market.public_series": 2}', 12.5, 'abc123');
            """);
        var before = await IngestedRowsAsync(cs);
        Assert.Contains("test-par-10y", before);

        // First seed (empty book) with a defaulted as-of: it bootstraps at the latest ingested date.
        var defaulted = SeededDatabase.Options() with { AsOf = new DateOnly(2026, 10, 6), AsOfDefaulted = true };
        var o = new StringWriter();
        Assert.Equal(0, await SeedRunner.RunAsync(defaulted, cs, o, new StringWriter(), Ct));
        Assert.Contains("SEED_BOOTSTRAP=ingested as-of 2026-10-05 (2 series)", o.ToString());
        Assert.Equal(IngestedAsOf, await ScalarAsync<DateOnly>(cs, "SELECT max(as_of_date) FROM core.position_snapshot"));
        Assert.Equal(before, await IngestedRowsAsync(cs));

        // A forced reseed (TRUNCATE of every seeded table) at an explicit as-of keeps every ingested row.
        var forced = SeededDatabase.Options(force: true);
        o = new StringWriter();
        Assert.Equal(0, await SeedRunner.RunAsync(forced, cs, o, new StringWriter(), Ct));
        Assert.Contains("SEED_ACTION=seeded", o.ToString());
        Assert.Contains("SEED_BOOTSTRAP=--as-of 2026-10-06 given; latest ingested as-of 2026-10-05 (2 series) not used", o.ToString());
        Assert.Equal(SeededDatabase.AsOf, await ScalarAsync<DateOnly>(cs, "SELECT max(as_of_date) FROM core.position_snapshot"));
        Assert.Equal(before, await IngestedRowsAsync(cs));
        Assert.Equal(3L, await ScalarAsync<long>(cs, "SELECT count(*) FROM market.public_series"));
        Assert.Equal(2L, await ScalarAsync<long>(cs, "SELECT count(*) FROM market.series_catalog"));
        Assert.Equal(1L, await ScalarAsync<long>(cs, "SELECT count(*) FROM app.ingest_run"));

        // The ingested rows don't leak into the seeded content: with the same options it matches main byte for byte.
        Assert.Equal(IngestedTablesTests.MainContentHash, await IngestedTablesTests.ContentHashAsync(cs, Ct));
    }

    private static async Task<string> IngestedRowsAsync(string cs)
    {
        var sb = new StringBuilder();
        foreach (var table in Loader.IngestedTables)
            sb.Append(table).Append('\n').Append(await ScalarAsync<string>(cs,
                $"SELECT coalesce(string_agg(t::text, E'\\n' ORDER BY t::text COLLATE \"C\"), '') FROM {Loader.QuoteTable(table)} t")).Append('\n');
        return sb.ToString();
    }

    private static async Task ExecAsync(string cs, string sql)
    {
        await using var conn = new NpgsqlConnection(cs);
        await conn.OpenAsync(Ct);
        await using var cmd = new NpgsqlCommand(sql, conn);
        await cmd.ExecuteNonQueryAsync(Ct);
    }

    private static async Task<T> ScalarAsync<T>(string cs, string sql)
    {
        await using var conn = new NpgsqlConnection(cs);
        await conn.OpenAsync(Ct);
        await using var cmd = new NpgsqlCommand(sql, conn);
        await using var r = await cmd.ExecuteReaderAsync(Ct);
        await r.ReadAsync(Ct);
        return r.GetFieldValue<T>(0);
    }
}

/// <summary>#545: the as-of resolution rule (ADR-0030 D12), without a database.</summary>
public sealed class IngestedSeriesResolveTests
{
    private static readonly DateOnly Default = new(2026, 10, 6);
    private static SeedOptions Options(bool defaulted) => SeededDatabase.Options() with { AsOf = Default, AsOfDefaulted = defaulted };

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void With_nothing_ingested_the_as_of_is_unchanged_and_silent(bool defaulted)
    {
        Assert.Equal(Default, IngestedSeries.ResolveAsOf(Options(defaulted), null, out var note));
        Assert.Null(note);
    }

    [Fact]
    public void A_defaulted_as_of_moves_to_the_latest_ingested_session()
    {
        Assert.Equal(new DateOnly(2026, 10, 5), IngestedSeries.ResolveAsOf(Options(true), new(new DateOnly(2026, 10, 5), 15), out var note));
        Assert.Equal("SEED_BOOTSTRAP=ingested as-of 2026-10-05 (15 series)", note);
    }

    [Fact]
    public void An_ingested_date_equal_to_the_default_is_used()
    {
        Assert.Equal(Default, IngestedSeries.ResolveAsOf(Options(true), new(Default, 3), out var note));
        Assert.StartsWith("SEED_BOOTSTRAP=ingested as-of 2026-10-06", note);
    }

    [Fact]
    public void An_explicit_as_of_wins()
    {
        Assert.Equal(Default, IngestedSeries.ResolveAsOf(Options(false), new(new DateOnly(2026, 10, 5), 15), out var note));
        Assert.Contains("--as-of 2026-10-06 given", note);
    }

    [Theory]
    [InlineData("2026-10-04", "is not an NYSE session")]   // a Sunday
    [InlineData("2026-11-26", "is not an NYSE session")]   // Thanksgiving
    [InlineData("2026-10-07", "is after the last completed session")]
    public void A_closed_or_future_ingested_date_keeps_the_default(string ingested, string reason)
    {
        var latest = new IngestedSeriesState(DateOnly.Parse(ingested, System.Globalization.CultureInfo.InvariantCulture), 1);
        Assert.Equal(Default, IngestedSeries.ResolveAsOf(Options(true), latest, out var note));
        Assert.Contains(reason, note);
    }
}
