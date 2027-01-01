using Elysian.Application.Features.CongressTrades.Queries;
using Elysian.Application.Features.Investments;
using Elysian.Application.Features.Scanners.Engine;
using Elysian.Application.Interfaces;
using MediatR;

namespace Elysian.Application.Features.Scanners
{
    /// <summary>
    /// What is saved about the stocks that fired tonight, for their context rows (robsmitha.com
    /// docs/market-scanners-plan.md, Part 4). Asked only for those stocks, a handful a night.
    /// </summary>
    public interface ISignalContextSource
    {
        /// <param name="companies">Which of the symbols are companies; a fund has no results, filings, insiders or ratings</param>
        /// <param name="firedOn">The trading day the signals fired on</param>
        Task<IReadOnlyDictionary<string, ContextFacts>> ReadAsync(IReadOnlyCollection<string> symbols, IReadOnlySet<string> companies, DateOnly firedOn,
            DateOnly today, CancellationToken cancellationToken);
    }

    /// <summary>
    /// Reads the answers already saved for the Markets pages and the briefings, as a job: a provider is asked only
    /// when its saved answer is stale, and never ahead of someone looking at a page. Form 4s and dividends are read
    /// from what their own jobs saved and call nobody. Congress trades go through the page's own query, so the site's
    /// licence for them and the person's access are checked there. What can't be read is left out, and no row is
    /// written about it.
    /// </summary>
    public class SignalContextSource(IMarketData data, IFilingData filings, IInsiderForms insiderForms, IMarketHistory history, IEconomyData economy,
        ISender sender, PastFactsReader past) : ISignalContextSource
    {
        /// <summary>The reports whose days are said, by FRED's release number</summary>
        public static readonly IReadOnlyList<(int Release, string What)> Reports =
        [
            (EconomyFigures.Cpi, "the consumer prices (CPI) report"),
            (EconomyFigures.Jobs, "the monthly jobs report"),
        ];

        /// <summary>Pages of a stock's Congress trades read at most, 20 groups each</summary>
        public const int CongressPagesMost = 3;

        public async Task<IReadOnlyDictionary<string, ContextFacts>> ReadAsync(IReadOnlyCollection<string> symbols, IReadOnlySet<string> companies,
            DateOnly firedOn, DateOnly today, CancellationToken cancellationToken)
        {
            var found = new Dictionary<string, ContextFacts>(StringComparer.Ordinal);
            if (symbols.Count == 0) return found;
            var stocks = symbols.Where(companies.Contains).ToList();

            // The saved release calendar: asked of FRED only when the saved copy is stale. Without it, no report's day is said.
            var calendar = (await economy.GetAsync(MarketCaller.Job, cancellationToken)).Calendar;
            List<EconomyDay>? due = calendar == null ? null
                : [.. Reports.SelectMany(r => calendar.Dates.GetValueOrDefault(r.Release, []).Select(day => new EconomyDay(r.What, day, SignalContextRules.Fred)))];

            var dividends = (await history.GetDividendsForAsync([.. symbols], firedOn, cancellationToken)).ToLookup(d => d.Symbol, StringComparer.Ordinal);
            foreach (var fund in symbols.Where(s => !companies.Contains(s))) found[fund] = new ContextFacts(Dividends: [.. dividends[fund]], Economy: due);
            if (stocks.Count == 0) return found;

            var earnings = await data.GetEarningsAsync(stocks, today, MarketCaller.Job, cancellationToken);
            var filed = await filings.GetAsync(stocks, MarketCaller.Job, cancellationToken);
            var ratings = await data.GetRatingsAsync(stocks, MarketCaller.Job, cancellationToken);
            var forms = await insiderForms.GetAsync(stocks, firedOn.AddDays(-SignalContextRules.InsiderDays), cancellationToken);
            // Saved results dates start a week before today: a day scanned later than that can't be judged on them
            var datesReach = firedOn >= today.AddDays(-7);
            // Headlines are kept for the 3 days to today, so they are counted only for a day scanned on its own night or the next
            var news = firedOn >= today.AddDays(-1) ? await data.GetNewsAsync(stocks, today, false, MarketCaller.Job, cancellationToken) : null;

            // Short interest from what the history job saved; company reports from the SEC, saved a day, for the few stocks that fired
            var reported = await past.ReadAsync(stocks, firedOn.AddDays(-90), cancellationToken);

            var licensed = true;
            foreach (var stock in stocks)
            {
                List<CongressTradeFact>? trades = null;
                if (licensed)
                {
                    trades = [];
                    for (var page = 1; page <= CongressPagesMost; page++)
                    {
                        var list = await sender.Send(new GetCongressTradesQuery(null, null, page, Ticker: stock,
                            DisclosedSince: firedOn.AddDays(-SignalContextRules.CongressDays)), cancellationToken);
                        if (!list.Licensed)
                        {
                            licensed = false;
                            trades = null;
                            break;
                        }
                        trades.AddRange(list.Groups.SelectMany(g => g.Trades).Where(t => t.Ticker == stock).Select(t => new CongressTradeFact(t.DisclosureDate,
                            GetCongressTradesPageQueryHandler.IsPurchase(t.Type), GetCongressTradesPageQueryHandler.IsSale(t.Type))));
                        if (!list.More) break;
                    }
                }
                found[stock] = new ContextFacts(
                    datesReach && !earnings.Waiting.Contains(stock) && earnings.Values.TryGetValue(stock, out var dates) ? dates : null,
                    !filed.Waiting.Contains(stock) && filed.Values.TryGetValue(stock, out var reports) ? reports : null,
                    forms.GetValueOrDefault(stock),
                    !ratings.Waiting.Contains(stock) && ratings.Values.TryGetValue(stock, out var counts) ? counts : null,
                    trades, [.. dividends[stock]],
                    news != null && !news.Waiting.Contains(stock) && news.Values.TryGetValue(stock, out var headlines)
                        ? [.. headlines.Select(h => MarketTime.NewYorkDate(h.At))] : null,
                    due, reported[stock].ShortInterest, reported[stock].Concepts,
                    (await data.GetClosesAsync(stock, firedOn.AddYears(-2), cancellationToken)).Splits);
            }
            return found;
        }
    }

    public static class ContextWords
    {
        public const string Note = "What was on record the night the signal fired, each with its source and date. It is shown beside the signal and was no part "
            + "of how the signal was found. Rules decide which way each fact points; nothing here reads a headline or the text of a filing.";

        public const string Split = "Live signals by what was on record the night each fired: at least one fact that pointed against it, at least one that "
            + "pointed its way and none against, or neither. With few in a row, a difference between the rows says little: the ranges show how little.";

        public const string NoneForBacktest = "A backtest's match has no context of its own. Its scanner's page compares them by short interest and company reports, the two that can be looked up for a past day.";

        public static string WouldChange(string direction, decimal invalidation, string? firstInWindow) =>
            $"The setup is taken to be wrong if the price trades {(direction == "up" ? "under" : "over")} {ScannerWords.Dollars(invalidation)}."
            + (firstInWindow == null ? "" : " Still to come: " + firstInWindow);
    }

    /// <param name="Stance">"supports", "contradicts" or "neutral"</param>
    /// <param name="InWindow">Something still to come before the signal's time runs out</param>
    /// <param name="By">"rule" for a fact code found; "model" for an item the assistant labelled</param>
    /// <param name="Quote">For an item the assistant labelled: the item's own words, found in its text by code</param>
    /// <param name="FoundOn">The night it was found</param>
    public record ContextModel(string Kind, string Stance, string Line, string Source, DateOnly? Date, bool InWindow, string? Url,
        string By = Domain.Data.SignalContext.ByRule, string? Quote = null, DateOnly? FoundOn = null);

    /// <summary>A scanner's live signals that were read the night they fired, by whether the assistant labelled anything against them</summary>
    public record ReadingSplitModel(ScanRecordModel Contradicted, ScanRecordModel NotContradicted, string Explain);

    /// <summary>A scanner's live signals split by their context the night they fired</summary>
    public record ContextSplitModel(ScanRecordModel Contradicted, ScanRecordModel Supported, ScanRecordModel Neither, string Explain);
}
