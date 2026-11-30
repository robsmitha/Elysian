using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Elysian.Migrations
{
    /// <inheritdoc />
    public partial class AddSiteOrders : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "SignupPreviewKey",
                columns: table => new
                {
                    SignupPreviewKeyId = table.Column<int>(type: "int", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    KeyHash = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    CreatedByUserId = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    ModifiedByUserId = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    ModifiedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    IsDeleted = table.Column<bool>(type: "bit", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SignupPreviewKey", x => x.SignupPreviewKeyId);
                });

            migrationBuilder.CreateTable(
                name: "SiteOrder",
                columns: table => new
                {
                    SiteOrderId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    PlanKey = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    Interval = table.Column<string>(type: "nvarchar(16)", maxLength: 16, nullable: false),
                    SiteName = table.Column<string>(type: "nvarchar(256)", maxLength: 256, nullable: false),
                    Identifier = table.Column<string>(type: "nvarchar(63)", maxLength: 63, nullable: false),
                    OwnerName = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: false),
                    OwnerEmail = table.Column<string>(type: "nvarchar(320)", maxLength: 320, nullable: false),
                    DomainNote = table.Column<string>(type: "nvarchar(500)", maxLength: 500, nullable: true),
                    Status = table.Column<string>(type: "nvarchar(32)", maxLength: 32, nullable: false),
                    TokenHash = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    InviteCodeHash = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    IsLive = table.Column<bool>(type: "bit", nullable: false),
                    SetupCents = table.Column<int>(type: "int", nullable: false),
                    RecurringCents = table.Column<int>(type: "int", nullable: false),
                    CheckoutId = table.Column<string>(type: "nvarchar(255)", maxLength: 255, nullable: true),
                    HoldEndsAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    TermsAcceptedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    ProviderCustomerId = table.Column<string>(type: "nvarchar(255)", maxLength: 255, nullable: true),
                    ProviderSubscriptionId = table.Column<string>(type: "nvarchar(255)", maxLength: 255, nullable: true),
                    PaidAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    TenantIdentifier = table.Column<string>(type: "nvarchar(63)", maxLength: 63, nullable: true),
                    Address = table.Column<string>(type: "nvarchar(253)", maxLength: 253, nullable: true),
                    ProvisionedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    InviteEmailedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    AlertedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    Attempts = table.Column<int>(type: "int", nullable: false),
                    Problem = table.Column<string>(type: "nvarchar(1000)", maxLength: 1000, nullable: true),
                    ClosedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    CreatedByUserId = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    ModifiedByUserId = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    ModifiedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    IsDeleted = table.Column<bool>(type: "bit", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SiteOrder", x => x.SiteOrderId);
                });

            migrationBuilder.CreateIndex(
                name: "AK_SiteOrder_TokenHash",
                table: "SiteOrder",
                column: "TokenHash",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_SiteOrder_Identifier",
                table: "SiteOrder",
                columns: new[] { "Identifier", "Status" });

            migrationBuilder.CreateIndex(
                name: "IX_SiteOrder_Status",
                table: "SiteOrder",
                columns: new[] { "Status", "HoldEndsAt" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "SignupPreviewKey");

            migrationBuilder.DropTable(
                name: "SiteOrder");
        }
    }
}
