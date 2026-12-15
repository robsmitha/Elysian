using Elysian.Application.Features.Investments.Models;
using Elysian.Application.Interfaces;
using Elysian.Infrastructure.Services.Market;
using Microsoft.Extensions.Logging.Abstractions;
using static Elysian.Tests.Financial.PlaidTestKit;
using static Elysian.Tests.Investments.MarketTestKit;

namespace Elysian.Tests.Investments
{
    /// <summary>52-week ranges, earnings calendars and symbol search: how long each is kept and what is asked</summary>
    public sealed class MarketExtrasServiceTests : IDisposable
    {
        private static readonly DateOnly Dec14 = new(2026, 12, 14);

        private readonly FakeClock clock = new(MidSession);
        private readonly Infrastructure.Context.PlatformContext platform = Platform();
        private readonly FakeFinnhub finnhub = new();
        private readonly MarketApiLimiter limiter;
        private readonly MarketDataService market;

        public MarketExtrasServiceTests()
        {
            finnhub.Quotes["AAPL"] = Aapl;
            finnhub.Metrics["AAPL"] = AaplMetric;
            finnhub.Metrics["VTI"] = VtiMetric;
            finnhub.Calendars["AAPL"] = AaplCalendar;
            finnhub.Calendars["MSFT"] = MsftCalendar;
            limiter = new MarketApiLimiter(platform, clock);
            market = new MarketDataService(platform, finnhub, limiter, clock, NullLogger<MarketDataService>.Instance);
        }

        public void Dispose() => platform.Dispose();

        [Fact]
        public async Task A_52_week_range_is_kept_a_day()
        {
            var first = await market.GetMetricsAsync(["aapl", "VTI"], MarketCaller.Page, default);
            Assert.Equal((360.83m, 243.42m, new DateOnly(2026, 11, 13)), (first.Values["AAPL"].High52, first.Values["AAPL"].Low52, first.Values["AAPL"].High52Date));
            Assert.Equal(2.5039m, first.Values["VTI"].Return52Weeks);
            Assert.Equal(2, first.Fetched);

            clock.Now = clock.Now.AddHours(23);
            Assert.Equal(0, (await market.GetMetricsAsync(["AAPL", "VTI"], MarketCaller.Page, default)).Fetched);
            Assert.Equal(2, finnhub.AskedMetrics.Count);

            clock.Now = clock.Now.AddHours(2);
            await market.GetMetricsAsync(["AAPL", "VTI"], MarketCaller.Page, default);
            Assert.Equal(4, finnhub.AskedMetrics.Count);
        }

        [Fact]
        public async Task The_evening_job_refreshes_a_range_older_than_twenty_hours()
        {
            await market.GetMetricsAsync(["AAPL"], MarketCaller.Page, default);
            clock.Now = clock.Now.AddHours(21);

            Assert.Equal(0, (await market.GetMetricsAsync(["AAPL"], MarketCaller.Page, default)).Fetched);
            Assert.Equal(1, (await market.GetMetricsAsync(["AAPL"], MarketCaller.Job, default, TimeSpan.FromHours(20))).Fetched);
        }

        [Fact]
        public async Task Only_the_fields_the_pages_use_are_saved()
        {
            await market.GetMetricsAsync(["AAPL"], MarketCaller.Page, default);
            var json = Assert.Single(platform.MarketData.Where(e => e.Endpoint == MarketDataService.MetricEndpoint)).Json;

            Assert.Contains("\"52WeekHigh\":360.83", json);
            Assert.Contains("\"peTTM\"", json);   // key numbers, for a stock's page
            Assert.DoesNotContain("10DayAverageTradingVolume", json);
        }

        [Fact]
        public async Task An_earnings_calendar_covers_a_week_back_to_ninety_days_ahead()
        {
            var batch = await market.GetEarningsAsync(["AAPL", "MSFT"], Dec14, MarketCaller.Page, default);

            Assert.All(finnhub.CalendarRanges, r => Assert.Equal((new DateOnly(2026, 12, 7), new DateOnly(2027, 3, 14)), r));
            var aapl = Assert.Single(batch.Values["AAPL"]);
            Assert.Equal((new DateOnly(2027, 1, 27), (string?)null, 2.9602m), (aapl.Date, aapl.Hour, aapl.EpsEstimate));
            Assert.Equal(EarningsHours.AfterClose, batch.Values["MSFT"][0].Hour);

            await market.GetEarningsAsync(["AAPL", "MSFT"], Dec14, MarketCaller.Page, default);
            Assert.Equal(2, finnhub.AskedCalendars.Count);   // kept a day
        }

        [Fact]
        public async Task One_page_request_has_one_deadline_for_everything_it_asks()
        {
            await market.GetQuotesAsync(["AAPL"], Open(), MarketCaller.Page, default);

            // 16 seconds into the same request: past the page's 15, so the ranges wait for the next refresh
            clock.Now = clock.Now.AddSeconds(16);
            var late = await market.GetMetricsAsync(["AAPL"], MarketCaller.Page, default);
            Assert.Empty(finnhub.AskedMetrics);
            Assert.Equal(["AAPL"], late.Waiting);
            Assert.NotNull(late.RetryAfter);

            // A minute on is another request, with its own 15 seconds
            clock.Now = clock.Now.AddSeconds(60);
            Assert.Equal(1, (await market.GetMetricsAsync(["AAPL"], MarketCaller.Page, default)).Fetched);
        }

        [Fact]
        public async Task A_search_is_kept_in_memory_only_and_asked_once()
        {
            finnhub.Searches["apple"] = [Match("AAPL", "APPLE INC"), Match("APLE", "APPLE HOSPITALITY REIT INC", "REIT")];

            var first = await market.SearchAsync(" apple ", default);
            var second = await market.SearchAsync("APPLE", default);

            Assert.Equal(["AAPL", "APLE"], first.Matches.Select(m => m.Symbol));
            Assert.Equal(first.Matches, second.Matches);
            Assert.Single(finnhub.AskedSearches);
            Assert.Empty(platform.MarketData);   // what someone typed is never saved
        }

        [Fact]
        public async Task Search_keeps_US_stocks_and_funds_only()
        {
            finnhub.Searches["berk"] =
            [
                Match("BRK.B", "BERKSHIRE HATHAWAY INC-CL B"),
                Match("BRK.MX", "BERKSHIRE HATHAWAY INC", "Common Stock"),
                Match("SPY", "SPDR S&P 500 ETF TRUST", "ETP"),
                Match("BRKWW", "SOME WARRANT", "Warrant"),
                Match("BRK B!", "BAD SYMBOL"),
            ];

            var matches = (await market.SearchAsync("berk", default)).Matches;

            Assert.Equal([("BRK.B", HoldingKinds.Stock), ("SPY", HoldingKinds.Fund)], matches.Select(m => (m.Symbol, m.Kind)));
        }

        [Fact]
        public async Task A_search_with_no_room_under_the_limit_says_when_to_try_again_and_asks_nothing()
        {
            await limiter.BlockAsync(TimeSpan.FromSeconds(60), default);

            var search = await market.SearchAsync("apple", default);

            Assert.Empty(search.Matches);
            Assert.NotNull(search.RetryAfter);
            Assert.Empty(finnhub.AskedSearches);
        }
    }
}
