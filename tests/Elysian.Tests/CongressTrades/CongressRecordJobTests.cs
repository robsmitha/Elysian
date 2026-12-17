using Elysian.Application.Features.CongressTrades;
using Elysian.Application.Features.CongressTrades.Commands;
using Elysian.Application.Features.CongressTrades.Models;
using Elysian.Application.Features.CongressTrades.Queries;
using Elysian.Application.Interfaces;
using Elysian.Domain.Data;
using Elysian.Infrastructure.Context;
using Elysian.Infrastructure.Settings;
using Elysian.Tests.Investments;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using static Elysian.Tests.CongressTrades.CongressTradesTestKit;

namespace Elysian.Tests.CongressTrades
{
    /// <summary>
    /// The record jobs end to end on one database (docs/congress-trades-plan.md, Phases 2 to 5): votes, committee
    /// seats, lobbying, the links, and the page that reads them. Made-up members, companies and bills.
    /// </summary>
    public sealed class CongressRecordJobTests : IDisposable
    {
        private static readonly DateTimeOffset Now = new(2026, 12, 15, 15, 40, 0, TimeSpan.Zero);
        private const string Ada = "Z000001";
        private const string Bo = "Z000002";

        private readonly TestHost host = new();
        private readonly PlatformContext platform;
        private readonly Clock clock = new(Now);
        private readonly FakeCongressGov congressGov = new();
        private readonly FakeSenate senate = new();
        private readonly FakeLda lda = new();
        private readonly FakeMarket market = new();
        private readonly LineLogger logs = new();

        public CongressRecordJobTests()
        {
            platform = new PlatformContext(new DbContextOptionsBuilder<PlatformContext>().UseInMemoryDatabase(host.DatabaseName).Options);
        }

        public void Dispose()
        {
            platform.Dispose();
            host.Dispose();
        }

        private ILogger<T> Log<T>() => new Logger<T>(new LoggerFactory([logs]));

        private Task<string> VotesAsync() =>
            new SaveCongressVotesCommandHandler(platform, congressGov, senate, clock, new NoWaitPacing(), Log<SaveCongressVotesCommandHandler>())
                .Handle(new SaveCongressVotesCommand(), default);

        private Task<string> LobbyingAsync() =>
            new SaveLobbyingCommandHandler(host.Context, platform, lda, congressGov, market, clock, new NoWaitPacing(), Log<SaveLobbyingCommandHandler>())
                .Handle(new SaveLobbyingCommand(), default);

        private Task<string> LinksAsync() =>
            new SaveTradeLinksCommandHandler(host.Context, platform, market, clock, Log<SaveTradeLinksCommandHandler>()).Handle(new SaveTradeLinksCommand(), default);

        private Task<CongressTradesPageModel> PageAsync(params string[] licensed) =>
            new GetCongressTradesPageQueryHandler(host.Context, host.ClaimsPrincipalAccessor,
                Options.Create(new CongressTradesSettings { Tenants = licensed.Length == 0 ? [TestHost.Tenant.Identifier!] : [.. licensed] }),
                host.TenantAccessor, clock).Handle(new GetCongressTradesPageQuery(), default);

        private async Task SeedMembersAsync()
        {
            platform.CongressMembers.AddRange(
                new CongressMember { Bioguide = Ada, Lis = "S901", FirstName = "Ada", LastName = "Example", OfficialName = "Ada Example", Current = true,
                    Terms = [new CongressMemberTerm { Bioguide = Ada, Chamber = "house", State = "ZZ", District = 1, Party = "Independent", Start = new(2025, 1, 3), End = new(2027, 1, 3) }] },
                new CongressMember { Bioguide = Bo, Lis = "S902", FirstName = "Bo", LastName = "Sample", OfficialName = "Bo Sample", Current = true,
                    Terms = [new CongressMemberTerm { Bioguide = Bo, Chamber = "senate", State = "ZZ", Party = "Independent", Start = new(2025, 1, 3), End = new(2031, 1, 3) }] });
            platform.CongressSourceRuns.Add(new CongressSourceRun { Source = CongressSources.LegislatorsCurrent, LastGoodAt = Now.AddHours(-1) });
            await platform.SaveChangesAsync();
        }

        private async Task<CongressTrade> SeedTradeAsync(string ticker = "EXMP", string? bioguide = Ada, DateOnly? traded = null, string slug = "ada-example")
        {
            var trade = new CongressTrade
            {
                Fingerprint = Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N"), MemberSlug = slug, MemberName = slug == "ada-example" ? "Ada Example" : "Bo Sample",
                Chamber = slug == "ada-example" ? "house" : "senate", State = "ZZ", District = slug == "ada-example" ? 1 : null, Ticker = ticker, Asset = "Example Widgets Inc",
                Type = "purchase", AmountRange = "$1,001 - $15,000", TransactionDate = traded ?? new DateOnly(2026, 10, 20),
                DisclosureDate = (traded ?? new DateOnly(2026, 10, 20)).AddDays(20), Bioguide = bioguide, FirstSeenAt = Now, LastSeenAt = Now,
            };
            host.Context.CongressTrades.Add(trade);
            await host.Context.SaveChangesAsync();
            return trade;
        }

        [Fact]
        public async Task Votes_in_both_chambers_are_saved_once_with_senators_found_by_their_senate_id()
        {
            await SeedMembersAsync();
            congressGov.HouseVotes = [new HouseVoteSummary(119, 2, 412, new DateOnly(2026, 12, 11), "Passed", "hr", 1234, null)];
            congressGov.Members[412] = new HouseVoteMembers("On Passage", "Passed", new Dictionary<string, string> { [Ada] = "Yes" });
            congressGov.Bills[("hr", 1234)] = new BillInfo(true, "Example Widget Safety Act", "Z000009", new DateOnly(2026, 2, 3));
            senate.Menu = [new SenateVoteSummary(308, new DateOnly(2026, 12, 15), "H.R. 1234", "On Passage of the Bill", "Passed", "Example Widget Safety Act", 60, 38)];
            senate.Votes[308] = new SenateVoteDetail(308, new DateOnly(2026, 12, 15), "On Passage of the Bill", "Bill Passed", null, "hr", 1234, 60, 38,
                new Dictionary<string, string> { ["S902"] = "No", ["S999"] = "Yes" });

            var line = await VotesAsync();

            var votes = await host.OtherContext().CongressVotes.Include(v => v.Casts).OrderBy(v => v.Chamber).ToListAsync();
            Assert.Equal(["house", "senate"], votes.Select(v => v.Chamber));
            Assert.Equal((Ada, "Yes"), (votes[0].Casts.Single().Bioguide, votes[0].Casts.Single().Cast));
            // The senator the member data doesn't know is left out, never guessed
            Assert.Equal((Bo, "No"), (votes[1].Casts.Single().Bioguide, votes[1].Casts.Single().Cast));
            Assert.Contains("1 votes by senators not known yet left out", line);
            Assert.True(await host.OtherContext().CongressBills.AnyAsync(b => b.Type == "hr" && b.Number == 1234 && b.Title == "Example Widget Safety Act"));
            // The hand-kept list's bills are looked up too
            Assert.Equal(StockTradingBills.All.Count + 1, await host.OtherContext().CongressBills.CountAsync());

            // Three hours later nothing is read again; each vote's members were asked for once
            Assert.Equal("Up to date", await VotesAsync());
            Assert.Equal(1, congressGov.MemberCalls);
            Assert.DoesNotContain(logs.Lines, l => l.Contains("Example") || l.Contains(Ada));
        }

        [Fact]
        public async Task A_seat_opens_the_day_its_seen_closes_when_its_gone_and_a_new_congress_waits_for_new_seats()
        {
            var legislators = new FakeLegislators();
            Task<string> Run() => new SaveCongressCommitteesCommandHandler(platform, legislators, clock, NullLogger<SaveCongressCommitteesCommandHandler>.Instance)
                .Handle(new SaveCongressCommitteesCommand(), default);

            legislators.Seats = ("\"v1\"", [new("HSAS", Ada, null, 3), new("HSAG", Ada, "Chair", 1)]);
            await Run();
            clock.Now = Now.AddDays(1);
            legislators.Seats = ("\"v2\"", [new("HSAS", Ada, null, 3)]);
            await Run();

            var seats = await host.OtherContext().CongressCommitteeSeats.OrderBy(s => s.ThomasId).ToListAsync();
            Assert.Equal(("HSAG", new DateOnly(2026, 12, 15), (DateOnly?)new DateOnly(2026, 12, 15)), (seats[0].ThomasId, seats[0].FirstSeen, seats[0].LastSeen));
            Assert.Equal(("HSAS", new DateOnly(2026, 12, 15), (DateOnly?)null), (seats[1].ThomasId, seats[1].FirstSeen, seats[1].LastSeen));

            // January 5, 2027: the 120th Congress has begun but the file is still the old one's
            clock.Now = new DateTimeOffset(2027, 1, 5, 12, 0, 0, TimeSpan.Zero);
            var line = await Run();
            Assert.Contains("not posted yet", line);
            var closed = await host.OtherContext().CongressCommitteeSeats.SingleAsync(s => s.ThomasId == "HSAS");
            Assert.Equal(new DateOnly(2026, 12, 16), closed.LastSeen);

            // The new seats arrive
            clock.Now = new DateTimeOffset(2027, 1, 20, 12, 0, 0, TimeSpan.Zero);
            legislators.Seats = ("\"v3\"", [new("HSAS", Ada, null, 2)]);
            await Run();
            var open = await host.OtherContext().CongressCommitteeSeats.SingleAsync(s => s.LastSeen == null);
            Assert.Equal((120, new DateOnly(2027, 1, 20)), (open.Congress, open.FirstSeen));
        }

        [Fact]
        public async Task A_company_is_suggested_approved_then_its_reports_link_a_trade_to_a_vote()
        {
            await SeedMembersAsync();
            host.Context.WatchListItems.Add(new WatchListItem { UserId = host.ClaimsPrincipalAccessor.UserId!, Symbol = "EXMP", Name = "Example Widgets Inc", AddedAt = Now });
            await host.Context.SaveChangesAsync();
            var trade = await SeedTradeAsync();
            market.Profiles["EXMP"] = new CompanyProfile("Example Widgets Inc", "NASDAQ", "Example Industry");
            lda.Clients = [new LobbyingClientInfo(101, "EXAMPLE WIDGETS INC."), new LobbyingClientInfo(102, "FIRM ON BEHALF OF EXAMPLE WIDGETS, INC."),
                new LobbyingClientInfo(103, "AMERICAN EXAMPLE WIDGETS ASSOCIATION")];

            // 1. Suggested: one name for the two firms' records, never the trade association
            await LobbyingAsync();
            var suggestion = Assert.Single(await host.OtherContext().LobbyingClientMatches.Where(m => m.ClientKey != "").ToListAsync());
            Assert.Equal(("EXMP", "EXAMPLEWIDGETS", 2, LobbyingClientMatch.Suggested), (suggestion.Ticker, suggestion.ClientKey, suggestion.Records, suggestion.Status));
            Assert.Empty(lda.FilingCalls);

            // Before approval the trade isn't checked, and says why
            await LinksAsync();
            var page = await PageAsync();
            var related = page.Owned.Single().Trades.Single().Related;
            Assert.Equal((RelatedModel.NotChecked, "company not mapped to a lobbying client yet"), (related.State, related.Reason));
            Assert.Equal(1, page.Waiting);

            // 2. Approved: the quarters around the trade are read
            await new SaveLobbyingClientMatchCommandHandler(host.Context, clock).Handle(new SaveLobbyingClientMatchCommand("EXMP", "Example Widgets, Inc.", true), default);
            lda.Filings = [new LobbyingFiling("00000000-0000-0000-0000-000000000001", 101, "EXAMPLE WIDGETS INC.", "EXAMPLE FIRM LLP", 2026, "third_quarter", "Q3",
                "https://lda.gov/filings/public/filing/1/print/", 30000m, null, null, ["H.R. 1234, Example Widget Safety Act; H.R. 5678"])];
            congressGov.Bills[("hr", 1234)] = new BillInfo(true, "Example Widget Safety Act", "Z000009", null);
            congressGov.Bills[("hr", 5678)] = new BillInfo(true, "Example Rural Roads Act", "Z000008", null);
            var house = new CongressVote { Chamber = "house", Congress = 119, Session = 2, Number = 300, Date = new DateOnly(2026, 10, 8), Question = "On Passage",
                Result = "Passed", BillType = "hr", BillNumber = 1234, Casts = [new CongressVoteCast { Bioguide = Ada, Cast = CongressVoteCast.Yes }] };
            platform.CongressVotes.Add(house);
            platform.CongressSourceRuns.AddRange(new CongressSourceRun { Source = CongressSources.HouseVotes, LastGoodAt = Now },
                new CongressSourceRun { Source = CongressSources.SenateVotes, LastGoodAt = Now });
            await platform.SaveChangesAsync();
            clock.Now = Now.AddHours(7);

            await LobbyingAsync();
            Assert.Contains(("EXAMPLE WIDGETS", 2026, "third_quarter"), lda.FilingCalls);
            var report = await host.OtherContext().LobbyingReports.Include(r => r.Bills).SingleAsync();
            Assert.Equal(2, report.BillsNamed);
            Assert.Equal(LobbyingReportBill.Matches, report.Bills.Single(b => b.Number == 1234).Check);
            // "H.R. 5678" has no title beside it: it can't be checked, so it's never linked
            Assert.Equal(LobbyingReportBill.NoTitle, report.Bills.Single(b => b.Number == 5678).Check);

            await LinksAsync();
            page = await PageAsync();
            var row = Assert.Single(page.Links);
            Assert.Equal(("Ada Example", "EXMP", "H.R. 1234", "Example Widget Safety Act", "Yes", (int?)12),
                (row.Member.Name, row.Trade.Ticker, row.Link.Bill, row.Link.BillTitle, row.Link.Vote!.Cast, row.Link.DaysFromVote));
            Assert.Equal("https://www.congress.gov/bill/119th-congress/house-bill/1234", row.Link.BillUrl);
            Assert.Equal(RelatedModel.HasLinks, page.Owned.Single().Trades.Single().Related.State);
            Assert.True(page.Owned.Single().Trades.Single().Watching);
            Assert.DoesNotContain(logs.Lines, l => l.Contains("EXMP") || l.Contains("Example") || l.Contains("EXAMPLE"));
        }

        [Fact]
        public async Task The_page_counts_and_ranks_stocks_never_members_and_shows_nothing_to_an_unlicensed_site()
        {
            await SeedMembersAsync();
            await SeedTradeAsync("AAAA", Ada, new DateOnly(2026, 11, 1));
            await SeedTradeAsync("AAAA", Bo, new DateOnly(2026, 11, 2), slug: "bo-sample");
            var late = await SeedTradeAsync("BBBB", Ada, new DateOnly(2026, 9, 20));
            late.DisclosureDate = new DateOnly(2026, 12, 1);
            await host.Context.SaveChangesAsync();

            var page = await PageAsync();

            Assert.True(page.Licensed);
            Assert.Equal(["AAAA", "BBBB"], page.MostTraded.Select(m => m.Ticker));
            Assert.Equal((2, 2, 2), (page.MostTraded[0].Members, page.MostTraded[0].Trades, page.MostTraded[0].Purchases));
            Assert.Equal((3, 2, 1, 45), (page.OnTime.Disclosed, page.OnTime.OnTime, page.OnTime.Late, page.OnTime.LimitDays));
            Assert.False(page.HasStocks);
            Assert.Empty(page.Owned);
            Assert.Equal(StockTradingBills.All.Count, page.StockTradingBills.Count);
            Assert.NotEmpty(page.Coverage);

            var unlicensed = await PageAsync("robsmitha");
            Assert.False(unlicensed.Licensed);
            Assert.Empty(unlicensed.MostTraded);
            Assert.Equal(0, unlicensed.OnTime.Disclosed);
        }

        [Fact]
        public async Task A_name_chosen_by_hand_goes_on_its_trades_and_they_are_linked_again()
        {
            await SeedMembersAsync();
            var trade = await SeedTradeAsync(bioguide: null);
            trade.RelatedAt = Now;
            host.Context.CongressMemberMatches.Add(new CongressMemberMatch { MemberSlug = "ada-example", Status = CongressMemberMatch.NeedsReview, Candidates = Ada, UpdatedAt = Now });
            await host.Context.SaveChangesAsync();

            await new SaveCongressMemberMatchCommandHandler(host.Context, clock).Handle(new SaveCongressMemberMatchCommand("ada-example", Ada), default);

            var saved = await host.OtherContext().CongressTrades.SingleAsync();
            Assert.Equal((Ada, (DateTimeOffset?)null), (saved.Bioguide, saved.RelatedAt));
            var match = await host.OtherContext().CongressMemberMatches.SingleAsync();
            Assert.Equal((CongressMemberMatch.User, CongressMemberMatch.Matched), (match.Source, match.Status));
        }

        // ---- Fakes

        private sealed class FakeCongressGov : ICongressGov
        {
            public List<HouseVoteSummary> HouseVotes { get; set; } = [];
            public Dictionary<int, HouseVoteMembers> Members { get; } = [];
            public Dictionary<(string, int), BillInfo> Bills { get; } = [];
            public int MemberCalls { get; private set; }

            public Task<CongressSourceResult<IReadOnlyList<HouseVoteSummary>>> GetHouseVotesAsync(int congress, int session, CancellationToken cancellationToken) =>
                Task.FromResult(CongressSourceResult<IReadOnlyList<HouseVoteSummary>>.Ok(session == 2 && congress == 119 ? HouseVotes : []));

            public Task<CongressSourceResult<HouseVoteMembers>> GetHouseVoteMembersAsync(int congress, int session, int number, CancellationToken cancellationToken)
            {
                MemberCalls++;
                return Task.FromResult(Members.TryGetValue(number, out var members)
                    ? CongressSourceResult<HouseVoteMembers>.Ok(members) : CongressSourceResult<HouseVoteMembers>.Not(CongressSourceOutcome.Failed));
            }

            public Task<CongressSourceResult<BillInfo>> GetBillAsync(int congress, string type, int number, CancellationToken cancellationToken) =>
                Task.FromResult(CongressSourceResult<BillInfo>.Ok(Bills.TryGetValue((type, number), out var bill) ? bill : new BillInfo(true, $"Listed bill {number}", null, null)));
        }

        private sealed class FakeSenate : ISenateVotes
        {
            public List<SenateVoteSummary> Menu { get; set; } = [];
            public Dictionary<int, SenateVoteDetail> Votes { get; } = [];

            public Task<CongressSourceResult<IReadOnlyList<SenateVoteSummary>>> GetMenuAsync(int congress, int session, CancellationToken cancellationToken) =>
                Task.FromResult(CongressSourceResult<IReadOnlyList<SenateVoteSummary>>.Ok(session == 2 && congress == 119 ? Menu : []));

            public Task<CongressSourceResult<SenateVoteDetail>> GetVoteAsync(int congress, int session, int number, CancellationToken cancellationToken) =>
                Task.FromResult(CongressSourceResult<SenateVoteDetail>.Ok(Votes[number]));
        }

        private sealed class FakeLda : ILobbyingSource
        {
            public List<LobbyingClientInfo> Clients { get; set; } = [];
            public List<LobbyingFiling> Filings { get; set; } = [];
            public List<(string Name, int Year, string Period)> FilingCalls { get; } = [];

            public Task<CongressSourceResult<IReadOnlyList<LobbyingClientInfo>>> SearchClientsAsync(string name, CancellationToken cancellationToken) =>
                Task.FromResult(CongressSourceResult<IReadOnlyList<LobbyingClientInfo>>.Ok(Clients));

            public Task<CongressSourceResult<IReadOnlyList<LobbyingFiling>>> GetFilingsAsync(string clientName, int year, string period, CancellationToken cancellationToken)
            {
                FilingCalls.Add((clientName, year, period));
                return Task.FromResult(CongressSourceResult<IReadOnlyList<LobbyingFiling>>.Ok(Filings.Where(f => f.Year == year && f.Period == period).ToList()));
            }
        }

        private sealed class FakeLegislators : ILegislatorsSource
        {
            public (string ETag, List<CommitteeSeatInfo> Seats) Seats { get; set; } = ("", []);

            public Task<CongressSourceResult<IReadOnlyList<Legislator>>> GetCurrentAsync(string? etag, CancellationToken cancellationToken) => throw new NotImplementedException();

            public Task<CongressSourceResult<IReadOnlyList<Legislator>>> GetHistoricalAsync(DateOnly endedSince, string? etag, CancellationToken cancellationToken) => throw new NotImplementedException();

            public Task<CongressSourceResult<IReadOnlyList<CommitteeInfo>>> GetCommitteesAsync(string? etag, CancellationToken cancellationToken) =>
                Task.FromResult(CongressSourceResult<IReadOnlyList<CommitteeInfo>>.Ok([new CommitteeInfo("HSAS", "Committee on Armed Services", "house", null, null)], "\"c1\""));

            public Task<CongressSourceResult<IReadOnlyList<CommitteeSeatInfo>>> GetCommitteeMembershipAsync(string? etag, CancellationToken cancellationToken) =>
                Task.FromResult(etag == Seats.ETag
                    ? CongressSourceResult<IReadOnlyList<CommitteeSeatInfo>>.Not(CongressSourceOutcome.NotModified)
                    : CongressSourceResult<IReadOnlyList<CommitteeSeatInfo>>.Ok(Seats.Seats, Seats.ETag));
        }

        private sealed class FakeMarket : IMarketData
        {
            public Dictionary<string, CompanyProfile> Profiles { get; } = [];

            public Task<DataBatch<CompanyProfile>> GetProfilesAsync(IReadOnlyCollection<string> symbols, MarketCaller caller, CancellationToken cancellationToken) =>
                Task.FromResult(new DataBatch<CompanyProfile>(Profiles.Where(p => symbols.Contains(p.Key)).ToDictionary(), new HashSet<string>(), null, false));

            public Task<MarketState> GetMarketStateAsync(MarketCaller caller, CancellationToken cancellationToken) => throw new NotImplementedException();
            public Task<DataBatch<MarketMetric>> GetMetricsAsync(IReadOnlyCollection<string> symbols, MarketCaller caller, CancellationToken cancellationToken, TimeSpan? freshFor = null, bool withKeyNumbers = false) => throw new NotImplementedException();
            public Task<DataBatch<IReadOnlyList<EarningsDate>>> GetEarningsAsync(IReadOnlyCollection<string> symbols, DateOnly today, MarketCaller caller, CancellationToken cancellationToken, TimeSpan? freshFor = null) => throw new NotImplementedException();
            public Task<SymbolSearch> SearchAsync(string query, CancellationToken cancellationToken) => throw new NotImplementedException();
            public Task<IReadOnlySet<string>> SplitOnAsync(IReadOnlyCollection<string> symbols, DateOnly day, CancellationToken cancellationToken) => throw new NotImplementedException();
            public Task<QuoteBatch> GetQuotesAsync(IReadOnlyCollection<string> symbols, MarketState market, MarketCaller caller, CancellationToken cancellationToken) => throw new NotImplementedException();
            public Task<DataBatch<IReadOnlyList<EpsQuarter>>> GetEpsAsync(IReadOnlyCollection<string> symbols, MarketCaller caller, CancellationToken cancellationToken) => throw new NotImplementedException();
            public Task<DataBatch<IReadOnlyList<AnalystRatings>>> GetRatingsAsync(IReadOnlyCollection<string> symbols, MarketCaller caller, CancellationToken cancellationToken) => throw new NotImplementedException();
            public Task<DataBatch<IReadOnlyList<InsiderTrade>>> GetInsiderTradesAsync(IReadOnlyCollection<string> symbols, DateOnly today, MarketCaller caller, CancellationToken cancellationToken, TimeSpan? freshFor = null) => throw new NotImplementedException();
            public Task<DataBatch<IReadOnlyList<NewsHeadline>>> GetNewsAsync(IReadOnlyCollection<string> symbols, DateOnly today, bool marketOpen, MarketCaller caller, CancellationToken cancellationToken, TimeSpan? freshFor = null) => throw new NotImplementedException();
            public Task<PriceHistory> GetClosesAsync(string symbol, DateOnly from, CancellationToken cancellationToken) => throw new NotImplementedException();
            public Task<DataBatch<IReadOnlyList<string>>> GetPeersAsync(IReadOnlyCollection<string> symbols, MarketCaller caller, CancellationToken cancellationToken) => throw new NotImplementedException();
        }
    }
}
