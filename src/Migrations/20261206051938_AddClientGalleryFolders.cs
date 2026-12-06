using System;
using Elysian.Infrastructure.Context;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Elysian.Migrations
{
    /// <summary>
    /// Client galleries, Phase 5 cut B: folders and their shared page, copies and moves of photos between
    /// galleries, and the activity feed across a site. No row is rewritten: every new column's default is "as
    /// today" (in no folder, a copy of nothing, moving nothing), so every gallery that exists behaves exactly
    /// as it did.
    /// </summary>
    public partial class AddClientGalleryFolders : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "CopyOfMediaId",
                table: "ClientGalleryMedia",
                type: "uniqueidentifier",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "MovesSource",
                table: "ClientGalleryMedia",
                type: "bit",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<Guid>(
                name: "FolderId",
                table: "ClientGallery",
                type: "uniqueidentifier",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "ClientGalleryFolder",
                columns: table => new
                {
                    FolderId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Name = table.Column<string>(type: "nvarchar(120)", maxLength: 120, nullable: false),
                    Slug = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    IsShared = table.Column<bool>(type: "bit", nullable: false, defaultValue: false),
                    HeadVersion = table.Column<int>(type: "int", nullable: false, defaultValue: 0),
                    TenantId = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    CreatedByUserId = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    ModifiedByUserId = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    ModifiedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    IsDeleted = table.Column<bool>(type: "bit", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ClientGalleryFolder", x => x.FolderId);
                });

            migrationBuilder.CreateIndex(
                name: "IX_ClientGalleryActivity_Tenant_Activity",
                table: "ClientGalleryActivity",
                columns: new[] { "TenantId", "ActivityId" });

            migrationBuilder.CreateIndex(
                name: "IX_ClientGallery_Tenant_FolderId",
                table: "ClientGallery",
                columns: new[] { "TenantId", "FolderId" });

            migrationBuilder.CreateIndex(
                name: "AK_ClientGalleryFolder_Slug",
                table: "ClientGalleryFolder",
                columns: new[] { "Slug", "TenantId" },
                unique: true,
                filter: "[IsDeleted] = 0");

            // Strict from the start, like every gallery table before it: only hosts that declare their tenant
            // ever read or write a site's folders
            migrationBuilder.AddTenantRowLevelSecurity("ClientGalleryFolder", strict: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // The policy holds the table until its predicates are dropped
            migrationBuilder.DropTenantRowLevelSecurity("ClientGalleryFolder");

            migrationBuilder.DropTable(
                name: "ClientGalleryFolder");

            migrationBuilder.DropIndex(
                name: "IX_ClientGalleryActivity_Tenant_Activity",
                table: "ClientGalleryActivity");

            migrationBuilder.DropIndex(
                name: "IX_ClientGallery_Tenant_FolderId",
                table: "ClientGallery");

            migrationBuilder.DropColumn(
                name: "CopyOfMediaId",
                table: "ClientGalleryMedia");

            migrationBuilder.DropColumn(
                name: "MovesSource",
                table: "ClientGalleryMedia");

            migrationBuilder.DropColumn(
                name: "FolderId",
                table: "ClientGallery");
        }
    }
}
