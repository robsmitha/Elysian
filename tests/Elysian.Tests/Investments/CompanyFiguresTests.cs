using Elysian.Application.Features.Investments;
using Elysian.Application.Features.Investments.Models;
using Elysian.Application.Features.Investments.Queries;
using Elysian.Application.Interfaces;
using Elysian.Domain.Data;
using Elysian.Domain.Responses.Finnhub;
using Elysian.Infrastructure.Context;
using Elysian.Infrastructure.Services.Edgar;
using Elysian.Infrastructure.Services.Market;
using FluentValidation.TestHelper;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using static Elysian.Tests.Financial.PlaidTestKit;
using static Elysian.Tests.Investments.MarketTestKit;

namespace Elysian.Tests.Investments
{
    /// <summary>
    /// A made-up company's filings, as the SEC's company concept answers give them: a calendar year, three 10-Qs and
    /// two 10-Ks. The 10-K for 2025 changed 2024's revenue from 395 to 400. Cash flows are year to date in 10-Qs.
    /// </summary>
    public static class Acme
    {
        public const long Cik = 1000001;
        public const string K23 = "0001000001-23-000010", K24 = "0001000001-25-000010", Q1 = "0001000001-25-000020", Q2 = "0001000001-25-000030",
            Q3 = "0001000001-25-000040", K25 = "0001000001-26-000010";

        private static readonly Dictionary<string, (string Form, string Filed)> Filings = new()
        {
            [K23] = ("10-K", "2023-02-15"),
            [K24] = ("10-K", "2025-02-14"),
            [Q1] = ("10-Q", "2025-05-01"),
            [Q2] = ("10-Q", "2025-08-01"),
            [Q3] = ("10-Q", "2025-10-31"),
            [K25] = ("10-K", "2026-02-13"),
        };

        /// <summary>A value over a period (start..end), or a balance (end alone), from a filing</summary>
        public static ConceptFact F(string accession, string period, decimal value, string unit = CompanyFigures.Usd)
        {
            var parts = period.Split("..");
            var (form, filed) = Filings[accession];
            return new ConceptFact(unit, parts.Length == 2 ? DateOnly.Parse(parts[0]) : null, DateOnly.Parse(parts[^1]), value, accession, form, DateOnly.Parse(filed));
        }

        public const string Y22 = "2022-01-01..2022-12-31", Y23 = "2023-01-01..2023-12-31", Y24 = "2024-01-01..2024-12-31", Y25 = "2025-01-01..2025-12-31";

        public static readonly Dictionary<string, List<ConceptFact>> Concepts = new()
        {
            ["us-gaap:RevenueFromContractWithCustomerExcludingAssessedTax"] =
            [
                F(K24, Y24, 395), F(K24, Y23, 350),
                F(Q1, "2025-01-01..2025-03-31", 100), F(Q1, "2024-01-01..2024-03-31", 90),
                F(Q2, "2025-04-01..2025-06-30", 110), F(Q2, "2025-01-01..2025-06-30", 210),
                F(Q3, "2025-07-01..2025-09-30", 120), F(Q3, "2025-01-01..2025-09-30", 330),
                F(K25, Y25, 460), F(K25, Y24, 400), F(K25, Y23, 350),
            ],
            // The tag it used before 2023
            ["us-gaap:Revenues"] = [F(K23, Y22, 300)],
            ["us-gaap:GrossProfit"] = [F(K24, Y24, 160), F(K25, Y25, 190), F(K25, Y24, 160)],
            ["us-gaap:PaymentsToAcquirePropertyPlantAndEquipment"] =
            [
                F(Q1, "2025-01-01..2025-03-31", 10), F(Q2, "2025-01-01..2025-06-30", 25), F(Q3, "2025-01-01..2025-09-30", 45), F(K25, Y25, 70),
            ],
            ["us-gaap:CashAndCashEquivalentsAtCarryingValue"] =
            [
                F(K24, "2024-12-31", 450), F(K24, "2023-12-31", 400),
                F(Q3, "2025-09-30", 500), F(Q3, "2024-12-31", 450),
                F(K25, "2025-12-31", 520), F(K25, "2024-12-31", 450),
            ],
            ["us-gaap:EarningsPerShareDiluted"] =
            [
                F(Q1, "2025-01-01..2025-03-31", 0.50m, CompanyFigures.UsdPerShare),
                F(Q2, "2025-04-01..2025-06-30", 0.55m, CompanyFigures.UsdPerShare), F(Q2, "2025-01-01..2025-06-30", 1.05m, CompanyFigures.UsdPerShare),
                F(Q3, "2025-07-01..2025-09-30", 0.60m, CompanyFigures.UsdPerShare), F(Q3, "2025-01-01..2025-09-30", 1.65m, CompanyFigures.UsdPerShare),
                F(K25, Y25, 2.30m, CompanyFigures.UsdPerShare),
            ],
            // No NetIncomeLoss: its net income is tagged with what minority owners get
            ["us-gaap:ProfitLoss"] = [F(K25, Y25, 50), F(K25, Y24, 45)],
            ["dei:EntityCommonStockSharesOutstanding"] = [F(Q3, "2025-10-24", 1_000_000, CompanyFigures.Shares), F(K25, "2026-02-06", 990_000, CompanyFigures.Shares)],
        };

        public static IReadOnlyDictionary<string, IReadOnlyList<ConceptFact>> ByTag => Concepts.ToDictionary(c => c.Key, c => (IReadOnlyList<ConceptFact>)c.Value);

        /// <summary>The company in the SEC's list, and its concepts as the SEC answers them</summary>
        /// <param name="usdScale">Dollar figures times this: a billion makes revenue $460 billion</param>
        /// <param name="sharesScale">Share counts times this</param>
        public static void Into(FakeEdgar edgar, decimal usdScale = 1, decimal sharesScale = 1)
        {
            edgar.Companies.Add(new EdgarCompany(Cik, "ACME"));
            foreach (var (key, facts) in Concepts)
            {
                edgar.Concepts[$"{Cik}:{key}"] = new EdgarConcept("Acme Example Corp", [.. facts.Select(f => f.Unit switch
                {
                    CompanyFigures.Usd => f with { Value = f.Value * usdScale },
                    CompanyFigures.Shares => f with { Value = f.Value * sharesScale },
                    _ => f,
                })]);
            }
        }
    }

    /// <summary>Quarters and years from what filings reported (robsmitha.com docs/markets-assistant-review.md, Phase 3)</summary>
    public sealed class CompanyFigureMathTests
    {
        private static FigureSeries Series(string figure, string periods, int count = 4) =>
            FigureMath.Series(CompanyFigures.Find(figure)!, Acme.ByTag, periods, count);

        [Fact]
        public void A_year_a_later_report_changed_takes_the_new_value_and_keeps_the_first()
        {
            var years = Series("revenue", FigureMath.Years).Periods;

            var y24 = years.Single(p => p.End == new DateOnly(2024, 12, 31));
            Assert.Equal(400m, y24.Value);
            Assert.Equal((395m, new DateOnly(2025, 2, 14), "10-K"), (y24.FirstReported, y24.FirstFiled, y24.FirstForm));
            Assert.Equal(Acme.K25, y24.Accession);
            // Unchanged: no first value
            Assert.Null(years.Single(p => p.End == new DateOnly(2023, 12, 31)).FirstReported);
            // Against the year before's latest value: 460 on 400
            Assert.Equal(15.0m, years[^1].ChangeFromYearBefore);
        }

        [Fact]
        public void Revenue_reads_the_newest_tag_and_takes_years_it_lacks_from_the_old_one()
        {
            var series = Series("revenue", FigureMath.Years);

            Assert.Equal("us-gaap:RevenueFromContractWithCustomerExcludingAssessedTax", series.Tag!.Key);
            Assert.True(series.Merged);
            Assert.Equal([300m, 350m, 400m, 460m], series.Periods.Select(p => p.Value));
            Assert.Equal([null, 16.7m, 14.3m, 15.0m], series.Periods.Select(p => p.ChangeFromYearBefore));
        }

        [Fact]
        public void The_fourth_quarter_is_the_year_less_nine_months_and_says_so()
        {
            var quarters = Series("revenue", FigureMath.Quarters).Periods;

            Assert.Equal([100m, 110m, 120m, 130m], quarters.Select(p => p.Value));
            var q4 = quarters[^1];
            Assert.Equal((new DateOnly(2025, 10, 1), new DateOnly(2025, 12, 31)), (q4.Start, q4.End));
            Assert.Equal("the 12 months to Dec 31, 2025 less the 9 months to Sep 30, 2025", q4.WorkedOut);
            Assert.Equal(("10-K", Acme.K25), (q4.Form, q4.Accession));
            Assert.All(quarters[..3], p => Assert.Null(p.WorkedOut));
            // Q1 2025 against Q1 2024 (90)
            Assert.Equal(11.1m, quarters[0].ChangeFromYearBefore);
        }

        [Fact]
        public void Cash_flow_quarters_come_from_year_to_date_totals()
        {
            var quarters = Series("capex", FigureMath.Quarters).Periods;

            Assert.Equal([10m, 15m, 20m, 25m], quarters.Select(p => p.Value));
            Assert.Null(quarters[0].WorkedOut);
            Assert.Equal("the 6 months to Jun 30, 2025 less the 3 months to Mar 31, 2025", quarters[1].WorkedOut);
            Assert.Equal("the 9 months to Sep 30, 2025 less the 6 months to Jun 30, 2025", quarters[2].WorkedOut);
        }

        [Fact]
        public void Earnings_per_share_is_never_worked_out_by_subtraction()
        {
            var quarters = Series("eps", FigureMath.Quarters).Periods;

            Assert.Equal([0.50m, 0.55m, 0.60m], quarters.Select(p => p.Value));
            Assert.Equal([2.30m], Series("eps", FigureMath.Years).Periods.Select(p => p.Value));
        }

        [Fact]
        public void A_balance_is_read_on_the_date_each_report_is_about_not_its_comparisons()
        {
            var quarters = Series("cash", FigureMath.Quarters).Periods;
            Assert.Equal([new DateOnly(2024, 12, 31), new DateOnly(2025, 9, 30), new DateOnly(2025, 12, 31)], quarters.Select(p => p.End));
            Assert.Equal(15.6m, quarters[^1].ChangeFromYearBefore);

            // Years: only annual reports' dates; Dec 31, 2023 is a comparison in the 10-K for 2024
            Assert.Equal([450m, 520m], Series("cash", FigureMath.Years).Periods.Select(p => p.Value));
        }

        [Fact]
        public void Units_and_kinds_must_match_the_figure()
        {
            // A share count in a USD figure's tag, and a balance in a period figure's, are never read
            var odd = new Dictionary<string, IReadOnlyList<ConceptFact>>
            {
                ["us-gaap:GrossProfit"] = [Acme.F(Acme.K25, Acme.Y25, 5, CompanyFigures.Shares), Acme.F(Acme.K25, "2025-12-31", 7)],
            };
            Assert.Null(FigureMath.Series(CompanyFigures.Find("gross_profit")!, odd, FigureMath.Years, 4).Tag);

            var shares = Series("shares", FigureMath.Quarters);
            Assert.Equal("Shares outstanding, from the report's cover", shares.Tag!.Label);
            Assert.Equal([1_000_000m, 990_000m], shares.Periods.Select(p => p.Value));
        }

        [Fact]
        public void A_margin_is_profit_over_revenue_for_the_same_period()
        {
            var revenue = Series("revenue", FigureMath.Years).Periods;
            var gross = Series("gross_profit", FigureMath.Years).Periods;

            var margin = FigureMath.Margin(gross, revenue, "gross profit divided by revenue");

            Assert.Equal([40.0m, 41.3m], margin.Select(p => p.Value));
            Assert.All(margin, p => Assert.Equal("gross profit divided by revenue", p.WorkedOut));
        }

        [Fact]
        public void A_filing_link_is_built_only_from_an_accession_number()
        {
            Assert.Equal("https://www.sec.gov/Archives/edgar/data/1000001/000100000126000010/0001000001-26-000010-index.htm",
                CompanyFigures.FilingUrl(Acme.Cik, Acme.K25));
            Assert.Null(CompanyFigures.FilingUrl(Acme.Cik, "../../evil"));
            Assert.Null(CompanyFigures.FilingUrl(Acme.Cik, "0001000001-26-00001"));
        }

        [Fact]
        public void The_query_checks_what_it_is_asked_for()
        {
            var validator = new GetCompanyFiguresQueryValidator();

            validator.TestValidate(new GetCompanyFiguresQuery("ACME", ["revenue", "eps"])).ShouldNotHaveAnyValidationErrors();
            validator.TestValidate(new GetCompanyFiguresQuery("ACME", ["ai_spending"])).ShouldHaveValidationErrorFor("Figures[0]");
            validator.TestValidate(new GetCompanyFiguresQuery("ACME", [])).ShouldHaveValidationErrorFor(q => q.Figures);
            validator.TestValidate(new GetCompanyFiguresQuery("ACME", ["revenue", "gross_profit", "operating_income", "net_income", "eps", "rd", "capex"]))
                .ShouldHaveValidationErrorFor(q => q.Figures);
            validator.TestValidate(new GetCompanyFiguresQuery("ACME", ["revenue"], "months")).ShouldHaveValidationErrorFor(q => q.Periods);
            validator.TestValidate(new GetCompanyFiguresQuery("ACME", ["revenue"], Count: 9)).ShouldHaveValidationErrorFor(q => q.Count);
            validator.TestValidate(new GetCompanyFiguresQuery("<b>", ["revenue"])).ShouldHaveValidationErrorFor(q => q.Symbol);
        }
    }

    /// <summary>The SEC's figures through the shared cache, the query that reads them, and similar companies</summary>
    public sealed class CompanyFiguresTests : IDisposable
    {
        private readonly FakeClock clock = new(AfterTheClose);
        private readonly PlatformContext platform = Platform();
        private readonly FakeEdgar edgar = new();
        private readonly FakeFinnhub finnhub = new();
        private readonly MarketDataService market;

        public CompanyFiguresTests()
        {
            Acme.Into(edgar);
            market = new MarketDataService(platform, finnhub, new MarketApiLimiter(platform, clock), clock, NullLogger<MarketDataService>.Instance);
        }

        public void Dispose() => platform.Dispose();

        private Task<CompanyFiguresModel> Ask(string symbol, List<string> figures, string periods = FigureMath.Years, bool peers = false)
        {
            // The SEC's 5 a second: a wait for the next second moves the clock
            var pacing = new NoWaitPacing(wait => clock.Now += wait);
            var filings = new EdgarFilingsService(platform, edgar, new MarketApiLimiter(platform, clock), pacing, clock);
            var service = new CompanyFiguresService(platform, edgar, filings, new MarketApiLimiter(platform, clock), pacing, clock);
            return new GetCompanyFiguresQueryHandler(service, market, clock).Handle(new GetCompanyFiguresQuery(symbol, figures, periods, 4, peers), default);
        }

        private List<string> ConceptsAsked() => [.. edgar.Asked.Where(a => a.StartsWith("concept:", StringComparison.Ordinal))];

        [Fact]
        public async Task Other_tags_are_asked_for_only_when_the_first_has_nothing_recent()
        {
            var m = await Ask("ACME", ["revenue", "net_income", "eps"]);

            Assert.Equal(
            [
                "concept:us-gaap:Revenues", "concept:us-gaap:RevenueFromContractWithCustomerExcludingAssessedTax", "concept:us-gaap:SalesRevenueNet",
                "concept:us-gaap:NetIncomeLoss", "concept:us-gaap:EarningsPerShareDiluted", "concept:us-gaap:ProfitLoss",
            ], ConceptsAsked());
            Assert.Equal(("Acme Example Corp", (long?)Acme.Cik, true), (m.Company, m.Cik, m.Listed));
            var net = m.Figures.Single(f => f.Key == "net_income");
            Assert.Equal(("us-gaap:ProfitLoss", "Net income, including the part that belongs to minority owners"), (net.Concept, net.Label));
            Assert.Equal([45m, 50m], net.Periods.Select(p => p.Value));
            Assert.Equal("usd-per-share", m.Figures.Single(f => f.Key == "eps").Unit);
            Assert.Equal("https://www.sec.gov/Archives/edgar/data/1000001/000100000126000010/0001000001-26-000010-index.htm",
                m.Figures.Single(f => f.Key == "revenue").Periods[^1].Url);
        }

        [Fact]
        public async Task Each_concept_is_saved_a_day_and_shared_and_a_tag_not_reported_is_saved_too()
        {
            await Ask("ACME", ["revenue", "net_income"]);
            var first = ConceptsAsked().Count;

            await Ask("ACME", ["revenue", "net_income"]);
            Assert.Equal(first, ConceptsAsked().Count);
            Assert.Single(edgar.Asked, "tickers");
            Assert.True(await platform.MarketData.AnyAsync(e => e.Endpoint == CompanyFiguresService.ConceptEndpoint && e.Key == "1000001:us-gaap:NetIncomeLoss"));

            clock.Now += CompanyFiguresService.ConceptFresh + TimeSpan.FromMinutes(1);
            await Ask("ACME", ["revenue", "net_income"]);
            Assert.Equal(first * 2, ConceptsAsked().Count);
        }

        [Fact]
        public async Task A_figure_the_company_doesnt_report_says_so_and_a_margin_comes_with_revenue()
        {
            var m = await Ask("ACME", ["revenue", "gross_profit", "dividends_paid"]);

            var dividends = m.Figures.Single(f => f.Key == "dividends_paid");
            Assert.True(dividends.NotReported);
            Assert.Empty(dividends.Periods);
            var margin = m.Figures.Single(f => f.Key == "gross_margin");
            Assert.Equal(("Gross margin", "percent"), (margin.Label, margin.Unit));
            Assert.Equal([40.0m, 41.3m], margin.Periods.Select(p => p.Value));
            Assert.Empty(m.Waiting);
        }

        [Fact]
        public async Task A_fund_or_a_company_the_SEC_doesnt_list_has_no_figures()
        {
            var m = await Ask("VTI", ["revenue"]);

            Assert.False(m.Listed);
            Assert.Empty(m.Figures);
            Assert.Empty(ConceptsAsked());
        }

        [Fact]
        public async Task When_the_SEC_says_too_many_the_figures_wait_and_say_when_to_ask_again()
        {
            edgar.Outcome = EdgarOutcome.RateLimited;

            var m = await Ask("ACME", ["revenue", "eps"]);

            Assert.True(m.Listed);
            Assert.Empty(m.Figures);
            Assert.Equal(["revenue", "eps"], m.Waiting);
            Assert.True(m.RetryInSeconds > 60);
            Assert.True(m.ProviderFailed);
        }

        [Fact]
        public async Task Yesterdays_figures_are_still_read_while_the_SEC_holds_off()
        {
            await Ask("ACME", ["revenue"]);
            clock.Now += TimeSpan.FromDays(2);
            edgar.Outcome = EdgarOutcome.RateLimited;
            var before = ConceptsAsked().Count;

            var m = await Ask("ACME", ["revenue"]);

            Assert.Equal([300m, 350m, 400m, 460m], m.Figures.Single().Periods.Select(p => p.Value));
            Assert.True(m.ProviderFailed);
            // The first 429 stops the rest
            Assert.Equal(before + 1, ConceptsAsked().Count);
        }

        [Fact]
        public async Task Peers_are_up_to_five_others_with_their_key_numbers_saved_a_week()
        {
            finnhub.Peers["ACME"] = ["ACME", "BETA", "GAMA", "<b>", "DELT", "EPSI", "ZETA", "ETAA"];
            foreach (var (symbol, pe) in new[] { ("ACME", 20m), ("BETA", 18m), ("GAMA", 25m), ("DELT", 30m), ("EPSI", 12m), ("ZETA", 40m) })
            {
                finnhub.Metrics[symbol] = new FinnhubMetric { PeTtm = pe, MarketCapitalization = 1000m };
                finnhub.Profiles[symbol] = new FinnhubProfile { Name = $"{symbol} Example", Industry = "Machinery", Ticker = symbol };
            }

            var m = await Ask("ACME", ["revenue"], peers: true);

            Assert.Equal(["BETA", "GAMA", "DELT", "EPSI", "ZETA"], m.Peers!.Peers.Select(p => p.Symbol));
            Assert.Equal("ACME", m.Peers.Company!.Symbol);
            Assert.Equal(18m, m.Peers.Peers[0].KeyNumbers!.Single(k => k.Label == "Price to earnings").Value);
            Assert.Equal("BETA Example", m.Peers.Peers[0].Name);
            Assert.DoesNotContain("ETAA", m.Peers.Peers.Select(p => p.Symbol));

            await Ask("ACME", ["revenue"], peers: true);
            Assert.Single(finnhub.Asked, "peers:ACME");
        }
    }

    /// <summary>A symbol nobody holds or watches, fetched for a question (Phase 3, Part 2 §4)</summary>
    public sealed class FillHistoryNowTests : IDisposable
    {
        private static readonly DateOnly Today = new(2026, 12, 14);
        private readonly FakeClock clock = new(AfterTheClose);
        private readonly PlatformContext platform = Platform();
        private readonly FakeMassive massive;
        private readonly MarketApiLimiter limiter;

        public FillHistoryNowTests()
        {
            massive = new FakeMassive(() => clock.Now);
            limiter = new MarketApiLimiter(platform, clock);
        }

        public void Dispose() => platform.Dispose();

        private MarketHistoryService Service() => new(platform, massive, limiter, new NoWaitPacing(wait => clock.Now += wait), clock, new MemoryMarketDayStore());

        [Fact]
        public async Task Its_two_years_are_fetched_now_splits_first_and_kept_like_a_watched_symbols()
        {
            massive.Daily("ZZZT", Today.AddYears(-2), Today, 20m);

            var h = await Service().FillNowAsync("zzzt", Today, default);

            Assert.Equal(HistoryStates.Ready, h.State);
            Assert.Equal(["splits:ZZZT", "dividends:ZZZT", "range:ZZZT"], massive.Asked);
            var row = await platform.MarketHistorySymbols.SingleAsync(s => s.Symbol == "ZZZT");
            Assert.Equal(MarketHistorySymbol.Done, row.State);
            Assert.Equal(clock.Now.Date, row.NeededAt.Date);
            // Up to Friday: Monday's bar isn't out until 8:30 PM ET
            Assert.Equal(new DateOnly(2026, 12, 11), await platform.MarketCloses.Where(c => c.Symbol == "ZZZT").MaxAsync(c => c.TradingDate));

            // Asked about again: nothing more is fetched
            await Service().FillNowAsync("ZZZT", Today, default);
            Assert.Equal(3, massive.Asked.Count);
        }

        [Fact]
        public async Task When_Massives_minute_is_used_up_it_says_ask_again_in_a_minute()
        {
            // The job's 4 this minute, one a second
            for (var i = 0; i < 4; i++)
            {
                Assert.Equal(1, await limiter.TakeAsync(MarketProvider.Massive, 1, MarketCaller.Job, default));
                clock.Now += TimeSpan.FromSeconds(1);
            }

            var h = await Service().FillNowAsync("ZZZT", Today, default);

            Assert.Equal((HistoryStates.Loading, (int?)1), (h.State, h.ReadyInMinutes));
            Assert.Empty(massive.Asked);
            Assert.Equal(MarketHistorySymbol.Waiting, (await platform.MarketHistorySymbols.SingleAsync(s => s.Symbol == "ZZZT")).State);
        }

        [Fact]
        public async Task A_symbol_Massive_doesnt_have_is_left_for_a_month()
        {
            var h = await Service().FillNowAsync("ZZZF", Today, default);

            Assert.Equal(HistoryStates.NotOnMassive, h.State);
            await Service().FillNowAsync("ZZZF", Today, default);
            Assert.Equal(3, massive.Asked.Count);
        }
    }
}
