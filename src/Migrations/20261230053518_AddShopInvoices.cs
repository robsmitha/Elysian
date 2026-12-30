using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Elysian.Migrations
{
    /// <inheritdoc />
    public partial class AddShopInvoices : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<long>(
                name: "ApplicationFeeCents",
                table: "InvoiceCheckout",
                type: "bigint",
                nullable: false,
                defaultValue: 0L);

            migrationBuilder.AddColumn<string>(
                name: "DisputeStatus",
                table: "InvoiceCheckout",
                type: "nvarchar(32)",
                maxLength: 32,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "StripeDisputeId",
                table: "InvoiceCheckout",
                type: "nvarchar(255)",
                maxLength: 255,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "AddressLine1",
                table: "Invoice",
                type: "nvarchar(120)",
                maxLength: 120,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "AddressLine2",
                table: "Invoice",
                type: "nvarchar(120)",
                maxLength: 120,
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "BusinessLocationId",
                table: "Invoice",
                type: "uniqueidentifier",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "City",
                table: "Invoice",
                type: "nvarchar(80)",
                maxLength: 80,
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "DeliveryCents",
                table: "Invoice",
                type: "bigint",
                nullable: false,
                defaultValue: 0L);

            migrationBuilder.AddColumn<bool>(
                name: "DeliveryTaxed",
                table: "Invoice",
                type: "bit",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<long>(
                name: "DiscountCents",
                table: "Invoice",
                type: "bigint",
                nullable: false,
                defaultValue: 0L);

            migrationBuilder.AddColumn<string>(
                name: "LocationName",
                table: "Invoice",
                type: "nvarchar(120)",
                maxLength: 120,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Method",
                table: "Invoice",
                type: "nvarchar(16)",
                maxLength: 16,
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "PlatformFeeBps",
                table: "Invoice",
                type: "int",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<string>(
                name: "PostalCode",
                table: "Invoice",
                type: "nvarchar(16)",
                maxLength: 16,
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "ReadyFrom",
                table: "Invoice",
                type: "datetimeoffset",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "ReadyTo",
                table: "Invoice",
                type: "datetimeoffset",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Region",
                table: "Invoice",
                type: "nvarchar(80)",
                maxLength: 80,
                nullable: true);

            migrationBuilder.AddColumn<decimal>(
                name: "TaxRate",
                table: "Invoice",
                type: "decimal(6,3)",
                precision: 6,
                scale: 3,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "TimeZone",
                table: "Invoice",
                type: "nvarchar(64)",
                maxLength: 64,
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "ApplicationFeeCents",
                table: "InvoiceCheckout");

            migrationBuilder.DropColumn(
                name: "DisputeStatus",
                table: "InvoiceCheckout");

            migrationBuilder.DropColumn(
                name: "StripeDisputeId",
                table: "InvoiceCheckout");

            migrationBuilder.DropColumn(
                name: "AddressLine1",
                table: "Invoice");

            migrationBuilder.DropColumn(
                name: "AddressLine2",
                table: "Invoice");

            migrationBuilder.DropColumn(
                name: "BusinessLocationId",
                table: "Invoice");

            migrationBuilder.DropColumn(
                name: "City",
                table: "Invoice");

            migrationBuilder.DropColumn(
                name: "DeliveryCents",
                table: "Invoice");

            migrationBuilder.DropColumn(
                name: "DeliveryTaxed",
                table: "Invoice");

            migrationBuilder.DropColumn(
                name: "DiscountCents",
                table: "Invoice");

            migrationBuilder.DropColumn(
                name: "LocationName",
                table: "Invoice");

            migrationBuilder.DropColumn(
                name: "Method",
                table: "Invoice");

            migrationBuilder.DropColumn(
                name: "PlatformFeeBps",
                table: "Invoice");

            migrationBuilder.DropColumn(
                name: "PostalCode",
                table: "Invoice");

            migrationBuilder.DropColumn(
                name: "ReadyFrom",
                table: "Invoice");

            migrationBuilder.DropColumn(
                name: "ReadyTo",
                table: "Invoice");

            migrationBuilder.DropColumn(
                name: "Region",
                table: "Invoice");

            migrationBuilder.DropColumn(
                name: "TaxRate",
                table: "Invoice");

            migrationBuilder.DropColumn(
                name: "TimeZone",
                table: "Invoice");
        }
    }
}
