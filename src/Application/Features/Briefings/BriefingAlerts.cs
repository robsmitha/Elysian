using Elysian.Application.Features.Briefings.Models;
using Elysian.Application.Features.Investments;
using Elysian.Application.Features.Investments.Models;
using Elysian.Application.Interfaces;
using Elysian.Domain.Data;
using static Elysian.Application.Features.Briefings.BriefingText;

namespace Elysian.Application.Features.Briefings
{
    /// <summary>The person's alert choices</summary>
    /// <param name="Muted">Sections left out for one stock, as "moves:ACME": an alert respects them as the digest does</param>
    public record AlertRules(IReadOnlyCollection<string> Kinds, int PerDay, TimeOnly QuietFrom, TimeOnly QuietTo, IReadOnlySet<string>? Muted = null)
    {
        public bool Has(string kind) => Kinds.Contains(kind);

        public bool IsMuted(string section, string symbol) => Muted?.Contains(BriefingMutes.Key(section, symbol)) == true;

        public static AlertRules From(BriefingSettings settings, IEnumerable<string>? muted = null) =>
            new(BriefingAlertKinds.Parse(settings.AlertKinds), settings.AlertsPerDay, settings.QuietFrom, settings.QuietTo,
                muted == null ? null : new HashSet<string>(muted, StringComparer.Ordinal));
    }

    /// <summary>One thing worth an alert, about a stock the person holds, and when it happened as best known</summary>
    public record AlertLine(string Symbol, DateTimeOffset At, BriefingLineModel Line);

    /// <summary>
    /// Alerts (robsmitha.com docs/market-briefings-review.md, Part 2 §5): a serious 8-K, or a move of 8% or more while the
    /// market is open, in a stock the person holds; and, when they turn it on, several insiders buying one. Found by code
    /// from saved data and fresh quotes, and written by code: an alert never goes to the model. Pure: no clock, no
    /// database.
    /// </summary>
    public static class BriefingAlerts
    {
        /// <summary>An alert goes out within this long of its event; after that, the event waits for the next digest</summary>
        public static readonly TimeSpan OnTime = TimeSpan.FromMinutes(60);

        /// <summary>Alerts are checked once each quarter hour, and everything one check finds goes in one email</summary>
        public static readonly TimeSpan CheckEvery = TimeSpan.FromMinutes(15);

        /// <summary>A price older than this isn't a move now</summary>
        public static readonly TimeSpan QuoteFreshFor = TimeSpan.FromMinutes(30);

        /// <summary>An alert not sent within this long of its check is late, and its events wait for the next digest</summary>
        public static readonly TimeSpan LeastSendTime = TimeSpan.FromMinutes(10);

        public const int MostPerDay = 5;

        /// <summary>When quiet hours may start and end, New York time: they always cross midnight and end before the open</summary>
        public static readonly IReadOnlyList<TimeOnly> QuietFromChoices = [new(18, 0), new(19, 0), new(20, 0), new(21, 0), new(22, 0), new(23, 0)];
        public static readonly IReadOnlyList<TimeOnly> QuietToChoices = [new(5, 0), new(6, 0), new(7, 0), new(8, 0), new(9, 0)];

        /// <summary>The New York quarter hour <paramref name="now"/> is in: its start in UTC, and the alert's period</summary>
        public static (DateTimeOffset Start, string Period) Slot(DateTimeOffset now)
        {
            var newYork = MarketTime.ToNewYork(now);
            var start = new DateTime(newYork.Year, newYork.Month, newYork.Day, newYork.Hour, newYork.Minute / 15 * 15, 0);
            return (BriefingSchedule.At(DateOnly.FromDateTime(start), TimeOnly.FromDateTime(start)), start.ToString("yyyy-MM-ddTHH:mm"));
        }

        public static bool IsQuiet(TimeOnly time, TimeOnly from, TimeOnly to) => from > to ? time >= from || time < to : time >= from && time < to;

        public static bool IsQuiet(DateTimeOffset now, AlertRules rules) => IsQuiet(TimeOnly.FromDateTime(MarketTime.ToNewYork(now)), rules.QuietFrom, rules.QuietTo);

        /// <summary>
        /// The earliest an event may have happened and still be alerted now: an hour back. In the hour after quiet hours
        /// end, when no emailed digest is coming that day, from when they began, so what happened overnight is sent once
        /// they're over; when a digest is coming, it tells those instead.
        /// </summary>
        public static DateTimeOffset Since(DateTimeOffset now, AlertRules rules, bool digestComing)
        {
            var hourBack = now - OnTime;
            if (digestComing) return hourBack;
            var today = MarketTime.NewYorkDate(now);
            var end = BriefingSchedule.At(today, rules.QuietTo);
            if (end > now) end = BriefingSchedule.At(today.AddDays(-1), rules.QuietTo);
            if (now - end >= OnTime) return hourBack;
            var endDay = MarketTime.NewYorkDate(end);
            var start = BriefingSchedule.At(rules.QuietFrom > rules.QuietTo ? endDay.AddDays(-1) : endDay, rules.QuietFrom);
            return start < hourBack ? start : hourBack;
        }

        /// <param name="since">The earliest an event may have happened and still be alerted (<see cref="Since"/>)</param>
        /// <param name="told">The person's ledger: what a digest or an alert already told</param>
        /// <param name="skip">Events already in an alert today, or in a digest that's built and waiting to go</param>
        public static List<AlertLine> Find(BriefingAlertFacts facts, AlertRules rules, DateTimeOffset now, DateTimeOffset since,
            IReadOnlyDictionary<string, ToldEvent> told, IReadOnlySet<string> skip)
        {
            var stocks = BriefingEvents.Stocks(facts.Investments);
            var lines = new List<AlertLine>();
            if (rules.Has(BriefingAlertKinds.Filings)) Filings(facts, stocks, rules, now, since, told, skip, lines);
            if (rules.Has(BriefingAlertKinds.Moves)) Moves(facts, stocks, rules, now, since, told, skip, lines);
            if (rules.Has(BriefingAlertKinds.Insiders)) Insiders(facts, stocks, rules, now, told, skip, lines);
            return lines;
        }

        // ---- A serious 8-K in a stock the person holds

        private static void Filings(BriefingAlertFacts facts, Dictionary<string, StockFacts> stocks, AlertRules rules, DateTimeOffset now,
            DateTimeOffset since, IReadOnlyDictionary<string, ToldEvent> told, IReadOnlySet<string> skip, List<AlertLine> lines)
        {
            var today = facts.Today;
            var seen = new HashSet<string>(StringComparer.Ordinal);
            // A filing two share classes both have is one filing: told once, under the larger holding
            foreach (var (symbol, filings) in facts.Filings.OrderByDescending(f => stocks.GetValueOrDefault(f.Key)?.Weight ?? 0).ThenBy(f => f.Key, StringComparer.Ordinal))
            {
                if (!stocks.TryGetValue(symbol, out var stock) || !stock.Owned || !stock.IsStock) continue;
                if (rules.IsMuted(BriefingSections.Filings, symbol)) continue;
                foreach (var filing in filings)
                {
                    // Original filings only, as on the page: an amendment repeats an old event
                    if (filing.Amended || CompanyFilings.Model(filing) is not { } model || CompanyFilings.Weight(model) != CompanyFilings.Serious) continue;
                    // When EDGAR accepted it; one saved before that was kept counts from now if it was filed today
                    DateTimeOffset at;
                    if (filing.AcceptedAt is DateTimeOffset accepted) at = accepted;
                    else if (filing.FiledOn == today) at = now;
                    else continue;
                    if (at < since || at > now.AddMinutes(5)) continue;
                    var line = BriefingEvents.FilingLine(model, today, filing.AcceptedAt);
                    if (!seen.Add(line.Key) || skip.Contains(line.Key)) continue;
                    if (told.TryGetValue(line.Key, out var before) && before.Hash == line.Hash) continue;
                    lines.Add(new AlertLine(symbol, at, line with { Tier = 1, Also = null }));
                }
            }
        }

        // ---- A move of 8% or more from the last close, and more than 3 times SPY's, while the market is open

        private static void Moves(BriefingAlertFacts facts, Dictionary<string, StockFacts> stocks, AlertRules rules, DateTimeOffset now,
            DateTimeOffset since, IReadOnlyDictionary<string, ToldEvent> told, IReadOnlySet<string> skip, List<AlertLine> lines)
        {
            var investments = facts.Investments;
            if (!investments.Market.IsOpen || investments.Totals.SpyChangePercent is not decimal spy) return;
            var today = facts.Today;
            foreach (var row in investments.Holdings)
            {
                if (row.Symbol is not string symbol || row.Kind != HoldingKinds.Stock || facts.SplitToday.Contains(symbol)) continue;
                if (row.DayChangePercent is not decimal moved || row.Price is not decimal price || row.PriceAsOf is not DateTimeOffset at) continue;
                if (at < now - QuoteFreshFor || at < since || MarketTime.NewYorkDate(at) != today) continue;
                if (Math.Abs(moved) < BriefingAlertKinds.MovePercent || Math.Abs(moved) <= BriefingAlertKinds.TimesMarket * Math.Abs(spy)) continue;
                if (rules.IsMuted(BriefingSections.Moves, symbol)) continue;
                // Once a stock a day, whatever it does after
                var key = IntradayKey(symbol, today);
                if (skip.Contains(key) || told.ContainsKey(key)) continue;
                var time = $"{Time(TimeOnly.FromDateTime(MarketTime.ToNewYork(at)))} ET";
                lines.Add(new AlertLine(symbol, at, new BriefingLineModel(key, BriefingEvents.Hash(decimal.Round(moved, 1, MidpointRounding.AwayFromZero)),
                    BriefingEventKinds.IntradayMove, today,
                    $"At {time} it was {UpDown(moved)} from its last close, at {Price(price)}. SPY was {UpDown(spy)}.",
                    null,
                    $"Finnhub quote, {time}.")
                {
                    Tier = 1,
                }));
            }
        }

        public static string IntradayKey(string symbol, DateOnly day) => $"intraday:{symbol}:{day:yyyy-MM-dd}";

        // ---- Several insiders buying, the newest filed today: the digest's own rule

        private static void Insiders(BriefingAlertFacts facts, Dictionary<string, StockFacts> stocks, AlertRules rules, DateTimeOffset now,
            IReadOnlyDictionary<string, ToldEvent> told, IReadOnlySet<string> skip, List<AlertLine> lines)
        {
            var digestFacts = new BriefingFacts
            {
                Today = facts.Today,
                GatheredAt = facts.GatheredAt,
                Investments = facts.Investments,
                Insiders = facts.Insiders,
            };
            var insiderRules = new BriefingRules([BriefingSections.Insiders], 0, 0, decimal.MaxValue, decimal.MaxValue, 100, rules.Muted);
            foreach (var found in BriefingEvents.Find(digestFacts, insiderRules, facts.Today, told))
            {
                if (found.Line.Kind != BriefingEventKinds.InsidersSeveral || found.Symbol is not string symbol || skip.Contains(found.Line.Key)) continue;
                if (!stocks.TryGetValue(symbol, out var stock) || !stock.Owned) continue;
                lines.Add(new AlertLine(symbol, now, found.Line));
            }
        }

        // ---- The alert

        /// <summary>
        /// The alert as it will be emailed and shown: one item for each stock, its lines in the order they happened, and
        /// the lines around them, from templates that never name a stock in the subject or preview
        /// </summary>
        /// <param name="number">Which alert of the day it is, for the "why"; null for one held back</param>
        /// <param name="held">Why it wasn't emailed: <see cref="BriefingReasons.AlertCap"/> or <see cref="BriefingReasons.SameStock"/></param>
        public static BriefingContent Compose(BriefingAlertFacts facts, IReadOnlyList<AlertLine> lines, AlertRules rules, DateTimeOffset since,
            DateTimeOffset now, int? number, string? held = null)
        {
            var today = facts.Today;
            var stocks = BriefingEvents.Stocks(facts.Investments);
            var items = lines
                .GroupBy(l => l.Symbol)
                .Select(g =>
                {
                    var stock = stocks.GetValueOrDefault(g.Key);
                    var name = stock?.Name ?? g.Key;
                    var ordered = g.OrderBy(l => l.At).ThenBy(l => l.Line.Key, StringComparer.Ordinal).ToList();
                    var links = new List<BriefingLinkModel>();
                    foreach (var line in ordered.Where(l => l.Line.Kind == BriefingEventKinds.Filing))
                    {
                        var url = facts.Filings.GetValueOrDefault(g.Key)?.FirstOrDefault(f => BriefingEvents.FilingKey(f.Url) == line.Line.Key)?.Url;
                        if (url != null && links.All(l => l.Href != url)) links.Add(new BriefingLinkModel("The 8-K on sec.gov", url));
                    }
                    links.Add(new BriefingLinkModel($"{g.Key}'s page", $"/markets/stocks/{Uri.EscapeDataString(g.Key)}"));
                    return new BriefingItemModel
                    {
                        Tier = 1,
                        Topic = BriefingTopics.Stock,
                        Symbol = g.Key,
                        Name = name,
                        Heading = string.Equals(name, g.Key, StringComparison.OrdinalIgnoreCase) ? g.Key : $"{name}, {g.Key}",
                        Relation = stock == null ? null : $"you hold it, {Share(stock.Weight)} of your portfolio",
                        Owned = true,
                        Lines = [.. ordered.Select(l => l.Line)],
                        Links = links,
                        Then = stock == null ? null : new StockThenModel(stock.Price, facts.Investments.Market.SessionDate, stock.DayChangePercent,
                            stock.Shares, stock.Worth, stock.Weight),
                        Headlines = [],
                    };
                })
                .OrderBy(i => lines.Where(l => l.Symbol == i.Symbol).Min(l => l.At))
                .ThenByDescending(i => stocks.GetValueOrDefault(i.Symbol!)?.Weight ?? 0)
                .Select((item, index) => item with { Number = index + 1 })
                .ToList();

            var all = items.SelectMany(i => i.Lines).ToList();
            var sources = new List<string>();
            if (all.Any(l => l.Source.Contains("SEC", StringComparison.Ordinal))) sources.Add("SEC EDGAR");
            sources.Add("Finnhub");
            var moves = all.Any(l => l.Kind == BriefingEventKinds.IntradayMove);
            var pricesAt = facts.Investments.PricesAsOf;
            return new BriefingContent
            {
                Kind = BriefingKinds.Alert,
                Date = today,
                CoversFrom = since,
                CoversTo = now,
                BuiltAt = now,
                PricesFrom = facts.Investments.Market.SessionDate,
                PricesLine = moves && pricesAt is DateTimeOffset at ? $"Prices are as of {Time(TimeOnly.FromDateTime(MarketTime.ToNewYork(at)))} ET." : null,
                Notes = all.Count > 1 ? [SameDayLine] : [],
                Items = items,
                EmailCount = items.Count,
                Sources = sources,
                Subject = Subject(items),
                Preview = Preview(all),
                WrittenBy = BriefingWriters.Code,
                Why = Why(rules, number, moves),
                HeldLine = held == null ? null : HeldLine(held, rules.PerDay, items),
            };
        }

        public const string SameDayLine = "These happened the same day. Nothing here says one caused the other.";

        /// <summary>"Alert · a serious filing in a stock you hold": never a stock's name</summary>
        public static string Subject(IReadOnlyList<BriefingItemModel> items)
        {
            var count = items.Sum(i => i.Lines.Count);
            if (items.Count > 1) return $"Alert · {count} things in {items.Count} stocks you hold";
            if (count > 1) return $"Alert · {count} things in a stock you hold";
            return items.Count == 0 ? "Alert" : $"Alert · {Thing(items[0].Lines[0].Kind)} in a stock you hold";
        }

        private static string Thing(string kind) => kind switch
        {
            BriefingEventKinds.Filing => "a serious filing",
            BriefingEventKinds.IntradayMove => "a move of 8% or more",
            BriefingEventKinds.InsidersSeveral => "several insiders buying",
            _ => "news",
        };

        /// <summary>"A serious filing and a large move, both today."</summary>
        public static string Preview(IReadOnlyList<BriefingLineModel> lines)
        {
            var things = new List<string>();
            foreach (var group in lines.GroupBy(l => l.Kind))
            {
                var many = group.Count() > 1;
                things.Add(group.Key switch
                {
                    BriefingEventKinds.Filing => many ? $"{group.Count()} serious filings" : "a serious filing",
                    BriefingEventKinds.IntradayMove => many ? $"{group.Count()} large moves" : "a large move",
                    BriefingEventKinds.InsidersSeveral => "several insiders buying",
                    _ => "news",
                });
            }
            var when = lines.Count switch { 1 => " today", 2 => ", both today", _ => ", all today" };
            return Capital(And(things)) + when + ".";
        }

        /// <summary>Why the person got it, which alert of the day it is, and what the next digest does with it</summary>
        public static string Why(AlertRules rules, int? number, bool moves)
        {
            var kinds = And([.. BriefingAlertKinds.All.Where(rules.Has).Select(BriefingAlertKinds.Words)]);
            var which = number is int n ? $" This is alert {n} of your {rules.PerDay} a day." : "";
            var next = moves
                ? " Your next digest won't repeat it, though it gives the close if the move is still a big one."
                : " Your next digest won't repeat it unless something changes.";
            return $"Why you got this: you get alerts for {kinds} in stocks you hold.{which}{next}";
        }

        public static string HeldLine(string reason, int perDay, IReadOnlyList<BriefingItemModel> items) => reason == BriefingReasons.SameStock
            ? $"Not emailed: you'd already had an alert about {And([.. items.Select(i => i.Symbol ?? i.Heading)])} today. Your next digest notes it."
            : $"Not emailed: you'd had your {Plural(perDay, "alert", "alerts")} for today. Your next digest notes it.";

        /// <summary>The digest's line for alerts held back since the last one</summary>
        public static string? DigestNote(int capped, int sameStock)
        {
            var held = capped + sameStock;
            if (held == 0) return null;
            var why = capped > 0 && sameStock > 0 ? "the day's most were sent, or a stock already had one"
                : capped > 0 ? "the day's most were sent" : "the stock already had one that day";
            return $"{Plural(held, "alert was", "alerts were")} held back since your last digest ({why}). {(held == 1 ? "It's" : "They're")} on the Briefings page.";
        }
    }
}
