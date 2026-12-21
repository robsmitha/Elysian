using System;
using Elysian.Infrastructure.Context;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Elysian.Migrations
{
    /// <inheritdoc />
    public partial class AddScanners : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "Scanner",
                columns: table => new
                {
                    ScannerId = table.Column<int>(type: "int", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    UserId = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: false),
                    Key = table.Column<string>(type: "nvarchar(40)", maxLength: 40, nullable: true),
                    Name = table.Column<string>(type: "nvarchar(80)", maxLength: 80, nullable: false),
                    IsOn = table.Column<bool>(type: "bit", nullable: false),
                    Lists = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: false),
                    ArchivedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    TurnedOnAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    CreatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    TenantId = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Scanner", x => x.ScannerId);
                });

            migrationBuilder.CreateTable(
                name: "ScanRun",
                columns: table => new
                {
                    ScanRunId = table.Column<int>(type: "int", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    UserId = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: false),
                    TradingDate = table.Column<DateOnly>(type: "date", nullable: false),
                    Timeframe = table.Column<string>(type: "nvarchar(8)", maxLength: 8, nullable: false),
                    StartedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    FinishedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    Late = table.Column<bool>(type: "bit", nullable: false),
                    Scanners = table.Column<int>(type: "int", nullable: false),
                    Stocks = table.Column<int>(type: "int", nullable: false),
                    Checked = table.Column<int>(type: "int", nullable: false),
                    Skipped = table.Column<int>(type: "int", nullable: false),
                    NewSignals = table.Column<int>(type: "int", nullable: false),
                    Closed = table.Column<int>(type: "int", nullable: false),
                    StillOpen = table.Column<int>(type: "int", nullable: false),
                    Milliseconds = table.Column<int>(type: "int", nullable: false),
                    SkippedJson = table.Column<string>(type: "nvarchar(max)", nullable: true),
                    RegimeJson = table.Column<string>(type: "nvarchar(max)", nullable: true),
                    TenantId = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ScanRun", x => x.ScanRunId);
                });

            migrationBuilder.CreateTable(
                name: "ScannerVersion",
                columns: table => new
                {
                    ScannerVersionId = table.Column<int>(type: "int", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    UserId = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: false),
                    ScannerId = table.Column<int>(type: "int", nullable: false),
                    Version = table.Column<int>(type: "int", nullable: false),
                    RuleJson = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    RuleHash = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    Engine = table.Column<int>(type: "int", nullable: false),
                    Timeframe = table.Column<string>(type: "nvarchar(8)", maxLength: 8, nullable: false),
                    Direction = table.Column<string>(type: "nvarchar(8)", maxLength: 8, nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    TenantId = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ScannerVersion", x => x.ScannerVersionId);
                    table.ForeignKey(
                        name: "FK_ScannerVersion_Scanner_ScannerId",
                        column: x => x.ScannerId,
                        principalTable: "Scanner",
                        principalColumn: "ScannerId",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "Signal",
                columns: table => new
                {
                    SignalId = table.Column<int>(type: "int", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    UserId = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: false),
                    ScannerId = table.Column<int>(type: "int", nullable: false),
                    ScannerVersionId = table.Column<int>(type: "int", nullable: false),
                    Source = table.Column<string>(type: "nvarchar(10)", maxLength: 10, nullable: false),
                    FoundLate = table.Column<bool>(type: "bit", nullable: false),
                    Symbol = table.Column<string>(type: "nvarchar(16)", maxLength: 16, nullable: false),
                    Timeframe = table.Column<string>(type: "nvarchar(8)", maxLength: 8, nullable: false),
                    FiredOn = table.Column<DateOnly>(type: "date", nullable: false),
                    Direction = table.Column<string>(type: "nvarchar(8)", maxLength: 8, nullable: false),
                    CloseAtFire = table.Column<decimal>(type: "decimal(18,4)", nullable: false),
                    Atr = table.Column<decimal>(type: "decimal(18,4)", nullable: false),
                    TriggerKind = table.Column<string>(type: "nvarchar(20)", maxLength: 20, nullable: false),
                    TriggerLevel = table.Column<decimal>(type: "decimal(18,4)", nullable: true),
                    ValidBars = table.Column<int>(type: "int", nullable: false),
                    InvalidationLevel = table.Column<decimal>(type: "decimal(18,4)", nullable: false),
                    TargetLevel = table.Column<decimal>(type: "decimal(18,4)", nullable: false),
                    HorizonBars = table.Column<int>(type: "int", nullable: false),
                    Engine = table.Column<int>(type: "int", nullable: false),
                    DetailJson = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    RecordHash = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    TenantId = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Signal", x => x.SignalId);
                    table.ForeignKey(
                        name: "FK_Signal_ScannerVersion_ScannerVersionId",
                        column: x => x.ScannerVersionId,
                        principalTable: "ScannerVersion",
                        principalColumn: "ScannerVersionId",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_Signal_Scanner_ScannerId",
                        column: x => x.ScannerId,
                        principalTable: "Scanner",
                        principalColumn: "ScannerId",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "SignalOutcome",
                columns: table => new
                {
                    SignalOutcomeId = table.Column<int>(type: "int", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    SignalId = table.Column<int>(type: "int", nullable: false),
                    UserId = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: false),
                    State = table.Column<string>(type: "nvarchar(12)", maxLength: 12, nullable: false),
                    Outcome = table.Column<string>(type: "nvarchar(20)", maxLength: 20, nullable: true),
                    EntryDate = table.Column<DateOnly>(type: "date", nullable: true),
                    EntryPrice = table.Column<decimal>(type: "decimal(18,4)", nullable: true),
                    EnteredAtOpen = table.Column<bool>(type: "bit", nullable: false),
                    ExitDate = table.Column<DateOnly>(type: "date", nullable: true),
                    ExitPrice = table.Column<decimal>(type: "decimal(18,4)", nullable: true),
                    BarsHeld = table.Column<int>(type: "int", nullable: false),
                    ResultPercent = table.Column<decimal>(type: "decimal(9,2)", nullable: true),
                    ResultR = table.Column<decimal>(type: "decimal(9,2)", nullable: true),
                    HighSince = table.Column<decimal>(type: "decimal(18,4)", nullable: true),
                    LowSince = table.Column<decimal>(type: "decimal(18,4)", nullable: true),
                    LastClose = table.Column<decimal>(type: "decimal(18,4)", nullable: true),
                    LastDay = table.Column<DateOnly>(type: "date", nullable: false),
                    MissingDays = table.Column<int>(type: "int", nullable: false),
                    UnsettledOn = table.Column<DateOnly>(type: "date", nullable: true),
                    Note = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: true),
                    HorizonClose = table.Column<decimal>(type: "decimal(18,4)", nullable: true),
                    Complete = table.Column<bool>(type: "bit", nullable: false),
                    SpyChangePercent = table.Column<decimal>(type: "decimal(9,2)", nullable: true),
                    DividendPerShare = table.Column<decimal>(type: "decimal(18,6)", nullable: true),
                    ResultWithDividendPercent = table.Column<decimal>(type: "decimal(9,2)", nullable: true),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    ClosedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    TenantId = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SignalOutcome", x => x.SignalOutcomeId);
                    table.ForeignKey(
                        name: "FK_SignalOutcome_Signal_SignalId",
                        column: x => x.SignalId,
                        principalTable: "Signal",
                        principalColumn: "SignalId",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "AK_Scanner_Tenant_User_Key",
                table: "Scanner",
                columns: new[] { "TenantId", "UserId", "Key" },
                unique: true,
                filter: "[Key] IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "AK_ScannerVersion_Tenant_Scanner_Version",
                table: "ScannerVersion",
                columns: new[] { "TenantId", "ScannerId", "Version" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_ScannerVersion_ScannerId",
                table: "ScannerVersion",
                column: "ScannerId");

            migrationBuilder.CreateIndex(
                name: "AK_ScanRun_Tenant_User_Day_Timeframe",
                table: "ScanRun",
                columns: new[] { "TenantId", "UserId", "TradingDate", "Timeframe" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "AK_Signal_Tenant_Version_Symbol_Day",
                table: "Signal",
                columns: new[] { "TenantId", "ScannerVersionId", "Symbol", "FiredOn", "Timeframe", "Source" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_Signal_ScannerId",
                table: "Signal",
                column: "ScannerId");

            migrationBuilder.CreateIndex(
                name: "IX_Signal_ScannerVersionId",
                table: "Signal",
                column: "ScannerVersionId");

            migrationBuilder.CreateIndex(
                name: "IX_Signal_Tenant_User_FiredOn",
                table: "Signal",
                columns: new[] { "TenantId", "UserId", "FiredOn" });

            migrationBuilder.CreateIndex(
                name: "IX_SignalOutcome_SignalId",
                table: "SignalOutcome",
                column: "SignalId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_SignalOutcome_Tenant_User_Complete",
                table: "SignalOutcome",
                columns: new[] { "TenantId", "UserId", "Complete" });

            // One person's scanners, signals and outcomes: each site sees only its own
            foreach (var table in Tables) migrationBuilder.AddTenantRowLevelSecurity(table, strict: true);
        }

        private static readonly string[] Tables = ["Scanner", "ScannerVersion", "ScanRun", "Signal", "SignalOutcome"];

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            foreach (var table in Tables) migrationBuilder.DropTenantRowLevelSecurity(table);

            migrationBuilder.DropTable(
                name: "ScanRun");

            migrationBuilder.DropTable(
                name: "SignalOutcome");

            migrationBuilder.DropTable(
                name: "Signal");

            migrationBuilder.DropTable(
                name: "ScannerVersion");

            migrationBuilder.DropTable(
                name: "Scanner");
        }
    }
}
