using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MockOrganizer.API.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddTransferLineageToMockTicket : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "previous_ticket_code",
                table: "mock_tickets",
                type: "character varying(128)",
                maxLength: 128,
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "transferred_at",
                table: "mock_tickets",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "ix_mock_tickets_previous_ticket_code",
                table: "mock_tickets",
                column: "previous_ticket_code");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "ix_mock_tickets_previous_ticket_code",
                table: "mock_tickets");

            migrationBuilder.DropColumn(
                name: "previous_ticket_code",
                table: "mock_tickets");

            migrationBuilder.DropColumn(
                name: "transferred_at",
                table: "mock_tickets");
        }
    }
}
