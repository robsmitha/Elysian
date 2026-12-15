using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Elysian.Migrations
{
    /// <inheritdoc />
    public partial class AddMarketData : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "MarketApiCall",
                columns: table => new
                {
                    MarketApiCallId = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    At = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    Calls = table.Column<int>(type: "int", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_MarketApiCall", x => x.MarketApiCallId);
                });

            migrationBuilder.CreateTable(
                name: "MarketClose",
                columns: table => new
                {
                    Symbol = table.Column<string>(type: "nvarchar(16)", maxLength: 16, nullable: false),
                    TradingDate = table.Column<DateOnly>(type: "date", nullable: false),
                    Close = table.Column<decimal>(type: "decimal(18,4)", nullable: false),
                    Source = table.Column<string>(type: "nvarchar(20)", maxLength: 20, nullable: false),
                    SavedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_MarketClose", x => new { x.Symbol, x.TradingDate });
                });

            migrationBuilder.CreateTable(
                name: "MarketDataCache",
                columns: table => new
                {
                    Endpoint = table.Column<string>(type: "nvarchar(40)", maxLength: 40, nullable: false),
                    Key = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    Json = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    FetchedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    FreshUntil = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_MarketDataCache", x => new { x.Endpoint, x.Key });
                });

            migrationBuilder.CreateTable(
                name: "MarketSplit",
                columns: table => new
                {
                    Symbol = table.Column<string>(type: "nvarchar(16)", maxLength: 16, nullable: false),
                    EffectiveDate = table.Column<DateOnly>(type: "date", nullable: false),
                    Factor = table.Column<decimal>(type: "decimal(18,8)", nullable: false),
                    DetectedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_MarketSplit", x => new { x.Symbol, x.EffectiveDate });
                });

            migrationBuilder.CreateIndex(
                name: "IX_MarketApiCall_At",
                table: "MarketApiCall",
                column: "At");

            migrationBuilder.CreateIndex(
                name: "IX_MarketDataCache_FetchedAt",
                table: "MarketDataCache",
                column: "FetchedAt");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "MarketApiCall");

            migrationBuilder.DropTable(
                name: "MarketClose");

            migrationBuilder.DropTable(
                name: "MarketDataCache");

            migrationBuilder.DropTable(
                name: "MarketSplit");
        }
    }
}
