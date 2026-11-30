using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Elysian.Migrations
{
    /// <inheritdoc />
    public partial class AddSiteBilling : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "SitePayment",
                columns: table => new
                {
                    SitePaymentId = table.Column<int>(type: "int", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    TenantIdentifier = table.Column<string>(type: "nvarchar(63)", maxLength: 63, nullable: false),
                    ProviderSubscriptionId = table.Column<string>(type: "nvarchar(255)", maxLength: 255, nullable: false),
                    ProviderInvoiceId = table.Column<string>(type: "nvarchar(255)", maxLength: 255, nullable: false),
                    Number = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: true),
                    Status = table.Column<string>(type: "nvarchar(32)", maxLength: 32, nullable: false),
                    AmountDueCents = table.Column<int>(type: "int", nullable: false),
                    AmountPaidCents = table.Column<int>(type: "int", nullable: false),
                    RefundedCents = table.Column<int>(type: "int", nullable: false),
                    IsDisputed = table.Column<bool>(type: "bit", nullable: false),
                    Reason = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: true),
                    InvoicedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    PaidAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    InvoiceUrl = table.Column<string>(type: "nvarchar(2000)", maxLength: 2000, nullable: true),
                    IsLive = table.Column<bool>(type: "bit", nullable: false),
                    CreatedByUserId = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    ModifiedByUserId = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    ModifiedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    IsDeleted = table.Column<bool>(type: "bit", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SitePayment", x => x.SitePaymentId);
                });

            migrationBuilder.CreateTable(
                name: "SiteSubscription",
                columns: table => new
                {
                    SiteSubscriptionId = table.Column<int>(type: "int", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    TenantIdentifier = table.Column<string>(type: "nvarchar(63)", maxLength: 63, nullable: false),
                    Kind = table.Column<string>(type: "nvarchar(16)", maxLength: 16, nullable: false),
                    PlanKey = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: true),
                    Interval = table.Column<string>(type: "nvarchar(16)", maxLength: 16, nullable: true),
                    AmountCents = table.Column<int>(type: "int", nullable: false),
                    ProviderCustomerId = table.Column<string>(type: "nvarchar(255)", maxLength: 255, nullable: true),
                    ProviderSubscriptionId = table.Column<string>(type: "nvarchar(255)", maxLength: 255, nullable: true),
                    Status = table.Column<string>(type: "nvarchar(32)", maxLength: 32, nullable: false),
                    CurrentPeriodEnd = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    CancelAtPeriodEnd = table.Column<bool>(type: "bit", nullable: false),
                    CanceledAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    StartedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    IsLive = table.Column<bool>(type: "bit", nullable: false),
                    SiteOrderId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    SyncRequestedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    LastSyncedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    LastEventAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    CreatedByUserId = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    ModifiedByUserId = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    ModifiedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    IsDeleted = table.Column<bool>(type: "bit", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SiteSubscription", x => x.SiteSubscriptionId);
                });

            migrationBuilder.CreateIndex(
                name: "AK_SitePayment_ProviderInvoiceId",
                table: "SitePayment",
                column: "ProviderInvoiceId",
                unique: true,
                filter: "[IsDeleted] = 0");

            migrationBuilder.CreateIndex(
                name: "IX_SitePayment_PaidAt",
                table: "SitePayment",
                column: "PaidAt");

            migrationBuilder.CreateIndex(
                name: "IX_SitePayment_Tenant",
                table: "SitePayment",
                columns: new[] { "TenantIdentifier", "InvoicedAt" });

            migrationBuilder.CreateIndex(
                name: "AK_SiteSubscription_ProviderSubscriptionId",
                table: "SiteSubscription",
                column: "ProviderSubscriptionId",
                unique: true,
                filter: "[ProviderSubscriptionId] IS NOT NULL AND [IsDeleted] = 0");

            migrationBuilder.CreateIndex(
                name: "IX_SiteSubscription_ProviderCustomerId",
                table: "SiteSubscription",
                column: "ProviderCustomerId");

            migrationBuilder.CreateIndex(
                name: "IX_SiteSubscription_TenantIdentifier",
                table: "SiteSubscription",
                column: "TenantIdentifier");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "SitePayment");

            migrationBuilder.DropTable(
                name: "SiteSubscription");
        }
    }
}
