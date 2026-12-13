using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Elysian.Migrations
{
    /// <inheritdoc />
    public partial class AddSiteExtrasVersion : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // TenantInfo belongs to the tenant store (TenantContext), which has no migrations of its own.
            // For a site with its own code: how many times its extras (posts, testimonials, the mailing
            // list's invitation) have been written to the edge, and a mark made from what was written.
            // The tenant store reads every column, so this must be applied before a host runs this version.
            migrationBuilder.Sql(@"
ALTER TABLE [TenantInfo] ADD
    [ExtrasVersion] int NULL,
    [ExtrasMark] nvarchar(64) NULL;
");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(@"
ALTER TABLE [TenantInfo] DROP COLUMN [ExtrasVersion], [ExtrasMark];
");
        }
    }
}
