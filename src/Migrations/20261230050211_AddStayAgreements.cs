using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Elysian.Migrations
{
    /// <inheritdoc />
    public partial class AddStayAgreements : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "StayPropertyId",
                table: "ContractTemplate",
                type: "uniqueidentifier",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "IsTest",
                table: "Contract",
                type: "bit",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<Guid>(
                name: "StayBookingId",
                table: "Contract",
                type: "uniqueidentifier",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "AK_Contract_Stay",
                table: "Contract",
                columns: new[] { "TenantId", "StayBookingId" },
                unique: true,
                filter: "[StayBookingId] IS NOT NULL AND [Status] <> 'void'");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "AK_Contract_Stay",
                table: "Contract");

            migrationBuilder.DropColumn(
                name: "StayPropertyId",
                table: "ContractTemplate");

            migrationBuilder.DropColumn(
                name: "IsTest",
                table: "Contract");

            migrationBuilder.DropColumn(
                name: "StayBookingId",
                table: "Contract");
        }
    }
}
