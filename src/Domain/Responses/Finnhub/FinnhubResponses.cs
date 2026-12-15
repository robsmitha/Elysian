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
}
