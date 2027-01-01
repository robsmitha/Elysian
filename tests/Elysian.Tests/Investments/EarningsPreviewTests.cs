using Elysian.Application.Features.Investments;
using Elysian.Application.Features.Investments.Models;
using Elysian.Application.Features.Investments.Queries;
using Elysian.Application.Features.Scanners;
using Elysian.Application.Interfaces;
using Elysian.Domain.Data;
using Elysian.Domain.Responses.Finnhub;
using Elysian.Infrastructure.Context;
using Elysian.Infrastructure.Services.Market;
using Elysian.Infrastructure.Settings;
using Elysian.Tests.Assistant;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using static Elysian.Tests.Financial.PlaidTestKit;
using static Elysian.Tests.Investments.MarketTestKit;

namespace Elysian.Tests.Investments
{
    /// <summary>What to know before a report (docs/market-daily-plan.md, Release 3)</summary>
    public sealed class EarningsPreviewTests : IDisposable
    {
        private static readonly DateOnly Dec14 = new(2026, 12, 14);
        private readonly FakeClock clock = new(AfterTheClose);
        private readonly PlatformContext platform = Platform();
        private readonly TestHost host;

        public EarningsPreviewTests() => host = new TestHost(TestHost.Principal(Me, "me@example.com"), clock: clock);

        public void Dispose()
        {
            host.Dispose();
            platform.Dispose();
        }

        private static MarketEarningsResult Result(DateOnly day, string? when = "after-close", decimal? eps = 1m) =>
            new() { Symbol = "AAPL", ReportedOn = day, When = when, EpsActual = eps, FirstSeenOn = day };
        private static MarketEarningsEstimate Estimate(DateOnly report, DateOnly seen, decimal eps = 1m, decimal? revenue = null, string? hour = null) =>
            new() { Symbol = "AAPL", ReportDate = report, SeenOn = seen, EpsEstimate = eps, RevenueEstimate = revenue, Hour = hour };

        /// <summary>A close every market day, each the one before unless a day is given its own change in percent</summary>
        private static List<CloseModel> Closes(DateOnly from, DateOnly to, params (DateOnly Day, decimal Percent)[] moves)
        {
            var (price, list) = (100m, new List<CloseModel>());
            for (var day = from; day <= to; day = MarketCalendar.NextMarketDay(day))
            {
                price *= 1 + moves.FirstOrDefault(m => m.Day == day).Percent / 100;
                list.Add(new CloseModel(day, price));
            }
            return list;
        }

        // ---- Which report

        [Fact]
        public void A_report_shows_from_fourteen_days_before_until_five_market_days_after()
        {
            PreviewReport? At(DateOnly today, params MarketEarningsResult[] results) =>
                EarningsPreview.Report(results, [], today <= Dec14 ? new NextReportModel(Dec14, "after-close", 1m) : null, today);

            Assert.Null(At(Dec14.AddDays(-15)));
            Assert.Equal(PreviewStages.Before, At(Dec14.AddDays(-14))!.Stage);
            Assert.Equal(PreviewStages.Due, At(Dec14)!.Stage);
            Assert.Equal(PreviewStages.After, At(Dec14, Result(Dec14))!.Stage);
            Assert.Equal(PreviewStages.After, At(new DateOnly(2026, 12, 21), Result(Dec14))!.Stage);
            Assert.Null(At(new DateOnly(2026, 12, 22), Result(Dec14)));
        }

        [Fact]
        public void A_day_that_passed_with_no_results_is_due_unless_the_date_moved()
        {
            var passed = Estimate(Dec14, Dec14.AddDays(-9));
            Assert.Equal((PreviewStages.Due, Dec14), (EarningsPreview.Report([], [passed], null, Dec14.AddDays(1))!.Stage, EarningsPreview.Report([], [passed], null, Dec14.AddDays(1))!.ReportOn));

            var moved = Estimate(Dec14.AddDays(4), Dec14.AddDays(1));
            var report = EarningsPreview.Report([], [passed, moved], new NextReportModel(Dec14.AddDays(4), null, 1m), Dec14.AddDays(1))!;
            Assert.Equal((PreviewStages.Before, Dec14.AddDays(4)), (report.Stage, report.ReportOn));
            var (first, last) = EarningsPreview.Expected([passed, moved], report);
            Assert.Equal((Dec14, Dec14.AddDays(4)), (first!.ReportDate, last!.ReportDate));
        }

        [Fact]
        public void Of_two_releases_in_a_quarter_the_one_with_earnings_counts()
        {
            var early = new DateOnly(2026, 10, 5);
            Assert.Equal([early.AddDays(20)], EarningsPreview.Releases([Result(early, eps: null), Result(early.AddDays(20))]).Select(r => r.ReportedOn));
            // A later 2.02 with no earnings doesn't replace the results
            Assert.Equal([early], EarningsPreview.Releases([Result(early), Result(early.AddDays(20), eps: null)]).Select(r => r.ReportedOn));
            Assert.Equal([early.AddDays(20)], EarningsPreview.Releases([Result(early, eps: null), Result(early.AddDays(20), eps: null)]).Select(r => r.ReportedOn));
        }

        // ---- The usual move

        [Fact]
        public void Each_release_time_goes_with_its_own_day_of_trading_and_the_direction_is_left_out()
        {
            var (jan, apr, jul, oct) = (new DateOnly(2026, 1, 29), new DateOnly(2026, 4, 30), new DateOnly(2026, 7, 30), new DateOnly(2026, 10, 29));
            var closes = Closes(new DateOnly(2025, 12, 1), Dec14, (MarketCalendar.NextMarketDay(jan), 4), (apr, -8), (jul, 3), (MarketCalendar.NextMarketDay(oct), -11));

            var moves = EarningsPreview.Moves([Result(jan), Result(apr, "before-open"), Result(jul, "during"), Result(oct)], closes, Dec14);

            Assert.Equal([-11m, 3m, -8m, 4m], moves.Results.Select(r => r.MovePercent));
            Assert.Equal((6m, 3m, 11m, 0m), (moves.Median, moves.Smallest, moves.Largest, moves.OrdinaryDay));
            Assert.Equal((0, 0), (moves.TimeNotKnown, moves.NoPrice));
        }

        [Fact]
        public void Under_four_results_there_is_no_usual_move_and_what_was_left_out_is_counted()
        {
            var (jan, apr, jul, oct) = (new DateOnly(2026, 1, 29), new DateOnly(2026, 4, 30), new DateOnly(2026, 7, 30), new DateOnly(2026, 10, 29));
            var closes = Closes(new DateOnly(2026, 3, 1).AddDays(1), Dec14, (jul, 3));

            var moves = EarningsPreview.Moves([Result(jan), Result(apr, null), Result(jul, "before-open"), Result(oct)], closes, Dec14);

            Assert.Equal(2, moves.Results.Count);
            Assert.Equal(((decimal?)null, (decimal?)null, 1, 1), (moves.Median, moves.Largest, moves.TimeNotKnown, moves.NoPrice));
        }

        [Fact]
        public void A_missing_day_isn_t_joined_to_the_next_and_the_report_itself_isn_t_among_the_past()
        {
            var oct = new DateOnly(2026, 10, 29);
            var closes = Closes(new DateOnly(2026, 10, 1), Dec14).Where(c => c.Date != oct).ToList();
            Assert.Equal(1, EarningsPreview.Moves([Result(oct)], closes, Dec14).NoPrice);
            Assert.Empty(EarningsPreview.Moves([Result(Dec14, "before-open")], Closes(oct, Dec14), Dec14).Results);
        }

        // ---- The endpoint

        private Task<EarningsPreviewModel> Ask(FakeFinnhub finnhub, bool scanners = false)
        {
            var market = new MarketDataService(platform, finnhub, new MarketApiLimiter(platform, clock), clock, NullLogger<MarketDataService>.Instance);
            var sender = QuerySender.ForMarkets(host, platform, finnhub, new FakeMassive(), new NoFilings(), clock);
            var pages = new ScannerPages(host.Context, host.ClaimsPrincipalAccessor, new MarketBarsReader(platform),
                Options.Create(new ScannersSettings { Tenants = scanners ? ["test"] : [] }), host.TenantAccessor);
            return new GetEarningsPreviewQueryHandler(market, Facts(platform, clock), sender, pages, clock).Handle(new GetEarningsPreviewQuery("aapl"), default);
        }

        [Fact]
        public async Task A_split_between_two_reports_doesn_t_look_like_a_move()
        {
            var day = new DateOnly(2026, 10, 29);
            platform.MarketEarningsResults.Add(Result(day, "before-open"));
            foreach (var c in Closes(new DateOnly(2026, 10, 1), Dec14, (day, 2)))
            {
                platform.MarketCloses.Add(new MarketClose { Symbol = "AAPL", TradingDate = c.Date, Close = Math.Round(c.Date < day ? c.Close * 4 : c.Close, 4), Source = "massive" });
            }
            platform.MarketSplits.Add(new MarketSplit { Symbol = "AAPL", EffectiveDate = day, Factor = 4, DetectedAt = clock.Now });
            platform.MarketEarningsEstimates.AddRange(Estimate(Dec14.AddDays(3), Dec14.AddDays(-20), 1.20m, 90m), Estimate(Dec14.AddDays(8), Dec14.AddDays(-2), 1.30m, 90m, "after-close"));
            await platform.SaveChangesAsync();
            var finnhub = new FakeFinnhub();
            finnhub.Calendars["AAPL"] = [new FinnhubEarningsDate { Date = "2026-12-22", Hour = "amc", EpsEstimate = 1.30m, Symbol = "AAPL" }];

            var preview = await Ask(finnhub);

            Assert.Equal((PreviewStages.Before, Dec14.AddDays(8), "after-close", Dec14.AddDays(3)), (preview.Stage, preview.ReportOn, preview.When, preview.MovedFrom));
            Assert.Equal(new ExpectedModel(1.30m, 1.20m, null), preview.Eps);
            Assert.Equal(new ExpectedModel(90m, null, null), preview.Revenue);
            Assert.Equal(Dec14.AddDays(-20), preview.EstimatesFrom);
            Assert.Equal(2m, Assert.Single(preview.Moves!.Results).MovePercent);
            Assert.Empty(preview.Signals!);
        }

        [Fact]
        public async Task After_the_results_what_happened_stands_beside_what_was_expected()
        {
            var day = Dec14.AddDays(-4);
            platform.MarketEarningsResults.Add(Result(day, eps: 1.41m));
            platform.MarketEarningsEstimates.Add(Estimate(day, day.AddDays(-20), 1.30m));
            foreach (var c in Closes(day, Dec14, (day.AddDays(1), -6))) platform.MarketCloses.Add(new MarketClose { Symbol = "AAPL", TradingDate = c.Date, Close = c.Close, Source = "massive" });
            await platform.SaveChangesAsync();

            var preview = await Ask(new FakeFinnhub());

            Assert.Equal((PreviewStages.After, -6m, day.AddDays(1)), (preview.Stage, preview.ReactionPercent, preview.ReactionOn));
            Assert.Equal(new ExpectedModel(1.30m, null, 1.41m), preview.Eps);
        }

        [Fact]
        public async Task With_no_report_near_nothing_slow_is_asked()
        {
            var finnhub = new FakeFinnhub();
            Assert.Equal(PreviewStages.None, (await Ask(finnhub)).Stage);
            Assert.DoesNotContain(platform.MarketData, e => e.Endpoint == MarketDataService.EpsEndpoint);
        }
    }
}
