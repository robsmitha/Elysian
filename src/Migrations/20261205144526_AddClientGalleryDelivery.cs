using System;
using Elysian.Infrastructure.Context;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Elysian.Migrations
{
    /// <inheritdoc />
    public partial class AddClientGalleryDelivery : Migration
    {
        private static readonly string[] DeliveryTables =
        [
            "ClientGalleryContact", "ClientGalleryVisitor", "ClientGalleryDownload", "ClientGalleryDownloadGrant", "ClientGalleryArchive",
            "ClientGalleryEmail", "ClientGalleryEmailTemplate", "ClientGalleryActivity", "ClientGalleryDailyStat",
        ];

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "DownloadPin",
                table: "ClientGallery",
                type: "nvarchar(8)",
                maxLength: 8,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Downloads",
                table: "ClientGallery",
                type: "nvarchar(2000)",
                maxLength: 2000,
                nullable: false,
                defaultValueSql: "N'{}'");

            migrationBuilder.AddColumn<string>(
                name: "Privacy",
                table: "ClientGallery",
                type: "nvarchar(2000)",
                maxLength: 2000,
                nullable: false,
                defaultValueSql: "N'{}'");

            migrationBuilder.AddColumn<int>(
                name: "WrongPinCount",
                table: "ClientGallery",
                type: "int",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "WrongPinWindowStart",
                table: "ClientGallery",
                type: "datetimeoffset",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "ClientGalleryActivity",
                columns: table => new
                {
                    ActivityId = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    GalleryId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Kind = table.Column<string>(type: "nvarchar(24)", maxLength: 24, nullable: false),
                    VisitorId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    Email = table.Column<string>(type: "nvarchar(320)", maxLength: 320, nullable: true),
                    Detail = table.Column<string>(type: "nvarchar(400)", maxLength: 400, nullable: true),
                    At = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    TenantId = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    CreatedByUserId = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    ModifiedByUserId = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    ModifiedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    IsDeleted = table.Column<bool>(type: "bit", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ClientGalleryActivity", x => x.ActivityId);
                    table.ForeignKey(
                        name: "FK_ClientGalleryActivity_ClientGallery_GalleryId",
                        column: x => x.GalleryId,
                        principalTable: "ClientGallery",
                        principalColumn: "GalleryId",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "ClientGalleryArchive",
                columns: table => new
                {
                    ArchiveId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    GalleryId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Scope = table.Column<string>(type: "nvarchar(16)", maxLength: 16, nullable: false),
                    SetId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    Size = table.Column<string>(type: "nvarchar(16)", maxLength: 16, nullable: false),
                    ContentVersion = table.Column<int>(type: "int", nullable: false),
                    Status = table.Column<string>(type: "nvarchar(16)", maxLength: 16, nullable: false),
                    Parts = table.Column<int>(type: "int", nullable: false),
                    PartsDone = table.Column<int>(type: "int", nullable: false),
                    Photos = table.Column<int>(type: "int", nullable: false),
                    Bytes = table.Column<long>(type: "bigint", nullable: false),
                    FileName = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: false),
                    RequestedByVisitorId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    ReadyAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    ExpiresAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    Error = table.Column<string>(type: "nvarchar(512)", maxLength: 512, nullable: true),
                    TenantId = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    CreatedByUserId = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    ModifiedByUserId = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    ModifiedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    IsDeleted = table.Column<bool>(type: "bit", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ClientGalleryArchive", x => x.ArchiveId);
                    table.ForeignKey(
                        name: "FK_ClientGalleryArchive_ClientGallery_GalleryId",
                        column: x => x.GalleryId,
                        principalTable: "ClientGallery",
                        principalColumn: "GalleryId",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "ClientGalleryContact",
                columns: table => new
                {
                    ContactId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    GalleryId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Name = table.Column<string>(type: "nvarchar(160)", maxLength: 160, nullable: false),
                    Email = table.Column<string>(type: "nvarchar(320)", maxLength: 320, nullable: false),
                    Phone = table.Column<string>(type: "nvarchar(40)", maxLength: 40, nullable: true),
                    Role = table.Column<string>(type: "nvarchar(16)", maxLength: 16, nullable: false),
                    SessionBookingId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    TenantId = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    CreatedByUserId = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    ModifiedByUserId = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    ModifiedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    IsDeleted = table.Column<bool>(type: "bit", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ClientGalleryContact", x => x.ContactId);
                    table.ForeignKey(
                        name: "FK_ClientGalleryContact_ClientGallery_GalleryId",
                        column: x => x.GalleryId,
                        principalTable: "ClientGallery",
                        principalColumn: "GalleryId",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "ClientGalleryDailyStat",
                columns: table => new
                {
                    StatId = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    GalleryId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Day = table.Column<DateOnly>(type: "date", nullable: false),
                    Views = table.Column<int>(type: "int", nullable: false),
                    Visitors = table.Column<int>(type: "int", nullable: false),
                    TenantId = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    CreatedByUserId = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    ModifiedByUserId = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    ModifiedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    IsDeleted = table.Column<bool>(type: "bit", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ClientGalleryDailyStat", x => x.StatId);
                    table.ForeignKey(
                        name: "FK_ClientGalleryDailyStat_ClientGallery_GalleryId",
                        column: x => x.GalleryId,
                        principalTable: "ClientGallery",
                        principalColumn: "GalleryId",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "ClientGalleryDownload",
                columns: table => new
                {
                    DownloadId = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    GalleryId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    VisitorId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    Email = table.Column<string>(type: "nvarchar(320)", maxLength: 320, nullable: true),
                    Kind = table.Column<string>(type: "nvarchar(16)", maxLength: 16, nullable: false),
                    Size = table.Column<string>(type: "nvarchar(16)", maxLength: 16, nullable: false),
                    MediaId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    SetId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    ArchiveId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    FileName = table.Column<string>(type: "nvarchar(256)", maxLength: 256, nullable: true),
                    Photos = table.Column<int>(type: "int", nullable: false),
                    Bytes = table.Column<long>(type: "bigint", nullable: false),
                    At = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    TenantId = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    CreatedByUserId = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    ModifiedByUserId = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    ModifiedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    IsDeleted = table.Column<bool>(type: "bit", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ClientGalleryDownload", x => x.DownloadId);
                    table.ForeignKey(
                        name: "FK_ClientGalleryDownload_ClientGallery_GalleryId",
                        column: x => x.GalleryId,
                        principalTable: "ClientGallery",
                        principalColumn: "GalleryId",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "ClientGalleryDownloadGrant",
                columns: table => new
                {
                    GrantId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    GalleryId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Email = table.Column<string>(type: "nvarchar(320)", maxLength: 320, nullable: false),
                    Count = table.Column<int>(type: "int", nullable: false),
                    Source = table.Column<string>(type: "nvarchar(16)", maxLength: 16, nullable: false),
                    Reference = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: true),
                    TenantId = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    CreatedByUserId = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    ModifiedByUserId = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    ModifiedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    IsDeleted = table.Column<bool>(type: "bit", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ClientGalleryDownloadGrant", x => x.GrantId);
                    table.ForeignKey(
                        name: "FK_ClientGalleryDownloadGrant_ClientGallery_GalleryId",
                        column: x => x.GalleryId,
                        principalTable: "ClientGallery",
                        principalColumn: "GalleryId",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "ClientGalleryEmail",
                columns: table => new
                {
                    EmailId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    GalleryId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    Kind = table.Column<string>(type: "nvarchar(24)", maxLength: 24, nullable: false),
                    ToEmail = table.Column<string>(type: "nvarchar(320)", maxLength: 320, nullable: false),
                    ToName = table.Column<string>(type: "nvarchar(160)", maxLength: 160, nullable: true),
                    ContactId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    VisitorId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    ArchiveId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    Subject = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: false),
                    Message = table.Column<string>(type: "nvarchar(4000)", maxLength: 4000, nullable: true),
                    Status = table.Column<string>(type: "nvarchar(16)", maxLength: 16, nullable: false),
                    DueAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    SentAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    ProviderId = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: true),
                    Attempts = table.Column<int>(type: "int", nullable: false),
                    Error = table.Column<string>(type: "nvarchar(512)", maxLength: 512, nullable: true),
                    TenantId = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    CreatedByUserId = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    ModifiedByUserId = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    ModifiedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    IsDeleted = table.Column<bool>(type: "bit", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ClientGalleryEmail", x => x.EmailId);
                    table.ForeignKey(
                        name: "FK_ClientGalleryEmail_ClientGallery_GalleryId",
                        column: x => x.GalleryId,
                        principalTable: "ClientGallery",
                        principalColumn: "GalleryId",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "ClientGalleryEmailTemplate",
                columns: table => new
                {
                    TemplateId = table.Column<int>(type: "int", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    Kind = table.Column<string>(type: "nvarchar(24)", maxLength: 24, nullable: false),
                    Subject = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: false),
                    Message = table.Column<string>(type: "nvarchar(4000)", maxLength: 4000, nullable: false),
                    TenantId = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    CreatedByUserId = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    ModifiedByUserId = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    ModifiedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    IsDeleted = table.Column<bool>(type: "bit", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ClientGalleryEmailTemplate", x => x.TemplateId);
                });

            migrationBuilder.CreateTable(
                name: "ClientGalleryVisitor",
                columns: table => new
                {
                    VisitorId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    GalleryId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Email = table.Column<string>(type: "nvarchar(320)", maxLength: 320, nullable: true),
                    Name = table.Column<string>(type: "nvarchar(160)", maxLength: 160, nullable: true),
                    RegisteredAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    FirstSeenAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    LastSeenAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    AddressHash = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: true),
                    IsContact = table.Column<bool>(type: "bit", nullable: false),
                    CodeHash = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: true),
                    CodeExpiresAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    CodeSentAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    CodeFailedAttempts = table.Column<int>(type: "int", nullable: false),
                    WrongTries = table.Column<int>(type: "int", nullable: false),
                    LockedUntil = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    TenantId = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    CreatedByUserId = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    ModifiedByUserId = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    ModifiedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    IsDeleted = table.Column<bool>(type: "bit", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ClientGalleryVisitor", x => x.VisitorId);
                    table.ForeignKey(
                        name: "FK_ClientGalleryVisitor_ClientGallery_GalleryId",
                        column: x => x.GalleryId,
                        principalTable: "ClientGallery",
                        principalColumn: "GalleryId",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_ClientGalleryActivity_Gallery_ActivityId",
                table: "ClientGalleryActivity",
                columns: new[] { "GalleryId", "ActivityId" });

            migrationBuilder.CreateIndex(
                name: "IX_ClientGalleryArchive_Gallery_Scope_Set_Size_Version",
                table: "ClientGalleryArchive",
                columns: new[] { "GalleryId", "Scope", "SetId", "Size", "ContentVersion" });

            migrationBuilder.CreateIndex(
                name: "IX_ClientGalleryArchive_Tenant_ExpiresAt",
                table: "ClientGalleryArchive",
                columns: new[] { "TenantId", "ExpiresAt" });

            migrationBuilder.CreateIndex(
                name: "AK_ClientGalleryContact_Gallery_Email",
                table: "ClientGalleryContact",
                columns: new[] { "GalleryId", "Email" },
                unique: true,
                filter: "[IsDeleted] = 0");

            migrationBuilder.CreateIndex(
                name: "AK_ClientGalleryDailyStat_Gallery_Day",
                table: "ClientGalleryDailyStat",
                columns: new[] { "GalleryId", "Day" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_ClientGalleryDownload_Gallery_DownloadId",
                table: "ClientGalleryDownload",
                columns: new[] { "GalleryId", "DownloadId" });

            migrationBuilder.CreateIndex(
                name: "IX_ClientGalleryDownload_Gallery_Email_Kind",
                table: "ClientGalleryDownload",
                columns: new[] { "GalleryId", "Email", "Kind" })
                .Annotation("SqlServer:Include", new[] { "MediaId" });

            migrationBuilder.CreateIndex(
                name: "IX_ClientGalleryDownloadGrant_Gallery_Email",
                table: "ClientGalleryDownloadGrant",
                columns: new[] { "GalleryId", "Email" });

            migrationBuilder.CreateIndex(
                name: "IX_ClientGalleryEmail_Gallery_CreatedAt",
                table: "ClientGalleryEmail",
                columns: new[] { "GalleryId", "CreatedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_ClientGalleryEmail_Tenant_SentAt",
                table: "ClientGalleryEmail",
                columns: new[] { "TenantId", "SentAt" });

            migrationBuilder.CreateIndex(
                name: "IX_ClientGalleryEmail_Tenant_Status_DueAt",
                table: "ClientGalleryEmail",
                columns: new[] { "TenantId", "Status", "DueAt" });

            migrationBuilder.CreateIndex(
                name: "AK_ClientGalleryEmailTemplate_Tenant_Kind",
                table: "ClientGalleryEmailTemplate",
                columns: new[] { "TenantId", "Kind" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "AK_ClientGalleryVisitor_Gallery_Email",
                table: "ClientGalleryVisitor",
                columns: new[] { "GalleryId", "Email" },
                unique: true,
                filter: "[Email] IS NOT NULL AND [IsDeleted] = 0");

            migrationBuilder.CreateIndex(
                name: "IX_ClientGalleryVisitor_Gallery_AddressHash",
                table: "ClientGalleryVisitor",
                columns: new[] { "GalleryId", "AddressHash" });

            migrationBuilder.CreateIndex(
                name: "IX_ClientGalleryVisitor_Gallery_LastSeenAt",
                table: "ClientGalleryVisitor",
                columns: new[] { "GalleryId", "LastSeenAt" });

            // Strict from the start, like the gallery tables before them: these hold visitors' email addresses,
            // contacts and download records, and only hosts that declare their tenant will ever write to them
            foreach (var table in DeliveryTables)
            {
                migrationBuilder.AddTenantRowLevelSecurity(table, strict: true);
            }
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // The policy holds each table until its predicates are dropped
            foreach (var table in DeliveryTables)
            {
                migrationBuilder.DropTenantRowLevelSecurity(table);
            }

            migrationBuilder.DropTable(
                name: "ClientGalleryActivity");

            migrationBuilder.DropTable(
                name: "ClientGalleryArchive");

            migrationBuilder.DropTable(
                name: "ClientGalleryContact");

            migrationBuilder.DropTable(
                name: "ClientGalleryDailyStat");

            migrationBuilder.DropTable(
                name: "ClientGalleryDownload");

            migrationBuilder.DropTable(
                name: "ClientGalleryDownloadGrant");

            migrationBuilder.DropTable(
                name: "ClientGalleryEmail");

            migrationBuilder.DropTable(
                name: "ClientGalleryEmailTemplate");

            migrationBuilder.DropTable(
                name: "ClientGalleryVisitor");

            migrationBuilder.DropColumn(
                name: "DownloadPin",
                table: "ClientGallery");

            migrationBuilder.DropColumn(
                name: "Downloads",
                table: "ClientGallery");

            migrationBuilder.DropColumn(
                name: "Privacy",
                table: "ClientGallery");

            migrationBuilder.DropColumn(
                name: "WrongPinCount",
                table: "ClientGallery");

            migrationBuilder.DropColumn(
                name: "WrongPinWindowStart",
                table: "ClientGallery");
        }
    }
}
