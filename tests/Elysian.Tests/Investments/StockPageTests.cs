using Elysian.Application.Exceptions;
using Elysian.Application.Features.Investments;
using Elysian.Application.Features.Investments.Models;
using Elysian.Application.Features.Investments.Queries;
using Elysian.Application.Interfaces;
using Elysian.Domain.Data;
using Elysian.Domain.Responses.Finnhub;
using Elysian.Infrastructure.Context;
using Elysian.Infrastructure.Identity;
using Elysian.Infrastructure.Services.Market;
using Microsoft.Extensions.Logging.Abstractions;
using static Elysian.Tests.Financial.PlaidTestKit;
using static Elysian.Tests.Investments.MarketTestKit;

namespace Elysian.Tests.Investments
{
    /// <summary>One stock's or fund's page, on the snapshot's Dec 14 figures</summary>
    public sealed class StockPageTests : IDisposable
    {
        private readonly TestHost host = new(TestHost.Principal(Me, "me@example.com"));
        private readonly FakeClock clock = new(AfterTheClose);
        private readonly PlatformContext platform = Platform();
        private readonly FakeFinnhub finnhub = new();
        private readonly FakeMassive massive = new();
        private readonly MarketDataService market;

        private static FinnhubMetric SpyMetric => new()
        {
            High52 = 711.64m, Low52 = 480.1m, Return5Days = -1.9m, Return13Weeks = 4.2m, Return26Weeks = 9.8m, ReturnYearToDate = 17.3m, Return52Weeks = 15.1m,
        };

        private static FinnhubMetric AaplWithKeyNumbers
        {
            get
            {
                var m = AaplMetric;
                m.Return5Days = -3.0933m;
                m.MarketCapitalization = 4834420.762680946m;
                m.PeTtm = 36.6518m;
                m.DividendYield = 0.50534m;
                m.Beta = 1.0965028m;
                return m;
            }
        }

        public StockPageTests()
        {
            finnhub.Quotes["AAPL"] = Aapl;
            finnhub.Quotes["MSFT"] = Msft;
            finnhub.Quotes["VTI"] = Vti;
            finnhub.Quotes["SPY"] = Spy;
            finnhub.Metrics["AAPL"] = AaplWithKeyNumbers;
            finnhub.Metrics["VTI"] = VtiMetric;
            finnhub.Metrics["MSFT"] = MsftMetric;
            finnhub.Metrics["SPY"] = SpyMetric;
            finnhub.Calendars["AAPL"] = AaplCalendar;
            finnhub.Profiles["AAPL"] = AaplProfile;
            finnhub.Profiles["MSFT"] = new FinnhubProfile { Name = "Microsoft Corp", Exchange = "NASDAQ NMS - GLOBAL MARKET", Industry = "Technology" };
            finnhub.Eps["AAPL"] = AaplEps;
            finnhub.Ratings["AAPL"] = AaplRatings;
            finnhub.Insiders["AAPL"] = AaplInsiders;
            market = new MarketDataService(platform, finnhub, new MarketApiLimiter(platform, clock), clock, NullLogger<MarketDataService>.Instance);
        }

        public void Dispose()
        {
            platform.Dispose();
            host.Dispose();
        }

        private Task<StockModel> Stock(string symbol, ClaimsPrincipalAccessor? who = null) =>
            new GetInvestmentStockQueryHandler(host.Context, market, History(), new NoFilings(), who ?? host.ClaimsPrincipalAccessor).Handle(new GetInvestmentStockQuery(symbol), default);

        private MarketHistoryService History() => new(platform, massive, new MarketApiLimiter(platform, clock), new NoWaitPacing(), clock, new MemoryMarketDayStore());

        private void HoldAapl(decimal costBasis)
        {
            HoldingSeeds.Brokerage(host, Me, 1, "mine", ("AAPL", 40, 13_000, "equity"), ("VTI", 10, 3_400, "etf"));
            host.Context.InvestmentHoldings.Single(h => h.TickerSymbol == "AAPL").CostBasis = costBasis;
            host.Context.SaveChanges();
        }

        [Fact]
        public async Task A_stock_I_hold_has_my_position_and_every_panel()
        {
            HoldAapl(10_000);

            var page = await Stock("aapl");

            Assert.Equal(("AAPL", "AAPL", "NASDAQ NMS - GLOBAL MARKET", "Technology", HoldingKinds.Stock), (page.Symbol, page.Name, page.Exchange, page.Industry, page.Kind));
            Assert.Equal((332.67m, -5.98m, -1.77m, PriceSources.Live), (page.Quote!.Price, page.Quote.Change, page.Quote.ChangePercent, page.Quote.Source));
            // 40 × 332.67, and its share of that plus VTI's 10 × 344.55
            var position = page.Position!;
            Assert.Equal((40m, 13_306.80m, 79.4m, -239.20m, 3_306.80m, 33.07m, 250m),
                (position.Shares, position.Worth, position.WeightPercent, position.DayChange, position.Gain, position.GainPercent, position.AverageCost));
            Assert.Equal(-1.11m, page.SpyChangePercent);
            Assert.Equal(new ReturnModel("5 days", -3.09m, -1.9m), page.Returns[0]);
            Assert.Equal(new ReturnModel("52 weeks", 21.80m, 15.1m), page.Returns[4]);
            Assert.Equal((243.42m, 360.83m), (page.Range52!.Low, page.Range52.High));
            Assert.NotNull(page.Range52.CostAt);
            Assert.Equal([new DateOnly(2026, 9, 30), new DateOnly(2026, 6, 30), new DateOnly(2026, 3, 31), new DateOnly(2025, 12, 31)], page.Eps!.Select(e => e.Period));
            Assert.Equal((2.1m, 2.0263m, 3.64m), (page.Eps[0].Actual, page.Eps[0].Expected, page.Eps[0].SurprisePercent));
            Assert.Equal(new NextReportModel(new DateOnly(2027, 1, 27), null, 2.9602m), page.NextReport);
            Assert.Equal(new RatingModel(new DateOnly(2026, 12, 1), 33, 13, 5), page.Ratings!.Now);
            Assert.Equal(new RatingModel(new DateOnly(2026, 9, 1), 34, 15, 4), page.Ratings.Before);
            Assert.Equal(4_834_420_762_681m, page.KeyNumbers!.Single(k => k.Label == "Company value").Value);
            Assert.Equal(36.65m, page.KeyNumbers!.Single(k => k.Label == "Price to earnings").Value);
            Assert.Null(page.KeyNumbers!.Single(k => k.Label == "Current ratio").Value);
            Assert.Equal([InsiderKinds.Sale, InsiderKinds.Sale], page.Insiders!.Select(i => i.Kind));
            Assert.Equal((2_398m, 350.37m), (page.Insiders[0].Shares, page.Insiders[0].Price));
            Assert.Equal(-4_796m, page.InsiderNet90Days);
            Assert.Empty(page.Pending);
            Assert.False(page.ProviderDown);
            Assert.Equal(120, page.RefreshAfterSeconds);   // the market is closed, but its two years of closes are on their way
            Assert.Equal(["profile:AAPL", "eps:AAPL", "ratings:AAPL", "insiders:AAPL"], finnhub.Asked);
            Assert.Equal(["AAPL"], finnhub.AskedCalendars);
        }

        [Fact]
        public async Task A_fund_skips_what_funds_dont_have()
        {
            HoldAapl(10_000);

            var page = await Stock("VTI");

            Assert.Equal((HoldingKinds.Fund, "VTI"), (page.Kind, page.Name));
            Assert.NotNull(page.Position);
            Assert.Null(page.Eps);
            Assert.Null(page.Ratings);
            Assert.Null(page.KeyNumbers);
            Assert.Null(page.Insiders);
            Assert.Null(page.InsiderNet90Days);
            Assert.Null(page.NextReport);
            // Known as a fund from the brokerage: no profile, EPS, ratings, insiders or calendar asked for
            Assert.Empty(finnhub.Asked);
            Assert.Empty(finnhub.AskedCalendars);
            Assert.Equal(["SPY", "VTI"], finnhub.AskedMetrics.Order());
        }

        [Fact]
        public async Task A_symbol_with_no_profile_is_taken_for_a_fund()
        {
            finnhub.Quotes["QQQ"] = Quote(610.2m, 615.4m);

            var page = await Stock("QQQ");

            Assert.Equal((HoldingKinds.Fund, "QQQ"), (page.Kind, page.Name));
            Assert.Null(page.Position);
            Assert.False(page.Watching);
            Assert.Equal(["profile:QQQ"], finnhub.Asked);
        }

        [Fact]
        public async Task A_stock_I_only_watch_has_no_position()
        {
            host.Context.WatchListItems.Add(new WatchListItem { UserId = Me, Symbol = "MSFT", Name = "MICROSOFT CORP", Kind = HoldingKinds.Stock, AddedAt = clock.Now });
            host.Context.SaveChanges();

            var page = await Stock("MSFT");

            Assert.Equal(("MICROSOFT CORP", true), (page.Name, page.Watching));
            Assert.Null(page.Position);
            Assert.Null(page.Range52!.CostAt);
            Assert.Empty(page.Eps!);
            Assert.Null(page.Ratings);
            Assert.Equal(0m, page.InsiderNet90Days);
        }

        [Fact]
        public async Task A_symbol_Finnhub_doesnt_have_isnt_found()
        {
            var error = await Assert.ThrowsAsync<NotFoundException>(() => Stock("ZZZZ"));

            Assert.Equal("Finnhub doesn't have ZZZZ as a US stock or fund.", error.Message);
        }

        [Fact]
        public async Task An_average_cost_outside_the_range_gets_no_mark_but_is_still_given()
        {
            HoldAapl(8_000);   // $200 a share, below the 52-week low of $243.42

            var page = await Stock("AAPL");

            Assert.Equal(200m, page.Position!.AverageCost);
            Assert.Null(page.Range52!.CostAt);
        }

        [Fact]
        public async Task Someone_elses_holding_isnt_my_position()
        {
            HoldAapl(10_000);
            var someone = new ClaimsPrincipalAccessor { Principal = TestHost.Principal("someone-else", "someone@example.com") };

            var page = await Stock("AAPL", someone);

            Assert.Null(page.Position);
        }

        [Fact]
        public async Task Closes_come_oldest_first_adjusted_for_a_split_with_the_gaps()
        {
            void Close(int day, decimal close) => platform.MarketCloses.Add(new MarketClose
            {
                Symbol = "AAPL", TradingDate = new DateOnly(2026, 12, day), Close = close, Source = MarketClose.FromQuote, SavedAt = clock.Now,
            });
            Close(11, 103);
            Close(1, 400);
            Close(2, 404);
            Close(3, 101);   // a 4-for-1 split took effect on the 3rd
            Close(4, 102);
            Close(9, 102.5m);   // Friday the 5th and Monday the 8th missing: a gap
            platform.MarketCloses.Add(new MarketClose { Symbol = "MSFT", TradingDate = new DateOnly(2026, 12, 4), Close = 1, Source = MarketClose.FromQuote, SavedAt = clock.Now });
            platform.MarketSplits.Add(new MarketSplit { Symbol = "AAPL", EffectiveDate = new DateOnly(2026, 12, 3), Factor = 4, DetectedAt = clock.Now });
            platform.SaveChanges();

            var page = await Stock("AAPL");

            Assert.Equal([(1, 100m), (2, 101m), (3, 101m), (4, 102m), (9, 102.5m), (11, 103m)], page.Closes.Select(c => (c.Date.Day, c.Close)));
            // Wednesday the 10th alone is missing before the 11th: it could be a holiday, so it isn't a gap
            Assert.Equal([new CloseGapModel(new DateOnly(2026, 12, 4), new DateOnly(2026, 12, 9))], page.Gaps);
            Assert.Equal([new SplitModel(new DateOnly(2026, 12, 3), 4)], page.Splits);
        }

        [Fact]
        public void Three_months_ago_is_the_month_three_before_the_newest()
        {
            var months = new List<AnalystRatings>
            {
                new(new DateOnly(2026, 10, 1), 1, 1, 1, 1, 1),
                new(new DateOnly(2026, 12, 1), 2, 2, 2, 0, 0),
                new(new DateOnly(2026, 9, 1), 5, 0, 1, 0, 1),
            };

            var ratings = InvestmentStock.Ratings(months)!;

            Assert.Equal(new RatingModel(new DateOnly(2026, 12, 1), 4, 2, 0), ratings.Now);
            Assert.Equal(new RatingModel(new DateOnly(2026, 9, 1), 5, 1, 1), ratings.Before);
            Assert.Null(InvestmentStock.Ratings([new(new DateOnly(2026, 12, 1), 1, 0, 0, 0, 0), new(new DateOnly(2026, 11, 1), 1, 0, 0, 0, 0)])!.Before);
            Assert.Null(InvestmentStock.Ratings([]));
        }

        [Fact]
        public void The_insider_net_adds_purchases_and_sales_only()
        {
            var day = new DateOnly(2026, 12, 1);
            var (trades, net) = InvestmentStock.Insiders(
            [
                new("A", 1_000, day, "P", 300, false),
                new("B", -400, day.AddDays(2), "S", 320, false),
                new("C", 5_000, day.AddDays(1), "A", null, false),   // an award isn't buying
                new("D", -900, day.AddDays(3), "F", 330, false),     // withheld for tax isn't selling
                new("E", 2_000, day.AddDays(4), "M", 100, true),     // options: not shares
            ]);

            Assert.Equal(600m, net);
            Assert.Equal([(InsiderKinds.TaxWithheld, 900m), (InsiderKinds.Sale, 400m), (InsiderKinds.Award, 5_000m), (InsiderKinds.Purchase, 1_000m)],
                trades.Select(t => (t.Kind, t.Shares)));
        }

        [Fact]
        public async Task A_metric_saved_before_key_numbers_were_kept_is_asked_for_again()
        {
            platform.MarketData.Add(new MarketDataEntry
            {
                Endpoint = MarketDataService.MetricEndpoint, Key = "AAPL", Json = """{"52WeekHigh":360.83,"52WeekLow":243.42}""",
                FetchedAt = clock.Now.AddHours(-1), FreshUntil = clock.Now.AddHours(23),
            });
            platform.SaveChanges();

            var page = await Stock("AAPL");

            Assert.Contains("AAPL", finnhub.AskedMetrics);
            Assert.Equal(36.65m, page.KeyNumbers!.Single(k => k.Label == "Price to earnings").Value);
        }

        [Fact]
        public async Task What_the_limit_couldnt_fit_comes_back_pending()
        {
            HoldAapl(10_000);
            new MarketApiLimiter(platform, clock).BlockAsync(TimeSpan.FromSeconds(40), default).GetAwaiter().GetResult();

            var page = await Stock("AAPL");

            Assert.Contains(StockParts.Quote, page.Pending);
            Assert.Contains(StockParts.Eps, page.Pending);
            Assert.NotNull(page.RetryAfterSeconds);
            Assert.Empty(finnhub.Asked);
        }

        [Fact]
        public async Task The_page_reads_two_years_of_closes()
        {
            HoldAapl(10_000);
            platform.MarketCloses.Add(new MarketClose { Symbol = "AAPL", TradingDate = new DateOnly(2024, 12, 16), Close = 250, Source = MarketClose.FromMassive, SavedAt = clock.Now });
            platform.MarketCloses.Add(new MarketClose { Symbol = "AAPL", TradingDate = new DateOnly(2024, 12, 13), Close = 249, Source = MarketClose.FromMassive, SavedAt = clock.Now });
            platform.SaveChanges();

            var page = await Stock("AAPL");

            // Dec 14, 2024 is two years before the snapshot's Dec 14
            Assert.Equal(new DateOnly(2024, 12, 16), page.Closes.First().Date);
        }

        private void History(string symbol, string state)
        {
            platform.MarketHistorySymbols.Add(new MarketHistorySymbol { Symbol = symbol, State = state, NeededAt = clock.Now });
            platform.SaveChanges();
        }

        [Fact]
        public async Task Each_state_of_a_stocks_history_is_told_to_the_page()
        {
            HoldAapl(10_000);
            History("VTI", MarketHistorySymbol.Done);
            History("MSFT", MarketHistorySymbol.NotFound);

            var held = await Stock("AAPL");   // held, not tracked yet: the job picks it up on its next run
            Assert.Equal(new HistoryModel(HistoryStates.Loading, 10), held.History);
            Assert.Equal(120, held.RefreshAfterSeconds);   // asked again every 2 minutes even with the market closed

            Assert.Equal(new HistoryModel(HistoryStates.Ready, null), (await Stock("VTI")).History);
            Assert.Null((await Stock("VTI")).RefreshAfterSeconds);
            Assert.Equal(HistoryStates.NotOnMassive, (await Stock("MSFT")).History.State);

            // Neither held nor watched: browsing doesn't queue calls, the page offers to watch it
            finnhub.Quotes["NVDA"] = Aapl;
            Assert.Equal(HistoryStates.NotTracked, (await Stock("NVDA")).History.State);

            // The page never calls Massive, whatever the state
            Assert.Empty(massive.Asked);
        }

        [Fact]
        public async Task SPY_is_always_tracked()
        {
            Assert.Equal(HistoryStates.Loading, (await Stock("SPY")).History.State);
        }

        [Fact]
        public async Task The_dividend_line_has_the_last_and_the_next()
        {
            HoldAapl(10_000);
            History("AAPL", MarketHistorySymbol.Done);
            platform.MarketDividends.AddRange(
                new MarketDividend { Id = "a", Symbol = "AAPL", ExDividendDate = new DateOnly(2026, 8, 11), PayDate = new DateOnly(2026, 8, 14), CashAmount = 0.26m, Currency = "USD", Frequency = 4, DistributionType = "recurring", SavedAt = clock.Now },
                new MarketDividend { Id = "b", Symbol = "AAPL", ExDividendDate = new DateOnly(2026, 11, 12), PayDate = new DateOnly(2026, 11, 16), CashAmount = 0.27m, Currency = "USD", Frequency = 4, DistributionType = "recurring", SavedAt = clock.Now },
                new MarketDividend { Id = "c", Symbol = "AAPL", ExDividendDate = new DateOnly(2027, 2, 9), CashAmount = 1m, Currency = "USD", Frequency = 0, DistributionType = "special", SavedAt = clock.Now },
                new MarketDividend { Id = "d", Symbol = "MSFT", ExDividendDate = new DateOnly(2026, 11, 20), CashAmount = 0.91m, Currency = "USD", Frequency = 4, DistributionType = "recurring", SavedAt = clock.Now });
            platform.SaveChanges();

            var page = await Stock("AAPL");

            Assert.Equal(new DividendModel(new DateOnly(2026, 11, 12), new DateOnly(2026, 11, 16), 0.27m, "USD", 4, false), page.LastDividend);
            Assert.Equal(new DividendModel(new DateOnly(2027, 2, 9), null, 1m, "USD", null, true), page.NextDividend);
            Assert.Null((await Stock("VTI")).LastDividend);
        }
    }
}
