using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Elysian.Migrations
{
    /// <inheritdoc />
    public partial class AddSampleContent : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // TenantInfo belongs to the tenant store (TenantContext), which has no migrations of its own.
            // A note about the site's sample content (Features/Samples, TenantSamples). The tenant store reads
            // every column, so this must be applied before a host runs this version.
            migrationBuilder.Sql(@"
ALTER TABLE [TenantInfo] ADD [Samples] nvarchar(max) NULL;
");

            migrationBuilder.AddColumn<bool>(
                name: "IsSample",
                table: "Testimonial",
                type: "bit",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<string>(
                name: "City",
                table: "SiteOrder",
                type: "nvarchar(40)",
                maxLength: 40,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "SampleSpecialty",
                table: "SiteOrder",
                type: "nvarchar(32)",
                maxLength: 32,
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "IsSample",
                table: "ProductSession",
                type: "bit",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<string>(
                name: "SampleCover",
                table: "ProductSession",
                type: "nvarchar(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "IsSample",
                table: "Post",
                type: "bit",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<string>(
                name: "SampleCover",
                table: "Post",
                type: "nvarchar(64)",
                maxLength: 64,
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(@"
ALTER TABLE [TenantInfo] DROP COLUMN [Samples];
");

            migrationBuilder.DropColumn(
                name: "IsSample",
                table: "Testimonial");

            migrationBuilder.DropColumn(
                name: "City",
                table: "SiteOrder");

            migrationBuilder.DropColumn(
                name: "SampleSpecialty",
                table: "SiteOrder");

            migrationBuilder.DropColumn(
                name: "IsSample",
                table: "ProductSession");

            migrationBuilder.DropColumn(
                name: "SampleCover",
                table: "ProductSession");

            migrationBuilder.DropColumn(
                name: "IsSample",
                table: "Post");

            migrationBuilder.DropColumn(
                name: "SampleCover",
                table: "Post");
        }
    }
}
