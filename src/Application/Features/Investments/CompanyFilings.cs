using Elysian.Application.Features.Investments.Models;
using Elysian.Application.Interfaces;

namespace Elysian.Application.Features.Investments
{
    /// <summary>
    /// What a company's 8-K says, in plain words (docs/investments-data-plan.md, Phase 7). Each item code that
    /// matters becomes a phrase after the symbol ("AAPL had a director or officer leave or join"); routine items
    /// (exhibits, Regulation FD, "other events", shareholder votes and the like) are left out, and a filing with
    /// only those isn't shown at all.
    /// </summary>
    public static class CompanyFilings
    {
        /// <summary>Serious: ahead of everything else in "Worth a look"</summary>
        public const int Serious = 1;

        /// <summary>Notable: after reported earnings, before near the high</summary>
        public const int Notable = 2;

        /// <summary>A filing counts in "Worth a look" for this many weekdays, today included</summary>
        public const int AlertWeekdays = 3;

        /// <summary>A stock's page lists those from this many days back</summary>
        public const int PageDays = 90;
        public const int PageMost = 10;

        /// <summary>In order of importance: the first that a filing has leads its line</summary>
        public static readonly IReadOnlyList<(string Code, string Text, int Weight)> Items =
        [
            ("1.03", "went into bankruptcy or receivership", Serious),
            ("4.02", "said its earlier results can't be relied on", Serious),
            ("3.01", "was told it may be delisted, or moved its listing", Serious),
            ("1.05", "reported a serious cybersecurity incident", Serious),
            ("5.01", "had a change in who controls the company", Serious),
            ("1.01", "signed a major agreement", Notable),
            ("1.02", "ended a major agreement", Notable),
            ("2.01", "bought or sold a business or assets", Notable),
            ("2.05", "announced job cuts or closing costs", Notable),
            ("2.06", "wrote down the value of an asset", Notable),
            ("4.01", "changed its auditor", Notable),
            ("5.02", "had a director or officer leave or join", Notable),
            ("2.02", "reported results", Notable),
        ];

        private static readonly Dictionary<string, int> Order = Items.Select((item, i) => (item.Code, i)).ToDictionary(x => x.Code, x => x.i);

        /// <summary>The items worth showing, most important first; empty when the filing is routine</summary>
        public static List<FilingItemModel> Shown(IEnumerable<string> codes) =>
            [.. codes.Where(Order.ContainsKey).Distinct().OrderBy(c => Order[c]).Select(c => new FilingItemModel(c, Items[Order[c]].Text))];

        public static int Weight(FilingModel filing) => filing.Items.Min(i => Items[Order[i.Code]].Weight);

        public static FilingModel? Model(CompanyFiling filing) =>
            Shown(filing.Items) is { Count: > 0 } items ? new FilingModel(filing.FiledOn, filing.Form, filing.Amended, items, filing.Url) : null;

        /// <summary>A stock page's list: the last 90 days of 8-Ks with something to say, newest first</summary>
        public static List<FilingModel> ForPage(IReadOnlyList<CompanyFiling>? filings, DateOnly today) =>
            [.. (filings ?? []).Where(f => f.FiledOn >= today.AddDays(-PageDays) && f.FiledOn <= today)
                .OrderByDescending(f => f.FiledOn)
                .Select(Model).OfType<FilingModel>()
                .Take(PageMost)];

        /// <summary>The News page's list of every stock's filings goes this far</summary>
        public const int ListMost = 40;

        /// <summary>
        /// The News page's list: every stock's 8-Ks with something to say from the last 90 days, newest first. A
        /// filing two share classes both have (the same document) is listed once, with both symbols.
        /// </summary>
        public static List<FilingListItemModel> ForList(IReadOnlyDictionary<string, IReadOnlyList<CompanyFiling>> bySymbol,
            IReadOnlySet<string> held, DateOnly today)
        {
            var byUrl = new Dictionary<string, (CompanyFiling Filing, SortedSet<string> Symbols)>(StringComparer.Ordinal);
            foreach (var (symbol, filings) in bySymbol)
            {
                foreach (var filing in filings.Where(f => f.FiledOn >= today.AddDays(-PageDays) && f.FiledOn <= today))
                {
                    if (!byUrl.TryGetValue(filing.Url, out var entry))
                    {
                        entry = (filing, new SortedSet<string>(StringComparer.Ordinal));
                        byUrl[filing.Url] = entry;
                    }
                    entry.Symbols.Add(symbol);
                }
            }
            return [.. byUrl.Values
                .Select(e => (e.Symbols, Model: Model(e.Filing)))
                .Where(e => e.Model != null)
                .OrderByDescending(e => e.Model!.FiledOn).ThenBy(e => e.Symbols.Min, StringComparer.Ordinal).ThenBy(e => e.Model!.Url, StringComparer.Ordinal)
                .Take(ListMost)
                .Select(e => new FilingListItemModel([.. e.Symbols], e.Symbols.Any(held.Contains), e.Model!))];
        }

        /// <summary>
        /// The filing for "Worth a look": an original 8-K (an amendment repeats an old event) from the last 3
        /// weekdays, the most important first, then the newest
        /// </summary>
        public static FilingModel? ForAlert(IReadOnlyList<CompanyFiling>? filings, DateOnly today)
        {
            var since = MarketTime.IsWeekday(today) ? today : MarketTime.PreviousWeekday(today);
            for (var counted = 1; counted < AlertWeekdays; counted++) since = MarketTime.PreviousWeekday(since);
            return (filings ?? []).Where(f => !f.Amended && f.FiledOn >= since && f.FiledOn <= today)
                .Select(Model).OfType<FilingModel>()
                .OrderBy(Weight).ThenByDescending(f => f.FiledOn)
                .FirstOrDefault();
        }
    }
}
