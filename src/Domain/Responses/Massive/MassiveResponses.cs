using System.Text.Json.Serialization;

namespace Elysian.Domain.Responses.Massive
{
    // Massive's answers (formerly Polygon.io, https://massive.com/docs/rest), only the fields used. Read with
    // case-sensitive options: a grouped bar has both "T" (the ticker) and "t" (the time), and options that ignore
    // case would make them collide. Prices are read as decimal, never double. Volume is read as a double, because
    // its numbers can come in exponent form (1.2345e+07) and with a fraction of a share, and rounded to whole shares.

    /// <summary>/v2/aggs/ticker/{t}/range/... and /v2/aggs/grouped/...: daily bars</summary>
    public class MassiveAggregates
    {
        [JsonPropertyName("status")] public string? Status { get; set; }
        [JsonPropertyName("adjusted")] public bool Adjusted { get; set; }
        [JsonPropertyName("resultsCount")] public int ResultsCount { get; set; }
        [JsonPropertyName("results")] public List<MassiveBar>? Results { get; set; }
        [JsonPropertyName("next_url")] public string? NextUrl { get; set; }
    }

    public class MassiveBar
    {
        /// <summary>The ticker: only in a grouped day's bars</summary>
        [JsonPropertyName("T")] public string? Ticker { get; set; }

        /// <summary>The close</summary>
        [JsonPropertyName("c")] public decimal? Close { get; set; }

        [JsonPropertyName("o")] public decimal? Open { get; set; }
        [JsonPropertyName("h")] public decimal? High { get; set; }
        [JsonPropertyName("l")] public decimal? Low { get; set; }

        /// <summary>Shares traded. A double on purpose: see the note at the top.</summary>
        [JsonPropertyName("v")] public double? Volume { get; set; }

        /// <summary>The volume-weighted average price. Not on every bar.</summary>
        [JsonPropertyName("vw")] public decimal? Vwap { get; set; }

        /// <summary>How many trades. Not on every bar.</summary>
        [JsonPropertyName("n")] public double? Trades { get; set; }

        /// <summary>
        /// The bar's time in Unix milliseconds. For a range bar its UTC date is the trading day (it comes at 05:00
        /// or 02:00 UTC that day); a grouped bar's is after the day ends, so the day asked for is used instead.
        /// </summary>
        [JsonPropertyName("t")] public long Time { get; set; }
    }

    /// <summary>/stocks/v1/splits</summary>
    public class MassiveSplits
    {
        [JsonPropertyName("status")] public string? Status { get; set; }
        [JsonPropertyName("results")] public List<MassiveSplitRecord>? Results { get; set; }
        [JsonPropertyName("next_url")] public string? NextUrl { get; set; }
    }

    public class MassiveSplitRecord
    {
        [JsonPropertyName("id")] public string? Id { get; set; }
        [JsonPropertyName("ticker")] public string? Ticker { get; set; }

        /// <summary>yyyy-MM-dd: the first day the stock trades on the new share count</summary>
        [JsonPropertyName("execution_date")] public string? ExecutionDate { get; set; }

        /// <summary>A 4-for-1 split is from 1 to 4</summary>
        [JsonPropertyName("split_from")] public decimal? SplitFrom { get; set; }
        [JsonPropertyName("split_to")] public decimal? SplitTo { get; set; }

        /// <summary>forward_split, reverse_split or stock_dividend</summary>
        [JsonPropertyName("adjustment_type")] public string? AdjustmentType { get; set; }
    }

    /// <summary>/stocks/v1/short-interest: twice a month, two years back on the free plan</summary>
    public class MassiveShortInterest
    {
        [JsonPropertyName("status")] public string? Status { get; set; }
        [JsonPropertyName("results")] public List<MassiveShortInterestRecord>? Results { get; set; }
        [JsonPropertyName("next_url")] public string? NextUrl { get; set; }
    }

    public class MassiveShortInterestRecord
    {
        [JsonPropertyName("ticker")] public string? Ticker { get; set; }

        /// <summary>yyyy-MM-dd: the day the positions were counted, not the day they were published</summary>
        [JsonPropertyName("settlement_date")] public string? SettlementDate { get; set; }
        [JsonPropertyName("short_interest")] public decimal? ShortInterest { get; set; }
        [JsonPropertyName("avg_daily_volume")] public decimal? AverageDailyVolume { get; set; }
        [JsonPropertyName("days_to_cover")] public decimal? DaysToCover { get; set; }
    }

    /// <summary>/stocks/v1/dividends</summary>
    public class MassiveDividends
    {
        [JsonPropertyName("status")] public string? Status { get; set; }
        [JsonPropertyName("results")] public List<MassiveDividendRecord>? Results { get; set; }
        [JsonPropertyName("next_url")] public string? NextUrl { get; set; }
    }

    public class MassiveDividendRecord
    {
        [JsonPropertyName("id")] public string? Id { get; set; }
        [JsonPropertyName("ticker")] public string? Ticker { get; set; }
        [JsonPropertyName("ex_dividend_date")] public string? ExDividendDate { get; set; }
        [JsonPropertyName("pay_date")] public string? PayDate { get; set; }
        [JsonPropertyName("record_date")] public string? RecordDate { get; set; }
        [JsonPropertyName("declaration_date")] public string? DeclarationDate { get; set; }

        /// <summary>A share, as paid (not adjusted for later splits)</summary>
        [JsonPropertyName("cash_amount")] public decimal? CashAmount { get; set; }
        [JsonPropertyName("currency")] public string? Currency { get; set; }

        /// <summary>Times a year: 1, 2, 4, 12; 0 when it isn't regular</summary>
        [JsonPropertyName("frequency")] public int? Frequency { get; set; }

        /// <summary>recurring, special, supplemental, ...</summary>
        [JsonPropertyName("distribution_type")] public string? DistributionType { get; set; }
    }
}
