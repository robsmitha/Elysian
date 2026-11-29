using System;
using Elysian.Infrastructure.Context;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Elysian.Migrations
{
    /// <inheritdoc />
    public partial class AddBookingPayment : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "CalendarSyncedAt",
                table: "SessionBooking",
                type: "datetimeoffset",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "DepositCents",
                table: "SessionBooking",
                type: "int",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "HoldEndsAt",
                table: "SessionBooking",
                type: "datetimeoffset",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "LinkTokenHash",
                table: "SessionBooking",
                type: "nvarchar(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.CreateTable(
                name: "BookingPayment",
                columns: table => new
                {
                    BookingPaymentId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    TenantId = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    SessionBookingId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    AmountCents = table.Column<int>(type: "int", nullable: false),
                    Currency = table.Column<string>(type: "nvarchar(3)", maxLength: 3, nullable: false),
                    IsLive = table.Column<bool>(type: "bit", nullable: false),
                    CheckoutSessionId = table.Column<string>(type: "nvarchar(128)", maxLength: 128, nullable: false),
                    PaymentId = table.Column<string>(type: "nvarchar(128)", maxLength: 128, nullable: true),
                    Status = table.Column<string>(type: "nvarchar(32)", maxLength: 32, nullable: false),
                    ExpiresAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    PaidAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    CreatedByUserId = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    ModifiedByUserId = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    ModifiedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    IsDeleted = table.Column<bool>(type: "bit", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_BookingPayment", x => x.BookingPaymentId);
                });

            migrationBuilder.CreateIndex(
                name: "IX_SessionBooking_Hold",
                table: "SessionBooking",
                columns: new[] { "Status", "HoldEndsAt" },
                filter: "[HoldEndsAt] IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_SessionBooking_LinkToken",
                table: "SessionBooking",
                columns: new[] { "LinkTokenHash", "TenantId" },
                filter: "[LinkTokenHash] IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "AK_BookingPayment_CheckoutSession",
                table: "BookingPayment",
                column: "CheckoutSessionId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_BookingPayment_Booking",
                table: "BookingPayment",
                columns: new[] { "TenantId", "SessionBookingId" });

            // Strict from the start: only hosts that declare their tenant on every connection ever use it
            migrationBuilder.AddTenantRowLevelSecurity("BookingPayment", strict: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTenantRowLevelSecurity("BookingPayment");

            migrationBuilder.DropTable(
                name: "BookingPayment");

            migrationBuilder.DropIndex(
                name: "IX_SessionBooking_Hold",
                table: "SessionBooking");

            migrationBuilder.DropIndex(
                name: "IX_SessionBooking_LinkToken",
                table: "SessionBooking");

            migrationBuilder.DropColumn(
                name: "CalendarSyncedAt",
                table: "SessionBooking");

            migrationBuilder.DropColumn(
                name: "DepositCents",
                table: "SessionBooking");

            migrationBuilder.DropColumn(
                name: "HoldEndsAt",
                table: "SessionBooking");

            migrationBuilder.DropColumn(
                name: "LinkTokenHash",
                table: "SessionBooking");
        }
    }
}
