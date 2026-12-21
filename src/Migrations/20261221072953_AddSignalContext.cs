using System;
using Elysian.Infrastructure.Context;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Elysian.Migrations
{
    /// <inheritdoc />
    public partial class AddSignalContext : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "SignalContext",
                columns: table => new
                {
                    SignalContextId = table.Column<int>(type: "int", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    UserId = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: false),
                    SignalId = table.Column<int>(type: "int", nullable: false),
                    Kind = table.Column<string>(type: "nvarchar(32)", maxLength: 32, nullable: false),
                    Stance = table.Column<string>(type: "nvarchar(16)", maxLength: 16, nullable: false),
                    By = table.Column<string>(type: "nvarchar(16)", maxLength: 16, nullable: false),
                    Quote = table.Column<string>(type: "nvarchar(400)", maxLength: 400, nullable: true),
                    FoundOn = table.Column<DateOnly>(type: "date", nullable: false),
                    Line = table.Column<string>(type: "nvarchar(600)", maxLength: 600, nullable: false),
                    Source = table.Column<string>(type: "nvarchar(60)", maxLength: 60, nullable: false),
                    SourceDate = table.Column<DateOnly>(type: "date", nullable: true),
                    InWindow = table.Column<bool>(type: "bit", nullable: false),
                    Url = table.Column<string>(type: "nvarchar(500)", maxLength: 500, nullable: true),
                    CreatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    TenantId = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SignalContext", x => x.SignalContextId);
                    table.ForeignKey(
                        name: "FK_SignalContext_Signal_SignalId",
                        column: x => x.SignalId,
                        principalTable: "Signal",
                        principalColumn: "SignalId",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_SignalContext_SignalId",
                table: "SignalContext",
                column: "SignalId");

            migrationBuilder.CreateIndex(
                name: "IX_SignalContext_Tenant_User_Signal",
                table: "SignalContext",
                columns: new[] { "TenantId", "UserId", "SignalId" });

            migrationBuilder.AddTenantRowLevelSecurity("SignalContext", strict: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTenantRowLevelSecurity("SignalContext");

            migrationBuilder.DropTable(
                name: "SignalContext");
        }
    }
}
