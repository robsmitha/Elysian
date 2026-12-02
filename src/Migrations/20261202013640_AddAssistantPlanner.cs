using System;
using Elysian.Infrastructure.Context;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Elysian.Migrations
{
    /// <inheritdoc />
    public partial class AddAssistantPlanner : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "DraftId",
                table: "AssistantAction",
                type: "uniqueidentifier",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "Sequence",
                table: "AssistantAction",
                type: "int",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<string>(
                name: "TargetKey",
                table: "AssistantAction",
                type: "nvarchar(200)",
                maxLength: 200,
                nullable: true);

            migrationBuilder.CreateTable(
                name: "AssistantConversation",
                columns: table => new
                {
                    AssistantConversationId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    UserId = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: false),
                    Surface = table.Column<string>(type: "nvarchar(16)", maxLength: 16, nullable: false),
                    Title = table.Column<string>(type: "nvarchar(120)", maxLength: 120, nullable: false),
                    StartedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    LastAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    TenantId = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AssistantConversation", x => x.AssistantConversationId);
                });

            migrationBuilder.CreateTable(
                name: "AssistantDraft",
                columns: table => new
                {
                    AssistantDraftId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    UserId = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: false),
                    Status = table.Column<string>(type: "nvarchar(20)", maxLength: 20, nullable: false),
                    Summary = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: false),
                    UnderstoodJson = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    ResultText = table.Column<string>(type: "nvarchar(300)", maxLength: 300, nullable: true),
                    CreatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    ExpiresAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    ConfirmedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    UndoUntil = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    UndoneAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    TenantId = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AssistantDraft", x => x.AssistantDraftId);
                });

            migrationBuilder.CreateTable(
                name: "AssistantUserSetting",
                columns: table => new
                {
                    AssistantUserSettingId = table.Column<int>(type: "int", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    UserId = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: false),
                    PerMinute = table.Column<int>(type: "int", nullable: true),
                    PerDay = table.Column<int>(type: "int", nullable: true),
                    MonthlyTokens = table.Column<long>(type: "bigint", nullable: true),
                    ConfirmsPerDay = table.Column<int>(type: "int", nullable: true),
                    KeepHistory = table.Column<bool>(type: "bit", nullable: false),
                    TenantId = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AssistantUserSetting", x => x.AssistantUserSettingId);
                });

            migrationBuilder.CreateTable(
                name: "AssistantWatch",
                columns: table => new
                {
                    AssistantWatchId = table.Column<int>(type: "int", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    UserId = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: false),
                    Kind = table.Column<string>(type: "nvarchar(32)", maxLength: 32, nullable: false),
                    FinancialAccountId = table.Column<int>(type: "int", nullable: true),
                    Label = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: false),
                    StartBalance = table.Column<decimal>(type: "decimal(18,2)", nullable: true),
                    ExpectedChange = table.Column<decimal>(type: "decimal(18,2)", nullable: true),
                    CreatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    ResolvedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    TenantId = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AssistantWatch", x => x.AssistantWatchId);
                });

            migrationBuilder.CreateTable(
                name: "SavedView",
                columns: table => new
                {
                    SavedViewId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    UserId = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: false),
                    Title = table.Column<string>(type: "nvarchar(120)", maxLength: 120, nullable: false),
                    SpecJson = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    Pinned = table.Column<bool>(type: "bit", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    TenantId = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SavedView", x => x.SavedViewId);
                });

            migrationBuilder.CreateTable(
                name: "AssistantMessage",
                columns: table => new
                {
                    AssistantMessageId = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    AssistantConversationId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Role = table.Column<string>(type: "nvarchar(16)", maxLength: 16, nullable: false),
                    Text = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    ReplyJson = table.Column<string>(type: "nvarchar(max)", nullable: true),
                    CreatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    TenantId = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AssistantMessage", x => x.AssistantMessageId);
                    table.ForeignKey(
                        name: "FK_AssistantMessage_AssistantConversation_AssistantConversationId",
                        column: x => x.AssistantConversationId,
                        principalTable: "AssistantConversation",
                        principalColumn: "AssistantConversationId",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_AssistantAction_DraftId",
                table: "AssistantAction",
                column: "DraftId");

            migrationBuilder.CreateIndex(
                name: "IX_AssistantConversation_UserId_LastAt",
                table: "AssistantConversation",
                columns: new[] { "UserId", "LastAt" });

            migrationBuilder.CreateIndex(
                name: "IX_AssistantDraft_UserId_CreatedAt",
                table: "AssistantDraft",
                columns: new[] { "UserId", "CreatedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_AssistantMessage_AssistantConversationId_AssistantMessageId",
                table: "AssistantMessage",
                columns: new[] { "AssistantConversationId", "AssistantMessageId" });

            migrationBuilder.CreateIndex(
                name: "IX_AssistantUserSetting_UserId",
                table: "AssistantUserSetting",
                column: "UserId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_AssistantWatch_UserId_ResolvedAt",
                table: "AssistantWatch",
                columns: new[] { "UserId", "ResolvedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_SavedView_UserId_UpdatedAt",
                table: "SavedView",
                columns: new[] { "UserId", "UpdatedAt" });
            // Strict from the start: only hosts that declare their tenant on every connection ever use these
            migrationBuilder.AddTenantRowLevelSecurity("AssistantConversation", strict: true);
            migrationBuilder.AddTenantRowLevelSecurity("AssistantDraft", strict: true);
            migrationBuilder.AddTenantRowLevelSecurity("AssistantMessage", strict: true);
            migrationBuilder.AddTenantRowLevelSecurity("AssistantUserSetting", strict: true);
            migrationBuilder.AddTenantRowLevelSecurity("AssistantWatch", strict: true);
            migrationBuilder.AddTenantRowLevelSecurity("SavedView", strict: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTenantRowLevelSecurity("AssistantConversation");
            migrationBuilder.DropTenantRowLevelSecurity("AssistantDraft");
            migrationBuilder.DropTenantRowLevelSecurity("AssistantMessage");
            migrationBuilder.DropTenantRowLevelSecurity("AssistantUserSetting");
            migrationBuilder.DropTenantRowLevelSecurity("AssistantWatch");
            migrationBuilder.DropTenantRowLevelSecurity("SavedView");

            migrationBuilder.DropTable(
                name: "AssistantDraft");

            migrationBuilder.DropTable(
                name: "AssistantMessage");

            migrationBuilder.DropTable(
                name: "AssistantUserSetting");

            migrationBuilder.DropTable(
                name: "AssistantWatch");

            migrationBuilder.DropTable(
                name: "SavedView");

            migrationBuilder.DropTable(
                name: "AssistantConversation");

            migrationBuilder.DropIndex(
                name: "IX_AssistantAction_DraftId",
                table: "AssistantAction");

            migrationBuilder.DropColumn(
                name: "DraftId",
                table: "AssistantAction");

            migrationBuilder.DropColumn(
                name: "Sequence",
                table: "AssistantAction");

            migrationBuilder.DropColumn(
                name: "TargetKey",
                table: "AssistantAction");
        }
    }
}
