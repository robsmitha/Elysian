using System;
using Elysian.Infrastructure.Context;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Elysian.Migrations
{
    /// <inheritdoc />
    public partial class AddMailings : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "PostalAddress",
                table: "MailingListSettings",
                type: "nvarchar(300)",
                maxLength: 300,
                nullable: true);

            migrationBuilder.CreateTable(
                name: "Mailing",
                columns: table => new
                {
                    MailingId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    TenantId = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    Subject = table.Column<string>(type: "nvarchar(150)", maxLength: 150, nullable: false),
                    Body = table.Column<string>(type: "nvarchar(max)", maxLength: 5000, nullable: false),
                    ButtonLabel = table.Column<string>(type: "nvarchar(40)", maxLength: 40, nullable: true),
                    ButtonUrl = table.Column<string>(type: "nvarchar(500)", maxLength: 500, nullable: true),
                    Status = table.Column<string>(type: "nvarchar(16)", maxLength: 16, nullable: false),
                    PostalAddress = table.Column<string>(type: "nvarchar(300)", maxLength: 300, nullable: true),
                    Recipients = table.Column<int>(type: "int", nullable: false),
                    SendRequestedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    FinishedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    CreatedByUserId = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    ModifiedByUserId = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    ModifiedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    IsDeleted = table.Column<bool>(type: "bit", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Mailing", x => x.MailingId);
                });

            migrationBuilder.CreateTable(
                name: "MailingRecipient",
                columns: table => new
                {
                    MailingRecipientId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    TenantId = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    MailingId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    SubscriberId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    TokenHash = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    Status = table.Column<string>(type: "nvarchar(16)", maxLength: 16, nullable: false),
                    Attempts = table.Column<int>(type: "int", nullable: false),
                    SentAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    CreatedByUserId = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    ModifiedByUserId = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    ModifiedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    IsDeleted = table.Column<bool>(type: "bit", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_MailingRecipient", x => x.MailingRecipientId);
                });

            migrationBuilder.CreateIndex(
                name: "IX_Mailing_Status",
                table: "Mailing",
                columns: new[] { "TenantId", "Status" });

            migrationBuilder.CreateIndex(
                name: "AK_MailingRecipient_Subscriber",
                table: "MailingRecipient",
                columns: new[] { "TenantId", "MailingId", "SubscriberId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_MailingRecipient_Status",
                table: "MailingRecipient",
                columns: new[] { "TenantId", "Status", "SentAt" });

            migrationBuilder.CreateIndex(
                name: "IX_MailingRecipient_Token",
                table: "MailingRecipient",
                columns: new[] { "TokenHash", "TenantId" });

            migrationBuilder.AddTenantRowLevelSecurity("Mailing", strict: true);
            migrationBuilder.AddTenantRowLevelSecurity("MailingRecipient", strict: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTenantRowLevelSecurity("MailingRecipient");
            migrationBuilder.DropTenantRowLevelSecurity("Mailing");

            migrationBuilder.DropTable(
                name: "Mailing");

            migrationBuilder.DropTable(
                name: "MailingRecipient");

            migrationBuilder.DropColumn(
                name: "PostalAddress",
                table: "MailingListSettings");
        }
    }
}
