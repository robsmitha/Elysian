using System;
using Elysian.Infrastructure.Context;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Elysian.Migrations
{
    /// <inheritdoc />
    public partial class AddBriefingFeedback : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "BriefingId",
                table: "AssistantConversation",
                type: "int",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "BriefingFeedback",
                columns: table => new
                {
                    BriefingFeedbackId = table.Column<int>(type: "int", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    UserId = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: false),
                    BriefingId = table.Column<int>(type: "int", nullable: false),
                    ItemNumber = table.Column<int>(type: "int", nullable: false),
                    Useful = table.Column<bool>(type: "bit", nullable: false),
                    Section = table.Column<string>(type: "nvarchar(20)", maxLength: 20, nullable: true),
                    Symbol = table.Column<string>(type: "nvarchar(12)", maxLength: 12, nullable: true),
                    CreatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    TenantId = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_BriefingFeedback", x => x.BriefingFeedbackId);
                });

            migrationBuilder.CreateTable(
                name: "BriefingMute",
                columns: table => new
                {
                    BriefingMuteId = table.Column<int>(type: "int", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    UserId = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: false),
                    Section = table.Column<string>(type: "nvarchar(20)", maxLength: 20, nullable: false),
                    Symbol = table.Column<string>(type: "nvarchar(12)", maxLength: 12, nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    TenantId = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_BriefingMute", x => x.BriefingMuteId);
                });

            migrationBuilder.CreateIndex(
                name: "IX_AssistantConversation_UserId_BriefingId",
                table: "AssistantConversation",
                columns: new[] { "UserId", "BriefingId" });

            migrationBuilder.CreateIndex(
                name: "AK_BriefingFeedback_Tenant_User_Briefing_Item",
                table: "BriefingFeedback",
                columns: new[] { "TenantId", "UserId", "BriefingId", "ItemNumber" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "AK_BriefingMute_Tenant_User_Section_Symbol",
                table: "BriefingMute",
                columns: new[] { "TenantId", "UserId", "Section", "Symbol" },
                unique: true);

            // One person's marks and what they left out of their briefings: each site sees only its own
            migrationBuilder.AddTenantRowLevelSecurity("BriefingFeedback", strict: true);
            migrationBuilder.AddTenantRowLevelSecurity("BriefingMute", strict: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTenantRowLevelSecurity("BriefingFeedback");
            migrationBuilder.DropTenantRowLevelSecurity("BriefingMute");

            migrationBuilder.DropTable(
                name: "BriefingFeedback");

            migrationBuilder.DropTable(
                name: "BriefingMute");

            migrationBuilder.DropIndex(
                name: "IX_AssistantConversation_UserId_BriefingId",
                table: "AssistantConversation");

            migrationBuilder.DropColumn(
                name: "BriefingId",
                table: "AssistantConversation");
        }
    }
}
