using System.Text.RegularExpressions;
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

        /// <summary>A symbol the pages accept: 1 to 12 of A-Z, 0-9, dot and dash, once upper-cased</summary>
        public static readonly Regex SymbolPattern = new(@"^[A-Z0-9.\-]{1,12}$", RegexOptions.CultureInvariant);

        public static bool IsSymbol(string? symbol) => symbol != null && SymbolPattern.IsMatch(symbol);

        /// <param name="everyMatch">Every alert rule each stock matches, for a market briefing, rather than the page's five</param>
        public static InvestmentsModel Build(IReadOnlyList<HoldingLot> lots, QuoteBatch batch, MarketState market, MarketExtras? extras = null,
            bool everyMatch = false)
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
            extras ??= MarketExtras.None;
            holdings = [.. holdings.Select(h => h with { Range52 = RangeFor(h, batch, extras) })];
            var owned = holdings.Concat(other).Where(r => r.Symbol != null).Select(r => r.Symbol!).ToHashSet();
            var watch = WatchRows(extras, batch, owned);
            var today = market.NewYorkDate;
            var candidates = InvestmentAlerts.Candidates(holdings, watch, batch, extras);
            var alerts = everyMatch ? InvestmentAlerts.All(candidates, spy, today) : InvestmentAlerts.Find(candidates, spy, today);
            var symbolsOnPage = SymbolsFor(lots).Concat(extras.Watch.Select(w => w.Symbol)).Distinct().Count();
            var pending = new List<(string Part, TimeSpan? Retry)>();
            if (batch.Waiting.Count > 0) pending.Add((PendingParts.Quotes, batch.RetryAfter));
            if (extras.Metrics?.Waiting.Count > 0) pending.Add((PendingParts.Ranges, extras.Metrics.RetryAfter));
            if (extras.Earnings?.Waiting.Count > 0) pending.Add((PendingParts.Earnings, extras.Earnings.RetryAfter));
            var retry = pending.Where(p => p.Retry != null).Select(p => p.Retry!.Value).DefaultIfEmpty().Min();

            return new InvestmentsModel
            {
                Market = new MarketStateModel(market.IsOpen, market.Session, market.Holiday,
                    spyQuote != null ? MarketTime.NewYorkDate(spyQuote.QuotedAt) : market.NewYorkDate, market.FromProvider),
                PricesAsOf = liveTimes.Count > 0 ? liveTimes.Max() : spyQuote?.QuotedAt,
                SharesAsOf = [.. lots.GroupBy(l => l.Institution).Select(g => new SharesAsOfModel(g.Key, g.Max(l => l.SyncedAt))).OrderBy(s => s.Institution)],
                Totals = totals,
                Holdings = Weighed(holdings.OrderByDescending(h => h.Worth).ThenBy(h => h.Symbol)),
                Other = Weighed(other.OrderBy(o => o.Kind == HoldingKinds.Cash).ThenByDescending(o => o.Worth).ThenBy(o => o.Name)),
                Watch = watch,
                Alerts = alerts,
                Pending = [.. pending.Select(p => p.Part)],
                RetryAfterSeconds = pending.Count > 0 && retry > TimeSpan.Zero ? (int)Math.Ceiling(retry.TotalSeconds) : null,
                RefreshAfterSeconds = market.IsOpen ? (symbolsOnPage > 30 ? 120 : 60) : null,
                ProviderDown = batch.ProviderFailed || extras.Metrics?.ProviderFailed == true || extras.Earnings?.ProviderFailed == true,
            };
        }

        /// <summary>
        /// Where the price sits in its 52-week range. The range is to the last close, so today's high or low
        /// widens it when it went past; the average cost gets a mark only when it falls inside.
        /// </summary>
        public static RangeModel? Range(MarketMetric? metric, MarketQuote? quote, decimal? averageCost)
        {
            if (metric is not { High52: decimal high52, Low52: decimal low52 } || quote == null || high52 <= 0 || low52 <= 0) return null;
            var low = quote.Low is decimal dayLow && dayLow > 0 ? Math.Min(low52, dayLow) : low52;
            var high = quote.High is decimal dayHigh && dayHigh > 0 ? Math.Max(high52, dayHigh) : high52;
            if (high <= low) return null;
            decimal Place(decimal value) => Math.Round(Math.Clamp((value - low) / (high - low) * 100m, 0, 100), 1, MidpointRounding.AwayFromZero);
            return new RangeModel(low, high, Place(quote.Price),
                averageCost is decimal cost && cost >= low && cost <= high ? Place(cost) : null);
        }

        private static RangeModel? RangeFor(HoldingRowModel row, QuoteBatch batch, MarketExtras extras)
        {
            if (row.Symbol == null || extras.Metrics?.Values.GetValueOrDefault(row.Symbol) is not { } metric) return null;
            var averageCost = row.CostBasis is decimal cost && row.Shares > 0 ? cost / row.Shares : (decimal?)null;
            return Range(metric, batch.Quotes.GetValueOrDefault(row.Symbol), averageCost);
        }

        private static List<WatchRowModel> WatchRows(MarketExtras extras, QuoteBatch batch, IReadOnlySet<string> owned) =>
            [.. extras.Watch.Select(w =>
            {
                var quote = batch.Quotes.GetValueOrDefault(w.Symbol);
                var metric = extras.Metrics?.Values.GetValueOrDefault(w.Symbol);
                return new WatchRowModel
                {
                    Symbol = w.Symbol,
                    Name = w.Name,
                    Kind = w.Kind,
                    Price = quote?.Price,
                    PriceSource = quote?.IsFresh == true ? PriceSources.Live : PriceSources.LastKnown,
                    PriceAsOf = quote?.QuotedAt,
                    DayChangePercent = Round2(quote?.ChangePercent),
                    YearChangePercent = Round2(metric?.Return52Weeks),
                    Range52 = Range(metric, quote, null),
                    Owned = owned.Contains(w.Symbol),
                    Note = quote != null ? null
                        : batch.Unknown.Contains(w.Symbol) ? $"No live price for {w.Symbol}"
                        : batch.Waiting.Contains(w.Symbol) ? "Waiting for a live price" : null,
                };
            })];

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
