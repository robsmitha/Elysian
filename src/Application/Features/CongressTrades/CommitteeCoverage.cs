namespace Elysian.Application.Features.CongressTrades
{
    /// <summary>
    /// Which committees cover which industries (robsmitha.com docs/congress-trades-plan.md, rule 2 and answer 4): a
    /// short list kept by hand, shown on the page under "How links are made". A committee link says only that the
    /// member sat on one of these committees on the trade date. The industries are Finnhub's; the committees are
    /// congress-legislators' thomas ids, and a subcommittee counts for its committee. Changing this list is an
    /// Elysian release, reviewed like any other change.
    /// </summary>
    public static class CommitteeCoverage
    {
        public static readonly IReadOnlyDictionary<string, string[]> ByIndustry = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase)
        {
            ["Aerospace & Defense"] = ["HSAS", "SSAS"],
            ["Airlines"] = ["HSPW", "SSCM"],
            ["Logistics & Transportation"] = ["HSPW", "SSCM"],
            ["Road & Rail"] = ["HSPW", "SSCM"],
            ["Marine"] = ["HSPW", "SSCM"],
            ["Automobiles"] = ["HSIF", "SSCM"],
            ["Auto Components"] = ["HSIF", "SSCM"],
            ["Banking"] = ["HSBA", "SSBK"],
            ["Financial Services"] = ["HSBA", "SSBK"],
            ["Insurance"] = ["HSBA", "SSBK"],
            ["Real Estate"] = ["HSBA", "SSBK"],
            ["Biotechnology"] = ["HSIF", "SSHR"],
            ["Pharmaceuticals"] = ["HSIF", "SSHR", "SSFI"],
            ["Health Care"] = ["HSIF", "SSHR", "SSFI"],
            ["Life Sciences Tools & Services"] = ["HSIF", "SSHR"],
            ["Communications"] = ["HSIF", "SSCM"],
            ["Telecommunication"] = ["HSIF", "SSCM"],
            ["Media"] = ["HSIF", "SSCM"],
            ["Technology"] = ["HSIF", "HSSY", "SSCM"],
            ["Semiconductors"] = ["HSIF", "HSSY", "SSCM"],
            ["Energy"] = ["HSIF", "SSEG"],
            ["Utilities"] = ["HSIF", "SSEG"],
            ["Metals & Mining"] = ["HSII", "SSEG"],
            ["Chemicals"] = ["HSIF", "SSEV"],
            ["Food Products"] = ["HSAG", "SSAF"],
            ["Beverages"] = ["HSAG", "SSAF"],
            ["Tobacco"] = ["HSAG", "SSAF"],
        };

        /// <summary>The committees covering an industry; empty when it isn't on the list</summary>
        public static IReadOnlyList<string> For(string? industry) =>
            industry != null && ByIndustry.TryGetValue(industry.Trim(), out var committees) ? committees : [];

        /// <summary>Whether a seat on <paramref name="thomasId"/> (or a subcommittee of it) counts for these committees</summary>
        public static bool Covers(IReadOnlyList<string> committees, string thomasId, string? parentId) =>
            committees.Contains(thomasId, StringComparer.Ordinal) || parentId != null && committees.Contains(parentId, StringComparer.Ordinal);
    }
}
