using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Elysian.Migrations
{
    /// <inheritdoc />
    public partial class AddBookingApproval : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "ApprovedAt",
                table: "SessionBooking",
                type: "datetimeoffset",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "PaidOutsideAt",
                table: "SessionBooking",
                type: "datetimeoffset",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "DepositCents",
                table: "ProductSession",
                type: "int",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "RefundedAt",
                table: "BookingPayment",
                type: "datetimeoffset",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "RefundedCents",
                table: "BookingPayment",
                type: "int",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "ApprovedAt",
                table: "SessionBooking");

            migrationBuilder.DropColumn(
                name: "PaidOutsideAt",
                table: "SessionBooking");

            migrationBuilder.DropColumn(
                name: "DepositCents",
                table: "ProductSession");

            migrationBuilder.DropColumn(
                name: "RefundedAt",
                table: "BookingPayment");

            migrationBuilder.DropColumn(
                name: "RefundedCents",
                table: "BookingPayment");
        }
    }
}
