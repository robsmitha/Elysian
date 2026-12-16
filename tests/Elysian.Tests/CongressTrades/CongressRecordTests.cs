using Elysian.Application.Features.CongressTrades;
using Elysian.Application.Features.CongressTrades.Commands;
using Elysian.Domain.Data;
using Elysian.Infrastructure.Services.CongressTrades;

namespace Elysian.Tests.CongressTrades
{
    /// <summary>
    /// The public record's small rules (docs/congress-trades-plan.md, Phases 2 to 5): sessions, bill numbers in
    /// lobbying reports and whether their titles fit, company names, members, and how votes are written. Made-up
    /// people and companies only.
    /// </summary>
    public class CongressRecordTests
    {
        // ---- Calendar

        [Theory]
        [InlineData(2026, 12, 15, 119, 2)]
        [InlineData(2027, 1, 2, 119, 2)]   // The old Congress runs to noon on January 3
        [InlineData(2027, 1, 3, 120, 1)]
        [InlineData(2025, 6, 1, 119, 1)]
        public void A_date_falls_in_one_congress_and_session(int year, int month, int day, int congress, int session)
        {
            Assert.Equal((congress, session), CongressCalendar.For(new DateOnly(year, month, day)));
        }

        [Fact]
        public void The_session_before_is_read_for_two_weeks_after_a_new_one_starts()
        {
            Assert.Contains((119, 2), CongressCalendar.SessionsToRead(new DateOnly(2027, 1, 10)));
            Assert.Contains((120, 1), CongressCalendar.SessionsToRead(new DateOnly(2027, 1, 10)));
            Assert.DoesNotContain((119, 2), CongressCalendar.SessionsToRead(new DateOnly(2027, 2, 10)));
            Assert.Equal(2026, CongressCalendar.YearOf(119, 2));
        }

        [Fact]
        public void Lobbying_quarters_whose_reports_are_due_are_read_newest_first()
        {
            var quarters = SaveLobbyingCommandHandler.Quarters(new DateOnly(2026, 5, 10), new DateOnly(2026, 12, 15));
            Assert.Equal([(2026, "second_quarter"), (2026, "third_quarter")], quarters.Select(q => (q.Year, q.Period)));
            // Q4 ends December 31 and its reports are due January 20
            Assert.DoesNotContain(quarters, q => q.Period == "fourth_quarter");
            Assert.Equal("Q3 2026", SaveLobbyingCommandHandler.QuarterLabel(2026, "third_quarter"));
        }

        // ---- Bill numbers in report text

        [Fact]
        public void Numbers_written_together_share_the_title_beside_them()
        {
            var found = BillNumbers.Find("Issues related to H.R.8800/S.4784, the National Defense Authorization Act for Fiscal Year 2027.");
            Assert.Equal([("hr", 8800), ("s", 4784)], found.Select(f => (f.Type, f.Number)));
            Assert.All(found, f => Assert.Contains("Defense Authorization", f.Beside));
        }

        [Fact]
        public void A_title_before_the_number_counts_too()
        {
            var found = BillNumbers.Find("Example Widget Safety Act (HR 1234); tariffs on imported widgets.");
            var bill = Assert.Single(found);
            Assert.Equal(("hr", 1234), (bill.Type, bill.Number));
            Assert.Contains("Widget Safety", bill.Beside);
            Assert.DoesNotContain("tariffs", bill.Beside);
        }

        [Fact]
        public void Kinds_of_bill_are_told_apart_and_US_isnt_a_senate_bill()
        {
            var found = BillNumbers.Find("H.J.Res. 12, S. Con. Res. 3 and H.Res.1075; 15 U.S.C. 78 and U.S. 2 markets");
            Assert.Equal([("hjres", 12), ("sconres", 3), ("hres", 1075)], found.Select(f => (f.Type, f.Number)));
        }

        [Fact]
        public void A_number_whose_title_disagrees_is_never_taken_for_its_neighbor()
        {
            const string ndaa = "National Defense Authorization Act for Fiscal Year 2027";
            const string other = "Example Rural Broadband Expansion Act";
            // The report means 8800 (the defense bill) but writes 8880
            var found = BillNumbers.Find("S. 4784, H.R. 8880, National Defense Authorization Act");
            Assert.Equal(LobbyingReportBill.Matches, BillNumbers.Check(found[0].Beside, ndaa));
            Assert.Equal(LobbyingReportBill.TitleDisagrees, BillNumbers.Check(found[1].Beside, other));
            Assert.Equal(LobbyingReportBill.Matches, BillNumbers.Check("FY27 NDAA", ndaa));
            Assert.Equal(LobbyingReportBill.NoTitle, BillNumbers.Check("", ndaa));
        }

        [Fact]
        public void A_bill_and_its_twin_share_a_family_only_with_the_same_title_and_sponsor()
        {
            var house = CongressBills.Family(119, "Example Farm Act of 2026", "Z000001");
            Assert.Equal(house, CongressBills.Family(119, "Example Farm Act of 2026", "z000001"));
            Assert.NotEqual(house, CongressBills.Family(119, "Example Farm Act of 2026", "Z000002"));
            Assert.NotEqual(house, CongressBills.Family(120, "Example Farm Act of 2026", "Z000001"));
            Assert.Null(CongressBills.Family(119, "Example Farm Act of 2026", null));
        }

        [Fact]
        public void Bill_labels_and_links_are_congress_govs()
        {
            Assert.Equal("H.R. 1234", BillNumbers.Label("hr", 1234));
            Assert.Equal("https://www.congress.gov/bill/119th-congress/senate-bill/42", BillNumbers.Url(119, "s", 42));
            Assert.Equal("hjres", BillNumbers.Type("H. J. Res."));
            Assert.Null(BillNumbers.Type("PN"));
        }

        // ---- Company names

        [Theory]
        [InlineData("EXAMPLE WIDGETS INC.", "Example Widgets Inc", true)]
        [InlineData("Example Widgets, Inc.", "Example Widgets Inc", true)]
        [InlineData("LAWFIRM LLP ON BEHALF OF EXAMPLE WIDGETS, INC.", "Example Widgets Inc", true)]
        [InlineData("EXAMPLE WIDGETS SERVICES, INC.", "Example Widgets Inc", true)]
        [InlineData("AMERICAN EXAMPLE WIDGETS ASSOCIATION", "Example Widgets Inc", false)]
        [InlineData("EXAMPLE WIDGETS FOUNDATION", "Example Widgets Inc", false)]
        [InlineData("AT&T SERVICES, INC.", "AT&T Inc", true)]
        public void A_lobbying_client_is_the_company_only_when_its_name_is(string client, string company, bool expected)
        {
            Assert.Equal(expected, LobbyingNames.IsCompany(client, company));
        }

        [Fact]
        public void Every_firms_record_for_a_company_shares_one_key()
        {
            Assert.Equal("EXAMPLEWIDGETS", LobbyingNames.Key("Example Widgets, Inc."));
            Assert.Equal(LobbyingNames.Key("EXAMPLE WIDGETS INC."), LobbyingNames.Key("SOME FIRM ON BEHALF OF EXAMPLE WIDGETS INC"));
            Assert.Equal("EXAMPLE WIDGETS", LobbyingNames.SearchTerm("The Example Widgets Corporation"));
        }

        // ---- Members

        private static CongressMember Member(string bioguide, string first, string last, params CongressMemberTerm[] terms) =>
            new() { Bioguide = bioguide, FirstName = first, LastName = last, OfficialName = $"{first} {last}", Terms = [.. terms] };

        private static CongressMemberTerm Term(string chamber, string state, int? district, string start, string end) =>
            new() { Chamber = chamber, State = state, District = district, Start = DateOnly.Parse(start), End = DateOnly.Parse(end), Party = "Independent" };

        [Fact]
        public void A_member_who_moved_from_the_house_to_the_senate_is_matched_in_both_seats()
        {
            var ada = Member("Z000001", "Ada", "Example",
                Term("house", "ZZ", 1, "2025-01-03", "2026-11-30"),
                Term("senate", "ZZ", null, "2026-11-30", "2029-01-03"));
            var other = Member("Z000002", "Bo", "Sample", Term("house", "ZZ", 1, "2023-01-03", "2025-01-03"));

            var (bioguide, candidates) = MemberMatching.Match(
            [
                new("Ada Example", "house", "ZZ", 1, new DateOnly(2026, 11, 17)),
                new("Ada Example", "senate", "ZZ", null, new DateOnly(2026, 12, 2)),
            ], [ada, other]);

            Assert.Equal("Z000001", bioguide);
            Assert.Empty(candidates);
        }

        [Fact]
        public void Two_members_of_the_same_name_in_the_seat_go_to_the_person()
        {
            var one = Member("Z000001", "Ada", "Example", Term("senate", "ZZ", null, "2025-01-03", "2031-01-03"));
            var two = Member("Z000003", "Cy", "Example", Term("senate", "ZZ", null, "2023-01-03", "2029-01-03"));

            var (bioguide, candidates) = MemberMatching.Match([new("Example", "senate", "ZZ", null, new DateOnly(2026, 6, 1))], [one, two]);

            Assert.Null(bioguide);
            Assert.Equal(["Z000001", "Z000003"], candidates);
        }

        [Fact]
        public void Names_are_compared_without_accents_titles_or_suffixes()
        {
            var member = Member("Z000004", "José", "Ñandú-Example");
            Assert.True(MemberMatching.NameFits("Hon. Jose Nandu Example Jr.", member));
            Assert.False(MemberMatching.NameFits("Jose Example", member));
        }

        // ---- Votes

        [Theory]
        [InlineData("Yea", "Yes")]
        [InlineData("Aye", "Yes")]
        [InlineData("Nay", "No")]
        [InlineData("No", "No")]
        [InlineData("Not Voting", "NotVoting")]
        [InlineData("Present", "Present")]
        [InlineData("Example", null)]
        public void Both_chambers_ways_of_writing_a_vote_come_out_the_same(string written, string? cast)
        {
            Assert.Equal(cast, CongressGovClient.Cast(written));
        }

        [Fact]
        public void Senate_dates_are_read_in_the_sessions_year()
        {
            Assert.Equal(new DateOnly(2026, 12, 15), SenateVotesClient.MenuDate("15-Dec", 2026, 2));
            Assert.Equal(new DateOnly(2027, 1, 2), SenateVotesClient.MenuDate("02-Jan", 2026, 2));
            Assert.Equal(new DateOnly(2026, 12, 14), SenateVotesClient.LongDate("December 14, 2026,  05:22 PM"));
            Assert.Null(SenateVotesClient.MenuDate("soon", 2026, 2));
        }

        [Fact]
        public void A_senate_vote_on_a_bill_named_only_in_the_list_is_still_tied_to_it()
        {
            Assert.Equal(("hr", (int?)1234), SaveCongressVotesCommandHandler.FromIssue("H.R. 1234"));
            Assert.Equal(((string?)null, (int?)null), SaveCongressVotesCommandHandler.FromIssue("PN123"));
        }

        // ---- Committees

        [Fact]
        public void A_subcommittee_counts_for_its_committee()
        {
            var defense = CommitteeCoverage.For("Aerospace & Defense");
            Assert.Contains("HSAS", defense);
            Assert.True(CommitteeCoverage.Covers(defense, "HSAS28", "HSAS"));
            Assert.False(CommitteeCoverage.Covers(defense, "HSAG", null));
            Assert.Empty(CommitteeCoverage.For("Example Industry"));
        }

        [Fact]
        public void The_seat_cursor_keeps_the_day_the_congress_and_the_file_it_started_with()
        {
            var cursor = SaveCongressCommitteesCommandHandler.WriteCursor(new DateOnly(2027, 1, 2), 120, "\"abc\"");
            Assert.Equal((new DateOnly(2027, 1, 2), 120, "\"abc\""), SaveCongressCommitteesCommandHandler.ReadCursor(cursor));
            Assert.Equal((null, null, ""), SaveCongressCommitteesCommandHandler.ReadCursor(null));
        }

        [Fact]
        public void The_stock_trading_bills_are_a_short_hand_kept_list()
        {
            Assert.InRange(StockTradingBills.All.Count, 1, 20);
            Assert.Equal(StockTradingBills.All.Count, StockTradingBills.All.Distinct().Count());
            Assert.All(StockTradingBills.All, b => Assert.NotNull(BillNumbers.Type(BillNumbers.Label(b.Type, b.Number).Split(' ')[0])));
        }
    }
}
