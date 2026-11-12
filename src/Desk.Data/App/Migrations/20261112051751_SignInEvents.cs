using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace Desk.Data.App.Migrations
{
    /// <inheritdoc />
    public partial class SignInEvents : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "sign_in_event",
                schema: "app",
                columns: table => new
                {
                    id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityAlwaysColumn),
                    at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    subject_key = table.Column<long>(type: "bigint", nullable: true),
                    address_key = table.Column<long>(type: "bigint", nullable: false),
                    outcome = table.Column<short>(type: "smallint", nullable: false),
                    known = table.Column<bool>(type: "boolean", nullable: false),
                    country = table.Column<string>(type: "char(2)", maxLength: 2, nullable: true),
                    ua_family = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_sign_in_event", x => x.id);
                });

            migrationBuilder.CreateIndex(
                name: "ix_sign_in_event_address_at",
                schema: "app",
                table: "sign_in_event",
                columns: new[] { "address_key", "at" });

            migrationBuilder.CreateIndex(
                name: "ix_sign_in_event_at",
                schema: "app",
                table: "sign_in_event",
                column: "at");

            migrationBuilder.CreateIndex(
                name: "ix_sign_in_event_subject_at",
                schema: "app",
                table: "sign_in_event",
                columns: new[] { "subject_key", "at" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "sign_in_event",
                schema: "app");
        }
    }
}
