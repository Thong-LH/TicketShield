using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TicketShield.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class MakePaymentReferenceUnique : Migration
    {
        /// <summary>Gives older duplicate payment codes a "-DUPn" suffix; the newest order keeps the code.</summary>
        public const string DeduplicateSql = """
            WITH ranked AS (
                SELECT id, payment_reference,
                       row_number() OVER (PARTITION BY payment_reference ORDER BY created_at DESC, id DESC) AS rn
                FROM escrow_transactions
                WHERE payment_reference IS NOT NULL
            )
            UPDATE escrow_transactions e
            SET payment_reference = left(ranked.payment_reference, 24) || '-DUP' || (ranked.rn - 1)
            FROM ranked
            WHERE e.id = ranked.id AND ranked.rn > 1;
            """;

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // D14: older data may hold the same payment code on several orders (the old fallback code). The
            // newest order keeps the code (it is the one a buyer may still be paying); older copies get a
            // "-DUPn" suffix, which no bank transfer can match, so the unique index can be created.
            migrationBuilder.Sql(DeduplicateSql);

            migrationBuilder.DropIndex(
                name: "ix_escrow_transactions_payment_reference",
                table: "escrow_transactions");

            migrationBuilder.CreateIndex(
                name: "ix_escrow_transactions_payment_reference",
                table: "escrow_transactions",
                column: "payment_reference",
                unique: true,
                filter: "payment_reference IS NOT NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "ix_escrow_transactions_payment_reference",
                table: "escrow_transactions");

            migrationBuilder.CreateIndex(
                name: "ix_escrow_transactions_payment_reference",
                table: "escrow_transactions",
                column: "payment_reference");
        }
    }
}
