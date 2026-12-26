using System;
using Elysian.Infrastructure.Context;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Elysian.Migrations
{
    /// <inheritdoc />
    public partial class AddStayProperties : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "StayProperty",
                columns: table => new
                {
                    StayPropertyId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    TenantId = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    Slug = table.Column<string>(type: "nvarchar(120)", maxLength: 120, nullable: false),
                    Name = table.Column<string>(type: "nvarchar(120)", maxLength: 120, nullable: false),
                    Summary = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: true),
                    Description = table.Column<string>(type: "nvarchar(max)", nullable: true),
                    PropertyType = table.Column<string>(type: "nvarchar(32)", maxLength: 32, nullable: true),
                    MaxGuests = table.Column<int>(type: "int", nullable: false),
                    Bedrooms = table.Column<int>(type: "int", nullable: false),
                    Beds = table.Column<int>(type: "int", nullable: false),
                    Bathrooms = table.Column<decimal>(type: "decimal(4,1)", precision: 4, scale: 1, nullable: false),
                    Amenities = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    HouseRules = table.Column<string>(type: "nvarchar(max)", nullable: true),
                    AddressLine1 = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: true),
                    AddressLine2 = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: true),
                    City = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: true),
                    Region = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: true),
                    PostalCode = table.Column<string>(type: "nvarchar(20)", maxLength: 20, nullable: true),
                    Country = table.Column<string>(type: "nvarchar(2)", maxLength: 2, nullable: true),
                    TimeZone = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    CheckInTime = table.Column<TimeOnly>(type: "time", nullable: false),
                    CheckOutTime = table.Column<TimeOnly>(type: "time", nullable: false),
                    CheckInInstructions = table.Column<string>(type: "nvarchar(max)", nullable: true),
                    Status = table.Column<string>(type: "nvarchar(16)", maxLength: 16, nullable: false),
                    ListedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    SortOrder = table.Column<int>(type: "int", nullable: false),
                    CreatedByUserId = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    ModifiedByUserId = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    ModifiedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    IsDeleted = table.Column<bool>(type: "bit", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_StayProperty", x => x.StayPropertyId);
                });

            migrationBuilder.CreateTable(
                name: "StayPropertyPhoto",
                columns: table => new
                {
                    StayPropertyPhotoId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    TenantId = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    StayPropertyId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    PhotoId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    SortOrder = table.Column<int>(type: "int", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_StayPropertyPhoto", x => x.StayPropertyPhotoId);
                    table.ForeignKey(
                        name: "FK_StayPropertyPhoto_StayProperty_StayPropertyId",
                        column: x => x.StayPropertyId,
                        principalTable: "StayProperty",
                        principalColumn: "StayPropertyId",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "AK_StayProperty_Slug",
                table: "StayProperty",
                columns: new[] { "TenantId", "Slug" },
                unique: true,
                filter: "[IsDeleted] = 0");

            migrationBuilder.CreateIndex(
                name: "IX_StayProperty_Status",
                table: "StayProperty",
                columns: new[] { "TenantId", "Status", "SortOrder" });

            migrationBuilder.CreateIndex(
                name: "AK_StayPropertyPhoto_Photo",
                table: "StayPropertyPhoto",
                columns: new[] { "TenantId", "StayPropertyId", "PhotoId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_StayPropertyPhoto_Photo",
                table: "StayPropertyPhoto",
                columns: new[] { "TenantId", "PhotoId" });

            migrationBuilder.CreateIndex(
                name: "IX_StayPropertyPhoto_StayPropertyId",
                table: "StayPropertyPhoto",
                column: "StayPropertyId");

            // A site's own places: it reads and writes only its own rows, and a connection that names no site none
            migrationBuilder.AddTenantRowLevelSecurity("StayProperty", strict: true);
            migrationBuilder.AddTenantRowLevelSecurity("StayPropertyPhoto", strict: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTenantRowLevelSecurity("StayPropertyPhoto");
            migrationBuilder.DropTenantRowLevelSecurity("StayProperty");

            migrationBuilder.DropTable(
                name: "StayPropertyPhoto");

            migrationBuilder.DropTable(
                name: "StayProperty");
        }
    }
}
