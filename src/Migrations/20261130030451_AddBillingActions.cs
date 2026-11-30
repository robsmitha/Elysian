using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Elysian.Migrations
{
    /// <inheritdoc />
    public partial class AddBillingActions : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "CheckoutCount",
                table: "SiteOrder",
                type: "int",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<string>(
                name: "Kind",
                table: "SiteOrder",
                type: "nvarchar(16)",
                maxLength: 16,
                nullable: false,
                defaultValue: "signup");

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "OfferEndsAt",
                table: "SiteOrder",
                type: "datetimeoffset",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "BillingAction",
                columns: table => new
                {
                    BillingActionId = table.Column<int>(type: "int", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    TenantIdentifier = table.Column<string>(type: "nvarchar(63)", maxLength: 63, nullable: false),
                    Action = table.Column<string>(type: "nvarchar(32)", maxLength: 32, nullable: false),
                    Detail = table.Column<string>(type: "nvarchar(500)", maxLength: 500, nullable: false),
                    Reason = table.Column<string>(type: "nvarchar(500)", maxLength: 500, nullable: true),
                    AmountCents = table.Column<int>(type: "int", nullable: true),
                    ActorName = table.Column<string>(type: "nvarchar(320)", maxLength: 320, nullable: true),
                    CreatedByUserId = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    ModifiedByUserId = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    ModifiedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    IsDeleted = table.Column<bool>(type: "bit", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_BillingAction", x => x.BillingActionId);
                });

            migrationBuilder.CreateIndex(
                name: "IX_BillingAction_Tenant",
                table: "BillingAction",
                columns: new[] { "TenantIdentifier", "CreatedAt" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "BillingAction");

            migrationBuilder.DropColumn(
                name: "CheckoutCount",
                table: "SiteOrder");

            migrationBuilder.DropColumn(
                name: "Kind",
                table: "SiteOrder");

            migrationBuilder.DropColumn(
                name: "OfferEndsAt",
                table: "SiteOrder");
        }
    }
}
