using System;
using Elysian.Infrastructure.Context;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Elysian.Migrations
{
    /// <inheritdoc />
    public partial class AddStayPayments : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "ClientRequestId",
                table: "StayBooking",
                type: "nvarchar(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "ConfirmedAt",
                table: "StayBooking",
                type: "datetimeoffset",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "HoldEndsAt",
                table: "StayBooking",
                type: "datetimeoffset",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "PaidAt",
                table: "StayBooking",
                type: "datetimeoffset",
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "PaidCents",
                table: "StayBooking",
                type: "bigint",
                nullable: false,
                defaultValue: 0L);

            migrationBuilder.AddColumn<string>(
                name: "PaidMethod",
                table: "StayBooking",
                type: "nvarchar(16)",
                maxLength: 16,
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "RefundedAt",
                table: "StayBooking",
                type: "datetimeoffset",
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "RefundedCents",
                table: "StayBooking",
                type: "bigint",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "StayBookingLink",
                columns: table => new
                {
                    StayBookingLinkId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    TenantId = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    StayBookingId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    TokenHash = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_StayBookingLink", x => x.StayBookingLinkId);
                });

            migrationBuilder.CreateTable(
                name: "StayPayment",
                columns: table => new
                {
                    StayPaymentId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    TenantId = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    StayBookingId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Kind = table.Column<string>(type: "nvarchar(16)", maxLength: 16, nullable: false),
                    AmountCents = table.Column<long>(type: "bigint", nullable: false),
                    IsLive = table.Column<bool>(type: "bit", nullable: false),
                    StripeAccountId = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    CheckoutSessionId = table.Column<string>(type: "nvarchar(255)", maxLength: 255, nullable: false),
                    StripePaymentId = table.Column<string>(type: "nvarchar(255)", maxLength: 255, nullable: true),
                    Status = table.Column<string>(type: "nvarchar(16)", maxLength: 16, nullable: false),
                    Attempt = table.Column<int>(type: "int", nullable: false),
                    ExpiresAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    PaidAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    RefundedCents = table.Column<long>(type: "bigint", nullable: true),
                    RefundedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    CreatedByUserId = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    ModifiedByUserId = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    ModifiedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    IsDeleted = table.Column<bool>(type: "bit", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_StayPayment", x => x.StayPaymentId);
                });

            migrationBuilder.CreateIndex(
                name: "AK_StayBooking_Request",
                table: "StayBooking",
                columns: new[] { "TenantId", "ClientRequestId" },
                unique: true,
                filter: "[ClientRequestId] IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_StayBooking_Hold",
                table: "StayBooking",
                columns: new[] { "Status", "HoldEndsAt" });

            migrationBuilder.CreateIndex(
                name: "AK_StayBookingLink_Token",
                table: "StayBookingLink",
                column: "TokenHash",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_StayBookingLink_Booking",
                table: "StayBookingLink",
                columns: new[] { "TenantId", "StayBookingId" });

            migrationBuilder.CreateIndex(
                name: "AK_StayPayment_Attempt",
                table: "StayPayment",
                columns: new[] { "TenantId", "StayBookingId", "Attempt" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "AK_StayPayment_Session",
                table: "StayPayment",
                column: "CheckoutSessionId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_StayPayment_Status",
                table: "StayPayment",
                columns: new[] { "TenantId", "Status" });

            // A site's payments and the keys to its guests' bookings are its own from the first row: no other tenant's connection can see or write them
            migrationBuilder.AddTenantRowLevelSecurity("StayBookingLink", strict: true);
            migrationBuilder.AddTenantRowLevelSecurity("StayPayment", strict: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTenantRowLevelSecurity("StayPayment");
            migrationBuilder.DropTenantRowLevelSecurity("StayBookingLink");

            migrationBuilder.DropTable(
                name: "StayBookingLink");

            migrationBuilder.DropTable(
                name: "StayPayment");

            migrationBuilder.DropIndex(
                name: "AK_StayBooking_Request",
                table: "StayBooking");

            migrationBuilder.DropIndex(
                name: "IX_StayBooking_Hold",
                table: "StayBooking");

            migrationBuilder.DropColumn(
                name: "ClientRequestId",
                table: "StayBooking");

            migrationBuilder.DropColumn(
                name: "ConfirmedAt",
                table: "StayBooking");

            migrationBuilder.DropColumn(
                name: "HoldEndsAt",
                table: "StayBooking");

            migrationBuilder.DropColumn(
                name: "PaidAt",
                table: "StayBooking");

            migrationBuilder.DropColumn(
                name: "PaidCents",
                table: "StayBooking");

            migrationBuilder.DropColumn(
                name: "PaidMethod",
                table: "StayBooking");

            migrationBuilder.DropColumn(
                name: "RefundedAt",
                table: "StayBooking");

            migrationBuilder.DropColumn(
                name: "RefundedCents",
                table: "StayBooking");
        }
    }
}
