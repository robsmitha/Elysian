using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Elysian.Migrations
{
    /// <inheritdoc />
    public partial class AddMarketHistory : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "Source",
                table: "MarketSplit",
                type: "nvarchar(20)",
                maxLength: 20,
                nullable: false,
                defaultValue: "inferred");

            migrationBuilder.AddColumn<string>(
                name: "Provider",
                table: "MarketApiCall",
                type: "nvarchar(20)",
                maxLength: 20,
                nullable: false,
                defaultValue: "finnhub");

            migrationBuilder.CreateTable(
                name: "MarketDividend",
                columns: table => new
                {
                    Id = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    Symbol = table.Column<string>(type: "nvarchar(16)", maxLength: 16, nullable: false),
                    ExDividendDate = table.Column<DateOnly>(type: "date", nullable: false),
                    PayDate = table.Column<DateOnly>(type: "date", nullable: true),
                    RecordDate = table.Column<DateOnly>(type: "date", nullable: true),
                    DeclarationDate = table.Column<DateOnly>(type: "date", nullable: true),
                    CashAmount = table.Column<decimal>(type: "decimal(18,6)", nullable: false),
                    Currency = table.Column<string>(type: "nvarchar(3)", maxLength: 3, nullable: false),
                    Frequency = table.Column<int>(type: "int", nullable: false),
                    DistributionType = table.Column<string>(type: "nvarchar(20)", maxLength: 20, nullable: false),
                    SavedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_MarketDividend", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "MarketHistoryDay",
                columns: table => new
                {
                    TradingDate = table.Column<DateOnly>(type: "date", nullable: false),
                    Bars = table.Column<int>(type: "int", nullable: false),
                    FetchedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_MarketHistoryDay", x => x.TradingDate);
                });

            migrationBuilder.CreateTable(
                name: "MarketHistorySymbol",
                columns: table => new
                {
                    Symbol = table.Column<string>(type: "nvarchar(16)", maxLength: 16, nullable: false),
                    State = table.Column<string>(type: "nvarchar(20)", maxLength: 20, nullable: false),
                    NeededAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    BackfilledFrom = table.Column<DateOnly>(type: "date", nullable: true),
                    BackfilledAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    Attempts = table.Column<int>(type: "int", nullable: false),
                    NextTryAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_MarketHistorySymbol", x => x.Symbol);
                });

            migrationBuilder.CreateIndex(
                name: "IX_MarketApiCall_Provider_At",
                table: "MarketApiCall",
                columns: new[] { "Provider", "At" });

            migrationBuilder.CreateIndex(
                name: "IX_MarketDividend_Symbol_ExDividendDate",
                table: "MarketDividend",
                columns: new[] { "Symbol", "ExDividendDate" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "MarketDividend");

            migrationBuilder.DropTable(
                name: "MarketHistoryDay");

            migrationBuilder.DropTable(
                name: "MarketHistorySymbol");

            migrationBuilder.DropIndex(
                name: "IX_MarketApiCall_Provider_At",
                table: "MarketApiCall");

            migrationBuilder.DropColumn(
                name: "Source",
                table: "MarketSplit");

            migrationBuilder.DropColumn(
                name: "Provider",
                table: "MarketApiCall");
        }
    }
}
