using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TicketShield.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class StoreTicketFeesOnOrderLinks : Migration
    {
        /// <summary>
        /// A7: older orders did not keep each ticket's fees. They are filled by price share, rounded to the dong,
        /// with the rounding rest on the dearest ticket so each order's link fees add up to its own fees.
        /// </summary>
        public const string BackfillSql = """
            WITH shares AS (
                SELECT etl.id,
                       e.buyer_fee AS order_buyer_fee,
                       e.seller_fee AS order_seller_fee,
                       round(e.buyer_fee * l.resale_price / sum(l.resale_price) OVER w) AS buyer_share,
                       round(e.seller_fee * l.resale_price / sum(l.resale_price) OVER w) AS seller_share,
                       row_number() OVER (PARTITION BY etl.escrow_id ORDER BY l.resale_price DESC, etl.id) AS rn,
                       sum(l.resale_price) OVER w AS total_price
                FROM escrow_transaction_listings etl
                JOIN escrow_transactions e ON e.id = etl.escrow_id
                JOIN resale_listings l ON l.id = etl.listing_id
                WHERE etl.buyer_fee IS NULL OR etl.seller_fee IS NULL
                WINDOW w AS (PARTITION BY etl.escrow_id)
            ),
            fixed AS (
                SELECT id,
                       CASE WHEN rn = 1 THEN order_buyer_fee - (sum(buyer_share) OVER p - buyer_share) ELSE buyer_share END AS buyer_fee,
                       CASE WHEN rn = 1 THEN order_seller_fee - (sum(seller_share) OVER p - seller_share) ELSE seller_share END AS seller_fee
                FROM (SELECT s.*, etl.escrow_id FROM shares s JOIN escrow_transaction_listings etl ON etl.id = s.id) x
                WHERE total_price > 0
                WINDOW p AS (PARTITION BY escrow_id)
            )
            UPDATE escrow_transaction_listings etl
            SET buyer_fee = fixed.buyer_fee, seller_fee = fixed.seller_fee
            FROM fixed
            WHERE etl.id = fixed.id;
            """;

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<decimal>(
                name: "buyer_fee",
                table: "escrow_transaction_listings",
                type: "numeric(15,2)",
                precision: 15,
                scale: 2,
                nullable: true);

            migrationBuilder.AddColumn<decimal>(
                name: "seller_fee",
                table: "escrow_transaction_listings",
                type: "numeric(15,2)",
                precision: 15,
                scale: 2,
                nullable: true);

            migrationBuilder.Sql(BackfillSql);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "buyer_fee",
                table: "escrow_transaction_listings");

            migrationBuilder.DropColumn(
                name: "seller_fee",
                table: "escrow_transaction_listings");
        }
    }
}
