using System;
using Elysian.Infrastructure.Context;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Elysian.Migrations
{
    /// <inheritdoc />
    public partial class AddShopOrders : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "ShopDeliveryZone",
                columns: table => new
                {
                    ShopDeliveryZoneId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    TenantId = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    BusinessLocationId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Zip = table.Column<string>(type: "nvarchar(5)", maxLength: 5, nullable: false),
                    FeeCents = table.Column<long>(type: "bigint", nullable: false),
                    MinimumCents = table.Column<long>(type: "bigint", nullable: false),
                    TaxRate = table.Column<decimal>(type: "decimal(6,3)", precision: 6, scale: 3, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ShopDeliveryZone", x => x.ShopDeliveryZoneId);
                });

            migrationBuilder.CreateTable(
                name: "ShopDiscount",
                columns: table => new
                {
                    ShopDiscountId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    TenantId = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    Code = table.Column<string>(type: "nvarchar(24)", maxLength: 24, nullable: false),
                    Kind = table.Column<string>(type: "nvarchar(16)", maxLength: 16, nullable: false),
                    Value = table.Column<long>(type: "bigint", nullable: false),
                    MinimumCents = table.Column<long>(type: "bigint", nullable: false),
                    StartsOn = table.Column<DateOnly>(type: "date", nullable: true),
                    EndsOn = table.Column<DateOnly>(type: "date", nullable: true),
                    MaxUses = table.Column<int>(type: "int", nullable: true),
                    Uses = table.Column<int>(type: "int", nullable: false),
                    IsActive = table.Column<bool>(type: "bit", nullable: false),
                    CreatedByUserId = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    ModifiedByUserId = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    ModifiedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    IsDeleted = table.Column<bool>(type: "bit", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ShopDiscount", x => x.ShopDiscountId);
                });

            migrationBuilder.CreateTable(
                name: "ShopDispute",
                columns: table => new
                {
                    ShopDisputeId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    TenantId = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    ShopOrderId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    ShopPaymentId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    StripeDisputeId = table.Column<string>(type: "nvarchar(128)", maxLength: 128, nullable: false),
                    AmountCents = table.Column<long>(type: "bigint", nullable: false),
                    Reason = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: true),
                    Status = table.Column<string>(type: "nvarchar(32)", maxLength: 32, nullable: false),
                    RespondBy = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    OpenedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    ToldAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ShopDispute", x => x.ShopDisputeId);
                });

            migrationBuilder.CreateTable(
                name: "ShopLocation",
                columns: table => new
                {
                    ShopLocationId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    TenantId = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    BusinessLocationId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    IsPaused = table.Column<bool>(type: "bit", nullable: false),
                    PickupEnabled = table.Column<bool>(type: "bit", nullable: false),
                    PickupPrepMinutes = table.Column<int>(type: "int", nullable: false),
                    PickupSlotMinutes = table.Column<int>(type: "int", nullable: false),
                    PickupPerSlot = table.Column<int>(type: "int", nullable: false),
                    PickupDaysAhead = table.Column<int>(type: "int", nullable: false),
                    PickupCutoff = table.Column<TimeOnly>(type: "time", nullable: true),
                    DeliveryEnabled = table.Column<bool>(type: "bit", nullable: false),
                    DeliveryPrepMinutes = table.Column<int>(type: "int", nullable: false),
                    DeliverySlotMinutes = table.Column<int>(type: "int", nullable: false),
                    DeliveryPerSlot = table.Column<int>(type: "int", nullable: false),
                    DeliveryDaysAhead = table.Column<int>(type: "int", nullable: false),
                    DeliveryCutoff = table.Column<TimeOnly>(type: "time", nullable: true),
                    DeliveryFreeOverCents = table.Column<long>(type: "bigint", nullable: true),
                    TaxRate = table.Column<decimal>(type: "decimal(6,3)", precision: 6, scale: 3, nullable: false),
                    CreatedByUserId = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    ModifiedByUserId = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    ModifiedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    IsDeleted = table.Column<bool>(type: "bit", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ShopLocation", x => x.ShopLocationId);
                });

            migrationBuilder.CreateTable(
                name: "ShopOrder",
                columns: table => new
                {
                    ShopOrderId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    TenantId = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    Number = table.Column<int>(type: "int", nullable: false),
                    BusinessLocationId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    LocationName = table.Column<string>(type: "nvarchar(120)", maxLength: 120, nullable: false),
                    TimeZone = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    Status = table.Column<string>(type: "nvarchar(16)", maxLength: 16, nullable: false),
                    Method = table.Column<string>(type: "nvarchar(16)", maxLength: 16, nullable: false),
                    CustomerName = table.Column<string>(type: "nvarchar(120)", maxLength: 120, nullable: false),
                    CustomerEmail = table.Column<string>(type: "nvarchar(254)", maxLength: 254, nullable: false),
                    CustomerPhone = table.Column<string>(type: "nvarchar(40)", maxLength: 40, nullable: true),
                    WindowStart = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    WindowEnd = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    ShopSlotId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    AddressLine1 = table.Column<string>(type: "nvarchar(120)", maxLength: 120, nullable: true),
                    AddressLine2 = table.Column<string>(type: "nvarchar(120)", maxLength: 120, nullable: true),
                    City = table.Column<string>(type: "nvarchar(80)", maxLength: 80, nullable: true),
                    Region = table.Column<string>(type: "nvarchar(80)", maxLength: 80, nullable: true),
                    PostalCode = table.Column<string>(type: "nvarchar(16)", maxLength: 16, nullable: true),
                    Country = table.Column<string>(type: "nvarchar(2)", maxLength: 2, nullable: true),
                    RecipientName = table.Column<string>(type: "nvarchar(120)", maxLength: 120, nullable: true),
                    RecipientPhone = table.Column<string>(type: "nvarchar(40)", maxLength: 40, nullable: true),
                    CardMessage = table.Column<string>(type: "nvarchar(300)", maxLength: 300, nullable: true),
                    HidePrices = table.Column<bool>(type: "bit", nullable: false),
                    Instructions = table.Column<string>(type: "nvarchar(500)", maxLength: 500, nullable: true),
                    QuoteJson = table.Column<string>(type: "nvarchar(max)", nullable: true),
                    SubtotalCents = table.Column<long>(type: "bigint", nullable: false),
                    DiscountCents = table.Column<long>(type: "bigint", nullable: false),
                    DiscountCode = table.Column<string>(type: "nvarchar(24)", maxLength: 24, nullable: true),
                    ShopDiscountId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    FeeCents = table.Column<long>(type: "bigint", nullable: false),
                    TaxCents = table.Column<long>(type: "bigint", nullable: false),
                    TaxRate = table.Column<decimal>(type: "decimal(6,3)", precision: 6, scale: 3, nullable: false),
                    FeeTaxed = table.Column<bool>(type: "bit", nullable: false),
                    TipCents = table.Column<long>(type: "bigint", nullable: false),
                    TotalCents = table.Column<long>(type: "bigint", nullable: false),
                    PlatformFeeCents = table.Column<long>(type: "bigint", nullable: false),
                    PaidCents = table.Column<long>(type: "bigint", nullable: false),
                    RefundedCents = table.Column<long>(type: "bigint", nullable: false),
                    Currency = table.Column<string>(type: "nvarchar(3)", maxLength: 3, nullable: false),
                    ClientRequestId = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: true),
                    HoldEndsAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    PaidAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    AcceptedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    UnacceptedToldAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    ReadyAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    CompletedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    CancelledAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    CancelReason = table.Column<string>(type: "nvarchar(500)", maxLength: 500, nullable: true),
                    CancelledBy = table.Column<string>(type: "nvarchar(16)", maxLength: 16, nullable: true),
                    TrackingCarrier = table.Column<string>(type: "nvarchar(16)", maxLength: 16, nullable: true),
                    TrackingNumber = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: true),
                    IsTest = table.Column<bool>(type: "bit", nullable: false),
                    CreatedByUserId = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    ModifiedByUserId = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    ModifiedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    IsDeleted = table.Column<bool>(type: "bit", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ShopOrder", x => x.ShopOrderId);
                });

            migrationBuilder.CreateTable(
                name: "ShopOrderEvent",
                columns: table => new
                {
                    ShopOrderEventId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    TenantId = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    ShopOrderId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    At = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    Kind = table.Column<string>(type: "nvarchar(16)", maxLength: 16, nullable: false),
                    Detail = table.Column<string>(type: "nvarchar(600)", maxLength: 600, nullable: true),
                    By = table.Column<string>(type: "nvarchar(16)", maxLength: 16, nullable: false),
                    ByName = table.Column<string>(type: "nvarchar(120)", maxLength: 120, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ShopOrderEvent", x => x.ShopOrderEventId);
                });

            migrationBuilder.CreateTable(
                name: "ShopOrderLink",
                columns: table => new
                {
                    ShopOrderLinkId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    TenantId = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    ShopOrderId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    TokenHash = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ShopOrderLink", x => x.ShopOrderLinkId);
                });

            migrationBuilder.CreateTable(
                name: "ShopPayment",
                columns: table => new
                {
                    ShopPaymentId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    TenantId = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    ShopOrderId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    AmountCents = table.Column<long>(type: "bigint", nullable: false),
                    ApplicationFeeCents = table.Column<long>(type: "bigint", nullable: false),
                    IsLive = table.Column<bool>(type: "bit", nullable: false),
                    IsTest = table.Column<bool>(type: "bit", nullable: false),
                    StripeAccountId = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    CheckoutSessionId = table.Column<string>(type: "nvarchar(128)", maxLength: 128, nullable: false),
                    StripePaymentId = table.Column<string>(type: "nvarchar(128)", maxLength: 128, nullable: true),
                    Status = table.Column<string>(type: "nvarchar(16)", maxLength: 16, nullable: false),
                    Attempt = table.Column<int>(type: "int", nullable: false),
                    ExpiresAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    PaidAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    RefundedCents = table.Column<long>(type: "bigint", nullable: false),
                    RefundedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ShopPayment", x => x.ShopPaymentId);
                });

            migrationBuilder.CreateTable(
                name: "ShopRefund",
                columns: table => new
                {
                    ShopRefundId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    TenantId = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    ShopOrderId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    ShopPaymentId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    AmountCents = table.Column<long>(type: "bigint", nullable: false),
                    PlatformFeeCents = table.Column<long>(type: "bigint", nullable: false),
                    LinesJson = table.Column<string>(type: "nvarchar(max)", nullable: true),
                    Restocked = table.Column<bool>(type: "bit", nullable: false),
                    Reason = table.Column<string>(type: "nvarchar(500)", maxLength: 500, nullable: true),
                    Status = table.Column<string>(type: "nvarchar(16)", maxLength: 16, nullable: false),
                    ClientRequestId = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: true),
                    ByName = table.Column<string>(type: "nvarchar(120)", maxLength: 120, nullable: true),
                    RequestedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    CompletedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ShopRefund", x => x.ShopRefundId);
                });

            migrationBuilder.CreateTable(
                name: "ShopSequence",
                columns: table => new
                {
                    ShopSequenceId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    TenantId = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    Name = table.Column<string>(type: "nvarchar(16)", maxLength: 16, nullable: false),
                    Next = table.Column<int>(type: "int", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ShopSequence", x => x.ShopSequenceId);
                });

            migrationBuilder.CreateTable(
                name: "ShopSetting",
                columns: table => new
                {
                    ShopSettingId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    TenantId = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    AcceptByHand = table.Column<bool>(type: "bit", nullable: false),
                    TipsOnPickup = table.Column<bool>(type: "bit", nullable: false),
                    TipsOnDelivery = table.Column<bool>(type: "bit", nullable: false),
                    TipsOnShipping = table.Column<bool>(type: "bit", nullable: false),
                    TaxDeliveryFee = table.Column<bool>(type: "bit", nullable: false),
                    ShippingEnabled = table.Column<bool>(type: "bit", nullable: false),
                    ShippingRateCents = table.Column<long>(type: "bigint", nullable: false),
                    ShippingFreeOverCents = table.Column<long>(type: "bigint", nullable: true),
                    ShipFromLocationId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    ShippingDays = table.Column<int>(type: "int", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ShopSetting", x => x.ShopSettingId);
                });

            migrationBuilder.CreateTable(
                name: "ShopSlot",
                columns: table => new
                {
                    ShopSlotId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    TenantId = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    BusinessLocationId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Method = table.Column<string>(type: "nvarchar(16)", maxLength: 16, nullable: false),
                    Start = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    Taken = table.Column<int>(type: "int", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ShopSlot", x => x.ShopSlotId);
                });

            migrationBuilder.CreateTable(
                name: "ShopStock",
                columns: table => new
                {
                    ShopStockId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    TenantId = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    ShopVariantId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    BusinessLocationId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Available = table.Column<int>(type: "int", nullable: true),
                    IsSoldOut = table.Column<bool>(type: "bit", nullable: false),
                    NotSold = table.Column<bool>(type: "bit", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ShopStock", x => x.ShopStockId);
                });

            migrationBuilder.CreateTable(
                name: "ShopStockMove",
                columns: table => new
                {
                    ShopStockMoveId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    TenantId = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    ShopVariantId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    BusinessLocationId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Quantity = table.Column<int>(type: "int", nullable: false),
                    Reason = table.Column<string>(type: "nvarchar(16)", maxLength: 16, nullable: false),
                    ShopOrderId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    By = table.Column<string>(type: "nvarchar(120)", maxLength: 120, nullable: true),
                    At = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ShopStockMove", x => x.ShopStockMoveId);
                });

            migrationBuilder.CreateTable(
                name: "ShopOrderLine",
                columns: table => new
                {
                    ShopOrderLineId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    TenantId = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    ShopOrderId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    ShopItemId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    ShopVariantId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Name = table.Column<string>(type: "nvarchar(120)", maxLength: 120, nullable: false),
                    Options = table.Column<string>(type: "nvarchar(400)", maxLength: 400, nullable: true),
                    AddOnsJson = table.Column<string>(type: "nvarchar(max)", nullable: true),
                    UnitCents = table.Column<long>(type: "bigint", nullable: false),
                    Quantity = table.Column<int>(type: "int", nullable: false),
                    Note = table.Column<string>(type: "nvarchar(500)", maxLength: 500, nullable: true),
                    NoteLabel = table.Column<string>(type: "nvarchar(80)", maxLength: 80, nullable: true),
                    TotalCents = table.Column<long>(type: "bigint", nullable: false),
                    Taxable = table.Column<bool>(type: "bit", nullable: false),
                    StockHeld = table.Column<bool>(type: "bit", nullable: false),
                    RefundedQuantity = table.Column<int>(type: "int", nullable: false),
                    RefundedCents = table.Column<long>(type: "bigint", nullable: false),
                    SortOrder = table.Column<int>(type: "int", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ShopOrderLine", x => x.ShopOrderLineId);
                    table.ForeignKey(
                        name: "FK_ShopOrderLine_ShopOrder_ShopOrderId",
                        column: x => x.ShopOrderId,
                        principalTable: "ShopOrder",
                        principalColumn: "ShopOrderId",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "AK_ShopDeliveryZone_Zip",
                table: "ShopDeliveryZone",
                columns: new[] { "TenantId", "Zip" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_ShopDeliveryZone_Location",
                table: "ShopDeliveryZone",
                columns: new[] { "TenantId", "BusinessLocationId" });

            migrationBuilder.CreateIndex(
                name: "AK_ShopDiscount_Code",
                table: "ShopDiscount",
                columns: new[] { "TenantId", "Code" },
                unique: true,
                filter: "[IsDeleted] = 0");

            migrationBuilder.CreateIndex(
                name: "AK_ShopDispute_Stripe",
                table: "ShopDispute",
                column: "StripeDisputeId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_ShopDispute_Order",
                table: "ShopDispute",
                columns: new[] { "TenantId", "ShopOrderId" });

            migrationBuilder.CreateIndex(
                name: "AK_ShopLocation_Location",
                table: "ShopLocation",
                columns: new[] { "TenantId", "BusinessLocationId" },
                unique: true,
                filter: "[IsDeleted] = 0");

            migrationBuilder.CreateIndex(
                name: "AK_ShopOrder_Number",
                table: "ShopOrder",
                columns: new[] { "TenantId", "Number" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "AK_ShopOrder_Request",
                table: "ShopOrder",
                columns: new[] { "TenantId", "ClientRequestId" },
                unique: true,
                filter: "[ClientRequestId] IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_ShopOrder_Hold",
                table: "ShopOrder",
                columns: new[] { "Status", "HoldEndsAt" });

            migrationBuilder.CreateIndex(
                name: "IX_ShopOrder_Location",
                table: "ShopOrder",
                columns: new[] { "TenantId", "BusinessLocationId", "CreatedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_ShopOrder_Status",
                table: "ShopOrder",
                columns: new[] { "TenantId", "Status", "WindowStart" });

            migrationBuilder.CreateIndex(
                name: "IX_ShopOrderEvent_Order",
                table: "ShopOrderEvent",
                columns: new[] { "TenantId", "ShopOrderId", "At" });

            migrationBuilder.CreateIndex(
                name: "IX_ShopOrderLine_Order",
                table: "ShopOrderLine",
                columns: new[] { "TenantId", "ShopOrderId", "SortOrder" });

            migrationBuilder.CreateIndex(
                name: "IX_ShopOrderLine_ShopOrderId",
                table: "ShopOrderLine",
                column: "ShopOrderId");

            migrationBuilder.CreateIndex(
                name: "IX_ShopOrderLine_Variant",
                table: "ShopOrderLine",
                columns: new[] { "TenantId", "ShopVariantId" });

            migrationBuilder.CreateIndex(
                name: "AK_ShopOrderLink_Token",
                table: "ShopOrderLink",
                column: "TokenHash",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_ShopOrderLink_Order",
                table: "ShopOrderLink",
                columns: new[] { "TenantId", "ShopOrderId" });

            migrationBuilder.CreateIndex(
                name: "AK_ShopPayment_Attempt",
                table: "ShopPayment",
                columns: new[] { "TenantId", "ShopOrderId", "Attempt" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "AK_ShopPayment_Session",
                table: "ShopPayment",
                column: "CheckoutSessionId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_ShopPayment_Status",
                table: "ShopPayment",
                columns: new[] { "TenantId", "Status" });

            migrationBuilder.CreateIndex(
                name: "AK_ShopRefund_Request",
                table: "ShopRefund",
                columns: new[] { "TenantId", "ClientRequestId" },
                unique: true,
                filter: "[ClientRequestId] IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_ShopRefund_Order",
                table: "ShopRefund",
                columns: new[] { "TenantId", "ShopOrderId" });

            migrationBuilder.CreateIndex(
                name: "AK_ShopSequence_Name",
                table: "ShopSequence",
                columns: new[] { "TenantId", "Name" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "AK_ShopSetting_Tenant",
                table: "ShopSetting",
                column: "TenantId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "AK_ShopSlot_Start",
                table: "ShopSlot",
                columns: new[] { "TenantId", "BusinessLocationId", "Method", "Start" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "AK_ShopStock_Variant",
                table: "ShopStock",
                columns: new[] { "TenantId", "ShopVariantId", "BusinessLocationId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_ShopStock_Location",
                table: "ShopStock",
                columns: new[] { "TenantId", "BusinessLocationId" });

            migrationBuilder.CreateIndex(
                name: "IX_ShopStockMove_Order",
                table: "ShopStockMove",
                columns: new[] { "TenantId", "ShopOrderId" });

            migrationBuilder.CreateIndex(
                name: "IX_ShopStockMove_Variant",
                table: "ShopStockMove",
                columns: new[] { "TenantId", "ShopVariantId", "At" });

            // Each site's orders, customers and payments are its own: the database itself refuses a read or a write for another tenant
            migrationBuilder.AddTenantRowLevelSecurity("ShopDeliveryZone", strict: true);
            migrationBuilder.AddTenantRowLevelSecurity("ShopDiscount", strict: true);
            migrationBuilder.AddTenantRowLevelSecurity("ShopDispute", strict: true);
            migrationBuilder.AddTenantRowLevelSecurity("ShopLocation", strict: true);
            migrationBuilder.AddTenantRowLevelSecurity("ShopOrder", strict: true);
            migrationBuilder.AddTenantRowLevelSecurity("ShopOrderEvent", strict: true);
            migrationBuilder.AddTenantRowLevelSecurity("ShopOrderLine", strict: true);
            migrationBuilder.AddTenantRowLevelSecurity("ShopOrderLink", strict: true);
            migrationBuilder.AddTenantRowLevelSecurity("ShopPayment", strict: true);
            migrationBuilder.AddTenantRowLevelSecurity("ShopRefund", strict: true);
            migrationBuilder.AddTenantRowLevelSecurity("ShopSequence", strict: true);
            migrationBuilder.AddTenantRowLevelSecurity("ShopSetting", strict: true);
            migrationBuilder.AddTenantRowLevelSecurity("ShopSlot", strict: true);
            migrationBuilder.AddTenantRowLevelSecurity("ShopStock", strict: true);
            migrationBuilder.AddTenantRowLevelSecurity("ShopStockMove", strict: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTenantRowLevelSecurity("ShopStockMove");
            migrationBuilder.DropTenantRowLevelSecurity("ShopStock");
            migrationBuilder.DropTenantRowLevelSecurity("ShopSlot");
            migrationBuilder.DropTenantRowLevelSecurity("ShopSetting");
            migrationBuilder.DropTenantRowLevelSecurity("ShopSequence");
            migrationBuilder.DropTenantRowLevelSecurity("ShopRefund");
            migrationBuilder.DropTenantRowLevelSecurity("ShopPayment");
            migrationBuilder.DropTenantRowLevelSecurity("ShopOrderLink");
            migrationBuilder.DropTenantRowLevelSecurity("ShopOrderLine");
            migrationBuilder.DropTenantRowLevelSecurity("ShopOrderEvent");
            migrationBuilder.DropTenantRowLevelSecurity("ShopOrder");
            migrationBuilder.DropTenantRowLevelSecurity("ShopLocation");
            migrationBuilder.DropTenantRowLevelSecurity("ShopDispute");
            migrationBuilder.DropTenantRowLevelSecurity("ShopDiscount");
            migrationBuilder.DropTenantRowLevelSecurity("ShopDeliveryZone");

            migrationBuilder.DropTable(
                name: "ShopDeliveryZone");

            migrationBuilder.DropTable(
                name: "ShopDiscount");

            migrationBuilder.DropTable(
                name: "ShopDispute");

            migrationBuilder.DropTable(
                name: "ShopLocation");

            migrationBuilder.DropTable(
                name: "ShopOrderEvent");

            migrationBuilder.DropTable(
                name: "ShopOrderLine");

            migrationBuilder.DropTable(
                name: "ShopOrderLink");

            migrationBuilder.DropTable(
                name: "ShopPayment");

            migrationBuilder.DropTable(
                name: "ShopRefund");

            migrationBuilder.DropTable(
                name: "ShopSequence");

            migrationBuilder.DropTable(
                name: "ShopSetting");

            migrationBuilder.DropTable(
                name: "ShopSlot");

            migrationBuilder.DropTable(
                name: "ShopStock");

            migrationBuilder.DropTable(
                name: "ShopStockMove");

            migrationBuilder.DropTable(
                name: "ShopOrder");
        }
    }
}
