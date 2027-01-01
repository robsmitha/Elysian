using System;
using Elysian.Infrastructure.Context;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Elysian.Migrations
{
    /// <inheritdoc />
    public partial class AddMarketDaily : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "Reasons",
                table: "ScanSettings",
                type: "bit",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<string>(
                name: "FactsJson",
                table: "BacktestRun",
                type: "nvarchar(max)",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "MarketEarningsEstimate",
                columns: table => new
                {
                    Symbol = table.Column<string>(type: "nvarchar(16)", maxLength: 16, nullable: false),
                    ReportDate = table.Column<DateOnly>(type: "date", nullable: false),
                    SeenOn = table.Column<DateOnly>(type: "date", nullable: false),
                    Hour = table.Column<string>(type: "nvarchar(16)", maxLength: 16, nullable: true),
                    EpsEstimate = table.Column<decimal>(type: "decimal(18,4)", nullable: true),
                    RevenueEstimate = table.Column<decimal>(type: "decimal(20,2)", nullable: true),
                    SavedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_MarketEarningsEstimate", x => new { x.Symbol, x.ReportDate, x.SeenOn });
                });

            migrationBuilder.CreateTable(
                name: "MarketEarningsResult",
                columns: table => new
                {
                    Symbol = table.Column<string>(type: "nvarchar(16)", maxLength: 16, nullable: false),
                    ReportedOn = table.Column<DateOnly>(type: "date", nullable: false),
                    When = table.Column<string>(type: "nvarchar(16)", maxLength: 16, nullable: true),
                    AcceptedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    Accession = table.Column<string>(type: "nvarchar(20)", maxLength: 20, nullable: true),
                    EpsActual = table.Column<decimal>(type: "decimal(18,4)", nullable: true),
                    EpsEstimate = table.Column<decimal>(type: "decimal(18,4)", nullable: true),
                    RevenueActual = table.Column<decimal>(type: "decimal(20,2)", nullable: true),
                    RevenueEstimate = table.Column<decimal>(type: "decimal(20,2)", nullable: true),
                    FirstSeenOn = table.Column<DateOnly>(type: "date", nullable: false),
                    SavedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_MarketEarningsResult", x => new { x.Symbol, x.ReportedOn });
                });

            migrationBuilder.CreateTable(
                name: "MarketShortInterest",
                columns: table => new
                {
                    Symbol = table.Column<string>(type: "nvarchar(16)", maxLength: 16, nullable: false),
                    SettlementDate = table.Column<DateOnly>(type: "date", nullable: false),
                    SharesShort = table.Column<long>(type: "bigint", nullable: false),
                    AverageVolume = table.Column<long>(type: "bigint", nullable: true),
                    DaysToCover = table.Column<decimal>(type: "decimal(9,2)", nullable: true),
                    FirstSeenOn = table.Column<DateOnly>(type: "date", nullable: false),
                    Backfilled = table.Column<bool>(type: "bit", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_MarketShortInterest", x => new { x.Symbol, x.SettlementDate });
                });

            migrationBuilder.CreateTable(
                name: "StockNote",
                columns: table => new
                {
                    StockNoteId = table.Column<int>(type: "int", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    UserId = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: false),
                    Symbol = table.Column<string>(type: "nvarchar(16)", maxLength: 16, nullable: false),
                    CurrentVersion = table.Column<int>(type: "int", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    TenantId = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_StockNote", x => x.StockNoteId);
                });

            migrationBuilder.CreateTable(
                name: "StockNoteReading",
                columns: table => new
                {
                    StockNoteReadingId = table.Column<int>(type: "int", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    StockNoteId = table.Column<int>(type: "int", nullable: false),
                    UserId = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: false),
                    Version = table.Column<int>(type: "int", nullable: false),
                    Kind = table.Column<string>(type: "nvarchar(40)", maxLength: 40, nullable: false),
                    Stance = table.Column<string>(type: "nvarchar(16)", maxLength: 16, nullable: false),
                    Quote = table.Column<string>(type: "nvarchar(400)", maxLength: 400, nullable: false),
                    Source = table.Column<string>(type: "nvarchar(60)", maxLength: 60, nullable: false),
                    SourceDate = table.Column<DateOnly>(type: "date", nullable: false),
                    Url = table.Column<string>(type: "nvarchar(500)", maxLength: 500, nullable: true),
                    ReadOn = table.Column<DateOnly>(type: "date", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    TenantId = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_StockNoteReading", x => x.StockNoteReadingId);
                    table.ForeignKey(
                        name: "FK_StockNoteReading_StockNote_StockNoteId",
                        column: x => x.StockNoteId,
                        principalTable: "StockNote",
                        principalColumn: "StockNoteId",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "StockNoteVersion",
                columns: table => new
                {
                    StockNoteVersionId = table.Column<int>(type: "int", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    StockNoteId = table.Column<int>(type: "int", nullable: false),
                    UserId = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: false),
                    Version = table.Column<int>(type: "int", nullable: false),
                    Why = table.Column<string>(type: "nvarchar(1000)", maxLength: 1000, nullable: false),
                    ChangeMind = table.Column<string>(type: "nvarchar(1000)", maxLength: 1000, nullable: false),
                    ChecksJson = table.Column<string>(type: "nvarchar(2000)", maxLength: 2000, nullable: false),
                    ReviewOn = table.Column<DateOnly>(type: "date", nullable: true),
                    CreatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    TenantId = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_StockNoteVersion", x => x.StockNoteVersionId);
                    table.ForeignKey(
                        name: "FK_StockNoteVersion_StockNote_StockNoteId",
                        column: x => x.StockNoteId,
                        principalTable: "StockNote",
                        principalColumn: "StockNoteId",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "AK_StockNote_Tenant_User_Symbol",
                table: "StockNote",
                columns: new[] { "TenantId", "UserId", "Symbol" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_StockNoteReading_StockNoteId",
                table: "StockNoteReading",
                column: "StockNoteId");

            migrationBuilder.CreateIndex(
                name: "IX_StockNoteReading_Tenant_Note_ReadOn",
                table: "StockNoteReading",
                columns: new[] { "TenantId", "StockNoteId", "ReadOn" });

            migrationBuilder.CreateIndex(
                name: "AK_StockNoteVersion_Tenant_Note_Version",
                table: "StockNoteVersion",
                columns: new[] { "TenantId", "StockNoteId", "Version" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_StockNoteVersion_StockNoteId",
                table: "StockNoteVersion",
                column: "StockNoteId");

            // One person's own words about their stocks, and what was read against them: strict row-level security
            migrationBuilder.AddTenantRowLevelSecurity("StockNote", strict: true);
            migrationBuilder.AddTenantRowLevelSecurity("StockNoteVersion", strict: true);
            migrationBuilder.AddTenantRowLevelSecurity("StockNoteReading", strict: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTenantRowLevelSecurity("StockNoteReading");
            migrationBuilder.DropTenantRowLevelSecurity("StockNoteVersion");
            migrationBuilder.DropTenantRowLevelSecurity("StockNote");

            migrationBuilder.DropTable(
                name: "MarketEarningsEstimate");

            migrationBuilder.DropTable(
                name: "MarketEarningsResult");

            migrationBuilder.DropTable(
                name: "MarketShortInterest");

            migrationBuilder.DropTable(
                name: "StockNoteReading");

            migrationBuilder.DropTable(
                name: "StockNoteVersion");

            migrationBuilder.DropTable(
                name: "StockNote");

            migrationBuilder.DropColumn(
                name: "Reasons",
                table: "ScanSettings");

            migrationBuilder.DropColumn(
                name: "FactsJson",
                table: "BacktestRun");
        }
    }
}
