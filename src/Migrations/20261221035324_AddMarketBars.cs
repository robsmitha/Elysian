using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Elysian.Migrations
{
    /// <inheritdoc />
    public partial class AddMarketBars : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "BarsFilledAt",
                table: "MarketHistorySymbol",
                type: "datetimeoffset",
                nullable: true);

            migrationBuilder.AddColumn<DateOnly>(
                name: "BarsFilledFrom",
                table: "MarketHistorySymbol",
                type: "date",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "Kept",
                table: "MarketHistoryDay",
                type: "bit",
                nullable: false,
                defaultValue: false);

            migrationBuilder.CreateTable(
                name: "MarketBar",
                columns: table => new
                {
                    Symbol = table.Column<string>(type: "nvarchar(16)", maxLength: 16, nullable: false),
                    TradingDate = table.Column<DateOnly>(type: "date", nullable: false),
                    Open = table.Column<decimal>(type: "decimal(18,4)", nullable: false),
                    High = table.Column<decimal>(type: "decimal(18,4)", nullable: false),
                    Low = table.Column<decimal>(type: "decimal(18,4)", nullable: false),
                    Close = table.Column<decimal>(type: "decimal(18,4)", nullable: false),
                    Volume = table.Column<long>(type: "bigint", nullable: false),
                    Vwap = table.Column<decimal>(type: "decimal(18,4)", nullable: true),
                    Trades = table.Column<int>(type: "int", nullable: true),
                    SavedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_MarketBar", x => new { x.Symbol, x.TradingDate });
                });

            migrationBuilder.CreateTable(
                name: "MarketBreadthDay",
                columns: table => new
                {
                    TradingDate = table.Column<DateOnly>(type: "date", nullable: false),
                    ComparedWith = table.Column<DateOnly>(type: "date", nullable: false),
                    Advancers = table.Column<int>(type: "int", nullable: false),
                    Decliners = table.Column<int>(type: "int", nullable: false),
                    Unchanged = table.Column<int>(type: "int", nullable: false),
                    AdvancingVolume = table.Column<long>(type: "bigint", nullable: false),
                    DecliningVolume = table.Column<long>(type: "bigint", nullable: false),
                    UnchangedVolume = table.Column<long>(type: "bigint", nullable: false),
                    SavedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_MarketBreadthDay", x => x.TradingDate);
                });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "MarketBar");

            migrationBuilder.DropTable(
                name: "MarketBreadthDay");

            migrationBuilder.DropColumn(
                name: "BarsFilledAt",
                table: "MarketHistorySymbol");

            migrationBuilder.DropColumn(
                name: "BarsFilledFrom",
                table: "MarketHistorySymbol");

            migrationBuilder.DropColumn(
                name: "Kept",
                table: "MarketHistoryDay");
        }
    }
}
