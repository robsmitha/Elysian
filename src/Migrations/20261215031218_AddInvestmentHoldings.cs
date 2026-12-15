using System;
using Elysian.Infrastructure.Context;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Elysian.Migrations
{
    /// <inheritdoc />
    public partial class AddInvestmentHoldings : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "SyncsHoldings",
                table: "InstitutionAccessItem",
                type: "bit",
                nullable: false,
                defaultValue: false);

            // Every connection made before holdings existed was linked for its transactions and keeps syncing them.
            // The model has no default (EF would skip writing false on insert); the app always sets it on a new link.
            migrationBuilder.AddColumn<bool>(
                name: "SyncsTransactions",
                table: "InstitutionAccessItem",
                type: "bit",
                nullable: false,
                defaultValue: true);

            migrationBuilder.CreateTable(
                name: "InvestmentHolding",
                columns: table => new
                {
                    InvestmentHoldingId = table.Column<int>(type: "int", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    FinancialAccountId = table.Column<int>(type: "int", nullable: false),
                    PlaidSecurityId = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: false),
                    TickerSymbol = table.Column<string>(type: "nvarchar(32)", maxLength: 32, nullable: true),
                    Name = table.Column<string>(type: "nvarchar(300)", maxLength: 300, nullable: true),
                    SecurityType = table.Column<string>(type: "nvarchar(40)", maxLength: 40, nullable: true),
                    IsCashEquivalent = table.Column<bool>(type: "bit", nullable: false),
                    Quantity = table.Column<decimal>(type: "decimal(24,8)", nullable: false),
                    InstitutionPrice = table.Column<decimal>(type: "decimal(24,8)", nullable: true),
                    InstitutionPriceAsOf = table.Column<DateOnly>(type: "date", nullable: true),
                    InstitutionValue = table.Column<decimal>(type: "decimal(18,2)", nullable: false),
                    CostBasis = table.Column<decimal>(type: "decimal(18,2)", nullable: true),
                    IsoCurrencyCode = table.Column<string>(type: "nvarchar(10)", maxLength: 10, nullable: true),
                    SyncedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    TenantId = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_InvestmentHolding", x => x.InvestmentHoldingId);
                    table.ForeignKey(
                        name: "FK_InvestmentHolding_FinancialAccount_FinancialAccountId",
                        column: x => x.FinancialAccountId,
                        principalTable: "FinancialAccount",
                        principalColumn: "FinancialAccountId",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_InvestmentHolding_FinancialAccountId",
                table: "InvestmentHolding",
                column: "FinancialAccountId");

            // Strict from the start: only hosts that declare their tenant on every connection ever use it
            migrationBuilder.AddTenantRowLevelSecurity("InvestmentHolding", strict: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTenantRowLevelSecurity("InvestmentHolding");

            migrationBuilder.DropTable(
                name: "InvestmentHolding");

            migrationBuilder.DropColumn(
                name: "SyncsHoldings",
                table: "InstitutionAccessItem");

            migrationBuilder.DropColumn(
                name: "SyncsTransactions",
                table: "InstitutionAccessItem");
        }
    }
}
