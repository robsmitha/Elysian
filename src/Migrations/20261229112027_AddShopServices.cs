using System;
using Elysian.Infrastructure.Context;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Elysian.Migrations
{
    /// <inheritdoc />
    public partial class AddShopServices : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // A row that is already there is given what a new one starts with (the defaults in ShopLocation and ShopSetting)
            migrationBuilder.AddColumn<int>(
                name: "ServiceCancelHours",
                table: "ShopSetting",
                type: "int",
                nullable: false,
                defaultValue: 24);

            migrationBuilder.AddColumn<bool>(
                name: "ServicesFollowCalendar",
                table: "ShopSetting",
                type: "bit",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<bool>(
                name: "TipsOnServices",
                table: "ShopSetting",
                type: "bit",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<string>(
                name: "CalendarEventId",
                table: "ShopOrder",
                type: "nvarchar(200)",
                maxLength: 200,
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "DepositCents",
                table: "ShopOrder",
                type: "bigint",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "RemindedAt",
                table: "ShopOrder",
                type: "datetimeoffset",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ServiceAt",
                table: "ShopOrder",
                type: "nvarchar(16)",
                maxLength: 16,
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "ServiceCapacity",
                table: "ShopLocation",
                type: "int",
                nullable: false,
                defaultValue: 1);

            migrationBuilder.AddColumn<int>(
                name: "ServiceDaysAhead",
                table: "ShopLocation",
                type: "int",
                nullable: false,
                defaultValue: 30);

            migrationBuilder.AddColumn<int>(
                name: "ServiceLeadMinutes",
                table: "ShopLocation",
                type: "int",
                nullable: false,
                defaultValue: 120);

            migrationBuilder.AddColumn<int>(
                name: "ServiceStepMinutes",
                table: "ShopLocation",
                type: "int",
                nullable: false,
                defaultValue: 30);

            migrationBuilder.AddColumn<bool>(
                name: "ServicesEnabled",
                table: "ShopLocation",
                type: "bit",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<long>(
                name: "DepositCents",
                table: "ShopItem",
                type: "bigint",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ServicePlace",
                table: "ShopItem",
                type: "nvarchar(16)",
                maxLength: 16,
                nullable: true);

            migrationBuilder.CreateTable(
                name: "ShopAppointmentSlot",
                columns: table => new
                {
                    ShopAppointmentSlotId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    TenantId = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    BusinessLocationId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Start = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    Lane = table.Column<int>(type: "int", nullable: false),
                    ShopOrderId = table.Column<Guid>(type: "uniqueidentifier", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ShopAppointmentSlot", x => x.ShopAppointmentSlotId);
                });

            migrationBuilder.CreateIndex(
                name: "AK_ShopAppointmentSlot_Start",
                table: "ShopAppointmentSlot",
                columns: new[] { "TenantId", "BusinessLocationId", "Start", "Lane" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_ShopAppointmentSlot_Order",
                table: "ShopAppointmentSlot",
                columns: new[] { "TenantId", "ShopOrderId" });

            // Each site's appointments are its own: the database itself refuses a read or a write for another tenant
            migrationBuilder.AddTenantRowLevelSecurity("ShopAppointmentSlot", strict: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTenantRowLevelSecurity("ShopAppointmentSlot");

            migrationBuilder.DropTable(
                name: "ShopAppointmentSlot");

            migrationBuilder.DropColumn(
                name: "ServiceCancelHours",
                table: "ShopSetting");

            migrationBuilder.DropColumn(
                name: "ServicesFollowCalendar",
                table: "ShopSetting");

            migrationBuilder.DropColumn(
                name: "TipsOnServices",
                table: "ShopSetting");

            migrationBuilder.DropColumn(
                name: "CalendarEventId",
                table: "ShopOrder");

            migrationBuilder.DropColumn(
                name: "DepositCents",
                table: "ShopOrder");

            migrationBuilder.DropColumn(
                name: "RemindedAt",
                table: "ShopOrder");

            migrationBuilder.DropColumn(
                name: "ServiceAt",
                table: "ShopOrder");

            migrationBuilder.DropColumn(
                name: "ServiceCapacity",
                table: "ShopLocation");

            migrationBuilder.DropColumn(
                name: "ServiceDaysAhead",
                table: "ShopLocation");

            migrationBuilder.DropColumn(
                name: "ServiceLeadMinutes",
                table: "ShopLocation");

            migrationBuilder.DropColumn(
                name: "ServiceStepMinutes",
                table: "ShopLocation");

            migrationBuilder.DropColumn(
                name: "ServicesEnabled",
                table: "ShopLocation");

            migrationBuilder.DropColumn(
                name: "DepositCents",
                table: "ShopItem");

            migrationBuilder.DropColumn(
                name: "ServicePlace",
                table: "ShopItem");
        }
    }
}
