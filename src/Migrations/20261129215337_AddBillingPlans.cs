using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Elysian.Migrations
{
    /// <inheritdoc />
    public partial class AddBillingPlans : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "BillingPlan",
                columns: table => new
                {
                    BillingPlanId = table.Column<int>(type: "int", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    PlanKey = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    SetupCents = table.Column<int>(type: "int", nullable: false),
                    MonthlyCents = table.Column<int>(type: "int", nullable: false),
                    YearlyCents = table.Column<int>(type: "int", nullable: false),
                    StorageQuotaGb = table.Column<int>(type: "int", nullable: true),
                    IsOffered = table.Column<bool>(type: "bit", nullable: false),
                    CreatedByUserId = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    ModifiedByUserId = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    ModifiedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    IsDeleted = table.Column<bool>(type: "bit", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_BillingPlan", x => x.BillingPlanId);
                });

            migrationBuilder.CreateTable(
                name: "BillingPrice",
                columns: table => new
                {
                    BillingPriceId = table.Column<int>(type: "int", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    PlanKey = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    Kind = table.Column<string>(type: "nvarchar(16)", maxLength: 16, nullable: false),
                    AmountCents = table.Column<int>(type: "int", nullable: false),
                    IsLive = table.Column<bool>(type: "bit", nullable: false),
                    ProviderPriceId = table.Column<string>(type: "nvarchar(255)", maxLength: 255, nullable: false),
                    RetiredAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    CreatedByUserId = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    ModifiedByUserId = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    ModifiedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    IsDeleted = table.Column<bool>(type: "bit", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_BillingPrice", x => x.BillingPriceId);
                });

            migrationBuilder.CreateIndex(
                name: "AK_BillingPlan_PlanKey",
                table: "BillingPlan",
                column: "PlanKey",
                unique: true,
                filter: "[IsDeleted] = 0");

            migrationBuilder.CreateIndex(
                name: "AK_BillingPrice_ProviderPriceId",
                table: "BillingPrice",
                column: "ProviderPriceId",
                unique: true,
                filter: "[IsDeleted] = 0");

            migrationBuilder.CreateIndex(
                name: "IX_BillingPrice_Plan",
                table: "BillingPrice",
                columns: new[] { "PlanKey", "Kind", "IsLive" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "BillingPlan");

            migrationBuilder.DropTable(
                name: "BillingPrice");
        }
    }
}
