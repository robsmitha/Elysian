using System;
using Elysian.Infrastructure.Context;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Elysian.Migrations
{
    /// <inheritdoc />
    public partial class AddScanLists : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AlterColumn<string>(
                name: "Lists",
                table: "Scanner",
                type: "nvarchar(200)",
                maxLength: 200,
                nullable: false,
                oldClrType: typeof(string),
                oldType: "nvarchar(100)",
                oldMaxLength: 100);

            migrationBuilder.CreateTable(
                name: "ScanList",
                columns: table => new
                {
                    ScanListId = table.Column<int>(type: "int", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    UserId = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: false),
                    Name = table.Column<string>(type: "nvarchar(60)", maxLength: 60, nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    TenantId = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ScanList", x => x.ScanListId);
                });

            migrationBuilder.CreateTable(
                name: "ScanListSymbol",
                columns: table => new
                {
                    ScanListSymbolId = table.Column<int>(type: "int", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    UserId = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: false),
                    ScanListId = table.Column<int>(type: "int", nullable: false),
                    Symbol = table.Column<string>(type: "nvarchar(16)", maxLength: 16, nullable: false),
                    Name = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: false),
                    Kind = table.Column<string>(type: "nvarchar(16)", maxLength: 16, nullable: false),
                    AddedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    TenantId = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ScanListSymbol", x => x.ScanListSymbolId);
                    table.ForeignKey(
                        name: "FK_ScanListSymbol_ScanList_ScanListId",
                        column: x => x.ScanListId,
                        principalTable: "ScanList",
                        principalColumn: "ScanListId",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "AK_ScanList_Tenant_User_Name",
                table: "ScanList",
                columns: new[] { "TenantId", "UserId", "Name" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "AK_ScanListSymbol_Tenant_List_Symbol",
                table: "ScanListSymbol",
                columns: new[] { "TenantId", "ScanListId", "Symbol" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_ScanListSymbol_ScanListId",
                table: "ScanListSymbol",
                column: "ScanListId");

            migrationBuilder.CreateIndex(
                name: "IX_ScanListSymbol_Tenant_User",
                table: "ScanListSymbol",
                columns: new[] { "TenantId", "UserId" });

            // A person's own lists: a site reads and writes only its own rows, and a connection that names no site none
            migrationBuilder.AddTenantRowLevelSecurity("ScanList", strict: true);
            migrationBuilder.AddTenantRowLevelSecurity("ScanListSymbol", strict: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTenantRowLevelSecurity("ScanListSymbol");
            migrationBuilder.DropTenantRowLevelSecurity("ScanList");

            migrationBuilder.DropTable(
                name: "ScanListSymbol");

            migrationBuilder.DropTable(
                name: "ScanList");

            migrationBuilder.AlterColumn<string>(
                name: "Lists",
                table: "Scanner",
                type: "nvarchar(100)",
                maxLength: 100,
                nullable: false,
                oldClrType: typeof(string),
                oldType: "nvarchar(200)",
                oldMaxLength: 200);
        }
    }
}
