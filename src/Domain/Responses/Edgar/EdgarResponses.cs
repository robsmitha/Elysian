using System.Text.Json.Serialization;

namespace Elysian.Domain.Responses.Edgar
{
    /// <summary>One row of https://www.sec.gov/files/company_tickers.json, an object keyed "0", "1", ...</summary>
    public class EdgarTickerRow
    {
        [JsonPropertyName("cik_str")]
        public long Cik { get; set; }

        [JsonPropertyName("ticker")]
        public string? Ticker { get; set; }

        [JsonPropertyName("title")]
        public string? Title { get; set; }
    }

    /// <summary>https://data.sec.gov/submissions/CIK##########.json: only what the filings list needs</summary>
    public class EdgarSubmissions
    {
        [JsonPropertyName("filings")]
        public EdgarFilingsBlock? Filings { get; set; }
    }

    public class EdgarFilingsBlock
    {
        /// <summary>The newest filings (at least a year, or 1,000), as parallel arrays</summary>
        [JsonPropertyName("recent")]
        public EdgarRecentFilings? Recent { get; set; }
    }

    public class EdgarRecentFilings
    {
        [JsonPropertyName("accessionNumber")]
        public List<string?>? AccessionNumber { get; set; }

        [JsonPropertyName("filingDate")]
        public List<string?>? FilingDate { get; set; }

        [JsonPropertyName("acceptanceDateTime")]
        public List<string?>? AcceptanceDateTime { get; set; }

        [JsonPropertyName("form")]
        public List<string?>? Form { get; set; }

        /// <summary>An 8-K's item codes, comma-separated: "2.02,9.01". Empty for other forms.</summary>
        [JsonPropertyName("items")]
        public List<string?>? Items { get; set; }

        [JsonPropertyName("primaryDocument")]
        public List<string?>? PrimaryDocument { get; set; }
    }
}
