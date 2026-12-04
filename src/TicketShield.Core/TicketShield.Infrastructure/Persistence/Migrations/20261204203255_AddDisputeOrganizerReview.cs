using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TicketShield.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddDisputeOrganizerReview : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "organizer_forward_note",
                table: "disputes",
                type: "character varying(1000)",
                maxLength: 1000,
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "organizer_forwarded_at",
                table: "disputes",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "organizer_responded_at",
                table: "disputes",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "organizer_response_note",
                table: "disputes",
                type: "character varying(1500)",
                maxLength: 1500,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "organizer_review_status",
                table: "disputes",
                type: "character varying(40)",
                maxLength: 40,
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "organizer_forward_note",
                table: "disputes");

            migrationBuilder.DropColumn(
                name: "organizer_forwarded_at",
                table: "disputes");

            migrationBuilder.DropColumn(
                name: "organizer_responded_at",
                table: "disputes");

            migrationBuilder.DropColumn(
                name: "organizer_response_note",
                table: "disputes");

            migrationBuilder.DropColumn(
                name: "organizer_review_status",
                table: "disputes");
        }
    }
}
