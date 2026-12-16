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
        /// <summary>The company's name as EDGAR has it</summary>
        [JsonPropertyName("name")]
        public string? Name { get; set; }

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

        /// <summary>The date a report is about (a 10-Q's quarter end); empty for most 8-Ks</summary>
        [JsonPropertyName("reportDate")]
        public List<string?>? ReportDate { get; set; }
    }

    /// <summary>https://www.sec.gov/Archives/edgar/data/{cik}/{accession}/index.json: a filing's folder</summary>
    public class EdgarFilingIndex
    {
        [JsonPropertyName("directory")]
        public EdgarFilingDirectory? Directory { get; set; }
    }

    public class EdgarFilingDirectory
    {
        [JsonPropertyName("item")]
        public List<EdgarFilingIndexItem?>? Item { get; set; }
    }

    public class EdgarFilingIndexItem
    {
        /// <summary>A file in the filing: its documents, exhibits, images and EDGAR's own index pages</summary>
        [JsonPropertyName("name")]
        public string? Name { get; set; }
    }

    /// <summary>
    /// https://data.sec.gov/api/xbrl/companyconcept/CIK##########/{taxonomy}/{tag}.json: one figure as a company
    /// reported it in every filing, by unit ("USD", "shares", "USD/shares")
    /// </summary>
    public class EdgarConceptResponse
    {
        [JsonPropertyName("entityName")]
        public string? EntityName { get; set; }

        [JsonPropertyName("units")]
        public Dictionary<string, List<EdgarConceptRow>>? Units { get; set; }
    }

    /// <summary>One value as one filing reported it. A duration has a start; a balance (an instant) has only an end.</summary>
    public class EdgarConceptRow
    {
        [JsonPropertyName("start")]
        public string? Start { get; set; }

        [JsonPropertyName("end")]
        public string? End { get; set; }

        [JsonPropertyName("val")]
        public decimal? Value { get; set; }

        [JsonPropertyName("accn")]
        public string? Accession { get; set; }

        [JsonPropertyName("form")]
        public string? Form { get; set; }

        [JsonPropertyName("filed")]
        public string? Filed { get; set; }
    }
}
