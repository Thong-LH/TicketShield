using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TicketShield.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class SupportWorkflowOverhaul : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                UPDATE support_requests
                SET status = 'InProgress', updated_at = CURRENT_TIMESTAMP
                WHERE status = 'WaitingForUser';

                UPDATE support_requests
                SET resolved_at = updated_at
                WHERE status = 'Resolved' AND resolved_at IS NULL;

                UPDATE support_request_messages
                SET is_internal = TRUE
                WHERE sender_role = 'System' AND is_internal = FALSE;
                """);

            migrationBuilder.CreateIndex(
                name: "ix_support_requests_status_resolved_at",
                table: "support_requests",
                columns: new[] { "status", "resolved_at" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "ix_support_requests_status_resolved_at",
                table: "support_requests");
        }
    }
}
