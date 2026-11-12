using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace Desk.Data.App.Migrations
{
    /// <summary>
    /// ADR-0030, #545: storage for ingested public market series and the ingest's run log. Expand only (README §14.4):
    /// three new, empty tables that the running app never reads, so the migration is safe before the version that uses
    /// them. No seed rows: the ingest (#546) owns every row, and the seeder never truncates these tables
    /// (<c>Loader.IngestedTables</c>).
    /// </summary>
    public partial class MarketSeriesSchema : Migration
    {
        // The series tables are data tables read with Dapper, so raw SQL like DataSchemas, outside the EF model.
        // series_catalog records each source's licence, terms and attribution before it is fetched, and its publication
        // lag (ADR-0030 D8, D11). public_series holds one value per series and as-of date; the as_of_date index serves
        // the latest-date read (the seeder bootstrap, D12) and the 730-day retention delete (D9).
        internal const string SeriesTablesSql = """
            CREATE TABLE market.series_catalog (
                series_id text PRIMARY KEY,
                source text NOT NULL,
                description text NOT NULL,
                unit text NOT NULL,
                attribution text NOT NULL,
                licence text NOT NULL,
                terms_url text NOT NULL,
                terms_checked_on date NOT NULL,
                publication_lag_days integer NOT NULL DEFAULT 0 CONSTRAINT ck_series_catalog_lag CHECK (publication_lag_days >= 0));
            CREATE TABLE market.public_series (
                series_id text NOT NULL REFERENCES market.series_catalog (series_id),
                as_of_date date NOT NULL,
                value double precision NOT NULL
                    CONSTRAINT ck_public_series_value_finite CHECK (value NOT IN ('NaN'::float8, 'Infinity'::float8, '-Infinity'::float8)),
                source text NOT NULL,
                fetched_at timestamptz NOT NULL,
                PRIMARY KEY (series_id, as_of_date));
            CREATE INDEX ix_public_series_as_of_date ON market.public_series (as_of_date);
            """;

        internal const string DropSeriesTablesSql = """
            DROP TABLE IF EXISTS market.public_series;
            DROP TABLE IF EXISTS market.series_catalog;
            """;

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(SeriesTablesSql);

            migrationBuilder.CreateTable(
                name: "ingest_run",
                schema: "app",
                columns: table => new
                {
                    run_id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    started_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    finished_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    as_of_date = table.Column<DateOnly>(type: "date", nullable: true),
                    status = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    rows_by_table = table.Column<string>(type: "jsonb", nullable: true),
                    db_size_mb = table.Column<decimal>(type: "numeric(10,1)", precision: 10, scale: 1, nullable: true),
                    git_sha = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ingest_run", x => x.run_id);
                    table.CheckConstraint("ck_ingest_run_status", "status IN ('running', 'succeeded', 'failed')");
                });

            migrationBuilder.CreateIndex(
                name: "IX_ingest_run_started_at",
                schema: "app",
                table: "ingest_run",
                column: "started_at");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(DropSeriesTablesSql);

            migrationBuilder.DropTable(
                name: "ingest_run",
                schema: "app");
        }
    }
}
