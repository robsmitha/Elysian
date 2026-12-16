using System.Text.RegularExpressions;
using Elysian.Application.Features.CongressTrades;
using Elysian.Application.Features.CongressTrades.Commands;
using Elysian.Domain.Data;
using Elysian.Infrastructure.Context;
using Microsoft.EntityFrameworkCore;
using static Elysian.Application.Features.CongressTrades.Commands.SaveTradeLinksCommandHandler;

namespace Elysian.Tests.CongressTrades
{
    /// <summary>
    /// What ties a trade to its member's record (docs/congress-trades-plan.md, "Rules for linking"), and the three
    /// states that must never look alike: links, nothing found, and not checked. Made-up members and companies.
    /// </summary>
    public class TradeLinksTests
    {
        private static readonly DateOnly Today = new(2026, 12, 15);
        private static readonly DateOnly Traded = new(2026, 10, 20);
        private const string Ada = "Z000001";

        private static CongressTrade Trade(string? bioguide = Ada, string ticker = "EXMP", string chamber = "house") => new()
        {
            CongressTradeId = 1, MemberSlug = "ada-example", MemberName = "Ada Example", Chamber = chamber, State = "ZZ", District = chamber == "house" ? 1 : null,
            Ticker = ticker, Asset = "Example Widgets Inc", Type = "purchase", AmountRange = "$1,001 - $15,000",
            TransactionDate = Traded, DisclosureDate = Traded.AddDays(20), Bioguide = bioguide,
        };

        private static LobbyingReport Report(string uuid, int billsNamed, params (string Type, int Number, string Check)[] bills) => new()
        {
            FilingUuid = uuid, ClientKey = "EXAMPLEWIDGETS", ClientName = "EXAMPLE WIDGETS INC.", Year = 2026, Period = "third_quarter", BillsNamed = billsNamed,
            Bills = [.. bills.Select(b => new LobbyingReportBill { FilingUuid = uuid, Written = b.Type, Congress = 119, Type = b.Type, Number = b.Number, Check = b.Check })],
        };

        private static LinkData Data(
            bool approved = true, bool votesLoaded = true, List<LobbyingReport>? reports = null, bool fetched = true,
            List<CongressVote>? votes = null, Dictionary<(int, string), string>? casts = null, string? industry = "Example Industry",
            List<CongressCommitteeSeat>? seats = null, DateOnly? seatsSince = null, List<CongressBill>? bills = null)
        {
            var quarters = SaveLobbyingCommandHandler.Quarters(Traded.AddDays(-QuarterWindowDays), Today);
            var allBills = bills ?? [];
            return new LinkData
            {
                Clients = new() { ["EXMP"] = [new LobbyingClientMatch { Ticker = "EXMP", ClientKey = "EXAMPLEWIDGETS", Status = approved ? LobbyingClientMatch.Approved : LobbyingClientMatch.Suggested }] },
                ReportsByKey = new() { ["EXAMPLEWIDGETS"] = reports ?? [] },
                Fetched = fetched ? quarters.Select(q => ("EXAMPLEWIDGETS", q.Year, q.Period)).ToHashSet() : [],
                Bills = allBills.ToDictionary(b => (b.Congress, b.Type, b.Number)),
                Families = allBills.Where(b => b.FamilyKey != null).GroupBy(b => b.FamilyKey!).ToDictionary(g => g.Key, g => g.ToList()),
                VotesByBill = (votes ?? []).GroupBy(v => (v.Congress, v.BillType!, v.BillNumber!.Value)).ToDictionary(g => g.Key, g => g.ToList()),
                Casts = (casts ?? []).ToDictionary(c => c.Key, c => c.Value),
                HouseVotesLoaded = votesLoaded,
                SenateVotesLoaded = votesLoaded,
                Industries = industry == null ? [] : new() { ["EXMP"] = industry },
                Seats = new() { [Ada] = seats ?? [] },
                Committees = new() { ["HSAS"] = new CongressCommittee { ThomasId = "HSAS", Name = "Committee on Armed Services", Chamber = "house" } },
                SeatsSince = seatsSince ?? new DateOnly(2026, 1, 1),
            };
        }

        private static CongressVote Vote(int id, string type, int number, DateOnly date) =>
            new() { CongressVoteId = id, Chamber = "house", Congress = 119, Session = 2, Number = id, Date = date, Question = "On Passage", BillType = type, BillNumber = number };

        [Fact]
        public void A_member_not_matched_yet_isnt_checked_and_says_so()
        {
            var (links, reasons) = Work(Trade(bioguide: null), Data(), Today);
            Assert.Empty(links);
            Assert.Equal(["member not matched yet"], reasons);
        }

        [Fact]
        public void A_report_naming_a_bill_the_member_voted_on_is_a_link_with_the_days_between_when_near()
        {
            var data = Data(reports: [Report("f-1", 3, ("hr", 1234, LobbyingReportBill.Matches))],
                votes: [Vote(7, "hr", 1234, Traded.AddDays(-12))], casts: new() { [(7, Ada)] = CongressVoteCast.Yes });

            var (links, reasons) = Work(Trade(), data, Today);

            var link = Assert.Single(links);
            Assert.Empty(reasons);
            Assert.Equal(CongressTradeLink.Lobbying, link.Kind);
            Assert.Equal(("hr", 1234, 3, CongressVoteCast.Yes, (int?)12), (link.BillType, link.BillNumber!.Value, link.BillsInReport!.Value, link.Cast, link.DaysFromVote));
            Assert.Equal("EXAMPLE WIDGETS INC.'s Q3 2026 lobbying report names H.R. 1234 among 3 bills", link.Basis);
        }

        [Fact]
        public void A_vote_far_from_the_trade_is_still_a_link_but_without_days()
        {
            var data = Data(reports: [Report("f-1", 1, ("hr", 1234, LobbyingReportBill.Matches))],
                votes: [Vote(7, "hr", 1234, Traded.AddDays(-200))], casts: new() { [(7, Ada)] = CongressVoteCast.No });

            var link = Assert.Single(Work(Trade(), data, Today).Links);
            Assert.Null(link.DaysFromVote);
        }

        [Fact]
        public void A_bill_whose_title_disagrees_or_the_member_didnt_vote_on_makes_no_link()
        {
            var data = Data(reports: [Report("f-1", 2, ("hr", 1234, LobbyingReportBill.TitleDisagrees), ("hr", 5678, LobbyingReportBill.Matches))],
                votes: [Vote(7, "hr", 1234, Traded), Vote(8, "hr", 5678, Traded)], casts: new() { [(7, Ada)] = CongressVoteCast.Yes });

            var (links, reasons) = Work(Trade(), data, Today);
            Assert.Empty(links);
            Assert.Empty(reasons);
        }

        [Fact]
        public void The_same_bill_under_another_number_counts_and_says_so()
        {
            var family = CongressBills.Family(119, "Example Farm Act of 2026", "Z000009");
            var data = Data(reports: [Report("f-1", 1, ("s", 42, LobbyingReportBill.Matches))],
                bills: [new CongressBill { Congress = 119, Type = "s", Number = 42, Title = "Example Farm Act of 2026", FamilyKey = family },
                        new CongressBill { Congress = 119, Type = "hr", Number = 99, Title = "Example Farm Act of 2026", FamilyKey = family }],
                votes: [Vote(7, "hr", 99, Traded.AddDays(3))], casts: new() { [(7, Ada)] = CongressVoteCast.Yes });

            var link = Assert.Single(Work(Trade(), data, Today).Links);
            Assert.Equal(("s", 42), (link.BillType, link.BillNumber!.Value));
            Assert.Contains("H.R. 99, the same bill under another number", link.Note);
            Assert.Equal(-3, link.DaysFromVote);
        }

        [Fact]
        public void The_report_naming_the_fewest_bills_is_kept_for_each_bill()
        {
            var data = Data(reports: [Report("broad", 40, ("hr", 1234, LobbyingReportBill.Matches)), Report("narrow", 2, ("hr", 1234, LobbyingReportBill.Matches))],
                votes: [Vote(7, "hr", 1234, Traded)], casts: new() { [(7, Ada)] = CongressVoteCast.Yes });

            var link = Assert.Single(Work(Trade(), data, Today).Links);
            Assert.Equal("narrow", link.FilingUuid);
        }

        [Fact]
        public void A_company_waiting_for_a_decision_isnt_checked_but_a_rejected_one_has_nothing_to_check()
        {
            var waiting = Work(Trade(), Data(approved: false, industry: null), Today);
            Assert.Contains("company not mapped to a lobbying client yet", waiting.Reasons);

            var rejected = Data(industry: null);
            rejected.Clients["EXMP"][0].Status = LobbyingClientMatch.Rejected;
            var (links, reasons) = Work(Trade(), rejected, Today);
            Assert.Empty(links);
            Assert.Empty(reasons);
        }

        [Fact]
        public void Quarters_not_read_yet_and_votes_not_loaded_are_reasons_not_nothing_found()
        {
            Assert.Contains(Work(Trade(), Data(fetched: false, industry: null), Today).Reasons, r => r.StartsWith("lobbying not loaded for Q3 2026", StringComparison.Ordinal) || r.Contains("Q3 2026"));
            Assert.Contains("votes not loaded yet", Work(Trade(), Data(votesLoaded: false, industry: null), Today).Reasons);
        }

        [Fact]
        public void A_seat_on_a_covering_committee_on_the_trade_date_is_a_committee_link()
        {
            var seat = new CongressCommitteeSeat { ThomasId = "HSAS", Bioguide = Ada, Congress = 119, FirstSeen = new DateOnly(2026, 2, 1) };
            var data = Data(approved: false, industry: "Aerospace & Defense", seats: [seat]);
            data.Clients.Clear();
            data.Clients["EXMP"] = [new LobbyingClientMatch { Ticker = "EXMP", ClientKey = "", Status = LobbyingClientMatch.Suggested }];

            var (links, reasons) = Work(Trade(), data, Today);

            var link = Assert.Single(links);
            Assert.Equal(CongressTradeLink.Committee, link.Kind);
            Assert.Equal("Sat on the Committee on Armed Services on the trade date; the list of committees by industry includes it for Aerospace & Defense", link.Basis);
            Assert.Empty(reasons);
        }

        [Fact]
        public void A_seat_that_ended_before_the_trade_is_no_link()
        {
            var seat = new CongressCommitteeSeat { ThomasId = "HSAS", Bioguide = Ada, Congress = 119, FirstSeen = new DateOnly(2026, 2, 1), LastSeen = new DateOnly(2026, 9, 1) };
            var other = new CongressCommitteeSeat { ThomasId = "HSAG", Bioguide = Ada, Congress = 119, FirstSeen = new DateOnly(2026, 2, 1) };
            var data = Data(approved: false, industry: "Aerospace & Defense", seats: [seat, other]);
            data.Clients.Clear();
            data.Clients["EXMP"] = [new LobbyingClientMatch { Ticker = "EXMP", ClientKey = "", Status = LobbyingClientMatch.Suggested }];

            Assert.Empty(Work(Trade(), data, Today).Links);
        }

        [Fact]
        public void A_trade_before_committees_were_first_recorded_says_so()
        {
            var data = Data(approved: false, industry: "Aerospace & Defense", seatsSince: new DateOnly(2026, 12, 1));
            data.Clients.Clear();

            var reasons = Work(Trade(), data, Today).Reasons;
            Assert.Contains("committees before Dec 1, 2026 weren't recorded", reasons);
        }

        // ---- Wording: facts and dates only

        private static readonly Regex Forbidden = new(
            @"\b(suspicious|suspect|corrupt\w*|insider|caus\w*|because|due to|led to|in exchange|profit\w*|score|rank(ing)? of members|worst|best|shady|red flag|conflict of interest)\b",
            RegexOptions.IgnoreCase);

        [Fact]
        public void The_words_a_link_can_say_are_facts_and_dates_only()
        {
            var root = FindRoot();
            var folder = Path.Combine(root, "src", "Application", "Features", "CongressTrades");
            var problems = new List<string>();
            foreach (var file in Directory.GetFiles(folder, "*.cs", SearchOption.AllDirectories))
            {
                // Only the text a person can see: string literals
                foreach (Match literal in Regex.Matches(File.ReadAllText(file), "\\$?\"(?:[^\"\\\\]|\\\\.)*\""))
                {
                    var found = Forbidden.Match(literal.Value);
                    if (found.Success) problems.Add($"{Path.GetFileName(file)}: {literal.Value}");
                }
            }
            Assert.Empty(problems);
        }

        // ---- Shared tables hold public facts only

        [Fact]
        public void The_shared_tables_hold_no_site_person_or_trade()
        {
            using var host = new TestHost();
            var context = host.Context;
            var shared = new[]
            {
                typeof(CongressMember), typeof(CongressMemberTerm), typeof(CongressSourceRun), typeof(CongressBill), typeof(CongressVote),
                typeof(CongressVoteCast), typeof(CongressCommittee), typeof(CongressCommitteeSeat), typeof(LobbyingReport), typeof(LobbyingReportBill), typeof(LobbyingFetch),
            };
            var forbidden = new[] { "tenant", "user", "ticker", "trade", "slug", "amount", "email" };
            foreach (var type in shared)
            {
                var entity = context.Model.FindEntityType(type)!;
                var columns = entity.GetProperties().Select(p => p.Name).ToList();
                Assert.DoesNotContain(columns, c => forbidden.Any(f => c.Contains(f, StringComparison.OrdinalIgnoreCase)));
                Assert.Contains(entity.GetTableName(), RowLevelSecurity.UnprotectedTables);
            }
            foreach (var table in new[] { "CongressTrade", "CongressTradeLink", "CongressTradeSync", "CongressMemberMatch", "LobbyingClientMatch" })
            {
                Assert.Contains(table, RowLevelSecurity.ProtectedTables);
            }
        }

        private static string FindRoot()
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir != null && !File.Exists(Path.Combine(dir.FullName, "src", "Elysian.csproj"))) dir = dir.Parent;
            return dir?.FullName ?? throw new InvalidOperationException("No repository root");
        }
    }
}
