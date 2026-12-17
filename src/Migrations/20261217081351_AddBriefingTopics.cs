using System;
using Elysian.Infrastructure.Context;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Elysian.Migrations
{
    /// <inheritdoc />
    public partial class AddBriefingTopics : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "TopicId",
                table: "BriefingUsage",
                type: "int",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "BriefingTopic",
                columns: table => new
                {
                    BriefingTopicId = table.Column<int>(type: "int", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    UserId = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: false),
                    Words = table.Column<string>(type: "nvarchar(300)", maxLength: 300, nullable: false),
                    ReadyMade = table.Column<string>(type: "nvarchar(32)", maxLength: 32, nullable: true),
                    Title = table.Column<string>(type: "nvarchar(80)", maxLength: 80, nullable: false),
                    Question = table.Column<string>(type: "nvarchar(300)", maxLength: 300, nullable: false),
                    Follows = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: false),
                    Why = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: false),
                    Sources = table.Column<string>(type: "nvarchar(60)", maxLength: 60, nullable: false),
                    Facts = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: false),
                    FilingTerms = table.Column<string>(type: "nvarchar(400)", maxLength: 400, nullable: false),
                    SearchTerms = table.Column<string>(type: "nvarchar(500)", maxLength: 500, nullable: false),
                    ImportantIf = table.Column<string>(type: "nvarchar(800)", maxLength: 800, nullable: false),
                    Ignore = table.Column<string>(type: "nvarchar(400)", maxLength: 400, nullable: false),
                    Every = table.Column<string>(type: "nvarchar(8)", maxLength: 8, nullable: false),
                    Day = table.Column<int>(type: "int", nullable: false),
                    OwnEmail = table.Column<bool>(type: "bit", nullable: false),
                    State = table.Column<string>(type: "nvarchar(8)", maxLength: 8, nullable: false),
                    PausedReason = table.Column<string>(type: "nvarchar(16)", maxLength: 16, nullable: true),
                    EmptyRuns = table.Column<int>(type: "int", nullable: false),
                    Story = table.Column<string>(type: "nvarchar(1200)", maxLength: 1200, nullable: true),
                    StorySince = table.Column<DateOnly>(type: "date", nullable: true),
                    Threads = table.Column<string>(type: "nvarchar(2000)", maxLength: 2000, nullable: false),
                    Seen = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    LastRunAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    NextRunAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    CreatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    TenantId = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_BriefingTopic", x => x.BriefingTopicId);
                });

            migrationBuilder.CreateIndex(
                name: "IX_BriefingTopic_Tenant_User",
                table: "BriefingTopic",
                columns: new[] { "TenantId", "UserId" });

            // One person's topics: each site sees only its own
            migrationBuilder.AddTenantRowLevelSecurity("BriefingTopic", strict: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTenantRowLevelSecurity("BriefingTopic");

            migrationBuilder.DropTable(
                name: "BriefingTopic");

            migrationBuilder.DropColumn(
                name: "TopicId",
                table: "BriefingUsage");
        }
    }
}
