using Elysian.Application.Features.Briefings;
using Elysian.Application.Features.Investments;
using Elysian.Application.Features.Investments.Models;
using Elysian.Application.Features.Investments.Queries;
using Elysian.Application.Interfaces;
using Elysian.Domain.Data;
using Elysian.Infrastructure.Context;
using Microsoft.EntityFrameworkCore;

namespace Elysian.Application.Features.Scanners
{
    /// <summary>One of a person's own lists, as the scan reads it</summary>
    public sealed record OwnList(int ScanListId, string Name, IReadOnlyList<ScanListSymbol> Symbols);

    /// <summary>
    /// The stocks one person's scanners can run over: what they hold, what they watch, their own lists, and the 11
    /// sector funds. A scanner names which of these it runs on (<see cref="Scanner.Lists"/>).
    /// </summary>
    /// <param name="Held">What they hold that has a live price</param>
    /// <param name="Companies">Those of all of them that are companies: a fund has no results dates, no filings and no sector</param>
    public sealed record StockLists(HashSet<string> Held, HashSet<string> Watching, HashSet<string> Companies, IReadOnlyList<OwnList> Own)
    {
        public static readonly IReadOnlyList<string> SectorFundSymbols = [.. SectorFunds.Names.Keys.Order(StringComparer.Ordinal)];

        /// <summary>The stocks a scanner with these lists runs over, in order. A list that was deleted since simply adds nothing.</summary>
        public SortedSet<string> For(string lists)
        {
            var stocks = new SortedSet<string>(StringComparer.Ordinal);
            foreach (var key in lists.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (key == Scanner.Holdings) stocks.UnionWith(Held);
                else if (key == Scanner.Watch) stocks.UnionWith(Watching);
                else if (key == Scanner.Sectors) stocks.UnionWith(SectorFundSymbols);
                else if (Own.FirstOrDefault(l => Scanner.ListKey(l.ScanListId) == key) is { } own) stocks.UnionWith(own.Symbols.Select(s => s.Symbol));
            }
            return stocks;
        }

        /// <summary>Everything of the person's own: held, watched and listed. The sector funds aren't theirs and aren't counted.</summary>
        public SortedSet<string> Mine()
        {
            var stocks = new SortedSet<string>(Held, StringComparer.Ordinal);
            stocks.UnionWith(Watching);
            foreach (var list in Own) stocks.UnionWith(list.Symbols.Select(s => s.Symbol));
            return stocks;
        }

        /// <summary>The keys of every list a scanner could name, for checking a choice</summary>
        public IEnumerable<string> Keys() => new[] { Scanner.Holdings, Scanner.Watch, Scanner.Sectors }.Concat(Own.Select(l => Scanner.ListKey(l.ScanListId)));
    }

    /// <summary>Each stock's sector fund, read as a rule first asks about it and kept for the run</summary>
    public sealed class SectorBook
    {
        /// <summary>Null: it has no sector fund (a fund itself, or an industry no fund covers)</summary>
        public Dictionary<string, string?> Fund { get; } = new(StringComparer.Ordinal);

        /// <summary>Its industry couldn't be read this time</summary>
        public HashSet<string> Unread { get; } = new(StringComparer.Ordinal);

        public bool Knows(string symbol) => Fund.ContainsKey(symbol) || Unread.Contains(symbol);
    }

    public class ScanStocks(ElysianContext context, IMarketData data)
    {
        public async Task<StockLists> ListsAsync(string userId, CancellationToken cancellationToken)
        {
            var lots = await HoldingLots.ForUserAsync(context, userId, cancellationToken);
            // Only what the person holds: the pages' own list adds SPY for comparison, which nobody here holds
            var held = lots.Where(InvestmentMath.CanPriceLive).Select(l => InvestmentMath.Normalize(l.Ticker!)).ToHashSet(StringComparer.Ordinal);
            var watched = await WatchList.ForUserAsync(context, userId, cancellationToken);
            var watching = watched.Select(w => InvestmentMath.Normalize(w.Symbol)).ToHashSet(StringComparer.Ordinal);
            var own = await OwnAsync(userId, cancellationToken);
            var companies = HoldingLots.StockSymbols(lots).Concat(watched.Where(w => w.Kind == HoldingKinds.Stock).Select(w => InvestmentMath.Normalize(w.Symbol)))
                .Concat(own.SelectMany(l => l.Symbols).Where(s => s.Kind == HoldingKinds.Stock).Select(s => s.Symbol))
                .ToHashSet(StringComparer.Ordinal);
            return new StockLists(held, watching, companies, own);
        }

        public async Task<List<OwnList>> OwnAsync(string userId, CancellationToken cancellationToken)
        {
            var lists = await context.ScanLists.AsNoTracking().Where(l => l.UserId == userId).OrderBy(l => l.Name).ToListAsync(cancellationToken);
            var symbols = await context.ScanListSymbols.AsNoTracking().Where(s => s.UserId == userId).OrderBy(s => s.Symbol).ToListAsync(cancellationToken);
            return [.. lists.Select(l => new OwnList(l.ScanListId, l.Name, [.. symbols.Where(s => s.ScanListId == l.ScanListId)]))];
        }

        /// <summary>
        /// Finds the sector fund of each stock the book doesn't know yet, from its industry (Finnhub's, saved 30 days).
        /// Asked only for the stocks a rule got as far as comparing with a sector. One that can't be read is marked
        /// unread, and the rule then skips it and says why.
        /// </summary>
        public async Task ReadSectorsAsync(IEnumerable<string> symbols, StockLists lists, SectorBook book, CancellationToken cancellationToken)
        {
            var asked = symbols.Where(s => !book.Knows(s)).Distinct().ToList();
            foreach (var fund in asked.Where(s => !lists.Companies.Contains(s))) book.Fund[fund] = null;
            var stocks = asked.Where(lists.Companies.Contains).ToList();
            if (stocks.Count == 0) return;

            var profiles = await data.GetProfilesAsync(stocks, MarketCaller.Job, cancellationToken);
            foreach (var stock in stocks)
            {
                if (profiles.Waiting.Contains(stock) || !profiles.Values.TryGetValue(stock, out var profile)) book.Unread.Add(stock);
                else book.Fund[stock] = SectorFunds.For(profile.Industry, stock);
            }
        }
    }
}
