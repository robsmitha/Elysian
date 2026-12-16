using System.Security.Cryptography;
using System.Text;
using Elysian.Application.Interfaces;

namespace Elysian.Application.Features.CongressTrades
{
    /// <summary>
    /// How the daily trade job walks the provider's 3 months (robsmitha.com docs/congress-trades-plan.md, "Jobs").
    /// Trades are asked for by trade date, a week at a time, newest week first: new disclosures land mostly in
    /// recent weeks, and a late one can land in any week, so every run of a sweep covers all of them. A week keeps
    /// each query well under the provider's 1,000-row cap.
    /// </summary>
    public static class TradeSweep
    {
        /// <summary>The provider serves the last 3 months of trades, by trade date</summary>
        public const int Days = 92;

        public const int WindowDays = 7;

        /// <summary>A finished sweep starts again only after this: about once a day, with two runs a day to finish one</summary>
        public static readonly TimeSpan RestartAfter = TimeSpan.FromHours(20);

        /// <summary>The most calls one run makes, whatever the provider says is left</summary>
        public const int MaxCallsPerRun = 40;

        /// <summary>Calls kept back for the day: a run stops before taking the provider's last ones</summary>
        public const int RequestsReserve = 2;

        /// <summary>The oldest trade date the provider still serves, on <paramref name="today"/></summary>
        public static DateOnly Oldest(DateOnly today) => today.AddDays(-(Days - 1));

        /// <summary>The week ending <paramref name="end"/>, cut at the oldest date served</summary>
        public static (DateOnly From, DateOnly To) Window(DateOnly end, DateOnly today)
        {
            var from = end.AddDays(-(WindowDays - 1));
            var oldest = Oldest(today);
            return (from < oldest ? oldest : from, end);
        }

        /// <summary>
        /// The fields that make a trade, hashed: the provider has no row id. Two genuinely identical trades share a
        /// fingerprint and are told apart by <see cref="Domain.Data.CongressTrade.Count"/>.
        /// </summary>
        public static string Fingerprint(CongressTradeRow row)
        {
            var text = string.Join('\u001f',
                row.MemberSlug.Trim().ToLowerInvariant(),
                row.Ticker.Trim().ToUpperInvariant(),
                row.Asset.Trim().ToLowerInvariant(),
                row.Type.Trim().ToLowerInvariant(),
                row.AmountLow?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "",
                row.AmountHigh?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "",
                row.TransactionDate.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture),
                row.DisclosureDate.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture));
            return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();
        }

        /// <summary>
        /// Each fingerprint in one answer (all the pages of one week), with how many times it appeared and its first
        /// row. Counted per answer: the same row seen again on another day is the same trade.
        /// </summary>
        public static Dictionary<string, (CongressTradeRow Row, int Count)> Count(IEnumerable<CongressTradeRow> rows)
        {
            var counted = new Dictionary<string, (CongressTradeRow Row, int Count)>(StringComparer.Ordinal);
            foreach (var row in rows)
            {
                var key = Fingerprint(row);
                counted[key] = counted.TryGetValue(key, out var seen) ? (seen.Row, seen.Count + 1) : (row, 1);
            }
            return counted;
        }
    }
}
