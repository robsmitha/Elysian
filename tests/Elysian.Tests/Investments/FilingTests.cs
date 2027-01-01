using System.Reflection;
using Elysian.Application.Features.Investments;
using Elysian.Application.Features.Investments.Commands;
using Elysian.Application.Features.Investments.Models;
using Elysian.Application.Features.Investments.Queries;
using Elysian.Application.Interfaces;
using Elysian.Infrastructure.Context;
using Elysian.Infrastructure.Services.Edgar;
using Elysian.Infrastructure.Services.Market;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using static Elysian.Tests.Financial.PlaidTestKit;
using static Elysian.Tests.Investments.FakeEdgar;
using static Elysian.Tests.Investments.MarketTestKit;

namespace Elysian.Tests.Investments
{
    /// <summary>Company filings (docs/investments-data-plan.md, Phase 7): an 8-K in plain words, in "Worth a look" and on the stock page</summary>
    public sealed class FilingTests : IDisposable
    {
        private const long Apple = 320193;

        /// <summary>Monday, Dec 14, 2026: the last 3 weekdays are Dec 14, 11 and 10</summary>
        private static readonly DateOnly Monday = new(2026, 12, 14);

        private readonly TestHost host = new(TestHost.Principal(Me, "me@example.com"));
        private readonly FakeClock clock = new(AfterTheClose);
        private readonly PlatformContext platform = Platform();
        private readonly FakeFinnhub finnhub = new();
        private readonly FakeEdgar edgar = new();
        private readonly MarketDataService market;

        public FilingTests()
        {
            finnhub.Quotes["AAPL"] = Aapl;
            finnhub.Quotes["MSFT"] = Msft;
            finnhub.Quotes["VTI"] = Vti;
            finnhub.Quotes["SPY"] = Spy;
            market = new MarketDataService(platform, finnhub, new MarketApiLimiter(platform, clock), clock, NullLogger<MarketDataService>.Instance);
        }

        public void Dispose()
        {
            platform.Dispose();
            host.Dispose();
        }

        private EdgarFilingsService Filings(MarketJobPacing? pacing = null) =>
            new(platform, edgar, new MarketApiLimiter(platform, clock), pacing ?? new NoWaitPacing(), clock);

        private static CompanyFiling Filed(DateOnly on, params string[] items) => new("8-K", on, items, "https://www.sec.gov/Archives/edgar/data/320193/000032019326000120/x.htm");

        [Fact]
        public void Items_become_plain_words_most_important_first_and_routine_ones_are_left_out()
        {
            Assert.Equal(
                [new FilingItemModel("5.02", "had a director or officer leave or join"), new FilingItemModel("2.02", "reported results")],
                CompanyFilings.Shown(["9.01", "2.02", "5.02"]));
            Assert.Empty(CompanyFilings.Shown(["7.01", "8.01", "9.01", "5.07"]));
            Assert.Null(CompanyFilings.Model(Filed(Monday, "8.01", "9.01")));
        }

        [Fact]
        public void Worth_a_look_counts_an_original_8K_from_the_last_3_weekdays_the_most_important_first()
        {
            var thursday = new DateOnly(2026, 12, 10);
            var wednesday = new DateOnly(2026, 12, 9);

            Assert.Equal(thursday, CompanyFilings.ForAlert([Filed(thursday, "5.02")], Monday)?.FiledOn);
            Assert.Null(CompanyFilings.ForAlert([Filed(wednesday, "1.03")], Monday));
            Assert.Null(CompanyFilings.ForAlert([new("8-K/A", Monday, ["4.02"], "https://www.sec.gov/x")], Monday));
            // On a Saturday the window is Friday, Thursday and Wednesday
            Assert.NotNull(CompanyFilings.ForAlert([Filed(wednesday, "5.02")], new DateOnly(2026, 12, 12)));
            // An older serious one beats a newer notable one
            Assert.Equal("4.02", CompanyFilings.ForAlert([Filed(Monday, "1.01"), Filed(thursday, "4.02")], Monday)!.Items[0].Code);
        }

        private static AlertCandidate Candidate(IReadOnlyList<CompanyFiling> filings, bool newHigh = false, bool reported = false, bool stock = true) =>
            new("AAPL", true, stock,
                new MarketQuote("AAPL", 332.67m, 338.65m, newHigh ? 361m : 340.46m, 331.28m, AfterTheClose, AfterTheClose, true), -240m,
                Metric(AaplMetric),
                reported ? [new EarningsDate(new DateOnly(2026, 12, 10), "amc", 2.1m, 2.3m)] : [],
                false, filings);

        [Fact]
        public void A_serious_filing_comes_before_a_new_high_and_a_notable_one_after_reported_earnings()
        {
            Assert.Equal(AlertKinds.Filing, InvestmentAlerts.Find([Candidate([Filed(Monday, "1.03")], newHigh: true)], -1.11m, Monday).Single().Kind);
            Assert.Equal(AlertKinds.NewHigh, InvestmentAlerts.Find([Candidate([Filed(Monday, "1.01")], newHigh: true)], -1.11m, Monday).Single().Kind);
            Assert.Equal(AlertKinds.Reported, InvestmentAlerts.Find([Candidate([Filed(Monday, "2.02", "9.01")], reported: true)], -1.11m, Monday).Single().Kind);
            // With no report from Finnhub, the 8-K's own "reported results" is the line
            var alert = InvestmentAlerts.Find([Candidate([Filed(Monday, "2.02", "9.01")])], -1.11m, Monday).Single();
            Assert.Equal((AlertKinds.Filing, "2.02"), (alert.Kind, alert.Filing!.Items.Single().Code));
            // A fund files no 8-Ks worth a line
            Assert.Empty(InvestmentAlerts.Find([Candidate([Filed(Monday, "1.03")], stock: false)], -1.11m, Monday));
        }

        [Fact]
        public async Task The_page_says_what_a_held_stock_filed_with_a_link_to_sec_gov()
        {
            HoldingSeeds.Brokerage(host, Me, 1, "mine", ("AAPL", 40, 13_000, "equity"), ("VTI", 10, 3_400, "etf"));
            edgar.Filings[Apple] = [EightK(new DateOnly(2026, 12, 11), "5.02", "9.01"), EightK(new DateOnly(2026, 11, 2), "2.02")];

            var page = await new GetInvestmentsQueryHandler(host.Context, market, Filings(), host.ClaimsPrincipalAccessor).Handle(new GetInvestmentsQuery(), default);

            var alert = Assert.Single(page.Alerts);
            Assert.Equal(("AAPL", AlertKinds.Filing), (alert.Symbol, alert.Kind));
            Assert.Equal(new DateOnly(2026, 12, 11), alert.Filing!.FiledOn);
            Assert.Equal([new FilingItemModel("5.02", "had a director or officer leave or join")], alert.Filing.Items);
            Assert.StartsWith("https://www.sec.gov/Archives/edgar/data/320193/", alert.Filing.Url);
            // A fund isn't looked up: only the stock's company is asked about
            Assert.Equal(["tickers", "cik:320193"], edgar.Asked);
        }

        [Fact]
        public async Task A_stock_page_lists_90_days_of_8Ks_that_say_something_and_a_fund_page_none()
        {
            HoldingSeeds.Brokerage(host, Me, 1, "mine", ("AAPL", 40, 13_000, "equity"), ("VTI", 10, 3_400, "etf"));
            edgar.Filings[Apple] =
            [
                EightK(new DateOnly(2026, 12, 11), "5.02", "9.01"),
                EightK(new DateOnly(2026, 12, 1), "8.01", "9.01"),
                new("8-K/A", new DateOnly(2026, 11, 20), null, ["5.02"], "0000320193-26-000111", "amend.htm"),
                EightK(new DateOnly(2026, 10, 30), "2.02", "9.01"),
                EightK(new DateOnly(2026, 8, 1), "1.01"),
            ];
            var massive = new FakeMassive(() => clock.Now);
            var history = new MarketHistoryService(platform, massive, new MarketApiLimiter(platform, clock), new NoWaitPacing(), clock, new MemoryMarketDayStore());
            var handler = new GetInvestmentStockQueryHandler(host.Context, market, history, Filings(), host.ClaimsPrincipalAccessor);

            var stock = await handler.Handle(new GetInvestmentStockQuery("AAPL"), default);
            var fund = await handler.Handle(new GetInvestmentStockQuery("VTI"), default);

            Assert.Equal([(new DateOnly(2026, 12, 11), false, "5.02"), (new DateOnly(2026, 11, 20), true, "5.02"), (new DateOnly(2026, 10, 30), false, "2.02")],
                stock.Filings!.Select(f => (f.FiledOn, f.Amended, f.Items[0].Code)));
            Assert.Null(fund.Filings);
        }

        [Fact]
        public async Task The_news_page_lists_every_held_and_watched_stocks_8Ks_newest_first_and_a_share_class_once()
        {
            HoldingSeeds.Brokerage(host, Me, 1, "mine", ("AAPL", 40, 13_000, "equity"), ("VTI", 10, 3_400, "etf"));
            host.Context.WatchListItems.AddRange(
                new Domain.Data.WatchListItem { UserId = Me, Symbol = "GOOGL", Name = "ALPHABET INC-CL A", Kind = HoldingKinds.Stock, AddedAt = clock.Now },
                new Domain.Data.WatchListItem { UserId = Me, Symbol = "GOOG", Name = "ALPHABET INC-CL C", Kind = HoldingKinds.Stock, AddedAt = clock.Now },
                new Domain.Data.WatchListItem { UserId = Me, Symbol = "SPY", Name = "SPDR S&P 500", Kind = HoldingKinds.Fund, AddedAt = clock.Now });
            host.Context.SaveChanges();
            edgar.Filings[Apple] =
            [
                EightK(new DateOnly(2026, 12, 11), "5.02", "9.01"),
                EightK(new DateOnly(2026, 12, 1), "8.01", "9.01"),
                EightK(new DateOnly(2026, 8, 1), "1.01"),
            ];
            edgar.Filings[1652044] = [EightK(new DateOnly(2026, 12, 12), "1.01"), EightK(new DateOnly(2026, 10, 28), "2.02")];

            var list = await new GetInvestmentFilingsQueryHandler(host.Context, market, Filings(), host.ClaimsPrincipalAccessor)
                .Handle(new GetInvestmentFilingsQuery(), default);

            // Newest first; Alphabet's filing once, for both classes; the routine 8-K and the one past 90 days left out
            Assert.Equal(
            [
                ("GOOG,GOOGL", false, new DateOnly(2026, 12, 12), "1.01"),
                ("AAPL", true, new DateOnly(2026, 12, 11), "5.02"),
                ("GOOG,GOOGL", false, new DateOnly(2026, 10, 28), "2.02"),
            ], list.Items.Select(i => (string.Join(",", i.Symbols), i.Owned, i.Filing.FiledOn, i.Filing.Items[0].Code)));
            Assert.False(list.Pending);
            // Funds aren't looked up, and the shared company is asked about once
            Assert.Equal(["tickers", "cik:320193", "cik:1652044"], edgar.Asked);
        }

        [Fact]
        public async Task The_news_page_has_no_filings_to_list_with_only_funds_and_asks_the_SEC_nothing()
        {
            HoldingSeeds.Brokerage(host, Me, 1, "mine", ("VTI", 10, 3_400, "etf"));

            var list = await new GetInvestmentFilingsQueryHandler(host.Context, market, Filings(), host.ClaimsPrincipalAccessor)
                .Handle(new GetInvestmentFilingsQuery(), default);

            Assert.Empty(list.Items);
            Assert.Empty(edgar.Asked);
        }

        [Fact]
        public async Task When_the_SEC_refuses_the_news_page_says_so_and_lists_nothing_made_up()
        {
            HoldingSeeds.Brokerage(host, Me, 1, "mine", ("AAPL", 40, 13_000, "equity"));
            edgar.Outcome = EdgarOutcome.Refused;

            var list = await new GetInvestmentFilingsQueryHandler(host.Context, market, Filings(), host.ClaimsPrincipalAccessor)
                .Handle(new GetInvestmentFilingsQuery(), default);

            Assert.Empty(list.Items);
            Assert.True(list.ProviderDown);
        }

        [Fact]
        public async Task Filings_are_saved_and_shared_and_a_share_class_is_asked_about_once()
        {
            edgar.Filings[1652044] = [EightK(Monday, "5.02")];

            var first = await Filings().GetAsync(["GOOGL", "GOOG", "BRK.B", "ZZZZ"], MarketCaller.Page, default);
            edgar.Asked.Clear();
            clock.Now += TimeSpan.FromMinutes(20);
            var again = await Filings().GetAsync(["GOOGL", "GOOG", "BRK.B", "ZZZZ"], MarketCaller.Page, default);

            Assert.Equal(["GOOG", "GOOGL"], first.Values.Where(v => v.Value.Count > 0).Select(v => v.Key).Order());
            // BRK.B is BRK-B to the SEC; ZZZZ isn't listed, so it has none, and the list isn't asked for again
            Assert.True(first.Values.ContainsKey("BRK.B"));
            Assert.Empty(first.Values["ZZZZ"]);
            Assert.Equal(3, first.Fetched);   // the list, Alphabet once, Berkshire
            Assert.Empty(edgar.Asked);
            Assert.Equal(first.Values["GOOG"].Single().Url, again.Values["GOOG"].Single().Url);
        }

        [Fact]
        public void Filings_are_kept_30_minutes_while_companies_file_and_6_hours_otherwise()
        {
            Assert.Equal(TimeSpan.FromMinutes(30), EdgarFilingsService.FreshFor(new DateTimeOffset(2026, 12, 14, 15, 0, 0, TimeSpan.Zero)));   // Mon 10 AM ET
            Assert.Equal(TimeSpan.FromMinutes(30), EdgarFilingsService.FreshFor(new DateTimeOffset(2026, 12, 15, 2, 30, 0, TimeSpan.Zero)));  // Mon 9:30 PM ET
            Assert.Equal(TimeSpan.FromHours(6), EdgarFilingsService.FreshFor(new DateTimeOffset(2026, 12, 15, 4, 0, 0, TimeSpan.Zero)));      // 11 PM ET
            Assert.Equal(TimeSpan.FromHours(6), EdgarFilingsService.FreshFor(new DateTimeOffset(2026, 12, 12, 17, 0, 0, TimeSpan.Zero)));     // Saturday
        }

        [Fact]
        public async Task The_job_refreshes_ahead_so_a_page_never_waits()
        {
            await Filings().GetAsync(["AAPL"], MarketCaller.Job, default);
            edgar.Asked.Clear();

            clock.Now += TimeSpan.FromMinutes(10);
            await Filings().GetAsync(["AAPL"], MarketCaller.Job, default, SaveMarketHistoryCommandHandler.FilingsAhead);
            Assert.Empty(edgar.Asked);   // 20 minutes left: not yet

            clock.Now += TimeSpan.FromMinutes(10);
            await Filings().GetAsync(["AAPL"], MarketCaller.Job, default, SaveMarketHistoryCommandHandler.FilingsAhead);
            Assert.Equal(["cik:320193"], edgar.Asked);
        }

        [Fact]
        public async Task A_page_takes_5_a_second_and_the_job_waits_for_the_rest()
        {
            string[] seven = ["AAPL", "MSFT", "GOOGL", "BRK.B", "SPY", "NVDA", "AMZN"];
            edgar.Companies.AddRange([new(1045810, "NVDA"), new(1018724, "AMZN")]);

            var page = await Filings().GetAsync(seven, MarketCaller.Page, default);
            // The list took one of the first second's 5
            Assert.Equal(5, page.Fetched);
            Assert.Equal(3, page.Waiting.Count);
            Assert.NotNull(page.RetryAfter);

            var pacing = new NoWaitPacing(wait => clock.Now += wait);
            var job = await Filings(pacing).GetAsync(seven, MarketCaller.Job, default);
            Assert.Empty(job.Waiting);
            Assert.Equal(7, job.Values.Count);
        }

        [Fact]
        public async Task When_the_SEC_refuses_every_instance_holds_off_10_minutes_and_shows_what_was_saved()
        {
            edgar.Filings[Apple] = [EightK(Monday, "5.02")];
            await Filings().GetAsync(["AAPL"], MarketCaller.Page, default);
            clock.Now += TimeSpan.FromHours(1);
            edgar.Outcome = EdgarOutcome.Refused;
            edgar.Asked.Clear();

            var refused = await Filings().GetAsync(["AAPL"], MarketCaller.Page, default);
            clock.Now += TimeSpan.FromMinutes(5);
            var held = await Filings().GetAsync(["AAPL"], MarketCaller.Page, default);

            Assert.True(refused.ProviderFailed);
            Assert.Single(refused.Values["AAPL"]);
            Assert.Single(held.Values["AAPL"]);
            Assert.Equal(["cik:320193"], edgar.Asked);   // one refusal, then nothing for 10 minutes
        }

        [Theory]
        [InlineData("0000320193-26-000120", "aapl-20261211.htm", "https://www.sec.gov/Archives/edgar/data/320193/000032019326000120/aapl-20261211.htm")]
        [InlineData("0000320193-26-000120", "../../x.htm", null)]
        [InlineData("0000320193-26-000120", "javascript:alert(1)", null)]
        [InlineData("not-an-accession", "a.htm", null)]
        public void A_link_is_only_ever_to_the_filing_on_sec_gov(string accession, string document, string? url) =>
            Assert.Equal(url, EdgarFilingsService.DocumentUrl(Apple, accession, document));

        [Fact]
        public async Task The_job_line_is_counts_only()
        {
            HoldingSeeds.Brokerage(host, Me, 1, "mine", ("AAPL", 40, 13_000, "equity"));
            var logs = new LineLogger();
            using var factory = LoggerFactory.Create(b => b.AddProvider(logs));
            var handler = new SaveMarketHistoryCommandHandler(host.Context, new IdleHistory(), Filings(), Facts(platform, clock, edgar), factory.CreateLogger<SaveMarketHistoryCommandHandler>());

            var line = await handler.Handle(new SaveMarketHistoryCommand(), default);

            Assert.Equal("filings 2 calls; asked the SEC about 1 company(ies)' past results", line);
            Assert.All(logs.Lines, l => Assert.DoesNotContain("AAPL", l));
        }

        private sealed class IdleHistory : IMarketHistory
        {
            public Task<string> RunAsync(IReadOnlyCollection<string> symbols, CancellationToken cancellationToken) =>
                Task.FromResult(SaveMarketHistoryCommandHandler.NothingToDo);

            public Task<SymbolHistory> FillNowAsync(string symbol, DateOnly today, CancellationToken cancellationToken) =>
                Task.FromResult(new SymbolHistory(HistoryStates.Ready, null, null, null));

            public Task<SymbolHistory> GetAsync(string symbol, bool tracked, DateOnly today, CancellationToken cancellationToken) =>
                Task.FromResult(new SymbolHistory(HistoryStates.Ready, null, null, null));

            public Task<IReadOnlyList<(DateOnly ExDate, decimal Amount)>> GetDividendsAsync(string symbol, DateOnly after, DateOnly through,
                CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<(DateOnly ExDate, decimal Amount)>>([]);

            public Task<IReadOnlyList<CorporateDividend>> GetDividendsForAsync(IReadOnlyCollection<string> symbols, DateOnly exFrom,
                CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<CorporateDividend>>([]);
        }
    }
}
