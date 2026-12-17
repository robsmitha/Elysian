using System.Text.Json.Serialization;

namespace Elysian.Domain.Responses.Finnhub
{
    // Finnhub's answers, as its API sends them (https://finnhub.io/docs/api). Numbers are read as decimal, never
    // double, because they become money on a page. Only the fields the pages use are declared, which is also what
    // gets saved in MarketDataCache.

    /// <summary>/quote: the latest price. Every field is 0 (and d, dp null) when Finnhub doesn't know the symbol.</summary>
    public class FinnhubQuote
    {
        /// <summary>Current price: the last trade, or the day's close once the market has closed</summary>
        [JsonPropertyName("c")] public decimal? Current { get; set; }

        [JsonPropertyName("d")] public decimal? Change { get; set; }
        [JsonPropertyName("dp")] public decimal? ChangePercent { get; set; }
        [JsonPropertyName("h")] public decimal? High { get; set; }
        [JsonPropertyName("l")] public decimal? Low { get; set; }
        [JsonPropertyName("o")] public decimal? Open { get; set; }

        /// <summary>The previous trading day's close (Finnhub adjusts it on the day of a split)</summary>
        [JsonPropertyName("pc")] public decimal? PreviousClose { get; set; }

        /// <summary>When the price is from, in Unix seconds: 4:00 PM ET exactly for a quote after the close</summary>
        [JsonPropertyName("t")] public long Time { get; set; }

        /// <summary>Finnhub's answer for a symbol it doesn't have</summary>
        [JsonIgnore]
        public bool IsUnknown => (Current ?? 0) == 0 && Time == 0;
    }

    /// <summary>/stock/market-status?exchange=US</summary>
    public class FinnhubMarketStatus
    {
        [JsonPropertyName("exchange")] public string? Exchange { get; set; }

        /// <summary>The holiday's name on a day the market is closed for one, otherwise null</summary>
        [JsonPropertyName("holiday")] public string? Holiday { get; set; }

        [JsonPropertyName("isOpen")] public bool IsOpen { get; set; }

        /// <summary>"pre-market", "regular", "post-market", "overnight", or null when closed</summary>
        [JsonPropertyName("session")] public string? Session { get; set; }

        [JsonPropertyName("t")] public long Time { get; set; }
        [JsonPropertyName("timezone")] public string? Timezone { get; set; }
    }

    /// <summary>/stock/metric?metric=all, trimmed to what the pages use. A fund has the range and returns too.</summary>
    public class FinnhubMetricResponse
    {
        [JsonPropertyName("metric")] public FinnhubMetric? Metric { get; set; }
    }

    /// <summary>Figures to the last close. Dates are yyyy-mm-dd. Returns are percents.</summary>
    public class FinnhubMetric
    {
        [JsonPropertyName("52WeekHigh")] public decimal? High52 { get; set; }
        [JsonPropertyName("52WeekHighDate")] public string? High52Date { get; set; }
        [JsonPropertyName("52WeekLow")] public decimal? Low52 { get; set; }
        [JsonPropertyName("52WeekLowDate")] public string? Low52Date { get; set; }
        [JsonPropertyName("52WeekPriceReturnDaily")] public decimal? Return52Weeks { get; set; }
        [JsonPropertyName("yearToDatePriceReturnDaily")] public decimal? ReturnYearToDate { get; set; }
        [JsonPropertyName("5DayPriceReturnDaily")] public decimal? Return5Days { get; set; }
        [JsonPropertyName("13WeekPriceReturnDaily")] public decimal? Return13Weeks { get; set; }
        [JsonPropertyName("26WeekPriceReturnDaily")] public decimal? Return26Weeks { get; set; }

        // Key numbers, for a stock's page
        /// <summary>In millions of dollars</summary>
        [JsonPropertyName("marketCapitalization")] public decimal? MarketCapitalization { get; set; }
        [JsonPropertyName("peTTM")] public decimal? PeTtm { get; set; }
        [JsonPropertyName("dividendYieldIndicatedAnnual")] public decimal? DividendYield { get; set; }
        [JsonPropertyName("beta")] public decimal? Beta { get; set; }
        [JsonPropertyName("grossMarginTTM")] public decimal? GrossMargin { get; set; }
        [JsonPropertyName("operatingMarginTTM")] public decimal? OperatingMargin { get; set; }
        [JsonPropertyName("netProfitMarginTTM")] public decimal? ProfitMargin { get; set; }
        [JsonPropertyName("roeTTM")] public decimal? ReturnOnEquity { get; set; }
        [JsonPropertyName("totalDebt/totalEquityQuarterly")] public decimal? DebtToEquity { get; set; }
        [JsonPropertyName("currentRatioQuarterly")] public decimal? CurrentRatio { get; set; }
    }

    /// <summary>/calendar/earnings?symbol=…: reports in a date range, past ones with the actual EPS</summary>
    public class FinnhubEarningsCalendar
    {
        [JsonPropertyName("earningsCalendar")] public List<FinnhubEarningsDate> EarningsCalendar { get; set; } = [];
    }

    public class FinnhubEarningsDate
    {
        [JsonPropertyName("symbol")] public string? Symbol { get; set; }

        /// <summary>yyyy-mm-dd</summary>
        [JsonPropertyName("date")] public string? Date { get; set; }

        /// <summary>"bmo" before the open, "amc" after the close, "dmh" during the day, or empty</summary>
        [JsonPropertyName("hour")] public string? Hour { get; set; }

        [JsonPropertyName("epsEstimate")] public decimal? EpsEstimate { get; set; }
        [JsonPropertyName("epsActual")] public decimal? EpsActual { get; set; }

        /// <summary>Dollars, when the plan's answer has them (market briefings, Phase 6); null otherwise</summary>
        [JsonPropertyName("revenueEstimate")] public decimal? RevenueEstimate { get; set; }
        [JsonPropertyName("revenueActual")] public decimal? RevenueActual { get; set; }
    }

    /// <summary>/search?q=…&amp;exchange=US</summary>
    public class FinnhubSearch
    {
        [JsonPropertyName("result")] public List<FinnhubSearchMatch> Result { get; set; } = [];
    }

    public class FinnhubSearchMatch
    {
        [JsonPropertyName("description")] public string? Description { get; set; }
        [JsonPropertyName("displaySymbol")] public string? DisplaySymbol { get; set; }
        [JsonPropertyName("symbol")] public string? Symbol { get; set; }

        /// <summary>"Common Stock", "ETP", "ADR", "REIT" and others</summary>
        [JsonPropertyName("type")] public string? Type { get; set; }
    }

    /// <summary>/stock/profile2: empty ({}) for a fund on the free plan</summary>
    public class FinnhubProfile
    {
        [JsonPropertyName("name")] public string? Name { get; set; }
        [JsonPropertyName("exchange")] public string? Exchange { get; set; }
        [JsonPropertyName("finnhubIndustry")] public string? Industry { get; set; }
        [JsonPropertyName("ticker")] public string? Ticker { get; set; }
    }

    /// <summary>/stock/earnings: one reported quarter</summary>
    public class FinnhubEpsQuarter
    {
        /// <summary>The quarter's end, yyyy-mm-dd</summary>
        [JsonPropertyName("period")] public string? Period { get; set; }
        [JsonPropertyName("estimate")] public decimal? Estimate { get; set; }
        [JsonPropertyName("actual")] public decimal? Actual { get; set; }
        [JsonPropertyName("surprisePercent")] public decimal? SurprisePercent { get; set; }
    }

    /// <summary>/stock/recommendation: analysts' counts for one month</summary>
    public class FinnhubRecommendation
    {
        /// <summary>The month, yyyy-mm-01</summary>
        [JsonPropertyName("period")] public string? Period { get; set; }
        [JsonPropertyName("strongBuy")] public int StrongBuy { get; set; }
        [JsonPropertyName("buy")] public int Buy { get; set; }
        [JsonPropertyName("hold")] public int Hold { get; set; }
        [JsonPropertyName("sell")] public int Sell { get; set; }
        [JsonPropertyName("strongSell")] public int StrongSell { get; set; }
    }

    /// <summary>/stock/insider-transactions</summary>
    public class FinnhubInsiderTransactions
    {
        [JsonPropertyName("data")] public List<FinnhubInsiderTrade> Data { get; set; } = [];
    }

    public class FinnhubInsiderTrade
    {
        [JsonPropertyName("name")] public string? Name { get; set; }

        /// <summary>Shares bought (positive) or sold (negative) in this filing</summary>
        [JsonPropertyName("change")] public decimal? Change { get; set; }

        [JsonPropertyName("transactionDate")] public string? TransactionDate { get; set; }

        /// <summary>SEC code: P purchase, S sale, A award, M options used, F withheld for tax, G gift</summary>
        [JsonPropertyName("transactionCode")] public string? TransactionCode { get; set; }

        [JsonPropertyName("transactionPrice")] public decimal? TransactionPrice { get; set; }
        [JsonPropertyName("isDerivative")] public bool? IsDerivative { get; set; }

        /// <summary>Shares the insider held after the filing's trades. Kept for market briefings, which say how big a trade is against it.</summary>
        [JsonPropertyName("share")] public decimal? Share { get; set; }

        /// <summary>The day the Form 4 was filed, yyyy-MM-dd</summary>
        [JsonPropertyName("filingDate")] public string? FilingDate { get; set; }
    }

    /// <summary>/company-news: one headline. The summary and image aren't kept.</summary>
    public class FinnhubNewsItem
    {
        [JsonPropertyName("id")] public long Id { get; set; }

        /// <summary>Unix seconds</summary>
        [JsonPropertyName("datetime")] public long Datetime { get; set; }

        [JsonPropertyName("headline")] public string? Headline { get; set; }
        [JsonPropertyName("source")] public string? Source { get; set; }
        [JsonPropertyName("url")] public string? Url { get; set; }

        /// <summary>The symbols Finnhub relates it to, comma-separated</summary>
        [JsonPropertyName("related")] public string? Related { get; set; }
    }
}
