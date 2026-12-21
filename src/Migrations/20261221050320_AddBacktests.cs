using System;
using Elysian.Infrastructure.Context;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Elysian.Migrations
{
    /// <inheritdoc />
    public partial class AddBacktests : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "BacktestRun",
                columns: table => new
                {
                    BacktestRunId = table.Column<int>(type: "int", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    UserId = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: false),
                    ScannerId = table.Column<int>(type: "int", nullable: false),
                    ScannerVersionId = table.Column<int>(type: "int", nullable: false),
                    State = table.Column<string>(type: "nvarchar(12)", maxLength: 12, nullable: false),
                    QueuedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    StartedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    FinishedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    FromDay = table.Column<DateOnly>(type: "date", nullable: true),
                    ThroughDay = table.Column<DateOnly>(type: "date", nullable: true),
                    Stocks = table.Column<int>(type: "int", nullable: false),
                    StockDays = table.Column<int>(type: "int", nullable: false),
                    Signals = table.Column<int>(type: "int", nullable: false),
                    Added = table.Column<int>(type: "int", nullable: false),
                    BaseDays = table.Column<int>(type: "int", nullable: false),
                    BaseHits = table.Column<int>(type: "int", nullable: false),
                    BaseInvalidated = table.Column<int>(type: "int", nullable: false),
                    BaseExpired = table.Column<int>(type: "int", nullable: false),
                    BaseNeverTriggered = table.Column<int>(type: "int", nullable: false),
                    Engine = table.Column<int>(type: "int", nullable: false),
                    Milliseconds = table.Column<int>(type: "int", nullable: false),
                    SkippedJson = table.Column<string>(type: "nvarchar(max)", nullable: true),
                    Error = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: true),
                    TenantId = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_BacktestRun", x => x.BacktestRunId);
                });

            migrationBuilder.CreateIndex(
                name: "IX_BacktestRun_Tenant_State",
                table: "BacktestRun",
                columns: new[] { "TenantId", "State" });

            migrationBuilder.CreateIndex(
                name: "IX_BacktestRun_Tenant_User_Version",
                table: "BacktestRun",
                columns: new[] { "TenantId", "UserId", "ScannerVersionId", "QueuedAt" });

            // One person's backtests: each site sees only its own
            migrationBuilder.AddTenantRowLevelSecurity("BacktestRun", strict: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTenantRowLevelSecurity("BacktestRun");

            migrationBuilder.DropTable(
                name: "BacktestRun");
        }
    }
}
