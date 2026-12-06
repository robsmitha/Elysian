using System;
using Elysian.Infrastructure.Context;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Elysian.Migrations
{
    /// <summary>
    /// Client galleries, Phase 5 cut A: stars, reminders before a gallery closes, replacing a photo, and presets.
    /// No row is rewritten: every new column's default is "as today" (not starred, no reminder, replacing
    /// nothing, about no closing date), so every gallery that exists behaves exactly as it did.
    /// </summary>
    public partial class AddClientGalleryOperations : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "ReplacesMediaId",
                table: "ClientGalleryMedia",
                type: "uniqueidentifier",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "ReminderFor",
                table: "ClientGalleryEmail",
                type: "datetimeoffset",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "IsStarred",
                table: "ClientGallery",
                type: "bit",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<string>(
                name: "Reminder",
                table: "ClientGallery",
                type: "nvarchar(2000)",
                maxLength: 2000,
                nullable: false,
                defaultValueSql: "N'{}'");

            migrationBuilder.CreateTable(
                name: "ClientGalleryPreset",
                columns: table => new
                {
                    PresetId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Name = table.Column<string>(type: "nvarchar(60)", maxLength: 60, nullable: false),
                    IsDefault = table.Column<bool>(type: "bit", nullable: false),
                    Design = table.Column<string>(type: "nvarchar(2000)", maxLength: 2000, nullable: false),
                    Privacy = table.Column<string>(type: "nvarchar(2000)", maxLength: 2000, nullable: false),
                    Downloads = table.Column<string>(type: "nvarchar(2000)", maxLength: 2000, nullable: false),
                    Favorites = table.Column<string>(type: "nvarchar(2000)", maxLength: 2000, nullable: false),
                    Reminder = table.Column<string>(type: "nvarchar(2000)", maxLength: 2000, nullable: false),
                    Language = table.Column<string>(type: "nvarchar(16)", maxLength: 16, nullable: false),
                    ExpiryDays = table.Column<int>(type: "int", nullable: true),
                    AccessCode = table.Column<bool>(type: "bit", nullable: false),
                    SetNames = table.Column<string>(type: "nvarchar(2000)", maxLength: 2000, nullable: false),
                    TenantId = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    CreatedByUserId = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    ModifiedByUserId = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    ModifiedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    IsDeleted = table.Column<bool>(type: "bit", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ClientGalleryPreset", x => x.PresetId);
                });

            migrationBuilder.CreateIndex(
                name: "AK_ClientGalleryEmail_Reminder",
                table: "ClientGalleryEmail",
                columns: new[] { "GalleryId", "ContactId", "ReminderFor" },
                unique: true,
                filter: "[Kind] = 'reminder' AND [ReminderFor] IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "AK_ClientGalleryPreset_Default",
                table: "ClientGalleryPreset",
                column: "TenantId",
                unique: true,
                filter: "[IsDefault] = 1 AND [IsDeleted] = 0");

            // Strict from the start, like every gallery table before it: only hosts that declare their tenant
            // ever read or write a site's presets
            migrationBuilder.AddTenantRowLevelSecurity("ClientGalleryPreset", strict: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // The policy holds the table until its predicates are dropped
            migrationBuilder.DropTenantRowLevelSecurity("ClientGalleryPreset");

            migrationBuilder.DropTable(
                name: "ClientGalleryPreset");

            migrationBuilder.DropIndex(
                name: "AK_ClientGalleryEmail_Reminder",
                table: "ClientGalleryEmail");

            migrationBuilder.DropColumn(
                name: "ReplacesMediaId",
                table: "ClientGalleryMedia");

            migrationBuilder.DropColumn(
                name: "ReminderFor",
                table: "ClientGalleryEmail");

            migrationBuilder.DropColumn(
                name: "IsStarred",
                table: "ClientGallery");

            migrationBuilder.DropColumn(
                name: "Reminder",
                table: "ClientGallery");
        }
    }
}
