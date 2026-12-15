using Elysian.Application.Features.Investments.Models;
using Elysian.Application.Interfaces;

namespace Elysian.Application.Features.Investments
{
    /// <summary>
    /// One holding in one account, as the brokerage reported it through Plaid, with where it is held
    /// </summary>
    /// <param name="SecurityKey">Plaid's id for the security, to group holdings that have no ticker</param>
    public record HoldingLot(string SecurityKey, string? Ticker, string? Name, string? SecurityType, bool IsCash, decimal Quantity,
        decimal? InstitutionPrice, DateOnly? InstitutionPriceAsOf, decimal InstitutionValue, decimal? CostBasis, string? Currency,
        string AccountName, string? AccountMask, string Institution, DateTimeOffset SyncedAt);

    /// <summary>
    /// The Investments page's numbers: rows, totals and what each leaves out. The page only formats and sorts
    /// them, so the totals it shows are always the sum of the rows it shows.
    ///
    /// The rules (docs/investments-plan.md, "The money math"):
    /// - A stock or ETF with a ticker the provider knows, in dollars, with shares held, is priced live:
    ///   worth = shares × price. Everything else counts at the brokerage's own value.
    /// - The same ticker in several accounts is one row.
    /// - A gain is shown only when what was paid is known for every lot; a total says which rows it leaves out.
    /// - Each row's worth is rounded to cents first, and totals add the rounded rows.
    /// - A live price is not trusted when it is more than 10% from the brokerage's own price for the same day:
    ///   a ticker that means something else to each of them, or a split one of them hasn't applied yet.
    /// </summary>
    public static class InvestmentMath
    {
        public const string MarketSymbol = "SPY";

        /// <summary>How far the brokerage's price and the live one may be apart for the same day</summary>
        public const decimal MismatchTolerance = 0.10m;

        private static readonly HashSet<string> LiveTypes = new(StringComparer.OrdinalIgnoreCase) { "equity", "etf" };

        public static bool IsDollars(HoldingLot lot) =>
            string.IsNullOrWhiteSpace(lot.Currency) || string.Equals(lot.Currency, "USD", StringComparison.OrdinalIgnoreCase);

        /// <summary>Whether a holding can be priced live, before knowing whether the provider has its ticker</summary>
        public static bool CanPriceLive(HoldingLot lot) =>
            !string.IsNullOrWhiteSpace(lot.Ticker) && !lot.IsCash && lot.Quantity > 0 && IsDollars(lot)
            && LiveTypes.Contains(lot.SecurityType ?? "");

        /// <summary>The symbols whose prices the page needs: what can be priced live, and the S&amp;P 500's stand-in</summary>
        public static List<string> SymbolsFor(IEnumerable<HoldingLot> lots) =>
            [.. lots.Where(CanPriceLive).Select(l => Normalize(l.Ticker!)).Append(MarketSymbol).Distinct()];

        public static string Normalize(string ticker) => ticker.Trim().ToUpperInvariant();

        public static InvestmentsModel Build(IReadOnlyList<HoldingLot> lots, QuoteBatch batch, MarketState market)
        {
            var foreign = lots.Where(l => !IsDollars(l)).ToList();
            var dollars = lots.Where(IsDollars).ToList();

            var holdings = new List<HoldingRowModel>();
            var other = new List<HoldingRowModel>();

            foreach (var group in dollars.Where(CanPriceLive).GroupBy(l => Normalize(l.Ticker!)))
            {
                var symbol = group.Key;
                var groupLots = group.ToList();
                if (!batch.Quotes.TryGetValue(symbol, out var quote))
                {
                    var note = batch.Unknown.Contains(symbol) ? $"No live price for {symbol}" : "Waiting for a live price";
                    other.Add(BankRow(groupLots, symbol, note));
                }
                else if (Mismatched(groupLots, quote))
                {
                    other.Add(BankRow(groupLots, symbol, $"Prices don't match {groupLots[0].Institution}'s for this ticker"));
                }
                else
                {
                    holdings.Add(LiveRow(groupLots, symbol, quote));
                }
            }

            foreach (var group in dollars.Where(l => !CanPriceLive(l)).GroupBy(l => string.IsNullOrWhiteSpace(l.Ticker) ? l.SecurityKey : Normalize(l.Ticker)))
            {
                var groupLots = group.ToList();
                var first = groupLots[0];
                var symbol = string.IsNullOrWhiteSpace(first.Ticker) ? null : Normalize(first.Ticker);
                other.Add(BankRow(groupLots, symbol, BankNote(first)));
            }

            var rows = holdings.Concat(other).ToList();
            var worth = rows.Sum(r => r.Worth);

            decimal? dayChange = holdings.Count == 0 ? null : holdings.Sum(r => r.DayChange ?? 0);
            decimal? dayPercent = dayChange is decimal d && worth - d != 0 ? d / (worth - d) * 100m : null;
            var spy = batch.Quotes.GetValueOrDefault(MarketSymbol)?.ChangePercent;

            var withGain = rows.Where(r => r.Kind != HoldingKinds.Cash && r.Gain != null).ToList();
            var gainCost = withGain.Sum(r => r.CostBasis ?? 0);
            decimal? gain = withGain.Count == 0 ? null : withGain.Sum(r => r.Gain!.Value);

            var totals = new InvestmentTotalsModel
            {
                Worth = worth,
                Count = rows.Count,
                DayChange = dayChange,
                DayChangePercent = Round2(dayPercent),
                DayLeavesOut = [.. other.Where(r => r.Kind != HoldingKinds.Cash).Select(Label)],
                SpyChangePercent = Round2(spy),
                VersusSpyPoints = dayPercent is decimal mine && spy is decimal market500 ? Round2(mine - market500) : null,
                Gain = gain,
                GainPercent = gain is decimal g && gainCost > 0 ? Round2(g / gainCost * 100m) : null,
                GainLeavesOut = [.. rows.Where(r => r.Kind != HoldingKinds.Cash && r.Gain == null).Select(Label)],
                LeftOutForeign = [.. foreign.Select(l => new ForeignHoldingModel(l.Name ?? l.Ticker ?? "A holding", l.InstitutionValue, l.Currency!.ToUpperInvariant()))],
            };

            List<HoldingRowModel> Weighed(IEnumerable<HoldingRowModel> list) =>
                [.. list.Select(r => r with { WeightPercent = worth > 0 ? Math.Round(r.Worth / worth * 100m, 1, MidpointRounding.AwayFromZero) : 0 })];

            var liveTimes = holdings.Where(h => h.PriceAsOf != null).Select(h => h.PriceAsOf!.Value).ToList();
            var spyQuote = batch.Quotes.GetValueOrDefault(MarketSymbol);
            var symbolsOnPage = SymbolsFor(lots).Count;

            return new InvestmentsModel
            {
                Market = new MarketStateModel(market.IsOpen, market.Session, market.Holiday,
                    spyQuote != null ? MarketTime.NewYorkDate(spyQuote.QuotedAt) : market.NewYorkDate, market.FromProvider),
                PricesAsOf = liveTimes.Count > 0 ? liveTimes.Max() : spyQuote?.QuotedAt,
                SharesAsOf = [.. lots.GroupBy(l => l.Institution).Select(g => new SharesAsOfModel(g.Key, g.Max(l => l.SyncedAt))).OrderBy(s => s.Institution)],
                Totals = totals,
                Holdings = Weighed(holdings.OrderByDescending(h => h.Worth).ThenBy(h => h.Symbol)),
                Other = Weighed(other.OrderBy(o => o.Kind == HoldingKinds.Cash).ThenByDescending(o => o.Worth).ThenBy(o => o.Name)),
                Pending = batch.Waiting.Count > 0 ? ["quotes"] : [],
                RetryAfterSeconds = batch.Waiting.Count > 0 && batch.RetryAfter is TimeSpan wait ? (int)Math.Ceiling(wait.TotalSeconds) : null,
                RefreshAfterSeconds = market.IsOpen ? (symbolsOnPage > 30 ? 120 : 60) : null,
                ProviderDown = batch.ProviderFailed,
            };
        }

        private static HoldingRowModel LiveRow(List<HoldingLot> lots, string symbol, MarketQuote quote)
        {
            var shares = lots.Sum(l => l.Quantity);
            var worth = Round2(shares * quote.Price);
            var cost = lots.All(l => l.CostBasis != null) ? lots.Sum(l => l.CostBasis!.Value) : (decimal?)null;
            var gain = cost is decimal c ? worth - c : (decimal?)null;
            return new HoldingRowModel
            {
                Symbol = symbol,
                Name = lots.Select(l => l.Name).FirstOrDefault(n => !string.IsNullOrWhiteSpace(n)) ?? symbol,
                Kind = Kind(lots[0]),
                Shares = shares,
                Price = quote.Price,
                PriceSource = quote.IsFresh ? PriceSources.Live : PriceSources.LastKnown,
                PriceAsOf = quote.QuotedAt,
                DayChange = quote.PreviousClose > 0 ? Round2(shares * (quote.Price - quote.PreviousClose)) : null,
                DayChangePercent = Round2(quote.ChangePercent),
                Worth = worth,
                CostBasis = cost,
                Gain = gain,
                GainPercent = gain is decimal g && cost is decimal basis && basis > 0 ? Round2(g / basis * 100m) : null,
                Accounts = [.. lots.GroupBy(l => (l.AccountName, l.AccountMask))
                    .Select(a => new HoldingAccountModel(a.Key.AccountName, a.Key.AccountMask, a.Sum(l => l.Quantity), Round2(a.Sum(l => l.Quantity) * quote.Price)))],
            };
        }

        private static HoldingRowModel BankRow(List<HoldingLot> lots, string? symbol, string? note)
        {
            var first = lots[0];
            var kind = Kind(first);
            var worth = lots.Sum(l => l.InstitutionValue);
            var cost = kind != HoldingKinds.Cash && lots.All(l => l.CostBasis != null) ? lots.Sum(l => l.CostBasis!.Value) : (decimal?)null;
            var gain = cost is decimal c ? worth - c : (decimal?)null;
            return new HoldingRowModel
            {
                Symbol = symbol,
                Name = lots.Select(l => l.Name).FirstOrDefault(n => !string.IsNullOrWhiteSpace(n)) ?? symbol ?? "A holding",
                Kind = kind,
                Shares = lots.Sum(l => l.Quantity),
                Price = kind == HoldingKinds.Cash ? null : first.InstitutionPrice,
                PriceSource = PriceSources.Bank,
                BankPriceAsOf = lots.Max(l => l.InstitutionPriceAsOf),
                Note = note,
                Worth = worth,
                CostBasis = cost,
                Gain = gain,
                GainPercent = gain is decimal g && cost is decimal basis && basis > 0 ? Round2(g / basis * 100m) : null,
                Accounts = [.. lots.GroupBy(l => (l.AccountName, l.AccountMask))
                    .Select(a => new HoldingAccountModel(a.Key.AccountName, a.Key.AccountMask, a.Sum(l => l.Quantity), a.Sum(l => l.InstitutionValue)))],
            };
        }

        /// <summary>
        /// Whether the brokerage's price and the live quote disagree for the same day. The brokerage's price is
        /// compared with the quote's price when it is from the quote's day, and with the previous close when it is
        /// from a few days before. An older brokerage price can't be compared, so it is let be.
        /// </summary>
        public static bool Mismatched(IEnumerable<HoldingLot> lots, MarketQuote quote)
        {
            var quoteDay = MarketTime.NewYorkDate(quote.QuotedAt);
            foreach (var lot in lots)
            {
                if (lot.InstitutionPrice is not decimal bankPrice || bankPrice <= 0 || lot.InstitutionPriceAsOf is not DateOnly asOf) continue;
                decimal? compareWith = asOf == quoteDay ? quote.Price
                    : asOf < quoteDay && quoteDay.DayNumber - asOf.DayNumber <= 4 ? quote.PreviousClose
                    : null;
                if (compareWith is decimal live && live > 0 && Math.Abs(bankPrice / live - 1) > MismatchTolerance) return true;
            }
            return false;
        }

        public static string Kind(HoldingLot lot) =>
            lot.IsCash || string.Equals(lot.SecurityType, "cash", StringComparison.OrdinalIgnoreCase) ? HoldingKinds.Cash
            : (lot.SecurityType ?? "").ToLowerInvariant() switch
            {
                "equity" => HoldingKinds.Stock,
                "etf" => HoldingKinds.Fund,
                "mutual fund" => HoldingKinds.MutualFund,
                _ => HoldingKinds.Other
            };

        private static string? BankNote(HoldingLot lot) => Kind(lot) switch
        {
            HoldingKinds.Cash => null,
            HoldingKinds.MutualFund => "Mutual funds are priced once a day, after the close",
            // Options, crypto, bonds, short positions, and anything without a ticker
            _ => "Not priced live"
        };

        private static string Label(HoldingRowModel row) => row.Symbol ?? row.Name;

        private static decimal Round2(decimal value) => Math.Round(value, 2, MidpointRounding.AwayFromZero);

        private static decimal? Round2(decimal? value) => value is decimal v ? Round2(v) : null;
    }
}
