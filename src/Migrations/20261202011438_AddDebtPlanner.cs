using System;
using Elysian.Infrastructure.Context;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Elysian.Migrations
{
    /// <inheritdoc />
    public partial class AddDebtPlanner : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<decimal>(
                name: "ExpectedMonthlyCharges",
                table: "Debt",
                type: "decimal(18,2)",
                nullable: true);

            migrationBuilder.AddColumn<DateOnly>(
                name: "PayoffBy",
                table: "Debt",
                type: "date",
                nullable: true);

            migrationBuilder.AddColumn<decimal>(
                name: "PlannedPayment",
                table: "Debt",
                type: "decimal(18,2)",
                nullable: true);

            migrationBuilder.AddColumn<DateOnly>(
                name: "StartMonth",
                table: "Debt",
                type: "date",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "DebtPlanPayment",
                columns: table => new
                {
                    DebtPlanPaymentId = table.Column<int>(type: "int", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    UserId = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: false),
                    DebtId = table.Column<int>(type: "int", nullable: false),
                    Date = table.Column<DateOnly>(type: "date", nullable: false),
                    Amount = table.Column<decimal>(type: "decimal(18,2)", nullable: false),
                    AmountHigh = table.Column<decimal>(type: "decimal(18,2)", nullable: true),
                    Note = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: true),
                    TenantId = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    CreatedByUserId = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    ModifiedByUserId = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    ModifiedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    IsDeleted = table.Column<bool>(type: "bit", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_DebtPlanPayment", x => x.DebtPlanPaymentId);
                    table.ForeignKey(
                        name: "FK_DebtPlanPayment_Debt_DebtId",
                        column: x => x.DebtId,
                        principalTable: "Debt",
                        principalColumn: "DebtId",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_DebtPlanPayment_DebtId",
                table: "DebtPlanPayment",
                column: "DebtId");

            migrationBuilder.CreateIndex(
                name: "IX_DebtPlanPayment_UserId_Date",
                table: "DebtPlanPayment",
                columns: new[] { "UserId", "Date" });

            // Strict from the start: only hosts that declare their tenant on every connection ever use it
            migrationBuilder.AddTenantRowLevelSecurity("DebtPlanPayment", strict: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTenantRowLevelSecurity("DebtPlanPayment");

            migrationBuilder.DropTable(
                name: "DebtPlanPayment");

            migrationBuilder.DropColumn(
                name: "ExpectedMonthlyCharges",
                table: "Debt");

            migrationBuilder.DropColumn(
                name: "PayoffBy",
                table: "Debt");

            migrationBuilder.DropColumn(
                name: "PlannedPayment",
                table: "Debt");

            migrationBuilder.DropColumn(
                name: "StartMonth",
                table: "Debt");
        }
    }
}
