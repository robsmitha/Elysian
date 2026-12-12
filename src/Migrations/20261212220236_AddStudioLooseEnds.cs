using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Elysian.Migrations
{
    /// <inheritdoc />
    public partial class AddStudioLooseEnds : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "PhotoAlt",
                table: "Mailing",
                type: "nvarchar(300)",
                maxLength: 300,
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "PhotoId",
                table: "Mailing",
                type: "uniqueidentifier",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "PhotoUrl",
                table: "Mailing",
                type: "nvarchar(500)",
                maxLength: 500,
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "PostId",
                table: "Mailing",
                type: "uniqueidentifier",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "SendAt",
                table: "Mailing",
                type: "datetimeoffset",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "RefundedAt",
                table: "InvoiceCheckout",
                type: "datetimeoffset",
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "RefundedCents",
                table: "InvoiceCheckout",
                type: "bigint",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "SendOnBooking",
                table: "ContractTemplate",
                type: "bit",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "SendOnBookingSince",
                table: "ContractTemplate",
                type: "datetimeoffset",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "SignAs",
                table: "ContractTemplate",
                type: "nvarchar(100)",
                maxLength: 100,
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "FavoriteLimit",
                table: "ClientGallerySet",
                type: "int",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "PhotoAlt",
                table: "Mailing");

            migrationBuilder.DropColumn(
                name: "PhotoId",
                table: "Mailing");

            migrationBuilder.DropColumn(
                name: "PhotoUrl",
                table: "Mailing");

            migrationBuilder.DropColumn(
                name: "PostId",
                table: "Mailing");

            migrationBuilder.DropColumn(
                name: "SendAt",
                table: "Mailing");

            migrationBuilder.DropColumn(
                name: "RefundedAt",
                table: "InvoiceCheckout");

            migrationBuilder.DropColumn(
                name: "RefundedCents",
                table: "InvoiceCheckout");

            migrationBuilder.DropColumn(
                name: "SendOnBooking",
                table: "ContractTemplate");

            migrationBuilder.DropColumn(
                name: "SendOnBookingSince",
                table: "ContractTemplate");

            migrationBuilder.DropColumn(
                name: "SignAs",
                table: "ContractTemplate");

            migrationBuilder.DropColumn(
                name: "FavoriteLimit",
                table: "ClientGallerySet");
        }
    }
}
