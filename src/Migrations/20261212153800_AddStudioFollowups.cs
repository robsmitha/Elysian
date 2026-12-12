using System;
using Elysian.Infrastructure.Context;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Elysian.Migrations
{
    /// <inheritdoc />
    public partial class AddStudioFollowups : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "PhotoId",
                table: "Testimonial",
                type: "uniqueidentifier",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "PublishAt",
                table: "Post",
                type: "datetimeoffset",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "TaxBasisPoints",
                table: "Invoice",
                type: "int",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<int>(
                name: "SessionProductId",
                table: "EmailStep",
                type: "int",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Drawing",
                table: "ContractSignature",
                type: "nvarchar(max)",
                maxLength: 40000,
                nullable: true);

            migrationBuilder.CreateTable(
                name: "SavedReply",
                columns: table => new
                {
                    SavedReplyId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    TenantId = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    Name = table.Column<string>(type: "nvarchar(60)", maxLength: 60, nullable: false),
                    Body = table.Column<string>(type: "nvarchar(max)", maxLength: 5000, nullable: false),
                    CreatedByUserId = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    ModifiedByUserId = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    ModifiedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    IsDeleted = table.Column<bool>(type: "bit", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SavedReply", x => x.SavedReplyId);
                });

            migrationBuilder.CreateIndex(
                name: "IX_SavedReply_Name",
                table: "SavedReply",
                columns: new[] { "TenantId", "Name" });

            // Each site's rows are that site's alone
            migrationBuilder.AddTenantRowLevelSecurity("SavedReply", strict: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTenantRowLevelSecurity("SavedReply");

            migrationBuilder.DropTable(
                name: "SavedReply");

            migrationBuilder.DropColumn(
                name: "PhotoId",
                table: "Testimonial");

            migrationBuilder.DropColumn(
                name: "PublishAt",
                table: "Post");

            migrationBuilder.DropColumn(
                name: "TaxBasisPoints",
                table: "Invoice");

            migrationBuilder.DropColumn(
                name: "SessionProductId",
                table: "EmailStep");

            migrationBuilder.DropColumn(
                name: "Drawing",
                table: "ContractSignature");
        }
    }
}
