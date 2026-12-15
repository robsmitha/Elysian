using System.Text.Json;

namespace Elysian.Application.Features.Investments
{
    /// <summary>
    /// Which headlines to hide: any containing one of the person's phrases, ignoring case. No model reads them;
    /// the phrases are a list the person can read and change (docs/investments-plan.md, "The news filter").
    /// </summary>
    public static class NewsFilter
    {
        public const int MaxPhrases = 50;
        public const int MaxPhraseLength = 60;

        /// <summary>Headlines that sell a stock rather than report on it</summary>
        public static readonly IReadOnlyList<string> Defaults =
        [
            "should you buy", "should you sell", "buy, sell or hold", "is it a buy", "better buy", "stock to buy",
            "stocks to buy", "to own for", "with $1,000", "millionaire", "could make you", "is it too late", "no-brainer",
            "buy now", "before it's too late",
        ];

        public static bool Hides(string headline, IReadOnlyCollection<string> phrases) =>
            phrases.Any(p => headline.Contains(p, StringComparison.OrdinalIgnoreCase)
                // Headlines use a curly apostrophe as often as a straight one
                || headline.Replace('’', '\'').Contains(p.Replace('’', '\''), StringComparison.OrdinalIgnoreCase));

        /// <summary>Trimmed, without blanks or repeats (ignoring case), in the order given</summary>
        public static List<string> Clean(IEnumerable<string?> phrases) =>
            [.. phrases.Select(p => p?.Trim() ?? "").Where(p => p.Length > 0).DistinctBy(p => p.ToLowerInvariant())];

        /// <summary>The saved phrases, or the defaults when none are saved (or they can't be read)</summary>
        public static List<string> Read(string? saved)
        {
            if (saved == null) return [.. Defaults];
            try
            {
                return Clean(JsonSerializer.Deserialize<List<string?>>(saved) ?? []);
            }
            catch (JsonException)
            {
                return [.. Defaults];
            }
        }

        public static string? Write(IReadOnlyCollection<string>? phrases) => phrases == null ? null : JsonSerializer.Serialize(phrases);
    }
}
