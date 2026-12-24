using System;
using Elysian.Infrastructure.Context;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Elysian.Migrations
{
    /// <inheritdoc />
    public partial class AddStayCalendar : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "CheckInDays",
                table: "StayProperty",
                type: "nvarchar(max)",
                nullable: false,
                defaultValue: "[]");

            migrationBuilder.AddColumn<long>(
                name: "CleaningFeeCents",
                table: "StayProperty",
                type: "bigint",
                nullable: false,
                defaultValue: 0L);

            migrationBuilder.AddColumn<int>(
                name: "MaxAdvanceDays",
                table: "StayProperty",
                type: "int",
                nullable: false,
                defaultValue: 365);

            migrationBuilder.AddColumn<int>(
                name: "MaxNights",
                table: "StayProperty",
                type: "int",
                nullable: false,
                defaultValue: 30);

            migrationBuilder.AddColumn<int>(
                name: "MinNights",
                table: "StayProperty",
                type: "int",
                nullable: false,
                defaultValue: 1);

            migrationBuilder.AddColumn<int>(
                name: "MinNoticeDays",
                table: "StayProperty",
                type: "int",
                nullable: false,
                defaultValue: 1);

            migrationBuilder.AddColumn<long>(
                name: "NightlyRateCents",
                table: "StayProperty",
                type: "bigint",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "TaxesJson",
                table: "StayProperty",
                type: "nvarchar(max)",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "WeekendNights",
                table: "StayProperty",
                type: "nvarchar(max)",
                nullable: false,
                defaultValue: "[5,6]");

            migrationBuilder.AddColumn<long>(
                name: "WeekendRateCents",
                table: "StayProperty",
                type: "bigint",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "StayBlock",
                columns: table => new
                {
                    StayBlockId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    TenantId = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    StayPropertyId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Start = table.Column<DateOnly>(type: "date", nullable: false),
                    End = table.Column<DateOnly>(type: "date", nullable: false),
                    Note = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: true),
                    Source = table.Column<string>(type: "nvarchar(16)", maxLength: 16, nullable: false),
                    CreatedByUserId = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    ModifiedByUserId = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    ModifiedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    IsDeleted = table.Column<bool>(type: "bit", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_StayBlock", x => x.StayBlockId);
                });

            migrationBuilder.CreateTable(
                name: "StayBooking",
                columns: table => new
                {
                    StayBookingId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    TenantId = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    Reference = table.Column<string>(type: "nvarchar(16)", maxLength: 16, nullable: false),
                    StayPropertyId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    PropertyName = table.Column<string>(type: "nvarchar(120)", maxLength: 120, nullable: false),
                    PropertySlug = table.Column<string>(type: "nvarchar(120)", maxLength: 120, nullable: false),
                    CheckIn = table.Column<DateOnly>(type: "date", nullable: false),
                    CheckOut = table.Column<DateOnly>(type: "date", nullable: false),
                    Guests = table.Column<int>(type: "int", nullable: false),
                    GuestName = table.Column<string>(type: "nvarchar(120)", maxLength: 120, nullable: false),
                    GuestEmail = table.Column<string>(type: "nvarchar(254)", maxLength: 254, nullable: true),
                    GuestPhone = table.Column<string>(type: "nvarchar(40)", maxLength: 40, nullable: true),
                    GuestNote = table.Column<string>(type: "nvarchar(2000)", maxLength: 2000, nullable: true),
                    OwnerNote = table.Column<string>(type: "nvarchar(2000)", maxLength: 2000, nullable: true),
                    Status = table.Column<string>(type: "nvarchar(16)", maxLength: 16, nullable: false),
                    Source = table.Column<string>(type: "nvarchar(16)", maxLength: 16, nullable: false),
                    QuoteJson = table.Column<string>(type: "nvarchar(max)", nullable: true),
                    TotalCents = table.Column<long>(type: "bigint", nullable: false),
                    Currency = table.Column<string>(type: "nvarchar(3)", maxLength: 3, nullable: false),
                    CancelledAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    CancelReason = table.Column<string>(type: "nvarchar(500)", maxLength: 500, nullable: true),
                    CreatedByUserId = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    ModifiedByUserId = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    ModifiedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    IsDeleted = table.Column<bool>(type: "bit", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_StayBooking", x => x.StayBookingId);
                });

            migrationBuilder.CreateTable(
                name: "StayNight",
                columns: table => new
                {
                    StayNightId = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    TenantId = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    StayPropertyId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Night = table.Column<DateOnly>(type: "date", nullable: false),
                    StayBookingId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    StayBlockId = table.Column<Guid>(type: "uniqueidentifier", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_StayNight", x => x.StayNightId);
                });

            migrationBuilder.CreateTable(
                name: "StayRate",
                columns: table => new
                {
                    StayRateId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    TenantId = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    StayPropertyId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Name = table.Column<string>(type: "nvarchar(60)", maxLength: 60, nullable: false),
                    FirstNight = table.Column<DateOnly>(type: "date", nullable: false),
                    LastNight = table.Column<DateOnly>(type: "date", nullable: false),
                    NightlyRateCents = table.Column<long>(type: "bigint", nullable: false),
                    WeekendRateCents = table.Column<long>(type: "bigint", nullable: true),
                    MinNights = table.Column<int>(type: "int", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_StayRate", x => x.StayRateId);
                    table.ForeignKey(
                        name: "FK_StayRate_StayProperty_StayPropertyId",
                        column: x => x.StayPropertyId,
                        principalTable: "StayProperty",
                        principalColumn: "StayPropertyId",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_StayBlock_Property",
                table: "StayBlock",
                columns: new[] { "TenantId", "StayPropertyId", "Start" });

            migrationBuilder.CreateIndex(
                name: "AK_StayBooking_Reference",
                table: "StayBooking",
                columns: new[] { "TenantId", "Reference" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_StayBooking_CheckOut",
                table: "StayBooking",
                columns: new[] { "TenantId", "CheckOut" });

            migrationBuilder.CreateIndex(
                name: "IX_StayBooking_Property",
                table: "StayBooking",
                columns: new[] { "TenantId", "StayPropertyId", "CheckIn" });

            migrationBuilder.CreateIndex(
                name: "AK_StayNight_Property_Night",
                table: "StayNight",
                columns: new[] { "TenantId", "StayPropertyId", "Night" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_StayNight_Block",
                table: "StayNight",
                columns: new[] { "TenantId", "StayBlockId" });

            migrationBuilder.CreateIndex(
                name: "IX_StayNight_Booking",
                table: "StayNight",
                columns: new[] { "TenantId", "StayBookingId" });

            migrationBuilder.CreateIndex(
                name: "IX_StayRate_Property",
                table: "StayRate",
                columns: new[] { "TenantId", "StayPropertyId", "FirstNight" });

            migrationBuilder.CreateIndex(
                name: "IX_StayRate_StayPropertyId",
                table: "StayRate",
                column: "StayPropertyId");

            // A site's own calendar: it reads and writes only its own rows, and a connection that names no site none
            migrationBuilder.AddTenantRowLevelSecurity("StayBlock", strict: true);
            migrationBuilder.AddTenantRowLevelSecurity("StayBooking", strict: true);
            migrationBuilder.AddTenantRowLevelSecurity("StayNight", strict: true);
            migrationBuilder.AddTenantRowLevelSecurity("StayRate", strict: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTenantRowLevelSecurity("StayRate");
            migrationBuilder.DropTenantRowLevelSecurity("StayNight");
            migrationBuilder.DropTenantRowLevelSecurity("StayBooking");
            migrationBuilder.DropTenantRowLevelSecurity("StayBlock");

            migrationBuilder.DropTable(
                name: "StayBlock");

            migrationBuilder.DropTable(
                name: "StayBooking");

            migrationBuilder.DropTable(
                name: "StayNight");

            migrationBuilder.DropTable(
                name: "StayRate");

            migrationBuilder.DropColumn(
                name: "CheckInDays",
                table: "StayProperty");

            migrationBuilder.DropColumn(
                name: "CleaningFeeCents",
                table: "StayProperty");

            migrationBuilder.DropColumn(
                name: "MaxAdvanceDays",
                table: "StayProperty");

            migrationBuilder.DropColumn(
                name: "MaxNights",
                table: "StayProperty");

            migrationBuilder.DropColumn(
                name: "MinNights",
                table: "StayProperty");

            migrationBuilder.DropColumn(
                name: "MinNoticeDays",
                table: "StayProperty");

            migrationBuilder.DropColumn(
                name: "NightlyRateCents",
                table: "StayProperty");

            migrationBuilder.DropColumn(
                name: "TaxesJson",
                table: "StayProperty");

            migrationBuilder.DropColumn(
                name: "WeekendNights",
                table: "StayProperty");

            migrationBuilder.DropColumn(
                name: "WeekendRateCents",
                table: "StayProperty");
        }
    }
}
