using System;
using Elysian.Infrastructure.Context;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Elysian.Migrations
{
    /// <inheritdoc />
    public partial class AddPaydayPlan : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "KeepDuringPayoff",
                table: "SavingsGoal",
                type: "bit",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<int>(
                name: "DueDay",
                table: "FinancialCategory",
                type: "int",
                nullable: true);

            migrationBuilder.AddColumn<decimal>(
                name: "MonthlyLimit",
                table: "FinancialCategory",
                type: "decimal(18,2)",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "PaidFromAccountId",
                table: "FinancialCategory",
                type: "int",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "AccountChecked",
                table: "BankTransaction",
                type: "bit",
                nullable: false,
                defaultValue: false);

            migrationBuilder.CreateTable(
                name: "PaydaySettings",
                columns: table => new
                {
                    PaydaySettingsId = table.Column<int>(type: "int", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    UserId = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: false),
                    StartDate = table.Column<DateOnly>(type: "date", nullable: false),
                    Cushion = table.Column<decimal>(type: "decimal(18,2)", nullable: false),
                    CheckingAccountId = table.Column<int>(type: "int", nullable: true),
                    PauseGoals = table.Column<bool>(type: "bit", nullable: false),
                    TenantId = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    CreatedByUserId = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    ModifiedByUserId = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    ModifiedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    IsDeleted = table.Column<bool>(type: "bit", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PaydaySettings", x => x.PaydaySettingsId);
                });

            migrationBuilder.CreateTable(
                name: "PaydayStep",
                columns: table => new
                {
                    PaydayStepId = table.Column<int>(type: "int", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    UserId = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: false),
                    Payday = table.Column<DateOnly>(type: "date", nullable: false),
                    Kind = table.Column<string>(type: "nvarchar(16)", maxLength: 16, nullable: false),
                    RefId = table.Column<int>(type: "int", nullable: false),
                    Amount = table.Column<decimal>(type: "decimal(18,2)", nullable: false),
                    DoneAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    TookOffBalance = table.Column<bool>(type: "bit", nullable: false),
                    TenantId = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    CreatedByUserId = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    ModifiedByUserId = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    ModifiedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    IsDeleted = table.Column<bool>(type: "bit", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PaydayStep", x => x.PaydayStepId);
                });

            migrationBuilder.CreateIndex(
                name: "IX_PaydaySettings_UserId",
                table: "PaydaySettings",
                column: "UserId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_PaydayStep_UserId_Payday_Kind_RefId",
                table: "PaydayStep",
                columns: new[] { "UserId", "Payday", "Kind", "RefId" },
                unique: true);

            // Strict from the start: only hosts that declare their tenant on every connection ever use them
            migrationBuilder.AddTenantRowLevelSecurity("PaydaySettings", strict: true);
            migrationBuilder.AddTenantRowLevelSecurity("PaydayStep", strict: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTenantRowLevelSecurity("PaydayStep");
            migrationBuilder.DropTenantRowLevelSecurity("PaydaySettings");

            migrationBuilder.DropTable(
                name: "PaydaySettings");

            migrationBuilder.DropTable(
                name: "PaydayStep");

            migrationBuilder.DropColumn(
                name: "KeepDuringPayoff",
                table: "SavingsGoal");

            migrationBuilder.DropColumn(
                name: "DueDay",
                table: "FinancialCategory");

            migrationBuilder.DropColumn(
                name: "MonthlyLimit",
                table: "FinancialCategory");

            migrationBuilder.DropColumn(
                name: "PaidFromAccountId",
                table: "FinancialCategory");

            migrationBuilder.DropColumn(
                name: "AccountChecked",
                table: "BankTransaction");
        }
    }
}
