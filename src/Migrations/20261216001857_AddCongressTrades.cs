using System;
using Elysian.Infrastructure.Context;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Elysian.Migrations
{
    /// <inheritdoc />
    public partial class AddCongressTrades : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "CongressTrade",
                columns: table => new
                {
                    CongressTradeId = table.Column<int>(type: "int", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    Fingerprint = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    MemberSlug = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: false),
                    MemberName = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: false),
                    Chamber = table.Column<string>(type: "nvarchar(16)", maxLength: 16, nullable: false),
                    State = table.Column<string>(type: "nvarchar(2)", maxLength: 2, nullable: false),
                    District = table.Column<int>(type: "int", nullable: true),
                    Ticker = table.Column<string>(type: "nvarchar(16)", maxLength: 16, nullable: false),
                    Asset = table.Column<string>(type: "nvarchar(300)", maxLength: 300, nullable: false),
                    Type = table.Column<string>(type: "nvarchar(16)", maxLength: 16, nullable: false),
                    AmountLow = table.Column<long>(type: "bigint", nullable: true),
                    AmountHigh = table.Column<long>(type: "bigint", nullable: true),
                    AmountRange = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    TransactionDate = table.Column<DateOnly>(type: "date", nullable: false),
                    DisclosureDate = table.Column<DateOnly>(type: "date", nullable: false),
                    Count = table.Column<int>(type: "int", nullable: false),
                    Bioguide = table.Column<string>(type: "nvarchar(16)", maxLength: 16, nullable: true),
                    FirstSeenAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    LastSeenAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    TenantId = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_CongressTrade", x => x.CongressTradeId);
                });

            migrationBuilder.CreateTable(
                name: "CongressTradeSync",
                columns: table => new
                {
                    CongressTradeSyncId = table.Column<int>(type: "int", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    NextWindowEnd = table.Column<DateOnly>(type: "date", nullable: true),
                    SweepStartedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    LastFullSweepAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    LastRunAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    LastOutcome = table.Column<string>(type: "nvarchar(32)", maxLength: 32, nullable: true),
                    BlockedUntil = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    RequestsLeft = table.Column<int>(type: "int", nullable: true),
                    RowsLeft = table.Column<int>(type: "int", nullable: true),
                    TenantId = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_CongressTradeSync", x => x.CongressTradeSyncId);
                });

            migrationBuilder.CreateIndex(
                name: "AK_CongressTrade_Tenant_Fingerprint",
                table: "CongressTrade",
                columns: new[] { "TenantId", "Fingerprint" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_CongressTrade_Tenant_Disclosure",
                table: "CongressTrade",
                columns: new[] { "TenantId", "DisclosureDate" });

            migrationBuilder.CreateIndex(
                name: "IX_CongressTrade_Tenant_Member",
                table: "CongressTrade",
                columns: new[] { "TenantId", "MemberSlug" });

            migrationBuilder.CreateIndex(
                name: "IX_CongressTrade_Tenant_Ticker",
                table: "CongressTrade",
                columns: new[] { "TenantId", "Ticker" });

            migrationBuilder.CreateIndex(
                name: "AK_CongressTradeSync_Tenant",
                table: "CongressTradeSync",
                column: "TenantId",
                unique: true);

            // Licensed to one person: no other site may read them
            migrationBuilder.AddTenantRowLevelSecurity("CongressTrade", strict: true);
            migrationBuilder.AddTenantRowLevelSecurity("CongressTradeSync", strict: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTenantRowLevelSecurity("CongressTrade");
            migrationBuilder.DropTenantRowLevelSecurity("CongressTradeSync");

            migrationBuilder.DropTable(
                name: "CongressTrade");

            migrationBuilder.DropTable(
                name: "CongressTradeSync");
        }
    }
}
