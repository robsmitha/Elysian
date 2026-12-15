using System;
using Elysian.Infrastructure.Context;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Elysian.Migrations
{
    /// <inheritdoc />
    public partial class AddWatchList : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "InvestmentSettings",
                columns: table => new
                {
                    InvestmentSettingsId = table.Column<int>(type: "int", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    UserId = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: false),
                    HiddenHeadlinePhrases = table.Column<string>(type: "nvarchar(max)", nullable: true),
                    ShowHiddenHeadlines = table.Column<bool>(type: "bit", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    TenantId = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_InvestmentSettings", x => x.InvestmentSettingsId);
                });

            migrationBuilder.CreateTable(
                name: "WatchListItem",
                columns: table => new
                {
                    WatchListItemId = table.Column<int>(type: "int", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    UserId = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: false),
                    Symbol = table.Column<string>(type: "nvarchar(16)", maxLength: 16, nullable: false),
                    Name = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: false),
                    Kind = table.Column<string>(type: "nvarchar(16)", maxLength: 16, nullable: false),
                    AddedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    TenantId = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_WatchListItem", x => x.WatchListItemId);
                });

            migrationBuilder.CreateIndex(
                name: "AK_InvestmentSettings_Tenant_User",
                table: "InvestmentSettings",
                columns: new[] { "TenantId", "UserId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "AK_WatchListItem_Tenant_User_Symbol",
                table: "WatchListItem",
                columns: new[] { "TenantId", "UserId", "Symbol" },
                unique: true);

            migrationBuilder.AddTenantRowLevelSecurity("InvestmentSettings", strict: true);
            migrationBuilder.AddTenantRowLevelSecurity("WatchListItem", strict: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTenantRowLevelSecurity("InvestmentSettings");
            migrationBuilder.DropTenantRowLevelSecurity("WatchListItem");

            migrationBuilder.DropTable(
                name: "InvestmentSettings");

            migrationBuilder.DropTable(
                name: "WatchListItem");
        }
    }
}
