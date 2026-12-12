using System;
using Elysian.Infrastructure.Context;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Elysian.Migrations
{
    /// <summary>
    /// Contacts and the inquiry inbox. Three new tables and no change to any that exists. Every site starts
    /// with a contact for each person who has booked a session or been given a gallery, so the list isn't
    /// empty for a site that has been running; nothing about a booking or a gallery is rewritten.
    /// </summary>
    public partial class AddStudioContacts : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "StudioContact",
                columns: table => new
                {
                    ContactId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    TenantId = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    Name = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: false),
                    Email = table.Column<string>(type: "nvarchar(320)", maxLength: 320, nullable: false),
                    Phone = table.Column<string>(type: "nvarchar(30)", maxLength: 30, nullable: true),
                    Status = table.Column<string>(type: "nvarchar(16)", maxLength: 16, nullable: false),
                    Notes = table.Column<string>(type: "nvarchar(4000)", maxLength: 4000, nullable: true),
                    Tags = table.Column<string>(type: "nvarchar(600)", maxLength: 600, nullable: true),
                    Source = table.Column<string>(type: "nvarchar(16)", maxLength: 16, nullable: false),
                    LastHeardAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    AccessVersion = table.Column<int>(type: "int", nullable: false, defaultValue: 0),
                    CreatedByUserId = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    ModifiedByUserId = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    ModifiedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    IsDeleted = table.Column<bool>(type: "bit", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_StudioContact", x => x.ContactId);
                });

            migrationBuilder.CreateTable(
                name: "StudioInquiry",
                columns: table => new
                {
                    InquiryId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    TenantId = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    ContactId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    Name = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: false),
                    Email = table.Column<string>(type: "nvarchar(320)", maxLength: 320, nullable: false),
                    Phone = table.Column<string>(type: "nvarchar(30)", maxLength: 30, nullable: true),
                    Subject = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: false),
                    Message = table.Column<string>(type: "nvarchar(max)", maxLength: 5000, nullable: true),
                    ReferralSource = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: true),
                    SocialHandle = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: true),
                    IsSpam = table.Column<bool>(type: "bit", nullable: false),
                    SpamReason = table.Column<string>(type: "nvarchar(400)", maxLength: 400, nullable: true),
                    Status = table.Column<string>(type: "nvarchar(16)", maxLength: 16, nullable: false),
                    ReceivedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    OwnerEmailedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    CreatedByUserId = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    ModifiedByUserId = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    ModifiedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    IsDeleted = table.Column<bool>(type: "bit", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_StudioInquiry", x => x.InquiryId);
                });

            migrationBuilder.CreateTable(
                name: "StudioInquiryMessage",
                columns: table => new
                {
                    MessageId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    TenantId = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    InquiryId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Body = table.Column<string>(type: "nvarchar(max)", maxLength: 5000, nullable: false),
                    SentAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    EmailId = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: true),
                    CreatedByUserId = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    ModifiedByUserId = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    ModifiedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    IsDeleted = table.Column<bool>(type: "bit", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_StudioInquiryMessage", x => x.MessageId);
                });

            migrationBuilder.CreateIndex(
                name: "AK_StudioContact_Email",
                table: "StudioContact",
                columns: new[] { "Email", "TenantId" },
                unique: true,
                filter: "[IsDeleted] = 0");

            migrationBuilder.CreateIndex(
                name: "IX_StudioInquiry_Contact",
                table: "StudioInquiry",
                columns: new[] { "TenantId", "ContactId" });

            migrationBuilder.CreateIndex(
                name: "IX_StudioInquiry_Status",
                table: "StudioInquiry",
                columns: new[] { "TenantId", "Status", "ReceivedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_StudioInquiryMessage_Inquiry",
                table: "StudioInquiryMessage",
                columns: new[] { "TenantId", "InquiryId" });

            // Everyone already known, once. Bookings and galleries are read across tenants, which their
            // policies allow only to a connection that says it is platform work; what the connection said
            // before is put back, so the rest of the run is as it was. Each row keeps its own tenant.
            migrationBuilder.Sql("""
                DECLARE @was sql_variant = SESSION_CONTEXT(N'TenantBypass');
                EXEC sp_set_session_context @key = N'TenantBypass', @value = 1;

                INSERT INTO [StudioContact] ([ContactId], [TenantId], [Name], [Email], [Phone], [Status], [Source], [LastHeardAt], [AccessVersion],
                    [CreatedByUserId], [CreatedAt], [ModifiedByUserId], [ModifiedAt], [IsDeleted])
                SELECT NEWID(), b.[TenantId], LEFT(LTRIM(RTRIM(b.[ClientName])), 100), b.[Email], b.[ClientPhone], N'client', N'booking', b.[CreatedAt], 0,
                    N'migration', SYSDATETIMEOFFSET(), N'migration', SYSDATETIMEOFFSET(), 0
                FROM (
                    SELECT [TenantId], [ClientName], LOWER(LTRIM(RTRIM([ClientEmail]))) AS [Email], [ClientPhone], [CreatedAt],
                        ROW_NUMBER() OVER (PARTITION BY [TenantId], LOWER(LTRIM(RTRIM([ClientEmail]))) ORDER BY [CreatedAt] DESC) AS [Position]
                    FROM [SessionBooking]
                    WHERE [IsDeleted] = 0 AND [Status] NOT IN (N'Expired', N'Declined') AND LTRIM(RTRIM([ClientEmail])) <> N''
                ) b
                WHERE b.[Position] = 1;

                INSERT INTO [StudioContact] ([ContactId], [TenantId], [Name], [Email], [Phone], [Status], [Source], [LastHeardAt], [AccessVersion],
                    [CreatedByUserId], [CreatedAt], [ModifiedByUserId], [ModifiedAt], [IsDeleted])
                SELECT NEWID(), g.[TenantId], LEFT(LTRIM(RTRIM(g.[Name])), 100), g.[Email], g.[Phone], N'client', N'gallery', NULL, 0,
                    N'migration', SYSDATETIMEOFFSET(), N'migration', SYSDATETIMEOFFSET(), 0
                FROM (
                    SELECT [TenantId], [Name], LOWER(LTRIM(RTRIM([Email]))) AS [Email], [Phone],
                        ROW_NUMBER() OVER (PARTITION BY [TenantId], LOWER(LTRIM(RTRIM([Email]))) ORDER BY [CreatedAt] DESC) AS [Position]
                    FROM [ClientGalleryContact]
                    WHERE [IsDeleted] = 0 AND LTRIM(RTRIM([Email])) <> N''
                ) g
                WHERE g.[Position] = 1
                    AND NOT EXISTS (SELECT 1 FROM [StudioContact] s WHERE s.[TenantId] = g.[TenantId] AND s.[Email] = g.[Email]);

                EXEC sp_set_session_context @key = N'TenantBypass', @value = @was;
                """);

            // Strict from the start: only hosts that declare their tenant ever read or write a site's people
            migrationBuilder.AddTenantRowLevelSecurity("StudioContact", strict: true);
            migrationBuilder.AddTenantRowLevelSecurity("StudioInquiry", strict: true);
            migrationBuilder.AddTenantRowLevelSecurity("StudioInquiryMessage", strict: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTenantRowLevelSecurity("StudioInquiryMessage");
            migrationBuilder.DropTenantRowLevelSecurity("StudioInquiry");
            migrationBuilder.DropTenantRowLevelSecurity("StudioContact");

            migrationBuilder.DropTable(
                name: "StudioContact");

            migrationBuilder.DropTable(
                name: "StudioInquiry");

            migrationBuilder.DropTable(
                name: "StudioInquiryMessage");
        }
    }
}
