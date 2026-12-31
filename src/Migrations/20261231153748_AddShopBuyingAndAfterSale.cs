using System;
using Elysian.Infrastructure.Context;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Elysian.Migrations
{
    /// <inheritdoc />
    public partial class AddShopBuyingAndAfterSale : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "AK_ShopDiscount_Code",
                table: "ShopDiscount");

            migrationBuilder.AddColumn<string>(
                name: "SupplierCode",
                table: "ShopVariant",
                type: "nvarchar(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "OtherLocationId",
                table: "ShopStockMove",
                type: "uniqueidentifier",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "SourceId",
                table: "ShopStockMove",
                type: "uniqueidentifier",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "ReorderWeeks",
                table: "ShopSetting",
                type: "int",
                nullable: false,
                defaultValue: 4);

            migrationBuilder.AddColumn<string>(
                name: "ReturnsText",
                table: "ShopSetting",
                type: "nvarchar(1000)",
                maxLength: 1000,
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "TellWhenBack",
                table: "ShopSetting",
                type: "bit",
                nullable: false,
                defaultValue: true);

            migrationBuilder.AddColumn<Guid>(
                name: "ShopOrderChangeId",
                table: "ShopPayment",
                type: "uniqueidentifier",
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "DiscountCents",
                table: "ShopOrderLine",
                type: "bigint",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "SentQuantity",
                table: "ShopOrderLine",
                type: "int",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<long>(
                name: "UnitCostCents",
                table: "ShopOrderLine",
                type: "bigint",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "OffersJson",
                table: "ShopOrder",
                type: "nvarchar(max)",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "ShopSupplierId",
                table: "ShopItem",
                type: "uniqueidentifier",
                nullable: true);

            migrationBuilder.AlterColumn<string>(
                name: "Code",
                table: "ShopDiscount",
                type: "nvarchar(24)",
                maxLength: 24,
                nullable: true,
                oldClrType: typeof(string),
                oldType: "nvarchar(24)",
                oldMaxLength: 24);

            migrationBuilder.AddColumn<int>(
                name: "BuyQuantity",
                table: "ShopDiscount",
                type: "int",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<string>(
                name: "CategoryIdsJson",
                table: "ShopDiscount",
                type: "nvarchar(max)",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "Combines",
                table: "ShopDiscount",
                type: "bit",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<int>(
                name: "GetQuantity",
                table: "ShopDiscount",
                type: "int",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<string>(
                name: "Gives",
                table: "ShopDiscount",
                type: "nvarchar(16)",
                maxLength: 16,
                nullable: false,
                defaultValue: "order");

            migrationBuilder.AddColumn<bool>(
                name: "IsRunning",
                table: "ShopDiscount",
                type: "bit",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<string>(
                name: "ItemIdsJson",
                table: "ShopDiscount",
                type: "nvarchar(max)",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "MaxTimes",
                table: "ShopDiscount",
                type: "int",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Name",
                table: "ShopDiscount",
                type: "nvarchar(80)",
                maxLength: 80,
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "OncePerCustomer",
                table: "ShopDiscount",
                type: "bit",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<bool>(
                name: "SkipsSales",
                table: "ShopDiscount",
                type: "bit",
                nullable: false,
                defaultValue: false);

            migrationBuilder.CreateTable(
                name: "ShopCount",
                columns: table => new
                {
                    ShopCountId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    TenantId = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    BusinessLocationId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Scope = table.Column<string>(type: "nvarchar(16)", maxLength: 16, nullable: false),
                    ScopeId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    ScopeName = table.Column<string>(type: "nvarchar(120)", maxLength: 120, nullable: false),
                    Status = table.Column<string>(type: "nvarchar(16)", maxLength: 16, nullable: false),
                    StartedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    StartedBy = table.Column<string>(type: "nvarchar(120)", maxLength: 120, nullable: true),
                    EndedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    EndedBy = table.Column<string>(type: "nvarchar(120)", maxLength: 120, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ShopCount", x => x.ShopCountId);
                });

            migrationBuilder.CreateTable(
                name: "ShopCountEntry",
                columns: table => new
                {
                    ShopCountEntryId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    TenantId = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    ShopCountId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    ShopVariantId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Quantity = table.Column<int>(type: "int", nullable: false),
                    Expected = table.Column<int>(type: "int", nullable: true),
                    At = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    By = table.Column<string>(type: "nvarchar(120)", maxLength: 120, nullable: true),
                    RequestKey = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ShopCountEntry", x => x.ShopCountEntryId);
                });

            migrationBuilder.CreateTable(
                name: "ShopOfferUse",
                columns: table => new
                {
                    ShopOfferUseId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    TenantId = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    ShopDiscountId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    ShopOrderId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Email = table.Column<string>(type: "nvarchar(254)", maxLength: 254, nullable: false),
                    At = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ShopOfferUse", x => x.ShopOfferUseId);
                });

            migrationBuilder.CreateTable(
                name: "ShopOrderChange",
                columns: table => new
                {
                    ShopOrderChangeId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    TenantId = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    ShopOrderId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Status = table.Column<string>(type: "nvarchar(16)", maxLength: 16, nullable: false),
                    OutJson = table.Column<string>(type: "nvarchar(max)", nullable: true),
                    InJson = table.Column<string>(type: "nvarchar(max)", nullable: true),
                    DifferenceCents = table.Column<long>(type: "bigint", nullable: false),
                    PlatformFeeCents = table.Column<long>(type: "bigint", nullable: false),
                    ShopReturnCaseId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    Reason = table.Column<string>(type: "nvarchar(500)", maxLength: 500, nullable: true),
                    RequestedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    By = table.Column<string>(type: "nvarchar(120)", maxLength: 120, nullable: true),
                    HoldEndsAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    EndedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    RequestKey = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ShopOrderChange", x => x.ShopOrderChangeId);
                });

            migrationBuilder.CreateTable(
                name: "ShopParcel",
                columns: table => new
                {
                    ShopParcelId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    TenantId = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    ShopOrderId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Number = table.Column<int>(type: "int", nullable: false),
                    Carrier = table.Column<string>(type: "nvarchar(16)", maxLength: 16, nullable: true),
                    TrackingNumber = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: true),
                    SentAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    By = table.Column<string>(type: "nvarchar(120)", maxLength: 120, nullable: true),
                    RequestKey = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ShopParcel", x => x.ShopParcelId);
                });

            migrationBuilder.CreateTable(
                name: "ShopPurchase",
                columns: table => new
                {
                    ShopPurchaseId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    TenantId = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    Number = table.Column<int>(type: "int", nullable: false),
                    ShopSupplierId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    SupplierName = table.Column<string>(type: "nvarchar(120)", maxLength: 120, nullable: false),
                    BusinessLocationId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Status = table.Column<string>(type: "nvarchar(16)", maxLength: 16, nullable: false),
                    Note = table.Column<string>(type: "nvarchar(500)", maxLength: 500, nullable: true),
                    SentAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    SentBy = table.Column<string>(type: "nvarchar(120)", maxLength: 120, nullable: true),
                    EmailedTo = table.Column<string>(type: "nvarchar(254)", maxLength: 254, nullable: true),
                    EmailFailed = table.Column<bool>(type: "bit", nullable: false),
                    ExpectedOn = table.Column<DateOnly>(type: "date", nullable: true),
                    TheirInvoice = table.Column<string>(type: "nvarchar(60)", maxLength: 60, nullable: true),
                    ClosedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    ClientRequestId = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: true),
                    CreatedByUserId = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    ModifiedByUserId = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    ModifiedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    IsDeleted = table.Column<bool>(type: "bit", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ShopPurchase", x => x.ShopPurchaseId);
                });

            migrationBuilder.CreateTable(
                name: "ShopReceipt",
                columns: table => new
                {
                    ShopReceiptId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    TenantId = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    ShopPurchaseId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    At = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    By = table.Column<string>(type: "nvarchar(120)", maxLength: 120, nullable: true),
                    RequestKey = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ShopReceipt", x => x.ShopReceiptId);
                });

            migrationBuilder.CreateTable(
                name: "ShopReturnCase",
                columns: table => new
                {
                    ShopReturnCaseId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    TenantId = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    ShopOrderId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Status = table.Column<string>(type: "nvarchar(16)", maxLength: 16, nullable: false),
                    Wants = table.Column<string>(type: "nvarchar(16)", maxLength: 16, nullable: false),
                    Reason = table.Column<string>(type: "nvarchar(500)", maxLength: 500, nullable: true),
                    Carrier = table.Column<string>(type: "nvarchar(16)", maxLength: 16, nullable: true),
                    TrackingNumber = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: true),
                    SettledEarly = table.Column<bool>(type: "bit", nullable: false),
                    KeptCents = table.Column<long>(type: "bigint", nullable: false),
                    KeptWhy = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: true),
                    RefundedCents = table.Column<long>(type: "bigint", nullable: false),
                    StartedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    By = table.Column<string>(type: "nvarchar(120)", maxLength: 120, nullable: true),
                    EndedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    RequestKey = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ShopReturnCase", x => x.ShopReturnCaseId);
                });

            migrationBuilder.CreateTable(
                name: "ShopStockWatch",
                columns: table => new
                {
                    ShopStockWatchId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    TenantId = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    ShopItemId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    ShopVariantId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Email = table.Column<string>(type: "nvarchar(254)", maxLength: 254, nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    BackAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    ToldAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ShopStockWatch", x => x.ShopStockWatchId);
                });

            migrationBuilder.CreateTable(
                name: "ShopSupplier",
                columns: table => new
                {
                    ShopSupplierId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    TenantId = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    Name = table.Column<string>(type: "nvarchar(120)", maxLength: 120, nullable: false),
                    Email = table.Column<string>(type: "nvarchar(254)", maxLength: 254, nullable: true),
                    Phone = table.Column<string>(type: "nvarchar(40)", maxLength: 40, nullable: true),
                    LeadDays = table.Column<int>(type: "int", nullable: true),
                    MinimumCents = table.Column<long>(type: "bigint", nullable: true),
                    Note = table.Column<string>(type: "nvarchar(500)", maxLength: 500, nullable: true),
                    CreatedByUserId = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    ModifiedByUserId = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    ModifiedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    IsDeleted = table.Column<bool>(type: "bit", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ShopSupplier", x => x.ShopSupplierId);
                });

            migrationBuilder.CreateTable(
                name: "ShopParcelLine",
                columns: table => new
                {
                    ShopParcelLineId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    TenantId = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    ShopParcelId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    ShopOrderLineId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Name = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: false),
                    Options = table.Column<string>(type: "nvarchar(400)", maxLength: 400, nullable: true),
                    Quantity = table.Column<int>(type: "int", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ShopParcelLine", x => x.ShopParcelLineId);
                    table.ForeignKey(
                        name: "FK_ShopParcelLine_ShopParcel_ShopParcelId",
                        column: x => x.ShopParcelId,
                        principalTable: "ShopParcel",
                        principalColumn: "ShopParcelId",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "ShopPurchaseLine",
                columns: table => new
                {
                    ShopPurchaseLineId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    TenantId = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    ShopPurchaseId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    ShopItemId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    ShopVariantId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Name = table.Column<string>(type: "nvarchar(120)", maxLength: 120, nullable: false),
                    Options = table.Column<string>(type: "nvarchar(400)", maxLength: 400, nullable: true),
                    Code = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: true),
                    Quantity = table.Column<int>(type: "int", nullable: false),
                    CostCents = table.Column<long>(type: "bigint", nullable: true),
                    Arrived = table.Column<int>(type: "int", nullable: false),
                    Damaged = table.Column<int>(type: "int", nullable: false),
                    SortOrder = table.Column<int>(type: "int", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ShopPurchaseLine", x => x.ShopPurchaseLineId);
                    table.ForeignKey(
                        name: "FK_ShopPurchaseLine_ShopPurchase_ShopPurchaseId",
                        column: x => x.ShopPurchaseId,
                        principalTable: "ShopPurchase",
                        principalColumn: "ShopPurchaseId",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "ShopReceiptLine",
                columns: table => new
                {
                    ShopReceiptLineId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    TenantId = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    ShopReceiptId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    ShopPurchaseLineId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Arrived = table.Column<int>(type: "int", nullable: false),
                    Damaged = table.Column<int>(type: "int", nullable: false),
                    CostCents = table.Column<long>(type: "bigint", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ShopReceiptLine", x => x.ShopReceiptLineId);
                    table.ForeignKey(
                        name: "FK_ShopReceiptLine_ShopReceipt_ShopReceiptId",
                        column: x => x.ShopReceiptId,
                        principalTable: "ShopReceipt",
                        principalColumn: "ShopReceiptId",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "ShopReturnLine",
                columns: table => new
                {
                    ShopReturnLineId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    TenantId = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    ShopReturnCaseId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    ShopOrderLineId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    ShopVariantId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Name = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: false),
                    Options = table.Column<string>(type: "nvarchar(400)", maxLength: 400, nullable: true),
                    Quantity = table.Column<int>(type: "int", nullable: false),
                    Outcome = table.Column<string>(type: "nvarchar(16)", maxLength: 16, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ShopReturnLine", x => x.ShopReturnLineId);
                    table.ForeignKey(
                        name: "FK_ShopReturnLine_ShopReturnCase_ShopReturnCaseId",
                        column: x => x.ShopReturnCaseId,
                        principalTable: "ShopReturnCase",
                        principalColumn: "ShopReturnCaseId",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "AK_ShopDiscount_Code",
                table: "ShopDiscount",
                columns: new[] { "TenantId", "Code" },
                unique: true,
                filter: "[IsDeleted] = 0 AND [Code] IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "AK_ShopCount_Open",
                table: "ShopCount",
                columns: new[] { "TenantId", "BusinessLocationId" },
                unique: true,
                filter: "[Status] = N'open'");

            migrationBuilder.CreateIndex(
                name: "IX_ShopCount_Started",
                table: "ShopCount",
                columns: new[] { "TenantId", "StartedAt" });

            migrationBuilder.CreateIndex(
                name: "AK_ShopCountEntry_Request",
                table: "ShopCountEntry",
                columns: new[] { "TenantId", "RequestKey", "ShopVariantId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_ShopCountEntry_Count",
                table: "ShopCountEntry",
                columns: new[] { "TenantId", "ShopCountId", "ShopVariantId" });

            migrationBuilder.CreateIndex(
                name: "AK_ShopOfferUse_Once",
                table: "ShopOfferUse",
                columns: new[] { "TenantId", "ShopDiscountId", "Email" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_ShopOfferUse_Order",
                table: "ShopOfferUse",
                columns: new[] { "TenantId", "ShopOrderId" });

            migrationBuilder.CreateIndex(
                name: "AK_ShopOrderChange_Open",
                table: "ShopOrderChange",
                columns: new[] { "TenantId", "ShopOrderId" },
                unique: true,
                filter: "[Status] = N'waiting'");

            migrationBuilder.CreateIndex(
                name: "AK_ShopOrderChange_Request",
                table: "ShopOrderChange",
                columns: new[] { "TenantId", "RequestKey" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_ShopOrderChange_Hold",
                table: "ShopOrderChange",
                columns: new[] { "Status", "HoldEndsAt" });

            migrationBuilder.CreateIndex(
                name: "AK_ShopParcel_Number",
                table: "ShopParcel",
                columns: new[] { "TenantId", "ShopOrderId", "Number" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "AK_ShopParcel_Request",
                table: "ShopParcel",
                columns: new[] { "TenantId", "RequestKey" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_ShopParcelLine_ShopParcelId",
                table: "ShopParcelLine",
                column: "ShopParcelId");

            migrationBuilder.CreateIndex(
                name: "AK_ShopPurchase_Number",
                table: "ShopPurchase",
                columns: new[] { "TenantId", "Number" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "AK_ShopPurchase_Request",
                table: "ShopPurchase",
                columns: new[] { "TenantId", "ClientRequestId" },
                unique: true,
                filter: "[ClientRequestId] IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_ShopPurchase_Status",
                table: "ShopPurchase",
                columns: new[] { "TenantId", "Status", "BusinessLocationId" });

            migrationBuilder.CreateIndex(
                name: "IX_ShopPurchaseLine_ShopPurchaseId",
                table: "ShopPurchaseLine",
                column: "ShopPurchaseId");

            migrationBuilder.CreateIndex(
                name: "IX_ShopPurchaseLine_Variant",
                table: "ShopPurchaseLine",
                columns: new[] { "TenantId", "ShopVariantId" });

            migrationBuilder.CreateIndex(
                name: "AK_ShopReceipt_Request",
                table: "ShopReceipt",
                columns: new[] { "TenantId", "RequestKey" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_ShopReceipt_Purchase",
                table: "ShopReceipt",
                columns: new[] { "TenantId", "ShopPurchaseId" });

            migrationBuilder.CreateIndex(
                name: "IX_ShopReceiptLine_ShopReceiptId",
                table: "ShopReceiptLine",
                column: "ShopReceiptId");

            migrationBuilder.CreateIndex(
                name: "AK_ShopReturnCase_Open",
                table: "ShopReturnCase",
                columns: new[] { "TenantId", "ShopOrderId" },
                unique: true,
                filter: "[Status] = N'waiting'");

            migrationBuilder.CreateIndex(
                name: "AK_ShopReturnCase_Request",
                table: "ShopReturnCase",
                columns: new[] { "TenantId", "RequestKey" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_ShopReturnLine_ShopReturnCaseId",
                table: "ShopReturnLine",
                column: "ShopReturnCaseId");

            migrationBuilder.CreateIndex(
                name: "AK_ShopStockWatch_Once",
                table: "ShopStockWatch",
                columns: new[] { "TenantId", "ShopVariantId", "Email" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_ShopStockWatch_Email",
                table: "ShopStockWatch",
                columns: new[] { "TenantId", "Email", "CreatedAt" });

            migrationBuilder.CreateIndex(
                name: "AK_ShopSupplier_Name",
                table: "ShopSupplier",
                columns: new[] { "TenantId", "Name" },
                unique: true,
                filter: "[IsDeleted] = 0");

            migrationBuilder.AddTenantRowLevelSecurity("ShopCount", strict: true);
            migrationBuilder.AddTenantRowLevelSecurity("ShopCountEntry", strict: true);
            migrationBuilder.AddTenantRowLevelSecurity("ShopOfferUse", strict: true);
            migrationBuilder.AddTenantRowLevelSecurity("ShopOrderChange", strict: true);
            migrationBuilder.AddTenantRowLevelSecurity("ShopParcel", strict: true);
            migrationBuilder.AddTenantRowLevelSecurity("ShopParcelLine", strict: true);
            migrationBuilder.AddTenantRowLevelSecurity("ShopPurchase", strict: true);
            migrationBuilder.AddTenantRowLevelSecurity("ShopPurchaseLine", strict: true);
            migrationBuilder.AddTenantRowLevelSecurity("ShopReceipt", strict: true);
            migrationBuilder.AddTenantRowLevelSecurity("ShopReceiptLine", strict: true);
            migrationBuilder.AddTenantRowLevelSecurity("ShopReturnCase", strict: true);
            migrationBuilder.AddTenantRowLevelSecurity("ShopReturnLine", strict: true);
            migrationBuilder.AddTenantRowLevelSecurity("ShopStockWatch", strict: true);
            migrationBuilder.AddTenantRowLevelSecurity("ShopSupplier", strict: true);

            // What had already left the shop before a line said how much of it had. The policy hides every row
            // from a connection that names no tenant, so this one says it may see them all.
            migrationBuilder.Sql("""
                DECLARE @was sql_variant = SESSION_CONTEXT(N'TenantBypass');
                EXEC sp_set_session_context @key = N'TenantBypass', @value = 1;

                UPDATE l SET l.[SentQuantity] = l.[Quantity] - l.[RefundedQuantity]
                FROM [ShopOrderLine] l INNER JOIN [ShopOrder] o ON o.[ShopOrderId] = l.[ShopOrderId] AND o.[TenantId] = l.[TenantId]
                WHERE l.[SentQuantity] = 0 AND l.[Quantity] > l.[RefundedQuantity]
                    AND (o.[Status] = N'completed' OR (o.[Status] = N'ready' AND o.[Method] = N'shipping'));

                EXEC sp_set_session_context @key = N'TenantBypass', @value = @was;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTenantRowLevelSecurity("ShopCount");
            migrationBuilder.DropTenantRowLevelSecurity("ShopCountEntry");
            migrationBuilder.DropTenantRowLevelSecurity("ShopOfferUse");
            migrationBuilder.DropTenantRowLevelSecurity("ShopOrderChange");
            migrationBuilder.DropTenantRowLevelSecurity("ShopParcel");
            migrationBuilder.DropTenantRowLevelSecurity("ShopParcelLine");
            migrationBuilder.DropTenantRowLevelSecurity("ShopPurchase");
            migrationBuilder.DropTenantRowLevelSecurity("ShopPurchaseLine");
            migrationBuilder.DropTenantRowLevelSecurity("ShopReceipt");
            migrationBuilder.DropTenantRowLevelSecurity("ShopReceiptLine");
            migrationBuilder.DropTenantRowLevelSecurity("ShopReturnCase");
            migrationBuilder.DropTenantRowLevelSecurity("ShopReturnLine");
            migrationBuilder.DropTenantRowLevelSecurity("ShopStockWatch");
            migrationBuilder.DropTenantRowLevelSecurity("ShopSupplier");

            // An offer that works by itself has no code, and a table where every row needs one can't hold it
            migrationBuilder.Sql("""
                DECLARE @was sql_variant = SESSION_CONTEXT(N'TenantBypass');
                EXEC sp_set_session_context @key = N'TenantBypass', @value = 1;
                DELETE FROM [ShopDiscount] WHERE [Code] IS NULL;
                EXEC sp_set_session_context @key = N'TenantBypass', @value = @was;
                """);

            migrationBuilder.DropTable(
                name: "ShopCount");

            migrationBuilder.DropTable(
                name: "ShopCountEntry");

            migrationBuilder.DropTable(
                name: "ShopOfferUse");

            migrationBuilder.DropTable(
                name: "ShopOrderChange");

            migrationBuilder.DropTable(
                name: "ShopParcelLine");

            migrationBuilder.DropTable(
                name: "ShopPurchaseLine");

            migrationBuilder.DropTable(
                name: "ShopReceiptLine");

            migrationBuilder.DropTable(
                name: "ShopReturnLine");

            migrationBuilder.DropTable(
                name: "ShopStockWatch");

            migrationBuilder.DropTable(
                name: "ShopSupplier");

            migrationBuilder.DropTable(
                name: "ShopParcel");

            migrationBuilder.DropTable(
                name: "ShopPurchase");

            migrationBuilder.DropTable(
                name: "ShopReceipt");

            migrationBuilder.DropTable(
                name: "ShopReturnCase");

            migrationBuilder.DropIndex(
                name: "AK_ShopDiscount_Code",
                table: "ShopDiscount");

            migrationBuilder.DropColumn(
                name: "SupplierCode",
                table: "ShopVariant");

            migrationBuilder.DropColumn(
                name: "OtherLocationId",
                table: "ShopStockMove");

            migrationBuilder.DropColumn(
                name: "SourceId",
                table: "ShopStockMove");

            migrationBuilder.DropColumn(
                name: "ReorderWeeks",
                table: "ShopSetting");

            migrationBuilder.DropColumn(
                name: "ReturnsText",
                table: "ShopSetting");

            migrationBuilder.DropColumn(
                name: "TellWhenBack",
                table: "ShopSetting");

            migrationBuilder.DropColumn(
                name: "ShopOrderChangeId",
                table: "ShopPayment");

            migrationBuilder.DropColumn(
                name: "DiscountCents",
                table: "ShopOrderLine");

            migrationBuilder.DropColumn(
                name: "SentQuantity",
                table: "ShopOrderLine");

            migrationBuilder.DropColumn(
                name: "UnitCostCents",
                table: "ShopOrderLine");

            migrationBuilder.DropColumn(
                name: "OffersJson",
                table: "ShopOrder");

            migrationBuilder.DropColumn(
                name: "ShopSupplierId",
                table: "ShopItem");

            migrationBuilder.DropColumn(
                name: "BuyQuantity",
                table: "ShopDiscount");

            migrationBuilder.DropColumn(
                name: "CategoryIdsJson",
                table: "ShopDiscount");

            migrationBuilder.DropColumn(
                name: "Combines",
                table: "ShopDiscount");

            migrationBuilder.DropColumn(
                name: "GetQuantity",
                table: "ShopDiscount");

            migrationBuilder.DropColumn(
                name: "Gives",
                table: "ShopDiscount");

            migrationBuilder.DropColumn(
                name: "IsRunning",
                table: "ShopDiscount");

            migrationBuilder.DropColumn(
                name: "ItemIdsJson",
                table: "ShopDiscount");

            migrationBuilder.DropColumn(
                name: "MaxTimes",
                table: "ShopDiscount");

            migrationBuilder.DropColumn(
                name: "Name",
                table: "ShopDiscount");

            migrationBuilder.DropColumn(
                name: "OncePerCustomer",
                table: "ShopDiscount");

            migrationBuilder.DropColumn(
                name: "SkipsSales",
                table: "ShopDiscount");

            migrationBuilder.AlterColumn<string>(
                name: "Code",
                table: "ShopDiscount",
                type: "nvarchar(24)",
                maxLength: 24,
                nullable: false,
                defaultValue: "",
                oldClrType: typeof(string),
                oldType: "nvarchar(24)",
                oldMaxLength: 24,
                oldNullable: true);

            migrationBuilder.CreateIndex(
                name: "AK_ShopDiscount_Code",
                table: "ShopDiscount",
                columns: new[] { "TenantId", "Code" },
                unique: true,
                filter: "[IsDeleted] = 0");
        }
    }
}
