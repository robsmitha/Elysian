using Elysian.Application.Features.Investments;
using Elysian.Application.Features.Investments.Models;
using Elysian.Application.Interfaces;
using static Elysian.Tests.Investments.MarketTestKit;

namespace Elysian.Tests.Investments
{
    /// <summary>"Worth a look" and the 52-week range bar, on the snapshot's real figures</summary>
    public class InvestmentAlertsTests
    {
        private static readonly DateOnly Dec14 = new(2026, 12, 14);
        private const decimal SpyToday = -1.11m;

        private static AlertCandidate Held(string symbol, Domain.Responses.Finnhub.FinnhubQuote quote, Domain.Responses.Finnhub.FinnhubMetric? metric = null,
            decimal? dayDollars = null, IReadOnlyList<EarningsDate>? earnings = null, bool split = false, bool stock = true) =>
            new(symbol, true, stock, Live(symbol, quote), dayDollars, metric == null ? null : Metric(metric), earnings, split);

        private static AlertCandidate Watched(string symbol, Domain.Responses.Finnhub.FinnhubQuote? quote, Domain.Responses.Finnhub.FinnhubMetric? metric = null,
            IReadOnlyList<EarningsDate>? earnings = null, bool stock = true) =>
            new(symbol, false, stock, quote == null ? null : Live(symbol, quote), null, metric == null ? null : Metric(metric), earnings, false);

        [Fact]
        public void On_the_snapshot_day_only_Microsofts_fall_stands_out()
        {
            // AAPL fell 1.77%, under twice the S&P 500's 1.11%; MSFT fell 2.66%, over it
            var alerts = InvestmentAlerts.Find([Held("AAPL", Aapl, AaplMetric, -239.20m), Held("MSFT", Msft, MsftMetric, -210.96m)], SpyToday, Dec14);

            var alert = Assert.Single(alerts);
            Assert.Equal(("MSFT", AlertKinds.BigMove, true, 428.19m, -2.66m), (alert.Symbol, alert.Kind, alert.Owned, alert.Price, alert.Percent));
        }

        [Fact]
        public void Todays_high_past_the_52_week_high_is_a_new_high()
        {
            var alert = Assert.Single(InvestmentAlerts.Find([Held("AAPL", Quote(362m, 355m, high: 363.10m, low: 354m), AaplMetric)], SpyToday, Dec14));
            Assert.Equal((AlertKinds.NewHigh, 1.97m), (alert.Kind, alert.Percent));
        }

        [Fact]
        public void A_low_equal_to_the_52_week_low_counts_because_the_figure_may_already_include_today()
        {
            var alert = Assert.Single(InvestmentAlerts.Find([Held("AAPL", Quote(245m, 250m, high: 251m, low: 243.42m), AaplMetric)], SpyToday, Dec14));
            Assert.Equal(AlertKinds.NewLow, alert.Kind);
        }

        [Fact]
        public void A_new_low_on_the_day_of_a_split_is_not_one()
        {
            // A 4-for-1 split takes the price far below a range that is still in pre-split dollars
            var alerts = InvestmentAlerts.Find([Held("AAPL", Quote(83.17m, 84.66m, high: 85.12m, low: 82.82m), AaplMetric, split: true)], SpyToday, Dec14);
            Assert.DoesNotContain(alerts, a => a.Kind == AlertKinds.NewLow);
        }

        [Fact]
        public void A_52_week_high_from_the_range_alone_never_fires_without_todays_own_high()
        {
            // The range says 360.83, but today's high is under it: that high was set on another day
            var alerts = InvestmentAlerts.Find([Held("AAPL", Quote(350m, 349m, high: 352m, low: 348m), AaplMetric)], 0m, Dec14);
            Assert.DoesNotContain(alerts, a => a.Kind == AlertKinds.NewHigh);
        }

        [Fact]
        public void Earnings_reported_this_week_show_actual_against_expected()
        {
            List<EarningsDate> earnings = [new(new DateOnly(2026, 12, 10), EarningsHours.AfterClose, 1.20m, 1.31m), new(new DateOnly(2027, 3, 11), null, 1.4m, null)];
            var alert = Assert.Single(InvestmentAlerts.Find([Held("ORCL", Quote(200m, 199m), earnings: earnings)], SpyToday, Dec14));

            Assert.Equal((AlertKinds.Reported, 1.31m, 1.20m, new DateOnly(2026, 12, 10)), (alert.Kind, alert.EpsActual, alert.EpsExpected, alert.ReportedOn));
        }

        [Fact]
        public void A_report_more_than_a_week_old_or_without_its_numbers_is_not_news()
        {
            List<EarningsDate> earnings = [new(new DateOnly(2026, 12, 6), null, 1.20m, 1.31m), new(new DateOnly(2026, 12, 14), null, 1.0m, null)];
            Assert.Empty(InvestmentAlerts.Find([Held("ORCL", Quote(200m, 199m), earnings: earnings)], SpyToday, Dec14));
        }

        [Fact]
        public void A_fund_has_no_earnings_alert()
        {
            List<EarningsDate> earnings = [new(new DateOnly(2026, 12, 10), null, 1.20m, 1.31m)];
            Assert.Empty(InvestmentAlerts.Find([Held("VTI", Quote(344m, 343m), earnings: earnings, stock: false)], SpyToday, Dec14));
        }

        [Fact]
        public void Within_three_percent_of_the_high_says_how_far_below()
        {
            var alert = Assert.Single(InvestmentAlerts.Find([Held("AAPL", Quote(352m, 351m, high: 353m, low: 350m), AaplMetric)], SpyToday, Dec14));
            Assert.Equal((AlertKinds.NearHigh, 2.45m), (alert.Kind, alert.Percent));   // (360.83 − 352) ÷ 360.83
        }

        [Fact]
        public void A_small_move_is_not_big_however_quiet_the_market()
        {
            // 0.8% is more than twice a 0.1% market, but under the 1% floor
            Assert.Empty(InvestmentAlerts.Find([Held("AAPL", Quote(100.8m, 100m))], 0.1m, Dec14));
            Assert.Single(InvestmentAlerts.Find([Held("AAPL", Quote(101.2m, 100m))], 0.1m, Dec14));
        }

        [Fact]
        public void Without_a_price_only_an_earnings_report_can_be_worth_a_look()
        {
            List<EarningsDate> earnings = [new(new DateOnly(2026, 12, 11), null, 1.20m, 1.31m)];
            var alerts = InvestmentAlerts.Find([Watched("NVDA", null, AaplMetric), Watched("ORCL", null, earnings: earnings)], SpyToday, Dec14);
            Assert.Equal(["ORCL"], alerts.Select(a => a.Symbol));
        }

        [Fact]
        public void At_most_five_most_important_first_and_holdings_before_the_watch_list()
        {
            var big = Quote(95m, 100m);   // −5%: a big move
            var alerts = InvestmentAlerts.Find(
            [
                Watched("W1", Quote(90m, 100m)),                                   // big move, −10%
                Held("H1", big, dayDollars: -50m),
                Held("H2", big, dayDollars: -500m),
                Watched("W2", Quote(97m, 100m)),                                   // big move, −3%
                Held("NEWHI", Quote(362m, 355m, high: 363.10m, low: 354m), AaplMetric, dayDollars: 70m),
                Watched("NEAR", Quote(352m, 351m, high: 353m, low: 350m), AaplMetric),
            ], SpyToday, Dec14);

            Assert.Equal(["NEWHI", "NEAR", "H2", "H1", "W1"], alerts.Select(a => a.Symbol));
        }

        [Fact]
        public void The_range_bar_places_the_price_and_the_average_cost()
        {
            var range = InvestmentMath.Range(Metric(AaplMetric), Live("AAPL", Aapl), 325m)!;

            Assert.Equal((243.42m, 360.83m), (range.Low, range.High));
            Assert.Equal(76.0m, range.At);       // (332.67 − 243.42) ÷ (360.83 − 243.42)
            Assert.Equal(69.5m, range.CostAt);   // (325 − 243.42) ÷ 117.41
        }

        [Fact]
        public void A_cost_outside_the_range_gets_no_mark_and_todays_high_widens_it()
        {
            var range = InvestmentMath.Range(Metric(AaplMetric), Live("AAPL", Quote(365m, 355m, high: 370m, low: 354m)), 200m)!;

            Assert.Equal(370m, range.High);
            Assert.Null(range.CostAt);
            Assert.Null(InvestmentMath.Range(Metric(new Domain.Responses.Finnhub.FinnhubMetric()), Live("AAPL", Aapl), 325m));   // a fund Finnhub has no range for
        }
    }
}
