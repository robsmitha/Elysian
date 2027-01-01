using System.Globalization;
using Elysian.Application.Features.Briefings.Models;
using Elysian.Application.Features.Investments.Queries;

namespace Elysian.Application.Features.Briefings
{
    /// <summary>
    /// A digest's block about the person's own reasons for owning a stock: a check just met, or a day to look again that
    /// has come. Beside the items, never in them, so it isn't sent to the writer. Pure.
    /// </summary>
    public static class BriefingOwnReasons
    {
        public static ReasonsBlockModel? Block(IReadOnlyList<StockReasonFact>? facts, BriefingRules rules, DateOnly today, IReadOnlyDictionary<string, ToldEvent> told)
        {
            if (facts == null || !rules.Has(BriefingSections.Reasons)) return null;
            var quietFrom = BriefingSchedule.MarketDaysBefore(today, BriefingEvents.HighLowQuietMarketDays);
            bool New(StockReasonFact f) => !told.TryGetValue(f.Key, out var last)
                // A price back across its level: it left and returned since it was told, and not within days of that
                || (f.Quiet && last.ToldOn < quietFrom && string.CompareOrdinal(last.Hash, Hash(f)) < 0);
            var items = facts.Where(f => !rules.IsMuted(BriefingSections.Reasons, f.Symbol) && New(f))
                .Select(f => new BriefingReasonModel(f.Symbol, f.Text, f.Key, Hash(f))).ToList();
            return items.Count == 0 ? null : new ReasonsBlockModel(items);
        }

        /// <summary>The day it was first known, which sorts as text</summary>
        private static string Hash(StockReasonFact f) => f.Since.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
    }
}
