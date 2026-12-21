using System;
using Elysian.Infrastructure.Context;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Elysian.Migrations
{
    /// <inheritdoc />
    public partial class AddSignalMarks : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "SignalMark",
                columns: table => new
                {
                    SignalMarkId = table.Column<int>(type: "int", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    UserId = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: false),
                    SignalId = table.Column<int>(type: "int", nullable: false),
                    TradedOn = table.Column<DateOnly>(type: "date", nullable: true),
                    Note = table.Column<string>(type: "nvarchar(500)", maxLength: 500, nullable: true),
                    MarkedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    TenantId = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SignalMark", x => x.SignalMarkId);
                    table.ForeignKey(
                        name: "FK_SignalMark_Signal_SignalId",
                        column: x => x.SignalId,
                        principalTable: "Signal",
                        principalColumn: "SignalId",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_SignalMark_SignalId",
                table: "SignalMark",
                column: "SignalId");

            migrationBuilder.CreateIndex(
                name: "IX_SignalMark_Tenant_Signal",
                table: "SignalMark",
                columns: new[] { "TenantId", "SignalId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_SignalMark_Tenant_User",
                table: "SignalMark",
                columns: new[] { "TenantId", "UserId" });

            // One person's marks and notes: each site sees only its own
            migrationBuilder.AddTenantRowLevelSecurity("SignalMark", strict: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTenantRowLevelSecurity("SignalMark");

            migrationBuilder.DropTable(
                name: "SignalMark");
        }
    }
}
