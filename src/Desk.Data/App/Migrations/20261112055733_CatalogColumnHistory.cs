using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Desk.Data.App.Migrations
{
    /// <summary>
    /// #661 (ADR-0033 Amendment 2): which columns an older session of the daily window can show. Expand-only: a defaulted
    /// column the running app ignores; until the version-bumped reseed fills it every row reads "Latest" (shown as
    /// unavailable on an older session), which is safe. Metadata only: no snapshot or history rewrite.
    /// </summary>
    public partial class CatalogColumnHistory : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "history",
                schema: "app",
                table: "column_catalog",
                type: "character varying(16)",
                maxLength: 16,
                nullable: false,
                defaultValue: "Latest");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "history",
                schema: "app",
                table: "column_catalog");
        }
    }
}
