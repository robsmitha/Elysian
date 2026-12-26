using System;
using Elysian.Infrastructure.Context;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Elysian.Migrations
{
    /// <inheritdoc />
    public partial class AddStayFeeds : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "FeedKey",
                table: "StayProperty",
                type: "nvarchar(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "ConflictAt",
                table: "StayBlock",
                type: "datetimeoffset",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "ConflictToldAt",
                table: "StayBlock",
                type: "datetimeoffset",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ExternalUid",
                table: "StayBlock",
                type: "nvarchar(300)",
                maxLength: 300,
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "StayFeedId",
                table: "StayBlock",
                type: "uniqueidentifier",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "StayFeed",
                columns: table => new
                {
                    StayFeedId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    TenantId = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    StayPropertyId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Name = table.Column<string>(type: "nvarchar(60)", maxLength: 60, nullable: false),
                    Url = table.Column<string>(type: "nvarchar(1000)", maxLength: 1000, nullable: false),
                    LastFetchedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    LastSucceededAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    LastError = table.Column<string>(type: "nvarchar(300)", maxLength: 300, nullable: true),
                    EventCount = table.Column<int>(type: "int", nullable: false),
                    ToldFailingAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    CreatedByUserId = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    ModifiedByUserId = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    ModifiedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    IsDeleted = table.Column<bool>(type: "bit", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_StayFeed", x => x.StayFeedId);
                    table.ForeignKey(
                        name: "FK_StayFeed_StayProperty_StayPropertyId",
                        column: x => x.StayPropertyId,
                        principalTable: "StayProperty",
                        principalColumn: "StayPropertyId",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_StayProperty_FeedKey",
                table: "StayProperty",
                columns: new[] { "TenantId", "FeedKey" },
                filter: "[FeedKey] IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "AK_StayBlock_Feed_Uid",
                table: "StayBlock",
                columns: new[] { "TenantId", "StayFeedId", "ExternalUid" },
                unique: true,
                filter: "[StayFeedId] IS NOT NULL AND [IsDeleted] = 0");

            migrationBuilder.CreateIndex(
                name: "IX_StayFeed_Property",
                table: "StayFeed",
                columns: new[] { "TenantId", "StayPropertyId" });

            migrationBuilder.CreateIndex(
                name: "IX_StayFeed_StayPropertyId",
                table: "StayFeed",
                column: "StayPropertyId");

            migrationBuilder.AddTenantRowLevelSecurity("StayFeed", strict: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTenantRowLevelSecurity("StayFeed");

            migrationBuilder.DropTable(
                name: "StayFeed");

            migrationBuilder.DropIndex(
                name: "IX_StayProperty_FeedKey",
                table: "StayProperty");

            migrationBuilder.DropIndex(
                name: "AK_StayBlock_Feed_Uid",
                table: "StayBlock");

            migrationBuilder.DropColumn(
                name: "FeedKey",
                table: "StayProperty");

            migrationBuilder.DropColumn(
                name: "ConflictAt",
                table: "StayBlock");

            migrationBuilder.DropColumn(
                name: "ConflictToldAt",
                table: "StayBlock");

            migrationBuilder.DropColumn(
                name: "ExternalUid",
                table: "StayBlock");

            migrationBuilder.DropColumn(
                name: "StayFeedId",
                table: "StayBlock");
        }
    }
}
