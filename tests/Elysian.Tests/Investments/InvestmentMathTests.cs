using Elysian.Application.Features.Investments;
using Elysian.Application.Features.Investments.Models;
using Elysian.Application.Interfaces;
using static Elysian.Tests.Investments.MarketTestKit;

namespace Elysian.Tests.Investments
{
    /// <summary>The Investments page's numbers. Each expected figure was worked out by hand from the Dec 14 closes.</summary>
    public class InvestmentMathTests
    {
        private static readonly DateTimeOffset Synced = new(2026, 12, 14, 14, 2, 0, TimeSpan.Zero);
        private static readonly DateOnly Dec14 = new(2026, 12, 14);
        private static readonly DateOnly Dec11 = new(2026, 12, 11);

        private static HoldingLot Lot(string? ticker, decimal shares, decimal value, decimal? cost = null, string type = "equity",
            bool cash = false, decimal? bankPrice = null, DateOnly? bankPriceAsOf = null, string currency = "USD",
            string account = "Individual Brokerage", string? mask = "4321", string? name = null) =>
            new(ticker ?? name ?? "sec", ticker, name ?? ticker, type, cash, shares, bankPrice, bankPriceAsOf, value, cost, currency,
                account, mask, "E*TRADE", Synced);

        private static QuoteBatch Batch(params (string Symbol, Domain.Responses.Finnhub.FinnhubQuote Quote)[] quotes) =>
            new(quotes.ToDictionary(q => q.Symbol, q => Live(q.Symbol, q.Quote)), new HashSet<string>(), new HashSet<string>(), false, null);

        private static readonly HoldingLot[] Portfolio =
        [
            Lot("AAPL", 40, 13_000, cost: 7_488),
            Lot("VTI", 60, 20_000, cost: 15_726, type: "etf"),
            Lot(null, 590.09m, 590.09m, type: "cash", cash: true, name: "U.S. Dollar"),
        ];

        [Fact]
        public void Worth_today_and_gain_add_up_from_live_prices_and_the_bank_value_of_cash()
        {
            var model = InvestmentMath.Build(Portfolio, Batch(("AAPL", Aapl), ("VTI", Vti), ("SPY", Spy)), Closed());

            Assert.Equal(34_569.89m, model.Totals.Worth);           // 13,306.80 + 20,673.00 + 590.09
            Assert.Equal(3, model.Totals.Count);
            Assert.Equal(-469.00m, model.Totals.DayChange);         // 40 × −5.98 + 60 × −3.83
            Assert.Equal(-1.34m, model.Totals.DayChangePercent);    // −469 ÷ (34,569.89 + 469)
            Assert.Equal(-1.11m, model.Totals.SpyChangePercent);    // SPY 697.43 against 705.29
            Assert.Equal(-0.22m, model.Totals.VersusSpyPoints);
            Assert.Equal(10_765.80m, model.Totals.Gain);
            Assert.Equal(46.38m, model.Totals.GainPercent);         // 10,765.80 ÷ 23,214
            Assert.Empty(model.Totals.GainLeavesOut);
            Assert.Empty(model.Totals.DayLeavesOut);                // cash doesn't move

            Assert.Equal(["VTI", "AAPL"], model.Holdings.Select(h => h.Symbol));
            var aapl = model.Holdings.Single(h => h.Symbol == "AAPL");
            Assert.Equal(13_306.80m, aapl.Worth);
            Assert.Equal(-239.20m, aapl.DayChange);
            Assert.Equal(-1.77m, aapl.DayChangePercent);
            Assert.Equal(5_818.80m, aapl.Gain);
            Assert.Equal(77.71m, aapl.GainPercent);
            Assert.Equal(38.5m, aapl.WeightPercent);
            Assert.Equal(PriceSources.Live, aapl.PriceSource);
            Assert.Equal(HoldingKinds.Fund, model.Holdings[0].Kind);

            var cash = Assert.Single(model.Other);
            Assert.Equal(HoldingKinds.Cash, cash.Kind);
            Assert.Null(cash.Gain);
            Assert.Null(cash.Price);
        }

        [Fact]
        public void The_total_is_the_sum_of_the_rounded_rows_so_the_column_adds_up()
        {
            var lots = new[] { Lot("AAPL", 1.333m, 1, type: "equity"), Lot("MSFT", 2.777m, 1), Lot("VTI", 0.5555m, 1, type: "etf") };
            var model = InvestmentMath.Build(lots, Batch(("AAPL", Aapl), ("MSFT", Msft), ("VTI", Vti), ("SPY", Spy)), Closed());

            Assert.Equal(model.Holdings.Sum(h => h.Worth), model.Totals.Worth);
            Assert.All(model.Holdings, h => Assert.Equal(Math.Round(h.Worth, 2), h.Worth));
        }

        [Fact]
        public void The_same_ticker_in_two_accounts_is_one_row_that_lists_both()
        {
            var lots = new[]
            {
                Lot("aapl", 10, 3_000, cost: 2_000, account: "Individual Brokerage", mask: "4321"),
                Lot("AAPL", 5, 1_500, cost: 1_000, account: "Roth IRA", mask: "9876"),
            };
            var model = InvestmentMath.Build(lots, Batch(("AAPL", Aapl), ("SPY", Spy)), Closed());

            var row = Assert.Single(model.Holdings);
            Assert.Equal(15, row.Shares);
            Assert.Equal(4_990.05m, row.Worth);     // 15 × 332.67
            Assert.Equal(3_000, row.CostBasis);
            Assert.Equal(1_990.05m, row.Gain);
            Assert.Equal(["Individual Brokerage", "Roth IRA"], row.Accounts.Select(a => a.Name));
            Assert.Equal(3_326.70m, row.Accounts[0].Worth);
        }

        [Fact]
        public void A_lot_without_a_cost_leaves_its_row_without_a_gain_and_the_total_says_so()
        {
            var lots = new[] { Lot("AAPL", 10, 3_000, cost: 2_000), Lot("AAPL", 5, 1_500, cost: null, account: "Roth IRA"), Lot("MSFT", 2, 800, cost: 700) };
            var model = InvestmentMath.Build(lots, Batch(("AAPL", Aapl), ("MSFT", Msft), ("SPY", Spy)), Closed());

            Assert.Null(model.Holdings.Single(h => h.Symbol == "AAPL").Gain);
            Assert.Equal(["AAPL"], model.Totals.GainLeavesOut);
            Assert.Equal(156.38m, model.Totals.Gain);           // MSFT only: 856.38 − 700
            Assert.Equal(22.34m, model.Totals.GainPercent);     // 156.38 ÷ 700
        }

        [Fact]
        public void Holdings_that_cant_be_priced_live_count_at_the_bank_value_with_no_change_today()
        {
            var lots = new[]
            {
                Lot("AAPL", 10, 3_000, cost: 2_000),
                Lot("VFIAX", 3, 1_800, cost: 1_500, type: "mutual fund", bankPrice: 600, bankPriceAsOf: Dec11),
                Lot(null, 1, 250, type: "fixed income", name: "Treasury Note"),
                Lot("AAPL270115C00300000", 1, 4_200, type: "derivative"),
                Lot("ZZZZ", 4, 400, cost: 300),              // Finnhub doesn't know it
            };
            var batch = new QuoteBatch(new Dictionary<string, MarketQuote> { ["AAPL"] = Live("AAPL", Aapl), ["SPY"] = Live("SPY", Spy) },
                new HashSet<string> { "ZZZZ" }, new HashSet<string>(), false, null);

            var model = InvestmentMath.Build(lots, batch, Closed());

            Assert.Equal(["AAPL"], model.Holdings.Select(h => h.Symbol));
            Assert.Equal(4, model.Other.Count);
            Assert.All(model.Other, o => Assert.Equal(PriceSources.Bank, o.PriceSource));
            Assert.All(model.Other, o => Assert.Null(o.DayChange));
            Assert.Equal(3_326.70m + 1_800 + 250 + 4_200 + 400, model.Totals.Worth);
            Assert.Equal(-59.80m, model.Totals.DayChange);    // AAPL only
            Assert.Equal(["AAPL270115C00300000", "Treasury Note", "VFIAX", "ZZZZ"], model.Totals.DayLeavesOut.Order(StringComparer.Ordinal));

            var fund = model.Other.Single(o => o.Symbol == "VFIAX");
            Assert.Equal(HoldingKinds.MutualFund, fund.Kind);
            Assert.Equal(Dec11, fund.BankPriceAsOf);
            Assert.Equal(300, fund.Gain);                      // the bank's own value less what was paid
            Assert.Equal("No live price for ZZZZ", model.Other.Single(o => o.Symbol == "ZZZZ").Note);
        }

        [Fact]
        public void A_holding_in_another_currency_is_left_out_of_every_total()
        {
            var lots = new[] { Lot("AAPL", 10, 3_000), Lot("SHOP", 10, 1_000, currency: "CAD") };
            var model = InvestmentMath.Build(lots, Batch(("AAPL", Aapl), ("SPY", Spy)), Closed());

            Assert.Equal(3_326.70m, model.Totals.Worth);
            var left = Assert.Single(model.Totals.LeftOutForeign);
            Assert.Equal("CAD", left.Currency);
            Assert.DoesNotContain(model.Other, o => o.Symbol == "SHOP");
        }

        [Fact]
        public void A_live_price_far_from_the_banks_own_for_the_same_day_isnt_trusted()
        {
            // The bank priced AAPL on Friday at 15% under Finnhub's previous close: a different security, or a split
            var off = new[] { Lot("AAPL", 10, 2_880, bankPrice: 287.85m, bankPriceAsOf: Dec11) };
            var model = InvestmentMath.Build(off, Batch(("AAPL", Aapl), ("SPY", Spy)), Closed());
            Assert.Empty(model.Holdings);
            Assert.Equal("Prices don't match E*TRADE's for this ticker", model.Other.Single().Note);
            Assert.Equal(2_880, model.Totals.Worth);

            // 5% apart is a day's move, not a mismatch
            var close = new[] { Lot("AAPL", 10, 3_220, bankPrice: 321.72m, bankPriceAsOf: Dec11) };
            Assert.Single(InvestmentMath.Build(close, Batch(("AAPL", Aapl), ("SPY", Spy)), Closed()).Holdings);

            // A bank price from weeks ago can't be compared, so it is let be
            var old = new[] { Lot("AAPL", 10, 2_000, bankPrice: 200m, bankPriceAsOf: new DateOnly(2026, 11, 2)) };
            Assert.Single(InvestmentMath.Build(old, Batch(("AAPL", Aapl), ("SPY", Spy)), Closed()).Holdings);
        }

        [Fact]
        public void A_holding_still_waiting_for_its_first_price_counts_at_the_bank_value_and_the_page_is_told_to_ask_again()
        {
            var lots = new[] { Lot("AAPL", 10, 3_000) };
            var batch = new QuoteBatch(new Dictionary<string, MarketQuote>(), new HashSet<string>(), new HashSet<string> { "AAPL", "SPY" }, false, TimeSpan.FromSeconds(41.2));

            var model = InvestmentMath.Build(lots, batch, Open());

            Assert.Equal("Waiting for a live price", model.Other.Single().Note);
            Assert.Null(model.Totals.DayChange);
            Assert.Equal(["quotes"], model.Pending);
            Assert.Equal(42, model.RetryAfterSeconds);
            Assert.Equal(60, model.RefreshAfterSeconds);
        }

        [Fact]
        public void A_last_known_price_is_used_and_marked_as_such()
        {
            var batch = new QuoteBatch(new Dictionary<string, MarketQuote> { ["AAPL"] = Live("AAPL", Aapl, fresh: false) },
                new HashSet<string>(), new HashSet<string>(), ProviderFailed: true, null);

            var model = InvestmentMath.Build([Lot("AAPL", 10, 3_000)], batch, Open());

            Assert.Equal(PriceSources.LastKnown, model.Holdings.Single().PriceSource);
            Assert.True(model.ProviderDown);
            Assert.Null(model.Totals.SpyChangePercent);
        }

        [Fact]
        public void Nobody_with_holdings_gets_zeros_not_made_up_figures()
        {
            var model = InvestmentMath.Build([], Batch(("SPY", Spy)), Closed());

            Assert.Equal(0, model.Totals.Worth);
            Assert.Null(model.Totals.DayChange);
            Assert.Null(model.Totals.DayChangePercent);
            Assert.Null(model.Totals.Gain);
            Assert.Null(model.RefreshAfterSeconds);
            Assert.Equal(Dec14, model.Market.SessionDate);
        }

        [Fact]
        public void The_page_asks_for_SPY_and_only_the_holdings_that_can_be_priced_live()
        {
            var lots = new[] { Lot("aapl", 1, 1), Lot("VTI", 1, 1, type: "etf"), Lot(null, 1, 1, type: "cash", cash: true), Lot("VFIAX", 1, 1, type: "mutual fund"), Lot("SHOP", 1, 1, currency: "CAD"), Lot("SQQQ", -5, -50) };

            Assert.Equal(["AAPL", "VTI", "SPY"], InvestmentMath.SymbolsFor(lots));
        }
    }
}
