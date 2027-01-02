using System;
using Elysian.Infrastructure.Context;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Elysian.Migrations
{
    /// <inheritdoc />
    public partial class AddSiteSandbox : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // TenantInfo belongs to the tenant store (TenantContext), which has no migrations of its own.
            // A site's sandbox is a tenant that says which site it belongs to, and how its last copy went. The
            // tenant store reads every column, so this must be applied before a host runs this version.
            migrationBuilder.Sql(@"
ALTER TABLE [TenantInfo] ADD
    [SandboxOf] nvarchar(64) NULL,
    [SandboxState] nvarchar(16) NULL,
    [SandboxAskedAt] datetimeoffset NULL,
    [SandboxCopiedAt] datetimeoffset NULL;
");

            // One sandbox for a site, however many people ask for it at once. Run as text of its own because
            // the column is new to the batch.
            migrationBuilder.Sql("EXEC(N'CREATE UNIQUE INDEX [AK_TenantInfo_SandboxOf] ON [TenantInfo] ([SandboxOf]) WHERE [SandboxOf] IS NOT NULL');");

            // Which account a session's deposit was paid into, as shop orders, stays and invoices already say
            migrationBuilder.AddColumn<string>(
                name: "StripeAccountId",
                table: "BookingPayment",
                type: "nvarchar(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.CreateTable(
                name: "SandboxCalendarEvent",
                columns: table => new
                {
                    SandboxCalendarEventId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    TenantId = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    EventId = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: false),
                    Summary = table.Column<string>(type: "nvarchar(1000)", maxLength: 1000, nullable: false),
                    Description = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    Start = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    End = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    Tentative = table.Column<bool>(type: "bit", nullable: false),
                    PropertiesJson = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    IsGone = table.Column<bool>(type: "bit", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SandboxCalendarEvent", x => x.SandboxCalendarEventId);
                });

            migrationBuilder.CreateIndex(
                name: "AK_SandboxCalendarEvent_EventId",
                table: "SandboxCalendarEvent",
                columns: new[] { "TenantId", "EventId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_SandboxCalendarEvent_TenantId_Start",
                table: "SandboxCalendarEvent",
                columns: new[] { "TenantId", "Start" });

            migrationBuilder.AddTenantRowLevelSecurity("SandboxCalendarEvent", strict: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "StripeAccountId",
                table: "BookingPayment");

            migrationBuilder.DropTenantRowLevelSecurity("SandboxCalendarEvent");

            migrationBuilder.DropTable(
                name: "SandboxCalendarEvent");

            migrationBuilder.Sql(@"
DROP INDEX [AK_TenantInfo_SandboxOf] ON [TenantInfo];
ALTER TABLE [TenantInfo] DROP COLUMN [SandboxOf], [SandboxState], [SandboxAskedAt], [SandboxCopiedAt];
");
        }
    }
}
