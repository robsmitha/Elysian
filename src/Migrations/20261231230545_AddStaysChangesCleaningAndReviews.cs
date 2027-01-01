using Elysian.Infrastructure.Context;
using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Elysian.Migrations
{
    /// <inheritdoc />
    public partial class AddStaysChangesCleaningAndReviews : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "RoomKey",
                table: "StayPropertyPhoto",
                type: "nvarchar(40)",
                maxLength: 40,
                nullable: true);

            migrationBuilder.AddColumn<TimeOnly>(
                name: "BookBy",
                table: "StayProperty",
                type: "time",
                nullable: true);

            migrationBuilder.AddColumn<TimeOnly>(
                name: "CheckInUntil",
                table: "StayProperty",
                type: "time",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "CheckOutDaysJson",
                table: "StayProperty",
                type: "nvarchar(40)",
                maxLength: 40,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "CheckoutJson",
                table: "StayProperty",
                type: "nvarchar(max)",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "CleaningJson",
                table: "StayProperty",
                type: "nvarchar(max)",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "DiscountsJson",
                table: "StayProperty",
                type: "nvarchar(max)",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "DoorCode",
                table: "StayProperty",
                type: "nvarchar(60)",
                maxLength: 60,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "EntryMethod",
                table: "StayProperty",
                type: "nvarchar(16)",
                maxLength: 16,
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "ExtraGuestAfter",
                table: "StayProperty",
                type: "int",
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "ExtraGuestCents",
                table: "StayProperty",
                type: "bigint",
                nullable: false,
                defaultValue: 0L);

            migrationBuilder.AddColumn<string>(
                name: "FeaturedJson",
                table: "StayProperty",
                type: "nvarchar(max)",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "GapNights",
                table: "StayProperty",
                type: "int",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<string>(
                name: "GuideJson",
                table: "StayProperty",
                type: "nvarchar(max)",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "MapKey",
                table: "StayProperty",
                type: "nvarchar(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "MapOff",
                table: "StayProperty",
                type: "bit",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<string>(
                name: "NearbyJson",
                table: "StayProperty",
                type: "nvarchar(max)",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "PermitNumber",
                table: "StayProperty",
                type: "nvarchar(80)",
                maxLength: 80,
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "PetFeeCents",
                table: "StayProperty",
                type: "bigint",
                nullable: false,
                defaultValue: 0L);

            migrationBuilder.AddColumn<string>(
                name: "PetFeePer",
                table: "StayProperty",
                type: "nvarchar(8)",
                maxLength: 8,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "RoomsJson",
                table: "StayProperty",
                type: "nvarchar(max)",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "RulesJson",
                table: "StayProperty",
                type: "nvarchar(max)",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "StayCleanerId",
                table: "StayProperty",
                type: "uniqueidentifier",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "WifiName",
                table: "StayProperty",
                type: "nvarchar(60)",
                maxLength: 60,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "WifiPassword",
                table: "StayProperty",
                type: "nvarchar(100)",
                maxLength: 100,
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "StayChangeId",
                table: "StayPayment",
                type: "uniqueidentifier",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "IsGap",
                table: "StayNight",
                type: "bit",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<Guid>(
                name: "StayChangeId",
                table: "StayNight",
                type: "uniqueidentifier",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "ArrivalToldAt",
                table: "StayBooking",
                type: "datetimeoffset",
                nullable: true);

            migrationBuilder.AddColumn<TimeOnly>(
                name: "ArrivingAt",
                table: "StayBooking",
                type: "time",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "ChangedAt",
                table: "StayBooking",
                type: "datetimeoffset",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "Children",
                table: "StayBooking",
                type: "int",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<string>(
                name: "DoorCode",
                table: "StayBooking",
                type: "nvarchar(60)",
                maxLength: 60,
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "LaterCents",
                table: "StayBooking",
                type: "bigint",
                nullable: false,
                defaultValue: 0L);

            migrationBuilder.AddColumn<int>(
                name: "Pets",
                table: "StayBooking",
                type: "int",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<long>(
                name: "ReturnedCents",
                table: "StayBooking",
                type: "bigint",
                nullable: false,
                defaultValue: 0L);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "ReviewAskedAt",
                table: "StayBooking",
                type: "datetimeoffset",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "StayCodeId",
                table: "StayBooking",
                type: "uniqueidentifier",
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "EarnedCents",
                table: "StayBlock",
                type: "bigint",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "StayChange",
                columns: table => new
                {
                    StayChangeId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    TenantId = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    StayBookingId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Status = table.Column<string>(type: "nvarchar(16)", maxLength: 16, nullable: false),
                    AskedByGuest = table.Column<bool>(type: "bit", nullable: false),
                    StayPropertyId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    CheckIn = table.Column<DateOnly>(type: "date", nullable: false),
                    CheckOut = table.Column<DateOnly>(type: "date", nullable: false),
                    Adults = table.Column<int>(type: "int", nullable: false),
                    Children = table.Column<int>(type: "int", nullable: false),
                    Pets = table.Column<int>(type: "int", nullable: false),
                    Before = table.Column<string>(type: "nvarchar(300)", maxLength: 300, nullable: false),
                    QuoteJson = table.Column<string>(type: "nvarchar(max)", nullable: true),
                    PayCents = table.Column<long>(type: "bigint", nullable: false),
                    Note = table.Column<string>(type: "nvarchar(1000)", maxLength: 1000, nullable: true),
                    ExpiresAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    SettledAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    CreatedByUserId = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    ModifiedByUserId = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    ModifiedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    IsDeleted = table.Column<bool>(type: "bit", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_StayChange", x => x.StayChangeId);
                });

            migrationBuilder.CreateTable(
                name: "StayCharge",
                columns: table => new
                {
                    StayChargeId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    TenantId = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    StayBookingId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Kind = table.Column<string>(type: "nvarchar(16)", maxLength: 16, nullable: false),
                    Label = table.Column<string>(type: "nvarchar(120)", maxLength: 120, nullable: false),
                    Cents = table.Column<long>(type: "bigint", nullable: false),
                    CreatedByUserId = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    ModifiedByUserId = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    ModifiedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    IsDeleted = table.Column<bool>(type: "bit", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_StayCharge", x => x.StayChargeId);
                });

            migrationBuilder.CreateTable(
                name: "StayClean",
                columns: table => new
                {
                    StayCleanId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    TenantId = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    StayPropertyId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    StayBookingId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    StayBlockId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    Day = table.Column<DateOnly>(type: "date", nullable: false),
                    What = table.Column<string>(type: "nvarchar(80)", maxLength: 80, nullable: false),
                    StayCleanerId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    Status = table.Column<string>(type: "nvarchar(16)", maxLength: 16, nullable: false),
                    ChecklistJson = table.Column<string>(type: "nvarchar(max)", nullable: true),
                    Note = table.Column<string>(type: "nvarchar(1000)", maxLength: 1000, nullable: true),
                    CleanerNote = table.Column<string>(type: "nvarchar(1000)", maxLength: 1000, nullable: true),
                    TokenHash = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: true),
                    AskedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    StartedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    DoneAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    CreatedByUserId = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    ModifiedByUserId = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    ModifiedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    IsDeleted = table.Column<bool>(type: "bit", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_StayClean", x => x.StayCleanId);
                });

            migrationBuilder.CreateTable(
                name: "StayCleaner",
                columns: table => new
                {
                    StayCleanerId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    TenantId = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    Name = table.Column<string>(type: "nvarchar(80)", maxLength: 80, nullable: false),
                    Email = table.Column<string>(type: "nvarchar(254)", maxLength: 254, nullable: false),
                    Phone = table.Column<string>(type: "nvarchar(40)", maxLength: 40, nullable: true),
                    CreatedByUserId = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    ModifiedByUserId = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    ModifiedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    IsDeleted = table.Column<bool>(type: "bit", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_StayCleaner", x => x.StayCleanerId);
                });

            migrationBuilder.CreateTable(
                name: "StayCleanPhoto",
                columns: table => new
                {
                    StayCleanPhotoId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    TenantId = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    StayCleanId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    ContentType = table.Column<string>(type: "nvarchar(32)", maxLength: 32, nullable: false),
                    Content = table.Column<byte[]>(type: "varbinary(max)", nullable: false),
                    SentAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_StayCleanPhoto", x => x.StayCleanPhotoId);
                });

            migrationBuilder.CreateTable(
                name: "StayCode",
                columns: table => new
                {
                    StayCodeId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    TenantId = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    Code = table.Column<string>(type: "nvarchar(40)", maxLength: 40, nullable: false),
                    Percent = table.Column<int>(type: "int", nullable: true),
                    Cents = table.Column<long>(type: "bigint", nullable: true),
                    StayPropertyId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    FirstDay = table.Column<DateOnly>(type: "date", nullable: true),
                    LastDay = table.Column<DateOnly>(type: "date", nullable: true),
                    MinNights = table.Column<int>(type: "int", nullable: true),
                    MostUses = table.Column<int>(type: "int", nullable: true),
                    IsOff = table.Column<bool>(type: "bit", nullable: false),
                    CreatedByUserId = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    ModifiedByUserId = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    ModifiedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    IsDeleted = table.Column<bool>(type: "bit", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_StayCode", x => x.StayCodeId);
                });

            migrationBuilder.CreateTable(
                name: "StayExtra",
                columns: table => new
                {
                    StayExtraId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    TenantId = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    StayPropertyId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    Name = table.Column<string>(type: "nvarchar(60)", maxLength: 60, nullable: false),
                    Note = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: true),
                    Cents = table.Column<long>(type: "bigint", nullable: false),
                    Per = table.Column<string>(type: "nvarchar(8)", maxLength: 8, nullable: false),
                    IsOff = table.Column<bool>(type: "bit", nullable: false),
                    SortOrder = table.Column<int>(type: "int", nullable: false),
                    CreatedByUserId = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    ModifiedByUserId = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    ModifiedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    IsDeleted = table.Column<bool>(type: "bit", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_StayExtra", x => x.StayExtraId);
                });

            migrationBuilder.CreateTable(
                name: "StayMessage",
                columns: table => new
                {
                    StayMessageId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    TenantId = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    StayBookingId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    FromGuest = table.Column<bool>(type: "bit", nullable: false),
                    Body = table.Column<string>(type: "nvarchar(4000)", maxLength: 4000, nullable: false),
                    SentAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    ReadAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    Emailed = table.Column<bool>(type: "bit", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_StayMessage", x => x.StayMessageId);
                });

            migrationBuilder.CreateTable(
                name: "StayNightPrice",
                columns: table => new
                {
                    StayNightPriceId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    TenantId = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    StayPropertyId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Night = table.Column<DateOnly>(type: "date", nullable: false),
                    Cents = table.Column<long>(type: "bigint", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_StayNightPrice", x => x.StayNightPriceId);
                });

            migrationBuilder.CreateTable(
                name: "StayReview",
                columns: table => new
                {
                    StayReviewId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    TenantId = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    StayPropertyId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    StayBookingId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    Name = table.Column<string>(type: "nvarchar(60)", maxLength: 60, nullable: false),
                    Stars = table.Column<int>(type: "int", nullable: true),
                    Text = table.Column<string>(type: "nvarchar(4000)", maxLength: 4000, nullable: false),
                    StayedOn = table.Column<DateOnly>(type: "date", nullable: false),
                    Source = table.Column<string>(type: "nvarchar(16)", maxLength: 16, nullable: false),
                    Status = table.Column<string>(type: "nvarchar(16)", maxLength: 16, nullable: false),
                    Reply = table.Column<string>(type: "nvarchar(1000)", maxLength: 1000, nullable: true),
                    CreatedByUserId = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    ModifiedByUserId = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    ModifiedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    IsDeleted = table.Column<bool>(type: "bit", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_StayReview", x => x.StayReviewId);
                });

            migrationBuilder.CreateIndex(
                name: "AK_StayChange_Waiting",
                table: "StayChange",
                columns: new[] { "TenantId", "StayBookingId", "Status" },
                unique: true,
                filter: "[Status] IN (N'waiting', N'asked')");

            migrationBuilder.CreateIndex(
                name: "IX_StayChange_Booking",
                table: "StayChange",
                columns: new[] { "TenantId", "StayBookingId" });

            migrationBuilder.CreateIndex(
                name: "IX_StayCharge_Booking",
                table: "StayCharge",
                columns: new[] { "TenantId", "StayBookingId" });

            migrationBuilder.CreateIndex(
                name: "AK_StayClean_Block",
                table: "StayClean",
                columns: new[] { "TenantId", "StayBlockId" },
                unique: true,
                filter: "[StayBlockId] IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "AK_StayClean_Booking",
                table: "StayClean",
                columns: new[] { "TenantId", "StayBookingId" },
                unique: true,
                filter: "[StayBookingId] IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "AK_StayClean_Token",
                table: "StayClean",
                column: "TokenHash",
                unique: true,
                filter: "[TokenHash] IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_StayClean_Day",
                table: "StayClean",
                columns: new[] { "TenantId", "Day" });

            migrationBuilder.CreateIndex(
                name: "IX_StayCleanPhoto_Clean",
                table: "StayCleanPhoto",
                columns: new[] { "TenantId", "StayCleanId" });

            migrationBuilder.CreateIndex(
                name: "AK_StayCode_Code",
                table: "StayCode",
                columns: new[] { "TenantId", "Code" },
                unique: true,
                filter: "[IsDeleted] = 0");

            migrationBuilder.CreateIndex(
                name: "IX_StayExtra_Order",
                table: "StayExtra",
                columns: new[] { "TenantId", "SortOrder" });

            migrationBuilder.CreateIndex(
                name: "IX_StayMessage_Booking",
                table: "StayMessage",
                columns: new[] { "TenantId", "StayBookingId", "SentAt" });

            migrationBuilder.CreateIndex(
                name: "IX_StayMessage_Unread",
                table: "StayMessage",
                column: "TenantId",
                filter: "[FromGuest] = 1 AND [ReadAt] IS NULL");

            migrationBuilder.CreateIndex(
                name: "AK_StayNightPrice_Night",
                table: "StayNightPrice",
                columns: new[] { "TenantId", "StayPropertyId", "Night" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "AK_StayReview_Booking",
                table: "StayReview",
                columns: new[] { "TenantId", "StayBookingId" },
                unique: true,
                filter: "[StayBookingId] IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_StayReview_Property",
                table: "StayReview",
                columns: new[] { "TenantId", "StayPropertyId", "Status" });

            migrationBuilder.AddTenantRowLevelSecurity("StayChange", strict: true);
            migrationBuilder.AddTenantRowLevelSecurity("StayCharge", strict: true);
            migrationBuilder.AddTenantRowLevelSecurity("StayClean", strict: true);
            migrationBuilder.AddTenantRowLevelSecurity("StayCleanPhoto", strict: true);
            migrationBuilder.AddTenantRowLevelSecurity("StayCleaner", strict: true);
            migrationBuilder.AddTenantRowLevelSecurity("StayCode", strict: true);
            migrationBuilder.AddTenantRowLevelSecurity("StayExtra", strict: true);
            migrationBuilder.AddTenantRowLevelSecurity("StayMessage", strict: true);
            migrationBuilder.AddTenantRowLevelSecurity("StayNightPrice", strict: true);
            migrationBuilder.AddTenantRowLevelSecurity("StayReview", strict: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTenantRowLevelSecurity("StayChange");
            migrationBuilder.DropTenantRowLevelSecurity("StayCharge");
            migrationBuilder.DropTenantRowLevelSecurity("StayClean");
            migrationBuilder.DropTenantRowLevelSecurity("StayCleanPhoto");
            migrationBuilder.DropTenantRowLevelSecurity("StayCleaner");
            migrationBuilder.DropTenantRowLevelSecurity("StayCode");
            migrationBuilder.DropTenantRowLevelSecurity("StayExtra");
            migrationBuilder.DropTenantRowLevelSecurity("StayMessage");
            migrationBuilder.DropTenantRowLevelSecurity("StayNightPrice");
            migrationBuilder.DropTenantRowLevelSecurity("StayReview");

            migrationBuilder.DropTable(
                name: "StayChange");

            migrationBuilder.DropTable(
                name: "StayCharge");

            migrationBuilder.DropTable(
                name: "StayClean");

            migrationBuilder.DropTable(
                name: "StayCleaner");

            migrationBuilder.DropTable(
                name: "StayCleanPhoto");

            migrationBuilder.DropTable(
                name: "StayCode");

            migrationBuilder.DropTable(
                name: "StayExtra");

            migrationBuilder.DropTable(
                name: "StayMessage");

            migrationBuilder.DropTable(
                name: "StayNightPrice");

            migrationBuilder.DropTable(
                name: "StayReview");

            migrationBuilder.DropColumn(
                name: "RoomKey",
                table: "StayPropertyPhoto");

            migrationBuilder.DropColumn(
                name: "BookBy",
                table: "StayProperty");

            migrationBuilder.DropColumn(
                name: "CheckInUntil",
                table: "StayProperty");

            migrationBuilder.DropColumn(
                name: "CheckOutDaysJson",
                table: "StayProperty");

            migrationBuilder.DropColumn(
                name: "CheckoutJson",
                table: "StayProperty");

            migrationBuilder.DropColumn(
                name: "CleaningJson",
                table: "StayProperty");

            migrationBuilder.DropColumn(
                name: "DiscountsJson",
                table: "StayProperty");

            migrationBuilder.DropColumn(
                name: "DoorCode",
                table: "StayProperty");

            migrationBuilder.DropColumn(
                name: "EntryMethod",
                table: "StayProperty");

            migrationBuilder.DropColumn(
                name: "ExtraGuestAfter",
                table: "StayProperty");

            migrationBuilder.DropColumn(
                name: "ExtraGuestCents",
                table: "StayProperty");

            migrationBuilder.DropColumn(
                name: "FeaturedJson",
                table: "StayProperty");

            migrationBuilder.DropColumn(
                name: "GapNights",
                table: "StayProperty");

            migrationBuilder.DropColumn(
                name: "GuideJson",
                table: "StayProperty");

            migrationBuilder.DropColumn(
                name: "MapKey",
                table: "StayProperty");

            migrationBuilder.DropColumn(
                name: "MapOff",
                table: "StayProperty");

            migrationBuilder.DropColumn(
                name: "NearbyJson",
                table: "StayProperty");

            migrationBuilder.DropColumn(
                name: "PermitNumber",
                table: "StayProperty");

            migrationBuilder.DropColumn(
                name: "PetFeeCents",
                table: "StayProperty");

            migrationBuilder.DropColumn(
                name: "PetFeePer",
                table: "StayProperty");

            migrationBuilder.DropColumn(
                name: "RoomsJson",
                table: "StayProperty");

            migrationBuilder.DropColumn(
                name: "RulesJson",
                table: "StayProperty");

            migrationBuilder.DropColumn(
                name: "StayCleanerId",
                table: "StayProperty");

            migrationBuilder.DropColumn(
                name: "WifiName",
                table: "StayProperty");

            migrationBuilder.DropColumn(
                name: "WifiPassword",
                table: "StayProperty");

            migrationBuilder.DropColumn(
                name: "StayChangeId",
                table: "StayPayment");

            migrationBuilder.DropColumn(
                name: "IsGap",
                table: "StayNight");

            migrationBuilder.DropColumn(
                name: "StayChangeId",
                table: "StayNight");

            migrationBuilder.DropColumn(
                name: "ArrivalToldAt",
                table: "StayBooking");

            migrationBuilder.DropColumn(
                name: "ArrivingAt",
                table: "StayBooking");

            migrationBuilder.DropColumn(
                name: "ChangedAt",
                table: "StayBooking");

            migrationBuilder.DropColumn(
                name: "Children",
                table: "StayBooking");

            migrationBuilder.DropColumn(
                name: "DoorCode",
                table: "StayBooking");

            migrationBuilder.DropColumn(
                name: "LaterCents",
                table: "StayBooking");

            migrationBuilder.DropColumn(
                name: "Pets",
                table: "StayBooking");

            migrationBuilder.DropColumn(
                name: "ReturnedCents",
                table: "StayBooking");

            migrationBuilder.DropColumn(
                name: "ReviewAskedAt",
                table: "StayBooking");

            migrationBuilder.DropColumn(
                name: "StayCodeId",
                table: "StayBooking");

            migrationBuilder.DropColumn(
                name: "EarnedCents",
                table: "StayBlock");
        }
    }
}
