using System;
using Elysian.Infrastructure.Context;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Elysian.Migrations
{
    /// <inheritdoc />
    public partial class AddShopCatalog : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "ShopCategory",
                columns: table => new
                {
                    ShopCategoryId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    TenantId = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    Slug = table.Column<string>(type: "nvarchar(80)", maxLength: 80, nullable: false),
                    Name = table.Column<string>(type: "nvarchar(80)", maxLength: 80, nullable: false),
                    Description = table.Column<string>(type: "nvarchar(600)", maxLength: 600, nullable: true),
                    IsHidden = table.Column<bool>(type: "bit", nullable: false),
                    SortOrder = table.Column<int>(type: "int", nullable: false),
                    CreatedByUserId = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    ModifiedByUserId = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    ModifiedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    IsDeleted = table.Column<bool>(type: "bit", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ShopCategory", x => x.ShopCategoryId);
                });

            migrationBuilder.CreateTable(
                name: "ShopItem",
                columns: table => new
                {
                    ShopItemId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    TenantId = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    Slug = table.Column<string>(type: "nvarchar(120)", maxLength: 120, nullable: false),
                    Name = table.Column<string>(type: "nvarchar(120)", maxLength: 120, nullable: false),
                    Summary = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: true),
                    Description = table.Column<string>(type: "nvarchar(4000)", maxLength: 4000, nullable: true),
                    ShopCategoryId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    Kind = table.Column<string>(type: "nvarchar(16)", maxLength: 16, nullable: false),
                    Status = table.Column<string>(type: "nvarchar(16)", maxLength: 16, nullable: false),
                    PriceCents = table.Column<long>(type: "bigint", nullable: false),
                    Taxable = table.Column<bool>(type: "bit", nullable: false),
                    TracksStock = table.Column<bool>(type: "bit", nullable: false),
                    NoteLabel = table.Column<string>(type: "nvarchar(80)", maxLength: 80, nullable: true),
                    NoteRequired = table.Column<bool>(type: "bit", nullable: false),
                    Pickup = table.Column<bool>(type: "bit", nullable: false),
                    Delivery = table.Column<bool>(type: "bit", nullable: false),
                    Shipping = table.Column<bool>(type: "bit", nullable: false),
                    PrepMinutes = table.Column<int>(type: "int", nullable: true),
                    DurationMinutes = table.Column<int>(type: "int", nullable: true),
                    OptionsJson = table.Column<string>(type: "nvarchar(max)", nullable: true),
                    AddOnsJson = table.Column<string>(type: "nvarchar(max)", nullable: true),
                    SortOrder = table.Column<int>(type: "int", nullable: false),
                    EdgeRev = table.Column<string>(type: "nvarchar(32)", maxLength: 32, nullable: true),
                    CreatedByUserId = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    ModifiedByUserId = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    ModifiedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    IsDeleted = table.Column<bool>(type: "bit", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ShopItem", x => x.ShopItemId);
                });

            migrationBuilder.CreateTable(
                name: "ShopItemPhoto",
                columns: table => new
                {
                    ShopItemPhotoId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    TenantId = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    ShopItemId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    PhotoId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    SortOrder = table.Column<int>(type: "int", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ShopItemPhoto", x => x.ShopItemPhotoId);
                    table.ForeignKey(
                        name: "FK_ShopItemPhoto_ShopItem_ShopItemId",
                        column: x => x.ShopItemId,
                        principalTable: "ShopItem",
                        principalColumn: "ShopItemId",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "ShopVariant",
                columns: table => new
                {
                    ShopVariantId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    TenantId = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    ShopItemId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Key = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    PriceCents = table.Column<long>(type: "bigint", nullable: true),
                    Sku = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: true),
                    IsHidden = table.Column<bool>(type: "bit", nullable: false),
                    IsSoldOut = table.Column<bool>(type: "bit", nullable: false),
                    SortOrder = table.Column<int>(type: "int", nullable: false),
                    CreatedByUserId = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    ModifiedByUserId = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    ModifiedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    IsDeleted = table.Column<bool>(type: "bit", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ShopVariant", x => x.ShopVariantId);
                    table.ForeignKey(
                        name: "FK_ShopVariant_ShopItem_ShopItemId",
                        column: x => x.ShopItemId,
                        principalTable: "ShopItem",
                        principalColumn: "ShopItemId",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "AK_ShopCategory_Slug",
                table: "ShopCategory",
                columns: new[] { "TenantId", "Slug" },
                unique: true,
                filter: "[IsDeleted] = 0");

            migrationBuilder.CreateIndex(
                name: "IX_ShopCategory_Order",
                table: "ShopCategory",
                columns: new[] { "TenantId", "SortOrder" });

            migrationBuilder.CreateIndex(
                name: "AK_ShopItem_Slug",
                table: "ShopItem",
                columns: new[] { "TenantId", "Slug" },
                unique: true,
                filter: "[IsDeleted] = 0");

            migrationBuilder.CreateIndex(
                name: "IX_ShopItem_Category",
                table: "ShopItem",
                columns: new[] { "TenantId", "ShopCategoryId", "SortOrder" });

            migrationBuilder.CreateIndex(
                name: "AK_ShopItemPhoto_Photo",
                table: "ShopItemPhoto",
                columns: new[] { "TenantId", "ShopItemId", "PhotoId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_ShopItemPhoto_Photo",
                table: "ShopItemPhoto",
                columns: new[] { "TenantId", "PhotoId" });

            migrationBuilder.CreateIndex(
                name: "IX_ShopItemPhoto_ShopItemId",
                table: "ShopItemPhoto",
                column: "ShopItemId");

            migrationBuilder.CreateIndex(
                name: "AK_ShopVariant_Key",
                table: "ShopVariant",
                columns: new[] { "TenantId", "ShopItemId", "Key" },
                unique: true,
                filter: "[IsDeleted] = 0");

            migrationBuilder.CreateIndex(
                name: "IX_ShopVariant_ShopItemId",
                table: "ShopVariant",
                column: "ShopItemId");

            // Each site's catalogue is its own: the database itself refuses a read or a write for another tenant
            migrationBuilder.AddTenantRowLevelSecurity("ShopCategory", strict: true);
            migrationBuilder.AddTenantRowLevelSecurity("ShopItem", strict: true);
            migrationBuilder.AddTenantRowLevelSecurity("ShopItemPhoto", strict: true);
            migrationBuilder.AddTenantRowLevelSecurity("ShopVariant", strict: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTenantRowLevelSecurity("ShopVariant");
            migrationBuilder.DropTenantRowLevelSecurity("ShopItemPhoto");
            migrationBuilder.DropTenantRowLevelSecurity("ShopItem");
            migrationBuilder.DropTenantRowLevelSecurity("ShopCategory");

            migrationBuilder.DropTable(
                name: "ShopCategory");

            migrationBuilder.DropTable(
                name: "ShopItemPhoto");

            migrationBuilder.DropTable(
                name: "ShopVariant");

            migrationBuilder.DropTable(
                name: "ShopItem");
        }
    }
}
