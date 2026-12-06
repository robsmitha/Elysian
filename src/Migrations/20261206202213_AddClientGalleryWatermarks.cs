using System;
using Elysian.Infrastructure.Context;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Elysian.Migrations
{
    /// <summary>
    /// Client galleries, Phase 6: watermarks. One new table of watermark versions per site, and the columns that
    /// say which version a gallery shows and which a photo has been drawn with. No row is rewritten: every new
    /// column's default is "as today" (no watermark shown, nothing drawn), so every gallery that exists behaves
    /// exactly as it did.
    /// </summary>
    public partial class AddClientGalleryWatermarks : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<long>(
                name: "MarkedSize",
                table: "ClientGalleryMedia",
                type: "bigint",
                nullable: false,
                defaultValue: 0L);

            migrationBuilder.AddColumn<int>(
                name: "MarkedVersion",
                table: "ClientGalleryMedia",
                type: "int",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "MarkQueuedAt",
                table: "ClientGallery",
                type: "datetimeoffset",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "MarkVersion",
                table: "ClientGallery",
                type: "int",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "ClientGalleryWatermark",
                columns: table => new
                {
                    WatermarkId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Version = table.Column<int>(type: "int", nullable: false),
                    Kind = table.Column<string>(type: "nvarchar(8)", maxLength: 8, nullable: false),
                    Text = table.Column<string>(type: "nvarchar(60)", maxLength: 60, nullable: true),
                    TextColor = table.Column<string>(type: "nvarchar(8)", maxLength: 8, nullable: true),
                    ImageName = table.Column<string>(type: "nvarchar(256)", maxLength: 256, nullable: true),
                    ImageWidth = table.Column<int>(type: "int", nullable: true),
                    ImageHeight = table.Column<int>(type: "int", nullable: true),
                    ImageOpaque = table.Column<bool>(type: "bit", nullable: false, defaultValue: false),
                    Position = table.Column<string>(type: "nvarchar(16)", maxLength: 16, nullable: false),
                    SizePercent = table.Column<int>(type: "int", nullable: false),
                    OpacityPercent = table.Column<int>(type: "int", nullable: false),
                    Problem = table.Column<string>(type: "nvarchar(512)", maxLength: 512, nullable: true),
                    TenantId = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    CreatedByUserId = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    ModifiedByUserId = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    ModifiedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    IsDeleted = table.Column<bool>(type: "bit", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ClientGalleryWatermark", x => x.WatermarkId);
                });

            migrationBuilder.CreateIndex(
                name: "AK_ClientGalleryWatermark_Version",
                table: "ClientGalleryWatermark",
                columns: new[] { "Version", "TenantId" },
                unique: true);

            // Strict from the start, like every gallery table before it
            migrationBuilder.AddTenantRowLevelSecurity("ClientGalleryWatermark", strict: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // The policy holds the table until its predicates are dropped
            migrationBuilder.DropTenantRowLevelSecurity("ClientGalleryWatermark");

            migrationBuilder.DropTable(
                name: "ClientGalleryWatermark");

            migrationBuilder.DropColumn(
                name: "MarkedSize",
                table: "ClientGalleryMedia");

            migrationBuilder.DropColumn(
                name: "MarkedVersion",
                table: "ClientGalleryMedia");

            migrationBuilder.DropColumn(
                name: "MarkQueuedAt",
                table: "ClientGallery");

            migrationBuilder.DropColumn(
                name: "MarkVersion",
                table: "ClientGallery");
        }
    }
}
