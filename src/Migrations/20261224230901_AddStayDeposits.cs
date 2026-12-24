using System;
using Elysian.Infrastructure.Context;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Elysian.Migrations
{
    /// <inheritdoc />
    public partial class AddStayDeposits : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<long>(
                name: "SecurityDepositCents",
                table: "StayProperty",
                type: "bigint",
                nullable: false,
                defaultValue: 0L);

            migrationBuilder.AddColumn<long>(
                name: "SecurityDepositCents",
                table: "StayPayment",
                type: "bigint",
                nullable: false,
                defaultValue: 0L);

            migrationBuilder.AddColumn<string>(
                name: "CancelPolicy",
                table: "StayBooking",
                type: "nvarchar(16)",
                maxLength: 16,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "CancelTermsJson",
                table: "StayBooking",
                type: "nvarchar(400)",
                maxLength: 400,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "CancelledBy",
                table: "StayBooking",
                type: "nvarchar(16)",
                maxLength: 16,
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "DepositKeptCents",
                table: "StayBooking",
                type: "bigint",
                nullable: false,
                defaultValue: 0L);

            migrationBuilder.AddColumn<string>(
                name: "DepositKeptNote",
                table: "StayBooking",
                type: "nvarchar(500)",
                maxLength: 500,
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "DepositNeedsOwnerAt",
                table: "StayBooking",
                type: "datetimeoffset",
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "DepositPaidCents",
                table: "StayBooking",
                type: "bigint",
                nullable: false,
                defaultValue: 0L);

            migrationBuilder.AddColumn<DateOnly>(
                name: "DepositReturnOn",
                table: "StayBooking",
                type: "date",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "DepositReturnedAt",
                table: "StayBooking",
                type: "datetimeoffset",
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "SecurityDepositCents",
                table: "StayBooking",
                type: "bigint",
                nullable: false,
                defaultValue: 0L);

            migrationBuilder.CreateTable(
                name: "StayRefund",
                columns: table => new
                {
                    StayRefundId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    TenantId = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    StayBookingId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    StayPaymentId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    AmountCents = table.Column<long>(type: "bigint", nullable: false),
                    Reason = table.Column<string>(type: "nvarchar(16)", maxLength: 16, nullable: false),
                    Status = table.Column<string>(type: "nvarchar(16)", maxLength: 16, nullable: false),
                    RequestedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    Attempt = table.Column<int>(type: "int", nullable: false),
                    CompletedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    CreatedByUserId = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    ModifiedByUserId = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    ModifiedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    IsDeleted = table.Column<bool>(type: "bit", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_StayRefund", x => x.StayRefundId);
                });

            migrationBuilder.CreateIndex(
                name: "AK_StayRefund_Deposit",
                table: "StayRefund",
                columns: new[] { "TenantId", "StayBookingId" },
                unique: true,
                filter: "[Reason] = N'deposit'");

            migrationBuilder.CreateIndex(
                name: "IX_StayRefund_Booking",
                table: "StayRefund",
                columns: new[] { "TenantId", "StayBookingId", "Reason" });

            migrationBuilder.AddTenantRowLevelSecurity("StayRefund", strict: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTenantRowLevelSecurity("StayRefund");

            migrationBuilder.DropTable(
                name: "StayRefund");

            migrationBuilder.DropColumn(
                name: "SecurityDepositCents",
                table: "StayProperty");

            migrationBuilder.DropColumn(
                name: "SecurityDepositCents",
                table: "StayPayment");

            migrationBuilder.DropColumn(
                name: "CancelPolicy",
                table: "StayBooking");

            migrationBuilder.DropColumn(
                name: "CancelTermsJson",
                table: "StayBooking");

            migrationBuilder.DropColumn(
                name: "CancelledBy",
                table: "StayBooking");

            migrationBuilder.DropColumn(
                name: "DepositKeptCents",
                table: "StayBooking");

            migrationBuilder.DropColumn(
                name: "DepositKeptNote",
                table: "StayBooking");

            migrationBuilder.DropColumn(
                name: "DepositNeedsOwnerAt",
                table: "StayBooking");

            migrationBuilder.DropColumn(
                name: "DepositPaidCents",
                table: "StayBooking");

            migrationBuilder.DropColumn(
                name: "DepositReturnOn",
                table: "StayBooking");

            migrationBuilder.DropColumn(
                name: "DepositReturnedAt",
                table: "StayBooking");

            migrationBuilder.DropColumn(
                name: "SecurityDepositCents",
                table: "StayBooking");
        }
    }
}
