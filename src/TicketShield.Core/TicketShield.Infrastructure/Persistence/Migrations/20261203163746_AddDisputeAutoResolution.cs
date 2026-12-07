using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TicketShield.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddDisputeAutoResolution : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "auto_resolve_error",
                table: "disputes",
                type: "character varying(500)",
                maxLength: 500,
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "auto_resolve_failed_at",
                table: "disputes",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "escalated_at",
                table: "disputes",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "resolved_by_system",
                table: "disputes",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            // D4: orders already handed over get the report deadline they always had (the hold window).
            migrationBuilder.Sql(
                "UPDATE escrow_transactions SET dispute_deadline = unlock_at " +
                "WHERE dispute_deadline IS NULL AND transferred_at IS NOT NULL AND unlock_at IS NOT NULL;");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "auto_resolve_error",
                table: "disputes");

            migrationBuilder.DropColumn(
                name: "auto_resolve_failed_at",
                table: "disputes");

            migrationBuilder.DropColumn(
                name: "escalated_at",
                table: "disputes");

            migrationBuilder.DropColumn(
                name: "resolved_by_system",
                table: "disputes");
        }
    }
}
