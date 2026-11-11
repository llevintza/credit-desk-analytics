using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Desk.Data.App.Migrations
{
    /// <summary>
    /// ADR-0029 §5, #540: the demo-account marker. Expand-only: a new column with a constant default, so Postgres adds it
    /// without a table rewrite, and the running (older) app, which doesn't know the column, keeps inserting non-demo
    /// accounts through the default.
    /// </summary>
    public partial class DemoAccountMarker : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "is_demo",
                schema: "auth",
                table: "users",
                type: "boolean",
                nullable: false,
                defaultValue: false);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "is_demo",
                schema: "auth",
                table: "users");
        }
    }
}
