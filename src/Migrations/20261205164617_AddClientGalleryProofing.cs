using System;
using Elysian.Infrastructure.Context;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Elysian.Migrations
{
    /// <inheritdoc />
    public partial class AddClientGalleryProofing : Migration
    {
        private static readonly string[] ProofingTables = ["ClientGalleryFavoriteList", "ClientGalleryFavorite", "ClientGalleryComment"];

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<long>(
                name: "ThroughActivityId",
                table: "ClientGalleryEmail",
                type: "bigint",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "ForOwner",
                table: "ClientGalleryArchive",
                type: "bit",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<Guid>(
                name: "ListId",
                table: "ClientGalleryArchive",
                type: "uniqueidentifier",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "ListVersion",
                table: "ClientGalleryArchive",
                type: "int",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Favorites",
                table: "ClientGallery",
                type: "nvarchar(2000)",
                maxLength: 2000,
                nullable: false,
                defaultValueSql: "N'{}'");

            migrationBuilder.CreateTable(
                name: "ClientGalleryComment",
                columns: table => new
                {
                    CommentId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    GalleryId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    MediaId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    ThreadVisitorId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    ParentId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    ByOwner = table.Column<bool>(type: "bit", nullable: false),
                    AuthorName = table.Column<string>(type: "nvarchar(160)", maxLength: 160, nullable: true),
                    Email = table.Column<string>(type: "nvarchar(320)", maxLength: 320, nullable: true),
                    Text = table.Column<string>(type: "nvarchar(1000)", maxLength: 1000, nullable: false),
                    EditedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    ResolvedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    TenantId = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    CreatedByUserId = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    ModifiedByUserId = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    ModifiedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    IsDeleted = table.Column<bool>(type: "bit", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ClientGalleryComment", x => x.CommentId);
                    table.ForeignKey(
                        name: "FK_ClientGalleryComment_ClientGallery_GalleryId",
                        column: x => x.GalleryId,
                        principalTable: "ClientGallery",
                        principalColumn: "GalleryId",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "ClientGalleryFavorite",
                columns: table => new
                {
                    FavoriteId = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    GalleryId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    ListId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    MediaId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Note = table.Column<string>(type: "nvarchar(500)", maxLength: 500, nullable: true),
                    TenantId = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    CreatedByUserId = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    ModifiedByUserId = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    ModifiedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    IsDeleted = table.Column<bool>(type: "bit", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ClientGalleryFavorite", x => x.FavoriteId);
                    table.ForeignKey(
                        name: "FK_ClientGalleryFavorite_ClientGallery_GalleryId",
                        column: x => x.GalleryId,
                        principalTable: "ClientGallery",
                        principalColumn: "GalleryId",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "ClientGalleryFavoriteList",
                columns: table => new
                {
                    ListId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    GalleryId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    VisitorId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Name = table.Column<string>(type: "nvarchar(60)", maxLength: 60, nullable: false),
                    IsDefault = table.Column<bool>(type: "bit", nullable: false),
                    Version = table.Column<int>(type: "int", nullable: false),
                    SubmittedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    SubmitMessage = table.Column<string>(type: "nvarchar(1000)", maxLength: 1000, nullable: true),
                    TenantId = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    CreatedByUserId = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    ModifiedByUserId = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    ModifiedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    IsDeleted = table.Column<bool>(type: "bit", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ClientGalleryFavoriteList", x => x.ListId);
                    table.ForeignKey(
                        name: "FK_ClientGalleryFavoriteList_ClientGallery_GalleryId",
                        column: x => x.GalleryId,
                        principalTable: "ClientGallery",
                        principalColumn: "GalleryId",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_ClientGalleryArchive_Gallery_List",
                table: "ClientGalleryArchive",
                columns: new[] { "GalleryId", "ListId", "Size", "ListVersion" });

            migrationBuilder.CreateIndex(
                name: "IX_ClientGalleryComment_Gallery_CreatedAt",
                table: "ClientGalleryComment",
                columns: new[] { "GalleryId", "CreatedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_ClientGalleryComment_Gallery_Media",
                table: "ClientGalleryComment",
                columns: new[] { "GalleryId", "MediaId" });

            migrationBuilder.CreateIndex(
                name: "IX_ClientGalleryComment_Gallery_Visitor_CreatedAt",
                table: "ClientGalleryComment",
                columns: new[] { "GalleryId", "ThreadVisitorId", "CreatedAt" });

            migrationBuilder.CreateIndex(
                name: "AK_ClientGalleryFavorite_List_Media",
                table: "ClientGalleryFavorite",
                columns: new[] { "ListId", "MediaId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_ClientGalleryFavorite_Gallery_Media",
                table: "ClientGalleryFavorite",
                columns: new[] { "GalleryId", "MediaId" });

            migrationBuilder.CreateIndex(
                name: "AK_ClientGalleryFavoriteList_Visitor_Default",
                table: "ClientGalleryFavoriteList",
                columns: new[] { "GalleryId", "VisitorId" },
                unique: true,
                filter: "[IsDefault] = 1 AND [IsDeleted] = 0");

            migrationBuilder.CreateIndex(
                name: "IX_ClientGalleryFavoriteList_Gallery_SubmittedAt",
                table: "ClientGalleryFavoriteList",
                columns: new[] { "GalleryId", "SubmittedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_ClientGalleryFavoriteList_Gallery_Visitor",
                table: "ClientGalleryFavoriteList",
                columns: new[] { "GalleryId", "VisitorId" });

            // Strict from the start, like every gallery table before them: these hold what visitors chose
            // and wrote, and only hosts that declare their tenant will ever write to them
            foreach (var table in ProofingTables)
            {
                migrationBuilder.AddTenantRowLevelSecurity(table, strict: true);
            }
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // The policy holds each table until its predicates are dropped
            foreach (var table in ProofingTables)
            {
                migrationBuilder.DropTenantRowLevelSecurity(table);
            }

            migrationBuilder.DropTable(
                name: "ClientGalleryComment");

            migrationBuilder.DropTable(
                name: "ClientGalleryFavorite");

            migrationBuilder.DropTable(
                name: "ClientGalleryFavoriteList");

            migrationBuilder.DropIndex(
                name: "IX_ClientGalleryArchive_Gallery_List",
                table: "ClientGalleryArchive");

            migrationBuilder.DropColumn(
                name: "ThroughActivityId",
                table: "ClientGalleryEmail");

            migrationBuilder.DropColumn(
                name: "ForOwner",
                table: "ClientGalleryArchive");

            migrationBuilder.DropColumn(
                name: "ListId",
                table: "ClientGalleryArchive");

            migrationBuilder.DropColumn(
                name: "ListVersion",
                table: "ClientGalleryArchive");

            migrationBuilder.DropColumn(
                name: "Favorites",
                table: "ClientGallery");
        }
    }
}
