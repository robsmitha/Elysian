using System;
using Elysian.Infrastructure.Context;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Elysian.Migrations
{
    /// <inheritdoc />
    public partial class AddCongressData : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "RelatedAt",
                table: "CongressTrade",
                type: "datetimeoffset",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "RelatedReason",
                table: "CongressTrade",
                type: "nvarchar(300)",
                maxLength: 300,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "RelatedState",
                table: "CongressTrade",
                type: "nvarchar(16)",
                maxLength: 16,
                nullable: true);

            migrationBuilder.CreateTable(
                name: "CongressBill",
                columns: table => new
                {
                    Congress = table.Column<int>(type: "int", nullable: false),
                    Type = table.Column<string>(type: "nvarchar(10)", maxLength: 10, nullable: false),
                    Number = table.Column<int>(type: "int", nullable: false),
                    Title = table.Column<string>(type: "nvarchar(1000)", maxLength: 1000, nullable: false),
                    SponsorBioguide = table.Column<string>(type: "nvarchar(16)", maxLength: 16, nullable: true),
                    IntroducedOn = table.Column<DateOnly>(type: "date", nullable: true),
                    FamilyKey = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: true),
                    FetchedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    Found = table.Column<bool>(type: "bit", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_CongressBill", x => new { x.Congress, x.Type, x.Number });
                });

            migrationBuilder.CreateTable(
                name: "CongressCommittee",
                columns: table => new
                {
                    ThomasId = table.Column<string>(type: "nvarchar(16)", maxLength: 16, nullable: false),
                    Name = table.Column<string>(type: "nvarchar(300)", maxLength: 300, nullable: false),
                    Chamber = table.Column<string>(type: "nvarchar(16)", maxLength: 16, nullable: false),
                    ParentId = table.Column<string>(type: "nvarchar(16)", maxLength: 16, nullable: true),
                    Url = table.Column<string>(type: "nvarchar(300)", maxLength: 300, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_CongressCommittee", x => x.ThomasId);
                });

            migrationBuilder.CreateTable(
                name: "CongressCommitteeSeat",
                columns: table => new
                {
                    CongressCommitteeSeatId = table.Column<int>(type: "int", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    ThomasId = table.Column<string>(type: "nvarchar(16)", maxLength: 16, nullable: false),
                    Bioguide = table.Column<string>(type: "nvarchar(16)", maxLength: 16, nullable: false),
                    Title = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: true),
                    Rank = table.Column<int>(type: "int", nullable: true),
                    Congress = table.Column<int>(type: "int", nullable: false),
                    FirstSeen = table.Column<DateOnly>(type: "date", nullable: false),
                    LastSeen = table.Column<DateOnly>(type: "date", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_CongressCommitteeSeat", x => x.CongressCommitteeSeatId);
                });

            migrationBuilder.CreateTable(
                name: "CongressMember",
                columns: table => new
                {
                    Bioguide = table.Column<string>(type: "nvarchar(16)", maxLength: 16, nullable: false),
                    Lis = table.Column<string>(type: "nvarchar(16)", maxLength: 16, nullable: true),
                    FirstName = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: false),
                    LastName = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: false),
                    Nickname = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: true),
                    Suffix = table.Column<string>(type: "nvarchar(20)", maxLength: 20, nullable: true),
                    OfficialName = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: false),
                    Current = table.Column<bool>(type: "bit", nullable: false),
                    SeenAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_CongressMember", x => x.Bioguide);
                });

            migrationBuilder.CreateTable(
                name: "CongressMemberMatch",
                columns: table => new
                {
                    CongressMemberMatchId = table.Column<int>(type: "int", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    MemberSlug = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: false),
                    Bioguide = table.Column<string>(type: "nvarchar(16)", maxLength: 16, nullable: true),
                    Source = table.Column<string>(type: "nvarchar(16)", maxLength: 16, nullable: false),
                    Status = table.Column<string>(type: "nvarchar(16)", maxLength: 16, nullable: false),
                    Candidates = table.Column<string>(type: "nvarchar(400)", maxLength: 400, nullable: true),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    TenantId = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_CongressMemberMatch", x => x.CongressMemberMatchId);
                });

            migrationBuilder.CreateTable(
                name: "CongressSourceRun",
                columns: table => new
                {
                    Source = table.Column<string>(type: "nvarchar(40)", maxLength: 40, nullable: false),
                    LastTriedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    LastGoodAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    Outcome = table.Column<string>(type: "nvarchar(40)", maxLength: 40, nullable: true),
                    ETag = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: true),
                    Cursor = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_CongressSourceRun", x => x.Source);
                });

            migrationBuilder.CreateTable(
                name: "CongressTradeLink",
                columns: table => new
                {
                    CongressTradeLinkId = table.Column<int>(type: "int", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    CongressTradeId = table.Column<int>(type: "int", nullable: false),
                    Kind = table.Column<string>(type: "nvarchar(16)", maxLength: 16, nullable: false),
                    Rank = table.Column<int>(type: "int", nullable: false),
                    Basis = table.Column<string>(type: "nvarchar(500)", maxLength: 500, nullable: false),
                    BillCongress = table.Column<int>(type: "int", nullable: true),
                    BillType = table.Column<string>(type: "nvarchar(10)", maxLength: 10, nullable: true),
                    BillNumber = table.Column<int>(type: "int", nullable: true),
                    FilingUuid = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: true),
                    BillsInReport = table.Column<int>(type: "int", nullable: true),
                    CommitteeId = table.Column<string>(type: "nvarchar(16)", maxLength: 16, nullable: true),
                    CongressVoteId = table.Column<int>(type: "int", nullable: true),
                    Cast = table.Column<string>(type: "nvarchar(16)", maxLength: 16, nullable: true),
                    DaysFromVote = table.Column<int>(type: "int", nullable: true),
                    Note = table.Column<string>(type: "nvarchar(300)", maxLength: 300, nullable: true),
                    TenantId = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_CongressTradeLink", x => x.CongressTradeLinkId);
                    table.ForeignKey(
                        name: "FK_CongressTradeLink_CongressTrade_CongressTradeId",
                        column: x => x.CongressTradeId,
                        principalTable: "CongressTrade",
                        principalColumn: "CongressTradeId",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "CongressVote",
                columns: table => new
                {
                    CongressVoteId = table.Column<int>(type: "int", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    Chamber = table.Column<string>(type: "nvarchar(16)", maxLength: 16, nullable: false),
                    Congress = table.Column<int>(type: "int", nullable: false),
                    Session = table.Column<int>(type: "int", nullable: false),
                    Number = table.Column<int>(type: "int", nullable: false),
                    Date = table.Column<DateOnly>(type: "date", nullable: false),
                    Question = table.Column<string>(type: "nvarchar(300)", maxLength: 300, nullable: false),
                    Result = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: true),
                    BillType = table.Column<string>(type: "nvarchar(10)", maxLength: 10, nullable: true),
                    BillNumber = table.Column<int>(type: "int", nullable: true),
                    Title = table.Column<string>(type: "nvarchar(1000)", maxLength: 1000, nullable: true),
                    Yes = table.Column<int>(type: "int", nullable: false),
                    No = table.Column<int>(type: "int", nullable: false),
                    Url = table.Column<string>(type: "nvarchar(300)", maxLength: 300, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_CongressVote", x => x.CongressVoteId);
                });

            migrationBuilder.CreateTable(
                name: "LobbyingClientMatch",
                columns: table => new
                {
                    LobbyingClientMatchId = table.Column<int>(type: "int", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    Ticker = table.Column<string>(type: "nvarchar(16)", maxLength: 16, nullable: false),
                    Company = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: false),
                    ClientKey = table.Column<string>(type: "nvarchar(300)", maxLength: 300, nullable: false),
                    ClientName = table.Column<string>(type: "nvarchar(300)", maxLength: 300, nullable: false),
                    Records = table.Column<int>(type: "int", nullable: false),
                    Status = table.Column<string>(type: "nvarchar(16)", maxLength: 16, nullable: false),
                    DecidedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    TenantId = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_LobbyingClientMatch", x => x.LobbyingClientMatchId);
                });

            migrationBuilder.CreateTable(
                name: "LobbyingFetch",
                columns: table => new
                {
                    ClientKey = table.Column<string>(type: "nvarchar(300)", maxLength: 300, nullable: false),
                    Year = table.Column<int>(type: "int", nullable: false),
                    Period = table.Column<string>(type: "nvarchar(32)", maxLength: 32, nullable: false),
                    Reports = table.Column<int>(type: "int", nullable: false),
                    FetchedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_LobbyingFetch", x => new { x.ClientKey, x.Year, x.Period });
                });

            migrationBuilder.CreateTable(
                name: "LobbyingReport",
                columns: table => new
                {
                    FilingUuid = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    ClientId = table.Column<int>(type: "int", nullable: false),
                    ClientName = table.Column<string>(type: "nvarchar(300)", maxLength: 300, nullable: false),
                    ClientKey = table.Column<string>(type: "nvarchar(300)", maxLength: 300, nullable: false),
                    Registrant = table.Column<string>(type: "nvarchar(300)", maxLength: 300, nullable: true),
                    Year = table.Column<int>(type: "int", nullable: false),
                    Period = table.Column<string>(type: "nvarchar(32)", maxLength: 32, nullable: false),
                    FilingType = table.Column<string>(type: "nvarchar(16)", maxLength: 16, nullable: false),
                    DocumentUrl = table.Column<string>(type: "nvarchar(400)", maxLength: 400, nullable: true),
                    Income = table.Column<decimal>(type: "decimal(18,2)", precision: 18, scale: 2, nullable: true),
                    Expenses = table.Column<decimal>(type: "decimal(18,2)", precision: 18, scale: 2, nullable: true),
                    BillsNamed = table.Column<int>(type: "int", nullable: false),
                    PostedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    FetchedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_LobbyingReport", x => x.FilingUuid);
                });

            migrationBuilder.CreateTable(
                name: "CongressMemberTerm",
                columns: table => new
                {
                    CongressMemberTermId = table.Column<int>(type: "int", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    Bioguide = table.Column<string>(type: "nvarchar(16)", maxLength: 16, nullable: false),
                    Chamber = table.Column<string>(type: "nvarchar(16)", maxLength: 16, nullable: false),
                    State = table.Column<string>(type: "nvarchar(2)", maxLength: 2, nullable: false),
                    District = table.Column<int>(type: "int", nullable: true),
                    Party = table.Column<string>(type: "nvarchar(40)", maxLength: 40, nullable: true),
                    Start = table.Column<DateOnly>(type: "date", nullable: false),
                    End = table.Column<DateOnly>(type: "date", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_CongressMemberTerm", x => x.CongressMemberTermId);
                    table.ForeignKey(
                        name: "FK_CongressMemberTerm_CongressMember_Bioguide",
                        column: x => x.Bioguide,
                        principalTable: "CongressMember",
                        principalColumn: "Bioguide",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "CongressVoteCast",
                columns: table => new
                {
                    CongressVoteId = table.Column<int>(type: "int", nullable: false),
                    Bioguide = table.Column<string>(type: "nvarchar(16)", maxLength: 16, nullable: false),
                    Cast = table.Column<string>(type: "nvarchar(16)", maxLength: 16, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_CongressVoteCast", x => new { x.CongressVoteId, x.Bioguide });
                    table.ForeignKey(
                        name: "FK_CongressVoteCast_CongressVote_CongressVoteId",
                        column: x => x.CongressVoteId,
                        principalTable: "CongressVote",
                        principalColumn: "CongressVoteId",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "LobbyingReportBill",
                columns: table => new
                {
                    LobbyingReportBillId = table.Column<int>(type: "int", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    FilingUuid = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    Written = table.Column<string>(type: "nvarchar(40)", maxLength: 40, nullable: false),
                    TitleWritten = table.Column<string>(type: "nvarchar(300)", maxLength: 300, nullable: true),
                    Congress = table.Column<int>(type: "int", nullable: false),
                    Type = table.Column<string>(type: "nvarchar(10)", maxLength: 10, nullable: false),
                    Number = table.Column<int>(type: "int", nullable: false),
                    Check = table.Column<string>(type: "nvarchar(20)", maxLength: 20, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_LobbyingReportBill", x => x.LobbyingReportBillId);
                    table.ForeignKey(
                        name: "FK_LobbyingReportBill_LobbyingReport_FilingUuid",
                        column: x => x.FilingUuid,
                        principalTable: "LobbyingReport",
                        principalColumn: "FilingUuid",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_CongressBill_Family",
                table: "CongressBill",
                column: "FamilyKey");

            migrationBuilder.CreateIndex(
                name: "IX_CongressCommitteeSeat_Member",
                table: "CongressCommitteeSeat",
                columns: new[] { "Bioguide", "ThomasId" });

            migrationBuilder.CreateIndex(
                name: "IX_CongressMember_Lis",
                table: "CongressMember",
                column: "Lis");

            migrationBuilder.CreateIndex(
                name: "AK_CongressMemberMatch_Tenant_Slug",
                table: "CongressMemberMatch",
                columns: new[] { "TenantId", "MemberSlug" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_CongressMemberTerm_Bioguide",
                table: "CongressMemberTerm",
                column: "Bioguide");

            migrationBuilder.CreateIndex(
                name: "IX_CongressMemberTerm_Seat",
                table: "CongressMemberTerm",
                columns: new[] { "Chamber", "State", "End" });

            migrationBuilder.CreateIndex(
                name: "IX_CongressTradeLink_CongressTradeId",
                table: "CongressTradeLink",
                column: "CongressTradeId");

            migrationBuilder.CreateIndex(
                name: "AK_CongressVote_Roll",
                table: "CongressVote",
                columns: new[] { "Chamber", "Congress", "Session", "Number" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_CongressVote_Bill",
                table: "CongressVote",
                columns: new[] { "Congress", "BillType", "BillNumber" });

            migrationBuilder.CreateIndex(
                name: "IX_CongressVote_Date",
                table: "CongressVote",
                column: "Date");

            migrationBuilder.CreateIndex(
                name: "IX_CongressVoteCast_Member",
                table: "CongressVoteCast",
                column: "Bioguide");

            migrationBuilder.CreateIndex(
                name: "AK_LobbyingClientMatch_Tenant_Ticker_Client",
                table: "LobbyingClientMatch",
                columns: new[] { "TenantId", "Ticker", "ClientKey" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_LobbyingReport_Client_Period",
                table: "LobbyingReport",
                columns: new[] { "ClientKey", "Year", "Period" });

            migrationBuilder.CreateIndex(
                name: "IX_LobbyingReportBill_Bill",
                table: "LobbyingReportBill",
                columns: new[] { "Congress", "Type", "Number" });

            migrationBuilder.CreateIndex(
                name: "IX_LobbyingReportBill_FilingUuid",
                table: "LobbyingReportBill",
                column: "FilingUuid");

            migrationBuilder.AddTenantRowLevelSecurity("CongressMemberMatch", strict: true);
            migrationBuilder.AddTenantRowLevelSecurity("CongressTradeLink", strict: true);
            migrationBuilder.AddTenantRowLevelSecurity("LobbyingClientMatch", strict: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTenantRowLevelSecurity("CongressMemberMatch");
            migrationBuilder.DropTenantRowLevelSecurity("CongressTradeLink");
            migrationBuilder.DropTenantRowLevelSecurity("LobbyingClientMatch");

            migrationBuilder.DropTable(
                name: "CongressBill");

            migrationBuilder.DropTable(
                name: "CongressCommittee");

            migrationBuilder.DropTable(
                name: "CongressCommitteeSeat");

            migrationBuilder.DropTable(
                name: "CongressMemberMatch");

            migrationBuilder.DropTable(
                name: "CongressMemberTerm");

            migrationBuilder.DropTable(
                name: "CongressSourceRun");

            migrationBuilder.DropTable(
                name: "CongressTradeLink");

            migrationBuilder.DropTable(
                name: "CongressVoteCast");

            migrationBuilder.DropTable(
                name: "LobbyingClientMatch");

            migrationBuilder.DropTable(
                name: "LobbyingFetch");

            migrationBuilder.DropTable(
                name: "LobbyingReportBill");

            migrationBuilder.DropTable(
                name: "CongressMember");

            migrationBuilder.DropTable(
                name: "CongressVote");

            migrationBuilder.DropTable(
                name: "LobbyingReport");

            migrationBuilder.DropColumn(
                name: "RelatedAt",
                table: "CongressTrade");

            migrationBuilder.DropColumn(
                name: "RelatedReason",
                table: "CongressTrade");

            migrationBuilder.DropColumn(
                name: "RelatedState",
                table: "CongressTrade");
        }
    }
}
