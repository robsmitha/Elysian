using System;
using Elysian.Infrastructure.Context;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Elysian.Migrations
{
    /// <inheritdoc />
    public partial class AddGuestsAndCustomers : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "StayPropertyId",
                table: "EmailStep",
                type: "uniqueidentifier",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "EmailNote",
                columns: table => new
                {
                    EmailNoteId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    TenantId = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    Email = table.Column<string>(type: "nvarchar(32)", maxLength: 32, nullable: false),
                    PlaceId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    Text = table.Column<string>(type: "nvarchar(500)", maxLength: 500, nullable: false),
                    CreatedByUserId = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    ModifiedByUserId = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    ModifiedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    IsDeleted = table.Column<bool>(type: "bit", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_EmailNote", x => x.EmailNoteId);
                });

            migrationBuilder.CreateIndex(
                name: "AK_EmailNote_Place",
                table: "EmailNote",
                columns: new[] { "TenantId", "Email", "PlaceId" },
                unique: true,
                filter: "[IsDeleted] = 0");

            // The people who have already stayed, bought or booked, once each at a site, with the details they
            // gave last. Someone already in the list keeps what is there.
            // The policy hides every row from a connection that names no tenant, so this one says it may see them all.
            migrationBuilder.Sql("""
                DECLARE @was sql_variant = SESSION_CONTEXT(N'TenantBypass');
                EXEC sp_set_session_context @key = N'TenantBypass', @value = 1;

                UPDATE s SET s.[Status] = N'client', s.[ModifiedByUserId] = N'migration', s.[ModifiedAt] = SYSDATETIMEOFFSET()
                FROM [StudioContact] s
                WHERE s.[IsDeleted] = 0 AND s.[Status] = N'lead' AND EXISTS (SELECT 1 FROM (
                    SELECT [TenantId], [GuestName] AS [Name], LOWER(LTRIM(RTRIM([GuestEmail]))) AS [Email], NULLIF(LTRIM(RTRIM([GuestPhone])), N'') AS [Phone], N'stay' AS [Source], COALESCE([ConfirmedAt], [CreatedAt]) AS [At],
                        ROW_NUMBER() OVER (PARTITION BY [TenantId], LOWER(LTRIM(RTRIM([GuestEmail]))) ORDER BY [CreatedAt] DESC) AS [Position]
                    FROM [StayBooking]
                    WHERE [IsDeleted] = 0 AND [IsTest] = 0 AND [Status] = N'confirmed' AND LTRIM(RTRIM([GuestEmail])) <> N''
                ) p WHERE p.[TenantId] = s.[TenantId] AND p.[Email] = s.[Email]);

                INSERT INTO [StudioContact] ([ContactId], [TenantId], [Name], [Email], [Phone], [Status], [Source], [LastHeardAt], [AccessVersion],
                    [CreatedByUserId], [CreatedAt], [ModifiedByUserId], [ModifiedAt], [IsDeleted])
                SELECT NEWID(), p.[TenantId], LEFT(LTRIM(RTRIM(p.[Name])), 100), p.[Email], LEFT(p.[Phone], 30), N'client', p.[Source], p.[At], 0,
                    N'migration', SYSDATETIMEOFFSET(), N'migration', SYSDATETIMEOFFSET(), 0
                FROM (
                    SELECT [TenantId], [GuestName] AS [Name], LOWER(LTRIM(RTRIM([GuestEmail]))) AS [Email], NULLIF(LTRIM(RTRIM([GuestPhone])), N'') AS [Phone], N'stay' AS [Source], COALESCE([ConfirmedAt], [CreatedAt]) AS [At],
                        ROW_NUMBER() OVER (PARTITION BY [TenantId], LOWER(LTRIM(RTRIM([GuestEmail]))) ORDER BY [CreatedAt] DESC) AS [Position]
                    FROM [StayBooking]
                    WHERE [IsDeleted] = 0 AND [IsTest] = 0 AND [Status] = N'confirmed' AND LTRIM(RTRIM([GuestEmail])) <> N''
                ) p
                WHERE p.[Position] = 1
                    AND NOT EXISTS (SELECT 1 FROM [StudioContact] s WHERE s.[TenantId] = p.[TenantId] AND s.[Email] = p.[Email]);

                UPDATE s SET s.[Status] = N'client', s.[ModifiedByUserId] = N'migration', s.[ModifiedAt] = SYSDATETIMEOFFSET()
                FROM [StudioContact] s
                WHERE s.[IsDeleted] = 0 AND s.[Status] = N'lead' AND EXISTS (SELECT 1 FROM (
                    SELECT [TenantId], [CustomerName] AS [Name], LOWER(LTRIM(RTRIM([CustomerEmail]))) AS [Email], NULLIF(LTRIM(RTRIM([CustomerPhone])), N'') AS [Phone], CASE WHEN [Method] = N'service' THEN N'appointment' ELSE N'order' END AS [Source], COALESCE([PaidAt], [CreatedAt]) AS [At],
                        ROW_NUMBER() OVER (PARTITION BY [TenantId], LOWER(LTRIM(RTRIM([CustomerEmail]))) ORDER BY [CreatedAt] DESC) AS [Position]
                    FROM [ShopOrder]
                    WHERE [IsDeleted] = 0 AND [IsTest] = 0 AND [Status] IN (N'new', N'preparing', N'ready', N'completed') AND LTRIM(RTRIM([CustomerEmail])) <> N''
                ) p WHERE p.[TenantId] = s.[TenantId] AND p.[Email] = s.[Email]);

                INSERT INTO [StudioContact] ([ContactId], [TenantId], [Name], [Email], [Phone], [Status], [Source], [LastHeardAt], [AccessVersion],
                    [CreatedByUserId], [CreatedAt], [ModifiedByUserId], [ModifiedAt], [IsDeleted])
                SELECT NEWID(), p.[TenantId], LEFT(LTRIM(RTRIM(p.[Name])), 100), p.[Email], LEFT(p.[Phone], 30), N'client', p.[Source], p.[At], 0,
                    N'migration', SYSDATETIMEOFFSET(), N'migration', SYSDATETIMEOFFSET(), 0
                FROM (
                    SELECT [TenantId], [CustomerName] AS [Name], LOWER(LTRIM(RTRIM([CustomerEmail]))) AS [Email], NULLIF(LTRIM(RTRIM([CustomerPhone])), N'') AS [Phone], CASE WHEN [Method] = N'service' THEN N'appointment' ELSE N'order' END AS [Source], COALESCE([PaidAt], [CreatedAt]) AS [At],
                        ROW_NUMBER() OVER (PARTITION BY [TenantId], LOWER(LTRIM(RTRIM([CustomerEmail]))) ORDER BY [CreatedAt] DESC) AS [Position]
                    FROM [ShopOrder]
                    WHERE [IsDeleted] = 0 AND [IsTest] = 0 AND [Status] IN (N'new', N'preparing', N'ready', N'completed') AND LTRIM(RTRIM([CustomerEmail])) <> N''
                ) p
                WHERE p.[Position] = 1
                    AND NOT EXISTS (SELECT 1 FROM [StudioContact] s WHERE s.[TenantId] = p.[TenantId] AND s.[Email] = p.[Email]);

                EXEC sp_set_session_context @key = N'TenantBypass', @value = @was;
                """);

            migrationBuilder.AddTenantRowLevelSecurity("EmailNote", strict: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTenantRowLevelSecurity("EmailNote");

            migrationBuilder.DropTable(
                name: "EmailNote");

            migrationBuilder.DropColumn(
                name: "StayPropertyId",
                table: "EmailStep");
        }
    }
}
