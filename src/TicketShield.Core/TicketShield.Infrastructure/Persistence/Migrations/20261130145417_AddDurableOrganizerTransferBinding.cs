using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TicketShield.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddDurableOrganizerTransferBinding : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<long>(
                name: "organizer_lock_generation",
                table: "resale_listings",
                type: "bigint",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "organizer_lock_id",
                table: "resale_listings",
                type: "character varying(36)",
                maxLength: 36,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "organizer_verification_id",
                table: "resale_listings",
                type: "character varying(36)",
                maxLength: 36,
                nullable: true);

            // Production uses SeedMode=Keep, so existing demo rows are not
            // overwritten by DatabaseSeeder. Backfill their durable Organizer
            // bindings in the migration itself.
            migrationBuilder.Sql("""
                UPDATE resale_listings
                SET organizer_verification_id = CASE original_ticket_code
                        WHEN 'ATSH-GA-999' THEN 'd1000000-0000-0000-0000-000000000001'
                        WHEN 'ATSH-GA-001' THEN 'd1000000-0000-0000-0000-000000000002'
                        WHEN 'ATSH-GA-002' THEN 'd1000000-0000-0000-0000-000000000003'
                    END,
                    organizer_lock_id = CASE original_ticket_code
                        WHEN 'ATSH-GA-999' THEN 'd2000000-0000-0000-0000-000000000001'
                        WHEN 'ATSH-GA-001' THEN 'd2000000-0000-0000-0000-000000000002'
                        WHEN 'ATSH-GA-002' THEN 'd2000000-0000-0000-0000-000000000003'
                    END,
                    organizer_lock_generation = 1
                WHERE original_ticket_code IN ('ATSH-GA-999', 'ATSH-GA-001', 'ATSH-GA-002');
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "organizer_lock_generation",
                table: "resale_listings");

            migrationBuilder.DropColumn(
                name: "organizer_lock_id",
                table: "resale_listings");

            migrationBuilder.DropColumn(
                name: "organizer_verification_id",
                table: "resale_listings");
        }
    }
}
