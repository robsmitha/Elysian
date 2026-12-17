namespace Elysian.Application.Features.Briefings
{
    /// <summary>
    /// The 11 Select Sector SPDR funds, and which of Finnhub's industries each one stands for (robsmitha.com
    /// docs/market-briefings-review.md, row 22). A stock's big move is told beside its sector fund's move that day, as a
    /// fact: the line never says the stock is in the fund, or that one moved because of the other. Only industries
    /// whose sector is plain are on the list: Finnhub's "Retail" holds both grocers (staples) and department stores
    /// (discretionary), so it has no fund. Changing this list is an Elysian release.
    /// </summary>
    public static class SectorFunds
    {
        /// <summary>Each fund and what the line calls it</summary>
        public static readonly IReadOnlyDictionary<string, string> Names = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["XLB"] = "the materials fund",
            ["XLC"] = "the communication services fund",
            ["XLE"] = "the energy fund",
            ["XLF"] = "the financials fund",
            ["XLI"] = "the industrials fund",
            ["XLK"] = "the technology fund",
            ["XLP"] = "the consumer staples fund",
            ["XLRE"] = "the real estate fund",
            ["XLU"] = "the utilities fund",
            ["XLV"] = "the health care fund",
            ["XLY"] = "the consumer discretionary fund",
        };

        public static readonly IReadOnlyDictionary<string, string> ByIndustry = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["Technology"] = "XLK",
            ["Semiconductors"] = "XLK",
            ["Communications"] = "XLC",
            ["Telecommunication"] = "XLC",
            ["Media"] = "XLC",
            ["Banking"] = "XLF",
            ["Financial Services"] = "XLF",
            ["Insurance"] = "XLF",
            ["Real Estate"] = "XLRE",
            ["Pharmaceuticals"] = "XLV",
            ["Biotechnology"] = "XLV",
            ["Health Care"] = "XLV",
            ["Life Sciences Tools & Services"] = "XLV",
            ["Energy"] = "XLE",
            ["Utilities"] = "XLU",
            ["Metals & Mining"] = "XLB",
            ["Chemicals"] = "XLB",
            ["Packaging"] = "XLB",
            ["Food Products"] = "XLP",
            ["Beverages"] = "XLP",
            ["Tobacco"] = "XLP",
            ["Automobiles"] = "XLY",
            ["Auto Components"] = "XLY",
            ["Hotels, Restaurants & Leisure"] = "XLY",
            ["Textiles, Apparel & Luxury Goods"] = "XLY",
            ["Leisure Products"] = "XLY",
            ["Household Durables"] = "XLY",
            ["Aerospace & Defense"] = "XLI",
            ["Airlines"] = "XLI",
            ["Logistics & Transportation"] = "XLI",
            ["Road & Rail"] = "XLI",
            ["Marine"] = "XLI",
            ["Machinery"] = "XLI",
            ["Electrical Equipment"] = "XLI",
            ["Industrial Conglomerates"] = "XLI",
            ["Commercial Services & Supplies"] = "XLI",
            ["Professional Services"] = "XLI",
            ["Trading Companies & Distributors"] = "XLI",
        };

        /// <summary>The fund for an industry; null when it has none, and for a fund itself</summary>
        public static string? For(string? industry, string symbol) =>
            Names.ContainsKey(symbol) || industry == null ? null : ByIndustry.GetValueOrDefault(industry.Trim());

        /// <summary>"the technology fund (XLK)"</summary>
        public static string Label(string fund) => $"{Names.GetValueOrDefault(fund, "its sector fund")} ({fund})";
    }

    /// <summary>A sector fund's change on the session a stock's big move was on, from its own quote</summary>
    public record SectorMove(string Fund, decimal ChangePercent);
}
