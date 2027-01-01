using Elysian.Application.Features.Investments.Commands;
using Elysian.Domain.Data;
using Elysian.Infrastructure.Services.Market;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using static Elysian.Tests.Financial.PlaidTestKit;
using static Elysian.Tests.Investments.MarketTestKit;

namespace Elysian.Tests.Investments
{
    /// <summary>The evening job that saves each day's close: the charts' only history</summary>
    public sealed class SaveMarketClosesTests : IDisposable
    {
        private static readonly DateOnly Dec10 = new(2026, 12, 10);
        private static readonly DateOnly Dec11 = new(2026, 12, 11);
        private static readonly DateOnly Dec14 = new(2026, 12, 14);

        private readonly TestHost host = new();
        private readonly FakeClock clock = new(AfterTheClose);
        private readonly Infrastructure.Context.PlatformContext platform = Platform();
        private readonly FakeFinnhub finnhub = new();
        private readonly NoWaitPacing pacing;
        private readonly SaveMarketClosesCommandHandler handler;

        public SaveMarketClosesTests()
        {
            finnhub.Quotes["AAPL"] = Aapl;
            finnhub.Quotes["MSFT"] = Msft;
            finnhub.Quotes["SPY"] = Spy;
            HoldingSeeds.Brokerage(host, Me, 1, "item-1", ("AAPL", 40, 13_000, "equity"), ("MSFT", 18, 7_800, "equity"), (null, 590.09m, 590.09m, "cash"));
            pacing = new NoWaitPacing(wait => clock.Now += wait);
            var market = new MarketDataService(platform, finnhub, new MarketApiLimiter(platform, clock), clock, NullLogger<MarketDataService>.Instance);
            handler = new SaveMarketClosesCommandHandler(host.Context, platform, market, Facts(platform, clock), pacing, clock, NullLogger<SaveMarketClosesCommandHandler>.Instance);
        }

        public void Dispose()
        {
            platform.Dispose();
            host.Dispose();
        }

        private Task<string> Run() => handler.Handle(new SaveMarketClosesCommand(), default);

        private void Saved(string symbol, DateOnly day, decimal close)
        {
            platform.MarketCloses.Add(new MarketClose { Symbol = symbol, TradingDate = day, Close = close, Source = MarketClose.FromQuote, SavedAt = clock.Now.AddDays(-1) });
            platform.SaveChanges();
        }

        private List<MarketClose> Closes(string symbol) =>
            [.. platform.MarketCloses.AsNoTracking().Where(c => c.Symbol == symbol).OrderBy(c => c.TradingDate)];

        [Fact]
        public async Task After_the_close_it_saves_the_day_for_every_holding_and_the_SP_500()
        {
            Assert.Equal("Saved 3 close(s); refreshed 3 52-week range(s) and 2 earnings calendar(s)", await Run());

            Assert.Equal(332.67m, Closes("AAPL").Single(c => c.TradingDate == Dec14).Close);
            Assert.Equal(428.19m, Closes("MSFT").Single().Close);
            Assert.Equal(697.43m, Closes("SPY").Single().Close);
            Assert.Equal(MarketClose.FromQuote, Closes("SPY").Single().Source);
        }

        [Fact]
        public async Task A_second_run_the_same_evening_asks_for_nothing()
        {
            await Run();
            var asked = (finnhub.AskedQuotes.Count, finnhub.AskedMetrics.Count, finnhub.AskedCalendars.Count);

            clock.Now = clock.Now.AddHours(1);
            Assert.Equal("Today's closes are already saved", await Run());
            Assert.Equal(asked, (finnhub.AskedQuotes.Count, finnhub.AskedMetrics.Count, finnhub.AskedCalendars.Count));
        }

        [Fact]
        public async Task Watched_stocks_get_closes_and_ranges_too_and_only_stocks_get_calendars()
        {
            finnhub.Quotes["VTI"] = Vti;
            finnhub.Quotes["NVDA"] = Aapl;
            host.Context.WatchListItems.AddRange(
                new WatchListItem { UserId = "someone-else", Symbol = "VTI", Name = "VANGUARD", Kind = "fund", AddedAt = clock.Now },
                new WatchListItem { UserId = Me, Symbol = "NVDA", Name = "NVIDIA", Kind = "stock", AddedAt = clock.Now },
                new WatchListItem { UserId = "someone-else", Symbol = "NVDA", Name = "NVIDIA", Kind = "stock", AddedAt = clock.Now });
            host.Context.SaveChanges();

            Assert.Equal("Saved 5 close(s); refreshed 5 52-week range(s) and 3 earnings calendar(s)", await Run());
            Assert.Equal(["AAPL", "MSFT", "NVDA"], finnhub.AskedCalendars.Order());
        }

        [Fact]
        public async Task The_next_evening_refreshes_the_day_old_ranges_and_calendars()
        {
            await Run();
            clock.Now = clock.Now.AddDays(1);   // Tuesday evening: the ranges are past 20 hours old
            finnhub.Quotes["AAPL"] = Quote(335m, 332.67m, time: Dec14Close + 86_400);
            finnhub.Quotes["MSFT"] = Quote(430m, 428.19m, time: Dec14Close + 86_400);
            finnhub.Quotes["SPY"] = Quote(700m, 697.43m, time: Dec14Close + 86_400);

            Assert.Equal("Saved 3 close(s); refreshed 3 52-week range(s) and 2 earnings calendar(s)", await Run());
        }

        [Fact]
        public async Task Before_twenty_past_four_it_does_nothing()
        {
            clock.Now = new DateTimeOffset(2026, 12, 14, 21, 10, 0, TimeSpan.Zero);   // 4:10 PM ET

            Assert.Equal("Before today's close", await Run());
            Assert.Empty(finnhub.AskedQuotes);
            Assert.Equal(0, finnhub.StatusCalls);
        }

        [Fact]
        public async Task On_a_weekend_or_a_holiday_it_does_nothing()
        {
            clock.Now = new DateTimeOffset(2026, 12, 12, 21, 30, 0, TimeSpan.Zero);   // Saturday
            Assert.Equal("Not a trading day", await Run());

            clock.Now = new DateTimeOffset(2026, 12, 25, 21, 30, 0, TimeSpan.Zero);   // Christmas, a Friday
            finnhub.Status = new() { IsOpen = false, Holiday = "Christmas" };
            Assert.Equal("The market is closed today", await Run());
            Assert.Empty(finnhub.AskedQuotes);
            Assert.Empty(platform.MarketCloses);
        }

        [Fact]
        public async Task A_day_the_job_missed_is_filled_in_from_the_next_days_previous_close()
        {
            Saved("AAPL", Dec10, 341.43m);       // Thursday saved, Friday missed

            await Run();

            var closes = Closes("AAPL");
            Assert.Equal([Dec10, Dec11, Dec14], closes.Select(c => c.TradingDate));
            Assert.Equal(338.65m, closes[1].Close);
            Assert.Equal(MarketClose.FromPreviousClose, closes[1].Source);
        }

        [Fact]
        public async Task A_missed_day_that_was_a_holiday_is_not_filled_in()
        {
            Saved("AAPL", Dec10, 338.65m);       // nothing traded on the 11th, so the previous close is the 10th's

            await Run();

            Assert.Equal([Dec10, Dec14], Closes("AAPL").Select(c => c.TradingDate));
        }

        [Fact]
        public async Task Yesterdays_close_is_corrected_to_the_official_one()
        {
            Saved("AAPL", Dec11, 338.60m);

            await Run();

            Assert.Equal(338.65m, Closes("AAPL").Single(c => c.TradingDate == Dec11).Close);
        }

        [Fact]
        public async Task Massives_close_is_the_official_one_and_is_never_corrected()
        {
            platform.MarketCloses.Add(new MarketClose { Symbol = "AAPL", TradingDate = Dec11, Close = 338.60m, Source = MarketClose.FromMassive, SavedAt = clock.Now.AddDays(-1) });
            platform.SaveChanges();

            await Run();

            Assert.Equal((338.60m, MarketClose.FromMassive), Closes("AAPL").Where(c => c.TradingDate == Dec11).Select(c => (c.Close, c.Source)).Single());
        }

        [Fact]
        public async Task A_split_Massive_recorded_days_earlier_isnt_inferred_a_second_time()
        {
            Saved("AAPL", Dec11, 1_354.60m);
            platform.MarketSplits.Add(new MarketSplit { Symbol = "AAPL", EffectiveDate = Dec11, Factor = 4, DetectedAt = clock.Now, Source = MarketSplit.FromMassive });
            platform.SaveChanges();

            await Run();

            Assert.Equal(MarketSplit.FromMassive, Assert.Single(platform.MarketSplits).Source);
        }

        [Fact]
        public async Task A_four_for_one_split_is_recorded_instead_of_looking_like_a_crash()
        {
            Saved("AAPL", Dec11, 1_354.60m);     // 4 × 338.65: the price before the split

            await Run();

            var split = Assert.Single(platform.MarketSplits);
            Assert.Equal(("AAPL", Dec14, 4m), (split.Symbol, split.EffectiveDate, split.Factor));
            Assert.Equal(1_354.60m, Closes("AAPL").Single(c => c.TradingDate == Dec11).Close);   // kept as it was
        }

        [Fact]
        public async Task A_real_thirty_percent_fall_is_not_taken_for_a_split()
        {
            Saved("AAPL", Dec11, 480m);

            await Run();

            Assert.Empty(platform.MarketSplits);
            Assert.Equal(480m, Closes("AAPL").Single(c => c.TradingDate == Dec11).Close);
        }

        [Theory]
        [InlineData(2.0, 2.0)]
        [InlineData(4.03, 4.0)]
        [InlineData(0.1004, 0.1)]
        [InlineData(1.49, 1.5)]
        [InlineData(1.25, null)]     // a 25% move
        [InlineData(0.7, null)]
        [InlineData(2.2, null)]      // too far from any ratio
        public void Split_ratios_are_recognised_within_one_and_a_half_percent(double oldOverNew, double? expected)
        {
            var ratio = SaveMarketClosesCommandHandler.SplitRatio((decimal)oldOverNew);
            Assert.Equal(expected is double e ? Math.Round((decimal)e, 8) : null, ratio);
        }

        [Fact]
        public async Task A_stock_that_didnt_trade_today_gets_no_close_for_today()
        {
            finnhub.Quotes["MSFT"] = Quote(439.91m, 441.60m, time: Dec14Close - 3 * 86_400);   // last traded Friday

            Assert.Equal("Saved 2 close(s); 1 didn't trade today; refreshed 3 52-week range(s) and 2 earnings calendar(s)", await Run());
            Assert.Empty(Closes("MSFT"));
        }

        [Fact]
        public async Task More_symbols_than_the_jobs_share_of_the_limit_are_saved_over_several_minutes()
        {
            var tickers = Enumerable.Range(0, 40).Select(i => ($"S{i:00}", 1m, 1m, "equity")).ToArray();
            foreach (var (ticker, _, _, _) in tickers) finnhub.Quotes[ticker] = Aapl;
            HoldingSeeds.Brokerage(host, Me, 1, "item-2", [.. tickers.Select(t => ((string?)t.Item1, t.Item2, t.Item3, t.Item4))]);

            var line = await Run();

            Assert.StartsWith("Saved 43 close(s); refreshed 43 52-week range(s) and 42 earnings calendar(s)", line);
            Assert.NotEmpty(pacing.Waits);
            Assert.Equal(43, platform.MarketCloses.Count());
        }

        [Fact]
        public async Task Holdings_from_another_tenant_are_not_this_tenants_to_save()
        {
            var other = new ElysianTenantInfo { Id = "tenant-2", Identifier = "other", Name = "Other" };
            var (otherContext, _) = host.AsTenant(other);
            otherContext.FinancialAccounts.Add(new FinancialAccount
            {
                PlaidAccountId = "other-acct", Name = "Theirs", Type = "investment",
                InstitutionAccessItem = new InstitutionAccessItem { ItemId = "other-item", InstitutionId = "ins", SyncsHoldings = true },
                Holdings = [new InvestmentHolding { PlaidSecurityId = "x", TickerSymbol = "TSLA", SecurityType = "equity", Quantity = 1, InstitutionValue = 1, SyncedAt = clock.Now }],
            });
            otherContext.SaveChanges();
            finnhub.Quotes["TSLA"] = Aapl;

            await Run();

            Assert.DoesNotContain("TSLA", finnhub.AskedQuotes);
        }
    }
}
