using Elysian.Application.Features.Investments;
using Elysian.Application.Features.Investments.Commands;
using Elysian.Application.Interfaces;
using Elysian.Domain.Data;
using Elysian.Domain.Responses.Finnhub;
using Elysian.Infrastructure.Context;
using Elysian.Infrastructure.Services.Market;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using static Elysian.Tests.Financial.PlaidTestKit;
using static Elysian.Tests.Investments.MarketTestKit;

namespace Elysian.Tests.Investments
{
    /// <summary>What was expected, when results came out and what was sold short, kept from the day each is seen (docs/market-daily-plan.md, Release 1)</summary>
    public sealed class MarketFactsTests : IDisposable
    {
        private static readonly DateOnly Dec14 = new(2026, 12, 14);
        private static readonly DateOnly Jan26 = new(2027, 1, 26);

        private readonly FakeClock clock = new(AfterTheClose);
        private readonly PlatformContext platform = Platform();
        private readonly FakeEdgar edgar = new();

        public void Dispose() => platform.Dispose();

        private MarketFactsService Kept() => Facts(platform, clock, edgar);
        private DateOnly Today => MarketTime.NewYorkDate(clock.Now);

        private Task<int> Calendar(string symbol, params EarningsDate[] dates) =>
            Kept().SaveCalendarsAsync(new Dictionary<string, IReadOnlyList<EarningsDate>> { [symbol] = dates }, Today, default);

        private Task<int> Filed(string symbol, params CompanyFiling[] filings) =>
            Kept().SaveFilingsAsync(new Dictionary<string, IReadOnlyList<CompanyFiling>> { [symbol] = filings }, default);

        /// <summary>An 8-K accepted at this New York time (winter: five hours behind UTC)</summary>
        private static CompanyFiling Release(DateOnly day, int hour, int minute, string accession = "000032019327000005", string form = "8-K", string item = "2.02") =>
            new(form, day, [item, "9.01"], $"https://www.sec.gov/Archives/edgar/data/320193/{accession}/a.htm",
                new DateTimeOffset(day.ToDateTime(new TimeOnly(hour, minute)), TimeSpan.FromHours(-5)));

        private List<MarketEarningsEstimate> Estimates() => [.. platform.MarketEarningsEstimates.AsNoTracking().OrderBy(e => e.SavedAt)];
        private List<MarketEarningsResult> Results() => [.. platform.MarketEarningsResults.AsNoTracking().OrderBy(r => r.ReportedOn)];

        // ---- Estimates

        [Fact]
        public async Task An_estimate_is_kept_when_it_changes_and_not_when_it_doesn_t()
        {
            Assert.Equal(1, await Calendar("ACME", new EarningsDate(Jan26, "after-close", 1.20m, null, 5_000_000m)));
            clock.Now += TimeSpan.FromDays(1);
            Assert.Equal(0, await Calendar("ACME", new EarningsDate(Jan26, "after-close", 1.20m, null, 5_000_000m)));
            clock.Now += TimeSpan.FromDays(1);
            Assert.Equal(1, await Calendar("ACME", new EarningsDate(Jan26, "after-close", 1.25m, null, 5_000_000m)));

            Assert.Equal([(Dec14, 1.20m), (Dec14.AddDays(2), 1.25m)], Estimates().Select(e => (e.SeenOn, e.EpsEstimate!.Value)));
        }

        [Fact]
        public async Task When_a_report_moves_the_newest_date_seen_is_the_one_expected_even_if_it_moves_back()
        {
            await Calendar("ACME", new EarningsDate(Jan26, null, 1.20m, null));
            clock.Now += TimeSpan.FromDays(1);
            await Calendar("ACME", new EarningsDate(Jan26.AddDays(2), null, 1.20m, null));
            Assert.Equal(Jan26.AddDays(2), EarningsFacts.Current(Estimates(), Jan26)!.ReportDate);

            // Back again the same evening: two rows seen on one day, and the later one wins
            clock.Now += TimeSpan.FromMinutes(40);
            await Calendar("ACME", new EarningsDate(Jan26, null, 1.20m, null));

            Assert.Equal(3, Estimates().Count);
            Assert.Equal(Jan26, EarningsFacts.Current(Estimates(), Jan26)!.ReportDate);
        }

        [Fact]
        public async Task A_report_that_is_out_adds_no_estimate_and_two_dates_for_one_report_keep_the_sooner()
        {
            await Calendar("ACME", new EarningsDate(Dec14, "before-open", 1m, 1.1m), new EarningsDate(Jan26, null, 1.2m, null), new EarningsDate(Jan26.AddDays(3), null, 1.2m, null),
                new EarningsDate(Jan26.AddDays(91), null, 1.3m, null));

            Assert.Equal([Jan26, Jan26.AddDays(91)], Estimates().Select(e => e.ReportDate).Order());
        }

        // ---- Results

        [Theory]
        [InlineData(7, 0, "before-open")]
        [InlineData(9, 29, "before-open")]
        [InlineData(9, 30, "during")]
        [InlineData(15, 59, "during")]
        [InlineData(16, 0, "after-close")]
        [InlineData(21, 30, "after-close")]
        public async Task The_day_and_time_come_from_when_the_SEC_accepted_the_8K(int hour, int minute, string when)
        {
            Assert.Equal(1, await Filed("ACME", Release(Dec14, hour, minute)));

            var result = Assert.Single(Results());
            Assert.Equal((Dec14, when, "000032019327000005", Today), (result.ReportedOn, result.When, result.Accession, result.FirstSeenOn));
        }

        [Fact]
        public void An_early_close_and_a_closed_day_count_as_after_the_close()
        {
            Assert.Equal((new DateOnly(2026, 11, 27), "after-close"), ResultTimes.Of(new DateTimeOffset(2026, 11, 27, 13, 5, 0, TimeSpan.FromHours(-5))));
            Assert.Equal((new DateOnly(2026, 12, 25), "after-close"), ResultTimes.Of(new DateTimeOffset(2026, 12, 25, 8, 0, 0, TimeSpan.FromHours(-5))));
            Assert.Equal(new DateOnly(2026, 12, 28), ResultTimes.ReactionDay(new DateOnly(2026, 12, 25), "after-close"));
            Assert.Null(ResultTimes.ReactionDay(Dec14, null));
        }

        [Fact]
        public async Task Only_an_8K_with_results_counts_and_an_amendment_isn_t_the_release()
        {
            Assert.Equal(0, await Filed("ACME", Release(Dec14, 7, 0, item: "5.02"), Release(Dec14, 7, 0, form: "8-K/A")));
            Assert.Empty(Results());
        }

        [Fact]
        public async Task Finnhubs_figures_and_the_SECs_time_a_day_apart_become_one_result_whichever_comes_first()
        {
            // Finnhub first, on Friday; the SEC then says Monday morning
            var friday = new DateOnly(2026, 12, 11);
            await Calendar("ACME", new EarningsDate(friday, "after-close", 1.20m, 1.31m, 5m, 6m));
            await Filed("ACME", Release(Dec14, 7, 0));
            // The other way round
            await Filed("BOLT", Release(friday, 16, 5, "000078901927000002"));
            await Calendar("BOLT", new EarningsDate(Dec14, "before-open", 2.00m, 1.90m));

            var results = Results();
            Assert.Equal(2, results.Count);
            var acme = results.Single(r => r.Symbol == "ACME");
            Assert.Equal((Dec14, "before-open", 1.31m, 1.20m, 6m, 5m), (acme.ReportedOn, acme.When, acme.EpsActual, acme.EpsEstimate, acme.RevenueActual, acme.RevenueEstimate));
            var bolt = results.Single(r => r.Symbol == "BOLT");
            Assert.Equal((friday, "after-close", 1.90m), (bolt.ReportedOn, bolt.When, bolt.EpsActual));
        }

        [Fact]
        public async Task An_early_announcement_and_the_results_are_both_kept_and_reading_again_adds_nothing()
        {
            CompanyFiling[] two = [Release(new DateOnly(2026, 12, 1), 8, 0, "000032019327000001"), Release(Dec14, 8, 0)];
            Assert.Equal(2, await Filed("ACME", two));
            Assert.Equal(0, await Filed("ACME", two));
            await Calendar("ACME", new EarningsDate(Dec14, "before-open", 1m, 2m));

            Assert.Equal([null, 2m], Results().Select(r => r.EpsActual));
        }

        [Fact]
        public async Task Past_results_are_asked_for_once_a_company_and_shared_by_its_share_classes()
        {
            edgar.Filings[1652044] = [FakeEdgar.EightK(new DateOnly(2026, 10, 27), "2.02", "9.01"), FakeEdgar.EightK(new DateOnly(2026, 7, 28), "2.02"), FakeEdgar.EightK(new DateOnly(2026, 6, 1), "5.02")];

            var first = await Kept().BackfillResultsAsync(["GOOG", "GOOGL", "FUND"], default);
            edgar.Asked.Clear();
            var second = await Kept().BackfillResultsAsync(["GOOG", "GOOGL", "FUND"], default);

            Assert.Equal(new ResultsBackfill(1, 4, 0), first);
            Assert.Equal(new ResultsBackfill(0, 0, 0), second);
            Assert.Empty(edgar.Asked);
            Assert.Equal(2, Results().Count(r => r.Symbol == "GOOG"));
        }

        [Fact]
        public async Task A_company_the_SEC_didn_t_answer_about_is_asked_again()
        {
            await Kept().BackfillResultsAsync(["SPY"], default);   // the ticker list is saved
            edgar.Filings[320193] = [FakeEdgar.EightK(new DateOnly(2026, 10, 29), "2.02")];
            platform.MarketData.RemoveRange(platform.MarketData.Where(e => e.Endpoint == MarketFactsService.BackfillEndpoint));
            platform.MarketData.Add(new MarketDataEntry { Endpoint = "edgar-cik", Key = "AAPL", Json = """{"cik":320193}""", FetchedAt = clock.Now, FreshUntil = clock.Now.AddDays(30) });
            platform.SaveChanges();
            edgar.Outcome = EdgarOutcome.Failed;
            Assert.Equal(1, (await Kept().BackfillResultsAsync(["AAPL"], default)).Waiting);
            edgar.Outcome = null;
            clock.Now += TimeSpan.FromMinutes(10);

            Assert.Equal(new ResultsBackfill(1, 1, 0), await Kept().BackfillResultsAsync(["AAPL"], default));
        }

        [Fact]
        public async Task The_evening_close_job_keeps_the_estimates_it_already_read()
        {
            using var host = new TestHost();
            var finnhub = new FakeFinnhub();
            finnhub.Quotes["AAPL"] = Aapl;
            finnhub.Quotes["SPY"] = Spy;
            finnhub.Calendars["AAPL"] = AaplCalendar;
            HoldingSeeds.Brokerage(host, Me, 1, "item-1", ("AAPL", 40, 13_000, "equity"));
            var market = new MarketDataService(platform, finnhub, new MarketApiLimiter(platform, clock), clock, NullLogger<MarketDataService>.Instance);
            var job = new SaveMarketClosesCommandHandler(host.Context, platform, market, Kept(), new NoWaitPacing(w => clock.Now += w), clock,
                NullLogger<SaveMarketClosesCommandHandler>.Instance);

            await job.Handle(new SaveMarketClosesCommand(), default);
            var asked = finnhub.AskedCalendars.Count;
            await job.Handle(new SaveMarketClosesCommand(), default);

            Assert.Equal(1, asked);
            Assert.Equal(asked, finnhub.AskedCalendars.Count);
            var row = Assert.Single(Estimates());
            Assert.Equal(("AAPL", new DateOnly(2027, 1, 27), 2.9602m, (string?)null), (row.Symbol, row.ReportDate, row.EpsEstimate, row.Hour));
        }

        // ---- Short interest

        private readonly FakeMassive massive = new();

        private MarketHistoryService History() => new(platform, massive, new MarketApiLimiter(platform, clock), new NoWaitPacing(w => clock.Now += w), clock, new MemoryMarketDayStore());

        private void Tracked(params string[] symbols)
        {
            foreach (var symbol in symbols) platform.MarketHistorySymbols.Add(new MarketHistorySymbol { Symbol = symbol, State = MarketHistorySymbol.Done, NeededAt = clock.Now, BarsFilledFrom = new DateOnly(2024, 12, 14) });
            platform.SaveChanges();
        }

        private void Short(string symbol, DateOnly settled, long shares = 1_000_000, decimal cover = 3m) =>
            massive.ShortInterest.Add(new ShortInterestReport(symbol, settled, shares, 400_000, cover));

        [Fact]
        public async Task Two_years_of_short_interest_the_first_time_then_only_the_last_few_reports()
        {
            Tracked("ACME", "BOLT");
            Short("ACME", new DateOnly(2025, 3, 14));
            Short("ACME", new DateOnly(2026, 11, 30));
            massive.ShortInterestPage = 1;

            Assert.Contains("checked short interest (2 new)", await History().RunAsync([], default));
            Assert.All(massive.ShortInterestFrom, d => Assert.Equal(new DateOnly(2024, 12, 14), d));
            massive.ShortInterestFrom.Clear();
            clock.Now += TimeSpan.FromDays(1);
            Short("ACME", new DateOnly(2026, 12, 15), 1_200_000);
            Assert.Contains("(1 new)", await History().RunAsync([], default));

            // BOLT has none, so it is still asked for two years: one call, the same as any other
            Assert.Equal([Today.AddDays(-60), Today.AddDays(-60), new DateOnly(2024, 12, 15)], massive.ShortInterestFrom);
            var rows = platform.MarketShortInterests.AsNoTracking().OrderBy(s => s.SettlementDate).ToList();
            Assert.Equal([true, false, false], rows.Select(r => r.Backfilled));
        }

        [Fact]
        public async Task Short_interest_is_checked_once_a_day_and_a_refusal_stops_nothing_else()
        {
            Tracked("ACME");
            massive.ShortInterestOutcome = MassiveOutcome.Refused;

            Assert.Contains("Massive refused short interest", await History().RunAsync([], default));
            var asked = massive.Asked.Count(a => a.StartsWith("short"));
            await History().RunAsync([], default);

            Assert.Equal((1, 1), (asked, massive.Asked.Count(a => a.StartsWith("short"))));
        }

        [Fact]
        public void A_filled_in_report_counts_as_known_ten_market_days_after_it_settled()
        {
            var settled = new DateOnly(2026, 11, 30);
            // Dec 14 is the tenth market day after Nov 30
            Assert.Equal(Dec14, ShortInterestRules.PublishedBy(settled));
            Assert.Equal(Dec14, ShortInterestRules.KnownOn(new MarketShortInterest { SettlementDate = settled, FirstSeenOn = new DateOnly(2027, 1, 5) }));
            Assert.Equal(new DateOnly(2026, 12, 9), ShortInterestRules.KnownOn(new MarketShortInterest { SettlementDate = settled, FirstSeenOn = new DateOnly(2026, 12, 9) }));
            // 2025's holidays aren't listed: Dec 31, 2025 leaves room for New Year's Day
            Assert.True(ShortInterestRules.PublishedBy(new DateOnly(2025, 12, 15)) > new DateOnly(2025, 12, 30));
        }
    }
}
