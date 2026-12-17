using System;
using Elysian.Infrastructure.Context;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Elysian.Migrations
{
    /// <inheritdoc />
    public partial class AddMarketBriefings : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "Briefing",
                columns: table => new
                {
                    BriefingId = table.Column<int>(type: "int", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    PublicId = table.Column<string>(type: "nvarchar(32)", maxLength: 32, nullable: false),
                    UserId = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: false),
                    Kind = table.Column<string>(type: "nvarchar(16)", maxLength: 16, nullable: false),
                    Period = table.Column<string>(type: "nvarchar(32)", maxLength: 32, nullable: false),
                    State = table.Column<string>(type: "nvarchar(16)", maxLength: 16, nullable: false),
                    Reason = table.Column<string>(type: "nvarchar(32)", maxLength: 32, nullable: true),
                    ToEmail = table.Column<bool>(type: "bit", nullable: false),
                    Attempts = table.Column<int>(type: "int", nullable: false),
                    SendAttempts = table.Column<int>(type: "int", nullable: false),
                    AttemptedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    CreatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    DueAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    SendBy = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    BuiltAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    SendingSince = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    DeliveredAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    CoversFrom = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    CoversTo = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    ProviderId = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: true),
                    Subject = table.Column<string>(type: "nvarchar(300)", maxLength: 300, nullable: true),
                    Preview = table.Column<string>(type: "nvarchar(300)", maxLength: 300, nullable: true),
                    HtmlBody = table.Column<string>(type: "nvarchar(max)", nullable: true),
                    TextBody = table.Column<string>(type: "nvarchar(max)", nullable: true),
                    EmailHeaders = table.Column<string>(type: "nvarchar(1000)", maxLength: 1000, nullable: true),
                    Content = table.Column<string>(type: "nvarchar(max)", nullable: true),
                    ItemCount = table.Column<int>(type: "int", nullable: false),
                    EmailItemCount = table.Column<int>(type: "int", nullable: false),
                    Version = table.Column<string>(type: "nvarchar(16)", maxLength: 16, nullable: false),
                    TenantId = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Briefing", x => x.BriefingId);
                });

            migrationBuilder.CreateTable(
                name: "BriefingCorrection",
                columns: table => new
                {
                    BriefingCorrectionId = table.Column<int>(type: "int", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    UserId = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: false),
                    BriefingId = table.Column<int>(type: "int", nullable: false),
                    ItemNumber = table.Column<int>(type: "int", nullable: false),
                    CorrectedInBriefingId = table.Column<int>(type: "int", nullable: false),
                    CorrectedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    Was = table.Column<string>(type: "nvarchar(1000)", maxLength: 1000, nullable: false),
                    Now = table.Column<string>(type: "nvarchar(1000)", maxLength: 1000, nullable: false),
                    TenantId = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_BriefingCorrection", x => x.BriefingCorrectionId);
                });

            migrationBuilder.CreateTable(
                name: "BriefingSent",
                columns: table => new
                {
                    BriefingSentId = table.Column<int>(type: "int", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    UserId = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: false),
                    EventKey = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: false),
                    FactsHash = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    BriefingId = table.Column<int>(type: "int", nullable: false),
                    ItemNumber = table.Column<int>(type: "int", nullable: false),
                    ToldAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    ToldOn = table.Column<DateOnly>(type: "date", nullable: false),
                    TenantId = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_BriefingSent", x => x.BriefingSentId);
                });

            migrationBuilder.CreateTable(
                name: "BriefingSettings",
                columns: table => new
                {
                    BriefingSettingsId = table.Column<int>(type: "int", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    UserId = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: false),
                    On = table.Column<bool>(type: "bit", nullable: false),
                    EmailOn = table.Column<bool>(type: "bit", nullable: false),
                    Days = table.Column<int>(type: "int", nullable: false),
                    SendAt = table.Column<TimeOnly>(type: "time", nullable: false),
                    TimeZone = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    Sections = table.Column<string>(type: "nvarchar(400)", maxLength: 400, nullable: false),
                    Length = table.Column<int>(type: "int", nullable: false),
                    NothingNewLine = table.Column<bool>(type: "bit", nullable: false),
                    ShowAmounts = table.Column<bool>(type: "bit", nullable: false),
                    HoldingMovePercent = table.Column<decimal>(type: "decimal(9,2)", precision: 9, scale: 2, nullable: false),
                    WatchMovePercent = table.Column<decimal>(type: "decimal(9,2)", precision: 9, scale: 2, nullable: false),
                    InsiderMinDollars = table.Column<decimal>(type: "decimal(18,2)", precision: 18, scale: 2, nullable: false),
                    InsiderMinPercent = table.Column<decimal>(type: "decimal(9,2)", precision: 9, scale: 2, nullable: false),
                    StockLimitPercent = table.Column<decimal>(type: "decimal(9,2)", precision: 9, scale: 2, nullable: false),
                    NextDueAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    CheckedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    PausedReason = table.Column<string>(type: "nvarchar(32)", maxLength: 32, nullable: true),
                    ConfirmedEmail = table.Column<string>(type: "nvarchar(320)", maxLength: 320, nullable: true),
                    ConfirmedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    CodeHash = table.Column<string>(type: "nvarchar(128)", maxLength: 128, nullable: true),
                    CodeEmail = table.Column<string>(type: "nvarchar(320)", maxLength: 320, nullable: true),
                    CodeExpiresAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    CodeAttempts = table.Column<int>(type: "int", nullable: false),
                    CodeSentAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    CodesSent = table.Column<int>(type: "int", nullable: false),
                    CodesSentOn = table.Column<DateOnly>(type: "date", nullable: true),
                    CreatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    TenantId = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_BriefingSettings", x => x.BriefingSettingsId);
                });

            migrationBuilder.CreateTable(
                name: "BriefingStopToken",
                columns: table => new
                {
                    BriefingStopTokenId = table.Column<int>(type: "int", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    UserId = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: false),
                    Kind = table.Column<string>(type: "nvarchar(16)", maxLength: 16, nullable: false),
                    TokenHash = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    UsedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    TenantId = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_BriefingStopToken", x => x.BriefingStopTokenId);
                });

            migrationBuilder.CreateIndex(
                name: "AK_Briefing_Tenant_PublicId",
                table: "Briefing",
                columns: new[] { "TenantId", "PublicId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "AK_Briefing_Tenant_User_Kind_Period",
                table: "Briefing",
                columns: new[] { "TenantId", "UserId", "Kind", "Period" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_Briefing_Tenant_User_DueAt",
                table: "Briefing",
                columns: new[] { "TenantId", "UserId", "DueAt" });

            migrationBuilder.CreateIndex(
                name: "IX_BriefingCorrection_Tenant_Briefing",
                table: "BriefingCorrection",
                columns: new[] { "TenantId", "BriefingId" });

            migrationBuilder.CreateIndex(
                name: "AK_BriefingSent_Tenant_User_Event",
                table: "BriefingSent",
                columns: new[] { "TenantId", "UserId", "EventKey" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "AK_BriefingSettings_Tenant_User",
                table: "BriefingSettings",
                columns: new[] { "TenantId", "UserId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "AK_BriefingStopToken_Tenant_Hash",
                table: "BriefingStopToken",
                columns: new[] { "TenantId", "TokenHash" },
                unique: true);

            // One person's briefings, what they were told, and their stop links: each site sees only its own
            migrationBuilder.AddTenantRowLevelSecurity("BriefingSettings", strict: true);
            migrationBuilder.AddTenantRowLevelSecurity("Briefing", strict: true);
            migrationBuilder.AddTenantRowLevelSecurity("BriefingSent", strict: true);
            migrationBuilder.AddTenantRowLevelSecurity("BriefingCorrection", strict: true);
            migrationBuilder.AddTenantRowLevelSecurity("BriefingStopToken", strict: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTenantRowLevelSecurity("BriefingSettings");
            migrationBuilder.DropTenantRowLevelSecurity("Briefing");
            migrationBuilder.DropTenantRowLevelSecurity("BriefingSent");
            migrationBuilder.DropTenantRowLevelSecurity("BriefingCorrection");
            migrationBuilder.DropTenantRowLevelSecurity("BriefingStopToken");

            migrationBuilder.DropTable(
                name: "Briefing");

            migrationBuilder.DropTable(
                name: "BriefingCorrection");

            migrationBuilder.DropTable(
                name: "BriefingSent");

            migrationBuilder.DropTable(
                name: "BriefingSettings");

            migrationBuilder.DropTable(
                name: "BriefingStopToken");
        }
    }
}
