using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TicketShield.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddRefundedAtToEscrowTransaction : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "refunded_at",
                table: "escrow_transactions",
                type: "timestamp with time zone",
                nullable: true);

            // Rows refunded before this column existed: the refund worker last wrote updated_at,
            // so that is the best known refund time.
            migrationBuilder.Sql("""
                UPDATE escrow_transactions
                SET refunded_at = updated_at
                WHERE status = 'Refunded' AND refunded_at IS NULL;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "refunded_at",
                table: "escrow_transactions");
        }
    }
}
