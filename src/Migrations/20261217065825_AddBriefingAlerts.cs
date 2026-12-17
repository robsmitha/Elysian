using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Elysian.Migrations
{
    /// <inheritdoc />
    public partial class AddBriefingAlerts : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // Alerts (Phase 4): off for everyone until they turn them on, with the plan's defaults ready when they do
            migrationBuilder.AddColumn<string>(
                name: "AlertKinds",
                table: "BriefingSettings",
                type: "nvarchar(100)",
                maxLength: 100,
                nullable: false,
                defaultValue: "filings,moves");

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "AlertsCheckedAt",
                table: "BriefingSettings",
                type: "datetimeoffset",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "AlertsOn",
                table: "BriefingSettings",
                type: "bit",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<int>(
                name: "AlertsPerDay",
                table: "BriefingSettings",
                type: "int",
                nullable: false,
                defaultValue: 3);

            migrationBuilder.AddColumn<TimeOnly>(
                name: "QuietFrom",
                table: "BriefingSettings",
                type: "time",
                nullable: false,
                defaultValue: new TimeOnly(21, 0, 0));

            migrationBuilder.AddColumn<TimeOnly>(
                name: "QuietTo",
                table: "BriefingSettings",
                type: "time",
                nullable: false,
                defaultValue: new TimeOnly(7, 0, 0));
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "AlertKinds",
                table: "BriefingSettings");

            migrationBuilder.DropColumn(
                name: "AlertsCheckedAt",
                table: "BriefingSettings");

            migrationBuilder.DropColumn(
                name: "AlertsOn",
                table: "BriefingSettings");

            migrationBuilder.DropColumn(
                name: "AlertsPerDay",
                table: "BriefingSettings");

            migrationBuilder.DropColumn(
                name: "QuietFrom",
                table: "BriefingSettings");

            migrationBuilder.DropColumn(
                name: "QuietTo",
                table: "BriefingSettings");
        }
    }
}
