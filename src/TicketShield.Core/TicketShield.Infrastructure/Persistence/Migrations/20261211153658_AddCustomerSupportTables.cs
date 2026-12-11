using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TicketShield.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddCustomerSupportTables : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "opened_by_staff_id",
                table: "disputes",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "opened_on_behalf",
                table: "disputes",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.CreateTable(
                name: "support_requests",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    code = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    user_id = table.Column<Guid>(type: "uuid", nullable: false),
                    category = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    status = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    subject = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    description = table.Column<string>(type: "character varying(4000)", maxLength: 4000, nullable: false),
                    related_escrow_id = table.Column<Guid>(type: "uuid", nullable: true),
                    related_listing_id = table.Column<Guid>(type: "uuid", nullable: true),
                    related_verification_id = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    related_dispute_id = table.Column<Guid>(type: "uuid", nullable: true),
                    payment_reference = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    attachment_url = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                    assigned_staff_id = table.Column<Guid>(type: "uuid", nullable: true),
                    escalated_by_staff_id = table.Column<Guid>(type: "uuid", nullable: true),
                    escalated_to_admin = table.Column<bool>(type: "boolean", nullable: false),
                    resolution_code = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    resolution_summary = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: true),
                    closed_reason = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    resolved_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    closed_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    email_resend_count = table.Column<int>(type: "integer", nullable: false),
                    reopen_count = table.Column<int>(type: "integer", nullable: false),
                    buyer_confirmed_dispute_convert = table.Column<bool>(type: "boolean", nullable: false),
                    version = table.Column<int>(type: "integer", nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_support_requests", x => x.id);
                    table.ForeignKey(
                        name: "fk_support_requests_shadow_users_assigned_staff_id",
                        column: x => x.assigned_staff_id,
                        principalTable: "shadow_users",
                        principalColumn: "id",
                        onDelete: ReferentialAction.SetNull);
                    table.ForeignKey(
                        name: "fk_support_requests_shadow_users_user_id",
                        column: x => x.user_id,
                        principalTable: "shadow_users",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "support_request_messages",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    support_request_id = table.Column<Guid>(type: "uuid", nullable: false),
                    sender_id = table.Column<Guid>(type: "uuid", nullable: true),
                    sender_role = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    content = table.Column<string>(type: "character varying(4000)", maxLength: 4000, nullable: false),
                    attachment_url = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                    is_internal = table.Column<bool>(type: "boolean", nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_support_request_messages", x => x.id);
                    table.ForeignKey(
                        name: "fk_support_request_messages_shadow_users_sender_id",
                        column: x => x.sender_id,
                        principalTable: "shadow_users",
                        principalColumn: "id",
                        onDelete: ReferentialAction.SetNull);
                    table.ForeignKey(
                        name: "fk_support_request_messages_support_requests_support_request_id",
                        column: x => x.support_request_id,
                        principalTable: "support_requests",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "ix_support_request_messages_sender_id",
                table: "support_request_messages",
                column: "sender_id");

            migrationBuilder.CreateIndex(
                name: "ix_support_request_messages_support_request_id_created_at",
                table: "support_request_messages",
                columns: new[] { "support_request_id", "created_at" });

            migrationBuilder.CreateIndex(
                name: "ix_support_requests_assigned_staff_id",
                table: "support_requests",
                column: "assigned_staff_id");

            migrationBuilder.CreateIndex(
                name: "ix_support_requests_code",
                table: "support_requests",
                column: "code",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_support_requests_status_created_at",
                table: "support_requests",
                columns: new[] { "status", "created_at" });

            migrationBuilder.CreateIndex(
                name: "ix_support_requests_user_id_created_at",
                table: "support_requests",
                columns: new[] { "user_id", "created_at" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "support_request_messages");

            migrationBuilder.DropTable(
                name: "support_requests");

            migrationBuilder.DropColumn(
                name: "opened_by_staff_id",
                table: "disputes");

            migrationBuilder.DropColumn(
                name: "opened_on_behalf",
                table: "disputes");
        }
    }
}
