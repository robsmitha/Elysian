using System;
using Elysian.Infrastructure.Context;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Elysian.Migrations
{
    /// <inheritdoc />
    public partial class AddPaymentAccount : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "PaymentAccount",
                columns: table => new
                {
                    PaymentAccountId = table.Column<int>(type: "int", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    TenantId = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    StripeAccountId = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    IsLive = table.Column<bool>(type: "bit", nullable: false),
                    CanTakePayments = table.Column<bool>(type: "bit", nullable: false),
                    NeedsInformation = table.Column<bool>(type: "bit", nullable: false),
                    ReadyAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    LastCheckedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    DisconnectedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    CreatedByUserId = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    ModifiedByUserId = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    ModifiedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    IsDeleted = table.Column<bool>(type: "bit", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PaymentAccount", x => x.PaymentAccountId);
                });

            migrationBuilder.CreateIndex(
                name: "AK_PaymentAccount_StripeAccount",
                table: "PaymentAccount",
                column: "StripeAccountId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "AK_PaymentAccount_Tenant",
                table: "PaymentAccount",
                columns: new[] { "TenantId", "IsLive" },
                unique: true,
                filter: "[IsDeleted] = 0");

            // Strict from the start: only hosts that declare their tenant on every connection ever use it
            migrationBuilder.AddTenantRowLevelSecurity("PaymentAccount", strict: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTenantRowLevelSecurity("PaymentAccount");

            migrationBuilder.DropTable(
                name: "PaymentAccount");
        }
    }
}
