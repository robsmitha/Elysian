using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Elysian.Migrations
{
    /// <inheritdoc />
    public partial class AddStayRequests : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "ApprovedAt",
                table: "StayBooking",
                type: "datetimeoffset",
                nullable: true);

            migrationBuilder.AddColumn<DateOnly>(
                name: "BalanceDueOn",
                table: "StayBooking",
                type: "date",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "BalanceOverdueAt",
                table: "StayBooking",
                type: "datetimeoffset",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "BalanceRemindedAt",
                table: "StayBooking",
                type: "datetimeoffset",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ConfirmMode",
                table: "StayBooking",
                type: "nvarchar(16)",
                maxLength: 16,
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "DueNowCents",
                table: "StayBooking",
                type: "bigint",
                nullable: false,
                defaultValue: 0L);

            migrationBuilder.AddColumn<long>(
                name: "OtherPaidCents",
                table: "StayBooking",
                type: "bigint",
                nullable: false,
                defaultValue: 0L);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "ApprovedAt",
                table: "StayBooking");

            migrationBuilder.DropColumn(
                name: "BalanceDueOn",
                table: "StayBooking");

            migrationBuilder.DropColumn(
                name: "BalanceOverdueAt",
                table: "StayBooking");

            migrationBuilder.DropColumn(
                name: "BalanceRemindedAt",
                table: "StayBooking");

            migrationBuilder.DropColumn(
                name: "ConfirmMode",
                table: "StayBooking");

            migrationBuilder.DropColumn(
                name: "DueNowCents",
                table: "StayBooking");

            migrationBuilder.DropColumn(
                name: "OtherPaidCents",
                table: "StayBooking");
        }
    }
}
