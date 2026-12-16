using System.Text;

namespace Elysian.Application.Features.CongressTrades
{
    /// <summary>
    /// Company and lobbying client names, normalized so they can be compared (robsmitha.com
    /// docs/congress-trades-plan.md, "Companies"). LDA gives every lobbying firm its own client record for a
    /// company ("APPLE INC.", "APPLE, INC.", "COVINGTON &amp; BURLING ON BEHALF OF APPLE INC."), so one key covers them
    /// all; an approval names the key, not a record.
    /// </summary>
    public static class LobbyingNames
    {
        private static readonly HashSet<string> Corporate = new(StringComparer.Ordinal)
        {
            "INC", "INCORPORATED", "CORP", "CORPORATION", "CO", "COMPANY", "LLC", "LTD", "LIMITED", "PLC", "LP", "LLP", "NV", "SA", "AG",
            "THE", "COMMON", "STOCK", "CLASS", "SHARES", "ORDINARY", "ADR", "DEL", "DE",
        };

        /// <summary>Words that may follow a company's name on its own lobbying record: "AT&amp;T SERVICES", "TOYOTA MOTOR NORTH AMERICA"</summary>
        private static readonly HashSet<string> Affiliate = new(StringComparer.Ordinal)
        {
            "SERVICES", "USA", "US", "AMERICA", "NORTHAMERICA", "HOLDINGS", "GROUP", "INTERNATIONAL", "GLOBAL",
        };

        /// <summary>"Microsoft Corporation" → "MICROSOFT"; "JPMorgan Chase &amp; Co." → "JPMORGANCHASE"; the part after "on behalf of" when there is one</summary>
        public static string Key(string? name) => string.Concat(Words(name));

        /// <summary>What to search LDA for: the normalized words with spaces ("JPMORGAN CHASE")</summary>
        public static string SearchTerm(string? name) => string.Join(' ', Words(name));

        /// <summary>
        /// Whether a client name is the company: the same key, or the key followed only by affiliate words
        /// ("AT&amp;T SERVICES" for AT&amp;T). A trade association with the company's word in it ("U S APPLE ASSOCIATION")
        /// is not.
        /// </summary>
        public static bool IsCompany(string clientName, string companyName)
        {
            var company = Words(companyName).ToList();
            var client = Words(clientName).ToList();
            if (company.Count == 0 || client.Count < company.Count) return false;
            if (string.Concat(client) == string.Concat(company)) return true;
            var prefix = string.Concat(client.Take(company.Count));
            return prefix == string.Concat(company) && client.Skip(company.Count).All(Affiliate.Contains);
        }

        private static IEnumerable<string> Words(string? name)
        {
            if (string.IsNullOrWhiteSpace(name)) return [];
            var text = name.ToUpperInvariant();
            var behalf = text.LastIndexOf("ON BEHALF OF", StringComparison.Ordinal);
            if (behalf >= 0) text = text[(behalf + "ON BEHALF OF".Length)..];

            var plain = new StringBuilder();
            foreach (var c in text.Normalize(NormalizationForm.FormD))
            {
                if (System.Globalization.CharUnicodeInfo.GetUnicodeCategory(c) == System.Globalization.UnicodeCategory.NonSpacingMark) continue;
                // "AT&T" stays one word; "&" between words is dropped
                plain.Append(char.IsLetterOrDigit(c) ? c : c == '&' || c == '\'' || c == '.' ? '\0' : ' ');
            }
            var words = plain.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries)
                .Select(w => w.Replace("\0", ""))
                .Where(w => w.Length > 0)
                .ToList();
            return words.Where(w => !Corporate.Contains(w));
        }
    }
}
