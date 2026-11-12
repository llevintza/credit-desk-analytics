using Desk.Data.App;
using Desk.Data.App.Migrations;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using Npgsql;

namespace Desk.Data.Tests;

/// <summary>
/// ADR-0030, #545: <c>market.public_series</c>, <c>market.series_catalog</c> and <c>app.ingest_run</c>. The model, the
/// expand-only migration and, on a migrated Postgres 17, the keys and checks the ingest (#546) relies on.
/// </summary>
public sealed class MarketSeriesSchemaTests(MigratedDatabase db) : IClassFixture<MigratedDatabase>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public void The_model_maps_the_ingest_run_columns_of_the_issue()
    {
        using var ctx = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql("Host=localhost").Options);
        var run = ctx.Model.FindEntityType(typeof(IngestRun))!;
        Assert.Equal(("app", "ingest_run"), (run.GetSchema(), run.GetTableName()));
        Assert.Equal(
            ["as_of_date", "db_size_mb", "finished_at", "git_sha", "rows_by_table", "run_id", "started_at", "status"],
            run.GetProperties().Select(p => p.GetColumnName()).Order());
        Assert.Equal("run_id", Assert.Single(run.FindPrimaryKey()!.Properties).GetColumnName());
        Assert.Equal("jsonb", run.FindProperty(nameof(IngestRun.RowsByTable))!.GetColumnType());
        Assert.Equal(IngestRun.GitShaMaxLength, run.FindProperty(nameof(IngestRun.GitSha))!.GetMaxLength());
        Assert.Empty(run.GetForeignKeys());
    }

    [Fact]
    public void The_migration_only_creates_tables_and_an_index_and_drops_them_in_down()
    {
        // README §14.4 expand only: nothing dropped, renamed or altered in Up, and no rows inserted.
        var migration = new MarketSeriesSchema();
        Assert.DoesNotContain(migration.UpOperations, o => o is DropTableOperation or DropColumnOperation or RenameColumnOperation
            or RenameTableOperation or AlterColumnOperation or InsertDataOperation or UpdateDataOperation or DeleteDataOperation);
        var table = Assert.Single(migration.UpOperations.OfType<CreateTableOperation>());
        Assert.Equal(("app", "ingest_run"), (table.Schema, table.Name));
        Assert.Equal(MarketSeriesSchema.SeriesTablesSql, Assert.Single(migration.UpOperations.OfType<SqlOperation>()).Sql);
        foreach (var statement in MarketSeriesSchema.SeriesTablesSql.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            Assert.Matches(@"^CREATE (TABLE|INDEX) ", statement);
        Assert.Equal(MarketSeriesSchema.DropSeriesTablesSql, Assert.Single(migration.DownOperations.OfType<SqlOperation>()).Sql);
        Assert.Contains(migration.DownOperations, o => o is DropTableOperation { Schema: "app", Name: "ingest_run" });
    }

    [Fact]
    public async Task Public_series_rejects_an_unknown_series_a_duplicate_date_and_non_finite_values()
    {
        await using var conn = await db.OpenAsync();
        var series = $"test-{Guid.NewGuid():N}";
        await InsertCatalogAsync(conn, series);
        await InsertValueAsync(conn, series, new DateOnly(2026, 10, 5), 4.25);

        var dup = await Assert.ThrowsAsync<PostgresException>(() => InsertValueAsync(conn, series, new DateOnly(2026, 10, 5), 4.3));
        Assert.Equal(PostgresErrorCodes.UniqueViolation, dup.SqlState);
        var orphan = await Assert.ThrowsAsync<PostgresException>(() => InsertValueAsync(conn, "no-such-series", new DateOnly(2026, 10, 5), 1));
        Assert.Equal(PostgresErrorCodes.ForeignKeyViolation, orphan.SqlState);
        foreach (var bad in new[] { double.NaN, double.PositiveInfinity, double.NegativeInfinity })
        {
            var ex = await Assert.ThrowsAsync<PostgresException>(() => InsertValueAsync(conn, series, new DateOnly(2026, 10, 6), bad));
            Assert.Equal("ck_public_series_value_finite", ex.ConstraintName);
        }
    }

    [Fact]
    public async Task Series_catalog_rejects_a_negative_publication_lag()
    {
        await using var conn = await db.OpenAsync();
        var ex = await Assert.ThrowsAsync<PostgresException>(() => InsertCatalogAsync(conn, $"lag-{Guid.NewGuid():N}", lagDays: -1));
        Assert.Equal("ck_series_catalog_lag", ex.ConstraintName);
    }

    [Fact]
    public async Task Ingest_run_round_trips_through_ef_and_rejects_an_unknown_status()
    {
        await using (var ctx = db.NewContext())
        {
            ctx.IngestRuns.Add(new IngestRun
            {
                StartedAt = new DateTimeOffset(2026, 11, 11, 9, 40, 0, TimeSpan.Zero),
                FinishedAt = new DateTimeOffset(2026, 11, 11, 9, 42, 0, TimeSpan.Zero),
                AsOfDate = new DateOnly(2026, 11, 10),
                Status = IngestRunStatus.Succeeded,
                RowsByTable = """{"market.public_series": 15}""",
                DbSizeMb = 343.4m,
                GitSha = new string('a', IngestRun.GitShaMaxLength),
            });
            await ctx.SaveChangesAsync(Ct);
        }
        await using (var ctx = db.NewContext())
        {
            var run = await ctx.IngestRuns.AsNoTracking().SingleAsync(r => r.GitSha == new string('a', IngestRun.GitShaMaxLength), Ct);
            Assert.True(run.RunId > 0);
            Assert.Equal(new DateOnly(2026, 11, 10), run.AsOfDate);
            Assert.Equal(343.4m, run.DbSizeMb);
            Assert.Contains("\"market.public_series\": 15", run.RowsByTable);
        }

        await using var conn = await db.OpenAsync();
        await using var cmd = new NpgsqlCommand("INSERT INTO app.ingest_run (started_at, status) VALUES (now(), 'unknown')", conn);
        var ex = await Assert.ThrowsAsync<PostgresException>(() => cmd.ExecuteNonQueryAsync(Ct));
        Assert.Equal("ck_ingest_run_status", ex.ConstraintName);
        Assert.Equal(["failed", "running", "succeeded"], IngestRunStatus.All.Order());
    }

    [Fact]
    public async Task Down_then_up_drops_and_recreates_the_three_tables()
    {
        var all = typeof(AppDbContext).Assembly.GetTypes()
            .Where(t => t.IsSubclassOf(typeof(Migration)) && !t.IsAbstract)
            .Select(t => t.GetCustomAttributes(typeof(MigrationAttribute), false).Cast<MigrationAttribute>().Single().Id)
            .Order(StringComparer.Ordinal).ToList();
        var previous = all[all.FindIndex(id => id.EndsWith("_MarketSeriesSchema", StringComparison.Ordinal)) - 1];

        // Down needs empty tables to make the point; use a fresh database so the class fixture's rows are untouched.
        await using var conn = await db.OpenAsync();
        var dbName = $"down_{Guid.NewGuid():N}";
        await using (var create = new NpgsqlCommand($"CREATE DATABASE {dbName}", conn)) await create.ExecuteNonQueryAsync(Ct);
        var cs = new NpgsqlConnectionStringBuilder(db.ConnectionString) { Database = dbName }.ConnectionString;
        await using var ctx = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
            .UseNpgsql(cs, n => n.MigrationsHistoryTable("__ef_migrations_history", AppDbContext.Schema)).Options);
        await ctx.Database.MigrateAsync(Ct);
        Assert.Equal(3, await CountTablesAsync(cs));

        await ctx.GetService<IMigrator>().MigrateAsync(previous, cancellationToken: Ct);
        Assert.Equal(0, await CountTablesAsync(cs));

        await ctx.Database.MigrateAsync(Ct);
        Assert.Equal(3, await CountTablesAsync(cs));
        Assert.Empty(await ctx.Database.GetPendingMigrationsAsync(Ct));
    }

    private static async Task<long> CountTablesAsync(string cs)
    {
        await using var conn = new NpgsqlConnection(cs);
        await conn.OpenAsync(Ct);
        await using var cmd = new NpgsqlCommand("""
            SELECT count(*) FROM information_schema.tables
            WHERE (table_schema, table_name) IN (('market', 'public_series'), ('market', 'series_catalog'), ('app', 'ingest_run'))
            """, conn);
        return (long)(await cmd.ExecuteScalarAsync(Ct))!;
    }

    private static async Task InsertCatalogAsync(NpgsqlConnection conn, string series, int lagDays = 0)
    {
        await using var cmd = new NpgsqlCommand("""
            INSERT INTO market.series_catalog
                (series_id, source, description, unit, attribution, licence, terms_url, terms_checked_on, publication_lag_days)
            VALUES (@id, 'test-source', 'a test series', 'percent', 'Source: test', 'public domain', 'https://example.org/terms', '2026-11-11', @lag)
            """, conn);
        cmd.Parameters.AddWithValue("id", series);
        cmd.Parameters.AddWithValue("lag", lagDays);
        await cmd.ExecuteNonQueryAsync(Ct);
    }

    private static async Task InsertValueAsync(NpgsqlConnection conn, string series, DateOnly asOf, double value)
    {
        await using var cmd = new NpgsqlCommand("""
            INSERT INTO market.public_series (series_id, as_of_date, value, source, fetched_at)
            VALUES (@id, @d, @v, 'test-source', now())
            """, conn);
        cmd.Parameters.AddWithValue("id", series);
        cmd.Parameters.AddWithValue("d", asOf);
        cmd.Parameters.AddWithValue("v", value);
        await cmd.ExecuteNonQueryAsync(Ct);
    }
}
