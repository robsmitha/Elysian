using System;
using Elysian.Infrastructure.Context;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Elysian.Migrations
{
    /// <inheritdoc />
    public partial class AddShopInventoryAndImports : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "Barcode",
                table: "ShopVariant",
                type: "nvarchar(14)",
                maxLength: 14,
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "CostCents",
                table: "ShopVariant",
                type: "bigint",
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "SalePriceCents",
                table: "ShopVariant",
                type: "bigint",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "After",
                table: "ShopStockMove",
                type: "int",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Bucket",
                table: "ShopStockMove",
                type: "nvarchar(16)",
                maxLength: 16,
                nullable: false,
                defaultValue: "sell");

            migrationBuilder.AddColumn<string>(
                name: "Note",
                table: "ShopStockMove",
                type: "nvarchar(200)",
                maxLength: 200,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "RequestKey",
                table: "ShopStockMove",
                type: "nvarchar(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "Incoming",
                table: "ShopStock",
                type: "int",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<DateOnly>(
                name: "IncomingOn",
                table: "ShopStock",
                type: "date",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "LowToldAt",
                table: "ShopStock",
                type: "datetimeoffset",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "SetAside",
                table: "ShopStock",
                type: "int",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<int>(
                name: "LowStockAt",
                table: "ShopSetting",
                type: "int",
                nullable: true);

            migrationBuilder.AddColumn<DateOnly>(
                name: "LowStockToldOn",
                table: "ShopSetting",
                type: "date",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "ShowFewLeft",
                table: "ShopSetting",
                type: "bit",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<bool>(
                name: "Preorder",
                table: "ShopOrderLine",
                type: "bit",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<DateOnly>(
                name: "ReadyFrom",
                table: "ShopOrderLine",
                type: "date",
                nullable: true);

            migrationBuilder.AddColumn<DateOnly>(
                name: "ReadyFrom",
                table: "ShopOrder",
                type: "date",
                nullable: true);

            migrationBuilder.AddColumn<DateOnly>(
                name: "AvailableOn",
                table: "ShopItem",
                type: "date",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "LeadDays",
                table: "ShopItem",
                type: "int",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "LowStockAt",
                table: "ShopItem",
                type: "int",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "MostPastZero",
                table: "ShopItem",
                type: "int",
                nullable: true);

            migrationBuilder.AddColumn<DateOnly>(
                name: "SaleEndsOn",
                table: "ShopItem",
                type: "date",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "SaleOn",
                table: "ShopItem",
                type: "bit",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<long>(
                name: "SalePriceCents",
                table: "ShopItem",
                type: "bigint",
                nullable: true);

            migrationBuilder.AddColumn<DateOnly>(
                name: "SaleStartsOn",
                table: "ShopItem",
                type: "date",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "WhenOut",
                table: "ShopItem",
                type: "nvarchar(16)",
                maxLength: 16,
                nullable: false,
                defaultValue: "stop");

            migrationBuilder.CreateTable(
                name: "ShopImport",
                columns: table => new
                {
                    ShopImportId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    TenantId = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    Source = table.Column<string>(type: "nvarchar(32)", maxLength: 32, nullable: false),
                    FileName = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: true),
                    Status = table.Column<string>(type: "nvarchar(16)", maxLength: 16, nullable: false),
                    HeadingsJson = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    HeadingsKey = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    MappingJson = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    MappingUsed = table.Column<bool>(type: "bit", nullable: false),
                    OptionsJson = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    SuggestionsJson = table.Column<string>(type: "nvarchar(max)", nullable: true),
                    Items = table.Column<int>(type: "int", nullable: false),
                    Added = table.Column<int>(type: "int", nullable: false),
                    Updated = table.Column<int>(type: "int", nullable: false),
                    Skipped = table.Column<int>(type: "int", nullable: false),
                    Failed = table.Column<int>(type: "int", nullable: false),
                    By = table.Column<string>(type: "nvarchar(256)", maxLength: 256, nullable: true),
                    CreatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    StartedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    StepAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    FinishedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    UndoneAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ShopImport", x => x.ShopImportId);
                });

            migrationBuilder.CreateTable(
                name: "ShopImportPhoto",
                columns: table => new
                {
                    ShopImportPhotoId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    TenantId = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    ShopImportId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    ShopItemId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Url = table.Column<string>(type: "nvarchar(2000)", maxLength: 2000, nullable: false),
                    Alt = table.Column<string>(type: "nvarchar(300)", maxLength: 300, nullable: true),
                    SortOrder = table.Column<int>(type: "int", nullable: false),
                    State = table.Column<string>(type: "nvarchar(16)", maxLength: 16, nullable: false),
                    Reason = table.Column<string>(type: "nvarchar(400)", maxLength: 400, nullable: true),
                    Tries = table.Column<int>(type: "int", nullable: false),
                    PhotoId = table.Column<Guid>(type: "uniqueidentifier", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ShopImportPhoto", x => x.ShopImportPhotoId);
                });

            migrationBuilder.CreateTable(
                name: "ShopImportRow",
                columns: table => new
                {
                    ShopImportRowId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    TenantId = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    ShopImportId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Number = table.Column<int>(type: "int", nullable: false),
                    Item = table.Column<int>(type: "int", nullable: false),
                    CellsJson = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    FixesJson = table.Column<string>(type: "nvarchar(max)", nullable: true),
                    State = table.Column<string>(type: "nvarchar(16)", maxLength: 16, nullable: false),
                    Reason = table.Column<string>(type: "nvarchar(400)", maxLength: 400, nullable: true),
                    ShopItemId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    Fingerprint = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ShopImportRow", x => x.ShopImportRowId);
                });

            migrationBuilder.CreateIndex(
                name: "IX_ShopVariant_Barcode",
                table: "ShopVariant",
                columns: new[] { "TenantId", "Barcode" },
                filter: "[Barcode] IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_ShopVariant_Sku",
                table: "ShopVariant",
                columns: new[] { "TenantId", "Sku" },
                filter: "[Sku] IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "AK_ShopStockMove_Request",
                table: "ShopStockMove",
                columns: new[] { "TenantId", "RequestKey", "ShopVariantId", "BusinessLocationId", "Bucket" },
                unique: true,
                filter: "[RequestKey] IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_ShopStockMove_Location",
                table: "ShopStockMove",
                columns: new[] { "TenantId", "BusinessLocationId", "At" });

            migrationBuilder.CreateIndex(
                name: "AK_ShopImport_Busy",
                table: "ShopImport",
                column: "TenantId",
                unique: true,
                filter: "[Status] = N'running'");

            migrationBuilder.CreateIndex(
                name: "IX_ShopImport_Created",
                table: "ShopImport",
                columns: new[] { "TenantId", "CreatedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_ShopImport_Headings",
                table: "ShopImport",
                columns: new[] { "TenantId", "HeadingsKey" });

            migrationBuilder.CreateIndex(
                name: "IX_ShopImportPhoto_State",
                table: "ShopImportPhoto",
                columns: new[] { "TenantId", "ShopImportId", "State" });

            migrationBuilder.CreateIndex(
                name: "AK_ShopImportRow_Number",
                table: "ShopImportRow",
                columns: new[] { "TenantId", "ShopImportId", "Number" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_ShopImportRow_State",
                table: "ShopImportRow",
                columns: new[] { "TenantId", "ShopImportId", "State", "Item" });

            migrationBuilder.AddTenantRowLevelSecurity("ShopImport", strict: true);
            migrationBuilder.AddTenantRowLevelSecurity("ShopImportPhoto", strict: true);
            migrationBuilder.AddTenantRowLevelSecurity("ShopImportRow", strict: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTenantRowLevelSecurity("ShopImport");
            migrationBuilder.DropTenantRowLevelSecurity("ShopImportPhoto");
            migrationBuilder.DropTenantRowLevelSecurity("ShopImportRow");

            migrationBuilder.DropTable(
                name: "ShopImport");

            migrationBuilder.DropTable(
                name: "ShopImportPhoto");

            migrationBuilder.DropTable(
                name: "ShopImportRow");

            migrationBuilder.DropIndex(
                name: "IX_ShopVariant_Barcode",
                table: "ShopVariant");

            migrationBuilder.DropIndex(
                name: "IX_ShopVariant_Sku",
                table: "ShopVariant");

            migrationBuilder.DropIndex(
                name: "AK_ShopStockMove_Request",
                table: "ShopStockMove");

            migrationBuilder.DropIndex(
                name: "IX_ShopStockMove_Location",
                table: "ShopStockMove");

            migrationBuilder.DropColumn(
                name: "Barcode",
                table: "ShopVariant");

            migrationBuilder.DropColumn(
                name: "CostCents",
                table: "ShopVariant");

            migrationBuilder.DropColumn(
                name: "SalePriceCents",
                table: "ShopVariant");

            migrationBuilder.DropColumn(
                name: "After",
                table: "ShopStockMove");

            migrationBuilder.DropColumn(
                name: "Bucket",
                table: "ShopStockMove");

            migrationBuilder.DropColumn(
                name: "Note",
                table: "ShopStockMove");

            migrationBuilder.DropColumn(
                name: "RequestKey",
                table: "ShopStockMove");

            migrationBuilder.DropColumn(
                name: "Incoming",
                table: "ShopStock");

            migrationBuilder.DropColumn(
                name: "IncomingOn",
                table: "ShopStock");

            migrationBuilder.DropColumn(
                name: "LowToldAt",
                table: "ShopStock");

            migrationBuilder.DropColumn(
                name: "SetAside",
                table: "ShopStock");

            migrationBuilder.DropColumn(
                name: "LowStockAt",
                table: "ShopSetting");

            migrationBuilder.DropColumn(
                name: "LowStockToldOn",
                table: "ShopSetting");

            migrationBuilder.DropColumn(
                name: "ShowFewLeft",
                table: "ShopSetting");

            migrationBuilder.DropColumn(
                name: "Preorder",
                table: "ShopOrderLine");

            migrationBuilder.DropColumn(
                name: "ReadyFrom",
                table: "ShopOrderLine");

            migrationBuilder.DropColumn(
                name: "ReadyFrom",
                table: "ShopOrder");

            migrationBuilder.DropColumn(
                name: "AvailableOn",
                table: "ShopItem");

            migrationBuilder.DropColumn(
                name: "LeadDays",
                table: "ShopItem");

            migrationBuilder.DropColumn(
                name: "LowStockAt",
                table: "ShopItem");

            migrationBuilder.DropColumn(
                name: "MostPastZero",
                table: "ShopItem");

            migrationBuilder.DropColumn(
                name: "SaleEndsOn",
                table: "ShopItem");

            migrationBuilder.DropColumn(
                name: "SaleOn",
                table: "ShopItem");

            migrationBuilder.DropColumn(
                name: "SalePriceCents",
                table: "ShopItem");

            migrationBuilder.DropColumn(
                name: "SaleStartsOn",
                table: "ShopItem");

            migrationBuilder.DropColumn(
                name: "WhenOut",
                table: "ShopItem");
        }
    }
}
