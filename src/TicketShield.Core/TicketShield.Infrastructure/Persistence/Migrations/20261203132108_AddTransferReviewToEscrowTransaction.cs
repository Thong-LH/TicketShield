using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TicketShield.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddTransferReviewToEscrowTransaction : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "organizer_revoke_pending",
                table: "escrow_transactions",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "transfer_review_decide_at",
                table: "escrow_transactions",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "transfer_review_note",
                table: "escrow_transactions",
                type: "character varying(1000)",
                maxLength: 1000,
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "transfer_review_started_at",
                table: "escrow_transactions",
                type: "timestamp with time zone",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "organizer_revoke_pending",
                table: "escrow_transactions");

            migrationBuilder.DropColumn(
                name: "transfer_review_decide_at",
                table: "escrow_transactions");

            migrationBuilder.DropColumn(
                name: "transfer_review_note",
                table: "escrow_transactions");

            migrationBuilder.DropColumn(
                name: "transfer_review_started_at",
                table: "escrow_transactions");
        }
    }
}
