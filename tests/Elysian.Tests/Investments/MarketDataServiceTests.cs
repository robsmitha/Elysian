using Elysian.Application.Interfaces;
using Elysian.Infrastructure.Services.Market;
using Microsoft.Extensions.Logging.Abstractions;
using static Elysian.Tests.Financial.PlaidTestKit;
using static Elysian.Tests.Investments.MarketTestKit;

namespace Elysian.Tests.Investments
{
    /// <summary>Saved market data: what is asked of Finnhub, when, and what a page gets when it can't be asked</summary>
    public sealed class MarketDataServiceTests : IDisposable
    {
        private readonly FakeClock clock = new(MidSession);
        private readonly Infrastructure.Context.PlatformContext platform = Platform();
        private readonly FakeFinnhub finnhub = new();
        private readonly MarketDataService market;

        public MarketDataServiceTests()
        {
            finnhub.Quotes["AAPL"] = Aapl;
            finnhub.Quotes["MSFT"] = Msft;
            finnhub.Quotes["SPY"] = Spy;
            market = new MarketDataService(platform, finnhub, new MarketApiLimiter(platform, clock), clock, NullLogger<MarketDataService>.Instance);
        }

        public void Dispose() => platform.Dispose();

        private Task<QuoteBatch> Ask(MarketState state, params string[] symbols) =>
            market.GetQuotesAsync(symbols, state, MarketCaller.Page, default);

        [Fact]
        public async Task While_the_market_is_open_a_price_is_asked_for_again_after_a_minute_and_not_before()
        {
            var first = await Ask(Open(), "AAPL", "spy");
            Assert.Equal(["AAPL", "SPY"], finnhub.AskedQuotes.Order());
            Assert.Equal(332.67m, first.Quotes["AAPL"].Price);
            Assert.True(first.Quotes["AAPL"].IsFresh);

            clock.Now = clock.Now.AddSeconds(45);
            await Ask(Open(), "AAPL", "SPY");
            Assert.Equal(2, finnhub.AskedQuotes.Count);

            clock.Now = clock.Now.AddSeconds(20);
            await Ask(Open(), "AAPL", "SPY");
            Assert.Equal(4, finnhub.AskedQuotes.Count);
        }

        [Fact]
        public async Task A_page_with_many_symbols_refreshes_every_two_minutes_to_leave_room()
        {
            var symbols = Enumerable.Range(0, 31).Select(i => $"S{i}").ToArray();
            foreach (var s in symbols) finnhub.Quotes[s] = Aapl;

            await Ask(Open(), symbols);                 // 25: the most that go out in one second
            clock.Now = clock.Now.AddSeconds(2);
            await Ask(Open(), symbols);                 // the other 6
            Assert.Equal(31, finnhub.AskedQuotes.Count);

            clock.Now = clock.Now.AddSeconds(90);
            await Ask(Open(), symbols);
            Assert.Equal(31, finnhub.AskedQuotes.Count);

            clock.Now = clock.Now.AddSeconds(31);
            await Ask(Open(), symbols);
            Assert.Equal(56, finnhub.AskedQuotes.Count);
        }

        [Fact]
        public async Task A_price_asked_for_after_the_close_lasts_the_evening()
        {
            clock.Now = AfterTheClose;
            await Ask(Closed(), "AAPL");
            clock.Now = clock.Now.AddHours(5);
            await Ask(Closed(), "AAPL");

            Assert.Single(finnhub.AskedQuotes);
        }

        [Fact]
        public async Task A_price_saved_while_the_market_was_open_is_asked_for_again_once_it_closes()
        {
            await Ask(Open(), "AAPL");
            clock.Now = AfterTheClose;
            await Ask(Closed(), "AAPL");

            Assert.Equal(2, finnhub.AskedQuotes.Count);
        }

        [Fact]
        public async Task A_symbol_Finnhub_doesnt_know_is_not_asked_about_again_for_a_day()
        {
            var first = await Ask(Open(), "ZZZZ");
            Assert.Contains("ZZZZ", first.Unknown);
            Assert.Empty(first.Quotes);

            clock.Now = clock.Now.AddHours(23);
            var again = await Ask(Open(), "ZZZZ");
            Assert.Contains("ZZZZ", again.Unknown);
            Assert.Single(finnhub.AskedQuotes);

            clock.Now = clock.Now.AddHours(2);
            await Ask(Open(), "ZZZZ");
            Assert.Equal(2, finnhub.AskedQuotes.Count);
        }

        [Fact]
        public async Task When_Finnhub_fails_the_last_saved_price_comes_back_marked_as_old()
        {
            await Ask(Open(), "AAPL");
            clock.Now = clock.Now.AddMinutes(5);
            finnhub.Outcome = FinnhubOutcome.Failed;

            var batch = await Ask(Open(), "AAPL");

            Assert.True(batch.ProviderFailed);
            Assert.False(batch.Quotes["AAPL"].IsFresh);
            Assert.Equal(332.67m, batch.Quotes["AAPL"].Price);
            Assert.Equal(MidSession, batch.Quotes["AAPL"].FetchedAt);
        }

        [Fact]
        public async Task A_429_stops_every_caller_for_the_wait_and_the_page_is_told_when_to_ask_again()
        {
            finnhub.Outcome = FinnhubOutcome.RateLimited;
            finnhub.RetryAfter = TimeSpan.FromSeconds(60);

            var batch = await Ask(Open(), "AAPL");
            Assert.Contains("AAPL", batch.Waiting);
            Assert.Equal(TimeSpan.FromSeconds(60), batch.RetryAfter);

            finnhub.Outcome = null;
            clock.Now = clock.Now.AddSeconds(30);
            var still = await Ask(Open(), "AAPL");
            Assert.Single(finnhub.AskedQuotes);           // not asked again while blocked
            Assert.Contains("AAPL", still.Waiting);
        }

        [Fact]
        public async Task More_symbols_than_the_minute_allows_are_spread_over_requests()
        {
            var symbols = Enumerable.Range(0, 60).Select(i => $"S{i}").ToArray();
            foreach (var s in symbols) finnhub.Quotes[s] = Aapl;

            var first = await Ask(Open(), symbols);
            Assert.Equal(25, finnhub.AskedQuotes.Count);      // the per-second cap
            Assert.Equal(35, first.Waiting.Count);
            Assert.NotNull(first.RetryAfter);

            clock.Now = clock.Now.AddSeconds(2);
            await Ask(Open(), symbols);
            clock.Now = clock.Now.AddSeconds(2);
            var third = await Ask(Open(), symbols);
            Assert.Equal(55, finnhub.AskedQuotes.Count);      // the minute's cap
            Assert.Equal(5, third.Waiting.Count);
            Assert.Equal(55, third.Quotes.Count);
        }

        [Fact]
        public async Task The_market_status_is_asked_for_at_most_every_fifteen_minutes()
        {
            finnhub.Status = new() { IsOpen = true, Session = "regular" };
            var state = await market.GetMarketStateAsync(MarketCaller.Page, default);
            Assert.True(state.IsOpen);
            Assert.True(state.FromProvider);

            clock.Now = clock.Now.AddMinutes(14);
            await market.GetMarketStateAsync(MarketCaller.Page, default);
            Assert.Equal(1, finnhub.StatusCalls);

            clock.Now = clock.Now.AddMinutes(2);
            await market.GetMarketStateAsync(MarketCaller.Page, default);
            Assert.Equal(2, finnhub.StatusCalls);
        }

        [Fact]
        public async Task Without_the_market_status_the_clock_decides()
        {
            finnhub.Outcome = FinnhubOutcome.Failed;

            var during = await market.GetMarketStateAsync(MarketCaller.Page, default);
            Assert.True(during.IsOpen);
            Assert.False(during.FromProvider);

            clock.Now = AfterTheClose;
            Assert.False((await market.GetMarketStateAsync(MarketCaller.Page, default)).IsOpen);

            clock.Now = new DateTimeOffset(2026, 12, 12, 16, 0, 0, TimeSpan.Zero);   // a Saturday, 11 AM ET
            Assert.False((await market.GetMarketStateAsync(MarketCaller.Page, default)).IsOpen);
        }

        [Fact]
        public async Task A_holiday_comes_through_from_the_market_status()
        {
            finnhub.Status = new() { IsOpen = false, Holiday = "Christmas", Session = null };
            var state = await market.GetMarketStateAsync(MarketCaller.Page, default);

            Assert.Equal("Christmas", state.Holiday);
            Assert.False(state.IsOpen);
        }
    }
}
