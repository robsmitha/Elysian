using Elysian.Application.Features.Investments.Models;
using Elysian.Application.Interfaces;

namespace Elysian.Application.Features.Investments
{
    /// <summary>The stock page's figures from Finnhub's answers and the saved closes; the page only draws them</summary>
    public static class InvestmentStock
    {
        public const int MaxInsiders = 12;

        /// <summary>Finnhub's returns are to the last close, each beside the S&amp;P 500's over the same time</summary>
        public static List<ReturnModel> Returns(MarketMetric? own, MarketMetric? spy) =>
        [
            new("5 days", Round2(own?.Return5Days), Round2(spy?.Return5Days)),
            new("13 weeks", Round2(own?.Return13Weeks), Round2(spy?.Return13Weeks)),
            new("26 weeks", Round2(own?.Return26Weeks), Round2(spy?.Return26Weeks)),
            new("This year", Round2(own?.ReturnYearToDate), Round2(spy?.ReturnYearToDate)),
            new("52 weeks", Round2(own?.Return52Weeks), Round2(spy?.Return52Weeks)),
        ];

        /// <summary>
        /// Closes oldest first, each divided by every split found after it so the line doesn't drop at a split, and
        /// the stretches where more than one weekday is missing: one can be a holiday, two in a row can't.
        /// </summary>
        public static (List<CloseModel> Closes, List<CloseGapModel> Gaps) Closes(PriceHistory history)
        {
            var closes = history.Closes.OrderBy(c => c.Date)
                .Select(c =>
                {
                    var factor = history.Splits.Where(s => s.Date > c.Date && s.Factor > 0).Aggregate(1m, (f, s) => f * s.Factor);
                    return new CloseModel(c.Date, Math.Round(c.Close / factor, 4, MidpointRounding.AwayFromZero));
                })
                .ToList();
            var gaps = new List<CloseGapModel>();
            for (var i = 1; i < closes.Count; i++)
            {
                if (WeekdaysBetween(closes[i - 1].Date, closes[i].Date) > 1) gaps.Add(new CloseGapModel(closes[i - 1].Date, closes[i].Date));
            }
            return (closes, gaps);
        }

        private static int WeekdaysBetween(DateOnly from, DateOnly to)
        {
            var count = 0;
            for (var day = from.AddDays(1); day < to; day = day.AddDays(1))
            {
                if (day.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday)) count++;
            }
            return count;
        }

        /// <summary>The newest month, and the month 3 before it when Finnhub has it</summary>
        public static RatingsModel? Ratings(IReadOnlyList<AnalystRatings>? months)
        {
            if (months == null || months.Count == 0) return null;
            var newest = months.MaxBy(m => m.Period)!;
            var before = months.FirstOrDefault(m => m.Period == newest.Period.AddMonths(-3));
            return new RatingsModel(Rating(newest), before == null ? null : Rating(before));
        }

        private static RatingModel Rating(AnalystRatings m) => new(m.Period, m.StrongBuy + m.Buy, m.Hold, m.Sell + m.StrongSell);

        /// <summary>
        /// Trades of shares, newest first, and what insiders bought less what they sold. Awards, options used,
        /// shares withheld for tax and gifts are listed but aren't buying or selling, so they aren't in the net.
        /// </summary>
        public static (List<InsiderTradeModel> Trades, decimal Net) Insiders(IReadOnlyList<InsiderTrade> trades)
        {
            var shares = trades.Where(t => !t.IsDerivative && t.Change != 0).OrderByDescending(t => t.Date).ToList();
            var net = shares.Where(t => t.Code is "P" or "S").Sum(t => t.Change);
            return ([.. shares.Take(MaxInsiders).Select(t => new InsiderTradeModel(t.Name, InsiderKind(t.Code), Math.Abs(t.Change), t.Price, t.Date))], net);
        }

        public static string InsiderKind(string? code) => code switch
        {
            "P" => InsiderKinds.Purchase,
            "S" => InsiderKinds.Sale,
            "A" => InsiderKinds.Award,
            "M" => InsiderKinds.OptionsUsed,
            "F" => InsiderKinds.TaxWithheld,
            "G" => InsiderKinds.Gift,
            _ => InsiderKinds.Other
        };

        public static List<KeyNumberModel>? KeyNumbers(MarketMetric? metric)
        {
            if (metric?.Key is not { } k) return null;
            return
            [
                new("Company value", k.MarketCapitalization is decimal cap ? Math.Round(cap * 1_000_000m, 0) : null, KeyNumberUnits.Dollars),
                new("Price to earnings", Round2(k.PriceToEarnings), KeyNumberUnits.Ratio),
                new("Dividend yield", Round2(k.DividendYield), KeyNumberUnits.Percent),
                new("Beta", Round2(k.Beta), KeyNumberUnits.Ratio),
                new("Gross margin", Round2(k.GrossMargin), KeyNumberUnits.Percent),
                new("Operating margin", Round2(k.OperatingMargin), KeyNumberUnits.Percent),
                new("Profit margin", Round2(k.ProfitMargin), KeyNumberUnits.Percent),
                new("Return on equity", Round2(k.ReturnOnEquity), KeyNumberUnits.Percent),
                new("Debt to equity", Round2(k.DebtToEquity), KeyNumberUnits.Ratio),
                new("Current ratio", Round2(k.CurrentRatio), KeyNumberUnits.Ratio),
            ];
        }

        /// <summary>The next report on or after today that hasn't happened yet</summary>
        public static NextReportModel? NextReport(IReadOnlyList<EarningsDate>? dates, DateOnly today) =>
            dates?.Where(d => d.Date >= today && d.EpsActual == null).OrderBy(d => d.Date)
                .Select(d => new NextReportModel(d.Date, d.Hour, d.EpsEstimate)).FirstOrDefault();

        private static decimal? Round2(decimal? value) => value is decimal v ? Math.Round(v, 2, MidpointRounding.AwayFromZero) : null;
    }
}
