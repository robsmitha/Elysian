using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Elysian.Migrations
{
    /// <inheritdoc />
    public partial class AddPaymentsSandbox : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // TenantInfo belongs to the tenant store (TenantContext), which has no migrations of its own.
            // Whether a site's visitors can pay by card (PaymentsModes), who last changed that and when, and
            // when its owner asked for it. The tenant store reads every column, so this must be applied
            // before a host runs this version.
            migrationBuilder.Sql(@"
ALTER TABLE [TenantInfo] ADD
    [PaymentsMode] nvarchar(16) NULL,
    [PaymentsModeChangedAt] datetimeoffset NULL,
    [PaymentsModeChangedBy] nvarchar(256) NULL,
    [PaymentsLiveRequestedAt] datetimeoffset NULL;
");

            // No mode reads as sandbox, which is where a new site starts. A site that already has its own
            // live Stripe account connected was taking real payments before there was a mode, and goes on
            // doing so: nothing changes for it or its visitors.
            //
            // The accounts are read across tenants, which their policy allows only to a connection that says
            // it is platform work: without that this would find none, and every site would quietly stop
            // taking payments. What the connection said before is put back. The update is run as text of its
            // own because the column is new to the batch.
            migrationBuilder.Sql("""
                DECLARE @was sql_variant = SESSION_CONTEXT(N'TenantBypass');
                EXEC sp_set_session_context @key = N'TenantBypass', @value = 1;

                EXEC(N'UPDATE t SET t.[PaymentsMode] = N''live''
                    FROM [TenantInfo] t
                    WHERE EXISTS (SELECT 1 FROM [PaymentAccount] a
                        WHERE a.[TenantId] = t.[Id] AND a.[IsLive] = 1 AND a.[DisconnectedAt] IS NULL AND a.[IsDeleted] = 0)');

                EXEC sp_set_session_context @key = N'TenantBypass', @value = @was;
                """);

            migrationBuilder.DropIndex(
                name: "AK_Invoice_Number",
                table: "Invoice");

            migrationBuilder.AddColumn<bool>(
                name: "IsTest",
                table: "StayPayment",
                type: "bit",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<bool>(
                name: "IsTest",
                table: "StayBooking",
                type: "bit",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<bool>(
                name: "IsTest",
                table: "SessionBooking",
                type: "bit",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<bool>(
                name: "IsTest",
                table: "InvoiceCheckout",
                type: "bit",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<bool>(
                name: "IsTest",
                table: "Invoice",
                type: "bit",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<bool>(
                name: "IsTest",
                table: "BookingPayment",
                type: "bit",
                nullable: false,
                defaultValue: false);

            migrationBuilder.CreateIndex(
                name: "AK_Invoice_Number",
                table: "Invoice",
                columns: new[] { "TenantId", "IsTest", "Number" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(@"
ALTER TABLE [TenantInfo] DROP COLUMN [PaymentsMode], [PaymentsModeChangedAt], [PaymentsModeChangedBy], [PaymentsLiveRequestedAt];
");

            migrationBuilder.DropIndex(
                name: "AK_Invoice_Number",
                table: "Invoice");

            migrationBuilder.DropColumn(
                name: "IsTest",
                table: "StayPayment");

            migrationBuilder.DropColumn(
                name: "IsTest",
                table: "StayBooking");

            migrationBuilder.DropColumn(
                name: "IsTest",
                table: "SessionBooking");

            migrationBuilder.DropColumn(
                name: "IsTest",
                table: "InvoiceCheckout");

            migrationBuilder.DropColumn(
                name: "IsTest",
                table: "Invoice");

            migrationBuilder.DropColumn(
                name: "IsTest",
                table: "BookingPayment");

            migrationBuilder.CreateIndex(
                name: "AK_Invoice_Number",
                table: "Invoice",
                columns: new[] { "TenantId", "Number" },
                unique: true);
        }
    }
}
