using System;
using Elysian.Infrastructure.Context;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Elysian.Migrations
{
    /// <inheritdoc />
    public partial class AddBriefingWriting : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // The assistant writes the digest for everyone who has briefings now, within the $10 default limit; the
            // Briefings page turns it off. (The model has no database default, so a new row's own value is what's saved.)
            migrationBuilder.AddColumn<bool>(
                name: "AiWriting",
                table: "BriefingSettings",
                type: "bit",
                nullable: false,
                defaultValue: true);

            migrationBuilder.AddColumn<string>(
                name: "LimitToldMonth",
                table: "BriefingSettings",
                type: "nvarchar(7)",
                maxLength: 7,
                nullable: true);

            migrationBuilder.AddColumn<decimal>(
                name: "MonthlyLimit",
                table: "BriefingSettings",
                type: "decimal(9,2)",
                precision: 9,
                scale: 2,
                nullable: false,
                defaultValue: 10m);

            migrationBuilder.CreateTable(
                name: "BriefingUsage",
                columns: table => new
                {
                    BriefingUsageId = table.Column<int>(type: "int", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    UserId = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: false),
                    BriefingPublicId = table.Column<string>(type: "nvarchar(32)", maxLength: 32, nullable: true),
                    Kind = table.Column<string>(type: "nvarchar(20)", maxLength: 20, nullable: false),
                    Model = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    PromptVersion = table.Column<string>(type: "nvarchar(40)", maxLength: 40, nullable: false),
                    InputTokens = table.Column<int>(type: "int", nullable: false),
                    OutputTokens = table.Column<int>(type: "int", nullable: false),
                    CacheReadTokens = table.Column<int>(type: "int", nullable: false),
                    CacheWriteTokens = table.Column<int>(type: "int", nullable: false),
                    Searches = table.Column<int>(type: "int", nullable: false),
                    Cost = table.Column<decimal>(type: "decimal(18,6)", precision: 18, scale: 6, nullable: false),
                    Outcome = table.Column<string>(type: "nvarchar(20)", maxLength: 20, nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    TenantId = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_BriefingUsage", x => x.BriefingUsageId);
                });

            migrationBuilder.CreateIndex(
                name: "IX_BriefingUsage_Tenant_Created",
                table: "BriefingUsage",
                columns: new[] { "TenantId", "CreatedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_BriefingUsage_Tenant_User_Created",
                table: "BriefingUsage",
                columns: new[] { "TenantId", "UserId", "CreatedAt" });

            // The briefings' cost ledger: each site sees only its own
            migrationBuilder.AddTenantRowLevelSecurity("BriefingUsage", strict: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTenantRowLevelSecurity("BriefingUsage");

            migrationBuilder.DropTable(
                name: "BriefingUsage");

            migrationBuilder.DropColumn(
                name: "AiWriting",
                table: "BriefingSettings");

            migrationBuilder.DropColumn(
                name: "LimitToldMonth",
                table: "BriefingSettings");

            migrationBuilder.DropColumn(
                name: "MonthlyLimit",
                table: "BriefingSettings");
        }
    }
}
