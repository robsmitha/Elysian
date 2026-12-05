using System;
using Elysian.Infrastructure.Context;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Elysian.Migrations
{
    /// <inheritdoc />
    public partial class AddClientGalleries : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "ClientGallery",
                columns: table => new
                {
                    GalleryId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Title = table.Column<string>(type: "nvarchar(160)", maxLength: 160, nullable: false),
                    Slug = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    EventDate = table.Column<DateOnly>(type: "date", nullable: true),
                    Status = table.Column<string>(type: "nvarchar(16)", maxLength: 16, nullable: false),
                    PublishedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    CoverMediaId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    CoverFocusX = table.Column<double>(type: "float", nullable: false),
                    CoverFocusY = table.Column<double>(type: "float", nullable: false),
                    CoverVersion = table.Column<int>(type: "int", nullable: false),
                    AccessCode = table.Column<string>(type: "nvarchar(32)", maxLength: 32, nullable: true),
                    ExpiresAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    Language = table.Column<string>(type: "nvarchar(16)", maxLength: 16, nullable: false),
                    ContentVersion = table.Column<int>(type: "int", nullable: false),
                    AccessVersion = table.Column<int>(type: "int", nullable: false),
                    HeadVersion = table.Column<int>(type: "int", nullable: false),
                    StoredBytes = table.Column<long>(type: "bigint", nullable: false),
                    Design = table.Column<string>(type: "nvarchar(2000)", maxLength: 2000, nullable: false),
                    WrongCodeCount = table.Column<int>(type: "int", nullable: false),
                    WrongCodeWindowStart = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    TenantId = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    CreatedByUserId = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    ModifiedByUserId = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    ModifiedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    IsDeleted = table.Column<bool>(type: "bit", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ClientGallery", x => x.GalleryId);
                });

            migrationBuilder.CreateTable(
                name: "ClientGallerySet",
                columns: table => new
                {
                    SetId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    GalleryId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Name = table.Column<string>(type: "nvarchar(120)", maxLength: 120, nullable: false),
                    Description = table.Column<string>(type: "nvarchar(1000)", maxLength: 1000, nullable: true),
                    SortOrder = table.Column<int>(type: "int", nullable: false),
                    Visibility = table.Column<string>(type: "nvarchar(16)", maxLength: 16, nullable: false),
                    CanDownload = table.Column<bool>(type: "bit", nullable: false),
                    TenantId = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    CreatedByUserId = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    ModifiedByUserId = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    ModifiedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    IsDeleted = table.Column<bool>(type: "bit", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ClientGallerySet", x => x.SetId);
                    table.ForeignKey(
                        name: "FK_ClientGallerySet_ClientGallery_GalleryId",
                        column: x => x.GalleryId,
                        principalTable: "ClientGallery",
                        principalColumn: "GalleryId",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "ClientGalleryMedia",
                columns: table => new
                {
                    MediaId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    GalleryId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    SetId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    MediaType = table.Column<string>(type: "nvarchar(16)", maxLength: 16, nullable: false),
                    SortOrder = table.Column<int>(type: "int", nullable: false),
                    OriginalFileName = table.Column<string>(type: "nvarchar(256)", maxLength: 256, nullable: false),
                    OriginalBlobName = table.Column<string>(type: "nvarchar(512)", maxLength: 512, nullable: false),
                    DeclaredSize = table.Column<long>(type: "bigint", nullable: false),
                    OriginalSize = table.Column<long>(type: "bigint", nullable: false),
                    DerivedSize = table.Column<long>(type: "bigint", nullable: false),
                    MimeType = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: true),
                    Width = table.Column<int>(type: "int", nullable: true),
                    Height = table.Column<int>(type: "int", nullable: true),
                    CapturedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    Color = table.Column<string>(type: "nvarchar(7)", maxLength: 7, nullable: true),
                    Version = table.Column<int>(type: "int", nullable: false),
                    OriginalCrc32 = table.Column<long>(type: "bigint", nullable: true),
                    Status = table.Column<string>(type: "nvarchar(16)", maxLength: 16, nullable: false),
                    ProcessingError = table.Column<string>(type: "nvarchar(2048)", maxLength: 2048, nullable: true),
                    IsClientPrivate = table.Column<bool>(type: "bit", nullable: false),
                    IsHidden = table.Column<bool>(type: "bit", nullable: false),
                    TenantId = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    CreatedByUserId = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    ModifiedByUserId = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    ModifiedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    IsDeleted = table.Column<bool>(type: "bit", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ClientGalleryMedia", x => x.MediaId);
                    table.ForeignKey(
                        name: "FK_ClientGalleryMedia_ClientGallerySet_SetId",
                        column: x => x.SetId,
                        principalTable: "ClientGallerySet",
                        principalColumn: "SetId",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_ClientGalleryMedia_ClientGallery_GalleryId",
                        column: x => x.GalleryId,
                        principalTable: "ClientGallery",
                        principalColumn: "GalleryId",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "AK_ClientGallery_Slug",
                table: "ClientGallery",
                columns: new[] { "Slug", "TenantId" },
                unique: true,
                filter: "[IsDeleted] = 0");

            migrationBuilder.CreateIndex(
                name: "IX_ClientGallery_Tenant_CreatedAt",
                table: "ClientGallery",
                columns: new[] { "TenantId", "CreatedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_ClientGalleryMedia_GalleryId_SetId_SortOrder",
                table: "ClientGalleryMedia",
                columns: new[] { "GalleryId", "SetId", "SortOrder" });

            migrationBuilder.CreateIndex(
                name: "IX_ClientGalleryMedia_SetId",
                table: "ClientGalleryMedia",
                column: "SetId");

            migrationBuilder.CreateIndex(
                name: "IX_ClientGalleryMedia_Tenant_Status",
                table: "ClientGalleryMedia",
                columns: new[] { "TenantId", "Status" });

            migrationBuilder.CreateIndex(
                name: "IX_ClientGallerySet_GalleryId_SortOrder",
                table: "ClientGallerySet",
                columns: new[] { "GalleryId", "SortOrder" });

            // Strict from the start: these hold clients' photos and access codes, and only hosts that declare
            // their tenant on every connection will ever write to them
            migrationBuilder.AddTenantRowLevelSecurity("ClientGallery", strict: true);
            migrationBuilder.AddTenantRowLevelSecurity("ClientGallerySet", strict: true);
            migrationBuilder.AddTenantRowLevelSecurity("ClientGalleryMedia", strict: true);

            // TenantInfo belongs to the tenant store (TenantContext), which has no migrations of its own.
            // What a site's client galleries may hold, in gigabytes; null for the platform's default.
            // The tenant store reads every column, so this must be applied before a host runs this version.
            migrationBuilder.Sql(@"
ALTER TABLE [TenantInfo] ADD [DeliveryQuotaGb] int NULL;
");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(@"
ALTER TABLE [TenantInfo] DROP COLUMN [DeliveryQuotaGb];
");

            // The policy holds each table until its predicates are dropped
            migrationBuilder.DropTenantRowLevelSecurity("ClientGalleryMedia");
            migrationBuilder.DropTenantRowLevelSecurity("ClientGallerySet");
            migrationBuilder.DropTenantRowLevelSecurity("ClientGallery");

            migrationBuilder.DropTable(
                name: "ClientGalleryMedia");

            migrationBuilder.DropTable(
                name: "ClientGallerySet");

            migrationBuilder.DropTable(
                name: "ClientGallery");
        }
    }
}
