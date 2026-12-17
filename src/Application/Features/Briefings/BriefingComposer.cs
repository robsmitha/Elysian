using Elysian.Application.Features.Briefings.Models;
using Elysian.Application.Features.Investments;
using Elysian.Application.Features.Investments.Models;
using Elysian.Domain.Data;
using static Elysian.Application.Features.Briefings.BriefingText;

namespace Elysian.Application.Features.Briefings
{
    /// <summary>What the composer needs besides the lines: the briefing's time, the person's choices, and the week so far</summary>
    /// <param name="FirstOfWeek">No digest has reached the person yet this week: this one carries "This week" and "Last week"</param>
    /// <param name="LastDelivered">The New York date of the last briefing that reached them, for "nothing new since Friday"</param>
    public record ComposeContext(string Kind, DateOnly Today, DateTimeOffset CoversFrom, DateTimeOffset CoversTo, DateTimeOffset BuiltAt,
        BriefingRules Rules, int Length, bool FirstOfWeek, DateOnly? LastDelivered, bool NothingNewLine);

    /// <summary>
    /// Turns a digest's lines into a briefing: items grouped by subject, serious first, the email's share of them, the
    /// lines around them, and a subject and preview from templates that never name a stock. Pure.
    /// </summary>
    public static class BriefingComposer
    {
        /// <summary>A small item waits for a digest that's going anyway, for up to this many market days</summary>
        public const int SmallWaitMarketDays = 3;

        public const int ComingUpDays = 7;
        public const int ComingUpMost = 6;
        public const int ThisWeekMost = 10;
        public const int LastWeekMost = 3;
        public const int HeadlinesPerItem = 2;

        private static readonly string[] TopicOrder = [BriefingTopics.Stock, BriefingTopics.Portfolio, BriefingTopics.Economy, BriefingTopics.Congress];

        /// <summary>Whether the lines are worth an email: something that isn't a reminder, and isn't small unless it has waited</summary>
        public static bool WorthSending(IEnumerable<BriefingLineModel> lines, DateOnly today)
        {
            var waitedFrom = BriefingSchedule.MarketDaysBefore(today, SmallWaitMarketDays);
            return lines.Any(l => !l.Reminder && (!l.Small || l.Tier == 1 || l.Date <= waitedFrom));
        }

        /// <returns>The briefing, or null when there's nothing worth sending (and no "nothing new" line was asked for)</returns>
        public static BriefingContent? Compose(BriefingFacts facts, IReadOnlyList<EventLine> lines, ComposeContext context, bool always = false)
        {
            var today = context.Today;
            var stocks = BriefingEvents.Stocks(facts.Investments);
            var coming = Coming(facts, context);
            var notChecked = NotChecked(facts, context.Rules);
            var notes = Notes(facts, context);

            if (lines.Count == 0 || (!always && !WorthSending(lines.Select(l => l.Line), today)))
            {
                if (!context.NothingNewLine && !always) return null;
                var since = context.LastDelivered is DateOnly last ? $" since {(last >= today.AddDays(-6) ? Weekday(last) : Short(last, today))}" : "";
                var next = coming.Items.FirstOrDefault(c => c.Date > today);
                var line = $"Nothing new in your stocks{since}." + (next == null ? "" : $" Next: {Weekday(next.Date)}, {next.Text}.");
                return new BriefingContent
                {
                    Kind = context.Kind,
                    Date = today,
                    CoversFrom = context.CoversFrom,
                    CoversTo = context.CoversTo,
                    BuiltAt = context.BuiltAt,
                    PricesFrom = facts.Investments.Market.SessionDate,
                    PricesLine = PricesLine(facts),
                    Notes = notes,
                    ComingTitle = coming.Title,
                    Coming = coming.Items,
                    NotChecked = notChecked,
                    NothingNewLine = line,
                    Subject = $"Market briefing · {SubjectDay(today)} · nothing new",
                    Preview = "Nothing new in your stocks today.",
                };
            }

            var items = Items(facts, lines, stocks, context);
            var emailCount = Math.Min(context.Length, items.Count);
            var lastWeek = context.FirstOfWeek ? LastWeek(facts.LastWeek, today) : [];
            var sources = Sources(items, lastWeek.Count > 0);
            return new BriefingContent
            {
                Kind = context.Kind,
                Date = today,
                CoversFrom = context.CoversFrom,
                CoversTo = context.CoversTo,
                BuiltAt = context.BuiltAt,
                PricesFrom = facts.Investments.Market.SessionDate,
                PricesLine = PricesLine(facts),
                Notes = notes,
                Items = items,
                EmailCount = emailCount,
                LastWeek = lastWeek,
                ComingTitle = coming.Title,
                Coming = coming.Items,
                NotChecked = notChecked,
                Sources = sources,
                CongressCredit = items.Any(i => i.Topic == BriefingTopics.Congress),
                FredNotice = items.Any(i => i.Topic == BriefingTopics.Economy),
                Subject = Subject(today, items.Count),
                Preview = Preview(items.Take(emailCount).SelectMany(i => i.Lines).ToList(), today),
            };
        }

        // ---- Items: one per stock, one for the economy, one for Congress

        private static List<BriefingItemModel> Items(BriefingFacts facts, IReadOnlyList<EventLine> lines, Dictionary<string, StockFacts> stocks,
            ComposeContext context)
        {
            var items = new List<BriefingItemModel>();
            foreach (var group in lines.GroupBy(l => (l.Topic, l.Symbol)))
            {
                var ordered = group.Select(l => l.Line).OrderBy(l => l.Tier).ThenByDescending(l => l.Date).ThenBy(l => l.Key, StringComparer.Ordinal).ToList();
                var (topic, symbol) = group.Key;
                var tier = ordered.Min(l => l.Tier);
                if (topic == BriefingTopics.Stock && symbol != null)
                {
                    var stock = stocks.GetValueOrDefault(symbol);
                    var name = stock?.Name ?? symbol;
                    items.Add(new BriefingItemModel
                    {
                        Tier = tier,
                        Topic = topic,
                        Symbol = symbol,
                        Name = name,
                        Heading = string.Equals(name, symbol, StringComparison.OrdinalIgnoreCase) ? symbol : $"{name}, {symbol}",
                        Relation = stock == null ? null
                            : stock.Owned ? $"you hold it, {Share(stock.Weight)} of your portfolio" : "on your watch list",
                        Owned = stock?.Owned == true,
                        Lines = ordered,
                        Links = StockLinks(symbol, ordered, facts),
                        Then = stock == null ? null : new StockThenModel(stock.Price, facts.Investments.Market.SessionDate, stock.DayChangePercent,
                            stock.Shares, stock.Worth, stock.Owned ? stock.Weight : null),
                        Headlines = context.Rules.Has(BriefingSections.Headlines) && !context.Rules.IsMuted(BriefingSections.Headlines, symbol)
                            ? Headlines(facts.News, symbol, ordered) : [],
                    });
                }
                else if (topic == BriefingTopics.Economy)
                {
                    items.Add(new BriefingItemModel
                    {
                        Tier = tier,
                        Topic = topic,
                        Heading = "Economy",
                        Lines = ordered,
                        Links = [new BriefingLinkModel("The calendar", "/markets/calendar")],
                    });
                }
                else if (topic == BriefingTopics.Congress)
                {
                    var tickers = facts.CongressTrades.Where(t => ordered.SelectMany(l => l.Keys).Contains($"congress:{t.Id}"))
                        .GroupBy(t => t.Ticker).Select(g => new TickerCountModel(g.Key, g.Sum(t => Math.Max(1, t.Count))))
                        .OrderByDescending(t => t.Trades).ThenBy(t => t.Ticker, StringComparer.Ordinal).ToList();
                    items.Add(new BriefingItemModel
                    {
                        Tier = tier,
                        Topic = topic,
                        Heading = "Congress",
                        Lines = ordered,
                        Links = [new BriefingLinkModel("Congress trades", "/markets/congress")],
                        Tickers = tickers,
                    });
                }
            }
            var numbered = items
                .OrderBy(i => i.Tier)
                .ThenBy(i => Array.IndexOf(TopicOrder, i.Topic))
                .ThenByDescending(i => i.Owned)
                .ThenByDescending(i => i.Symbol == null ? 0 : stocks.GetValueOrDefault(i.Symbol)?.Weight ?? 0)
                .ThenBy(i => i.Symbol, StringComparer.Ordinal)
                .Select((item, index) => item with { Number = index + 1 })
                .ToList();
            return numbered;
        }

        private static List<BriefingLinkModel> StockLinks(string symbol, List<BriefingLineModel> lines, BriefingFacts facts)
        {
            var links = new List<BriefingLinkModel>();
            foreach (var line in lines.Where(l => l.Kind == BriefingEventKinds.Filing))
            {
                var filing = facts.Filings?.Items.FirstOrDefault(f => line.Key == $"8k:{BriefingEvents.Accession(f.Filing.Url)}");
                if (filing != null && links.All(l => l.Href != filing.Filing.Url)) links.Add(new BriefingLinkModel("The 8-K on sec.gov", filing.Filing.Url));
            }
            foreach (var vote in facts.LobbyingVotes.Where(v => lines.Any(l => l.Key == BriefingEvents.LobbyingKey(v))))
            {
                if (vote.ReportUrl is { Length: > 0 } report && links.All(l => l.Href != report)) links.Add(new BriefingLinkModel("The lobbying report on LDA.gov", report));
                if (vote.VoteUrl is { Length: > 0 } record && links.All(l => l.Href != record)) links.Add(new BriefingLinkModel("The vote's record", record));
            }
            foreach (var line in lines.Where(l => l.Kind == BriefingEventKinds.InsiderSale))
            {
                if (BriefingEvents.SaleUrl(facts, symbol, line.Key) is { Length: > 0 } url && links.All(l => l.Href != url))
                {
                    links.Add(new BriefingLinkModel("The Form 4 on sec.gov", url));
                }
            }
            links.Add(new BriefingLinkModel($"{symbol}'s page", $"/markets/stocks/{Uri.EscapeDataString(symbol)}"));
            return links;
        }

        /// <summary>Headlines about the stock published the same New York day as one of its lines, the hidden ones left out</summary>
        private static List<HeadlineModel> Headlines(NewsModel? news, string symbol, List<BriefingLineModel> lines)
        {
            if (news == null) return [];
            var days = lines.Select(l => l.Date).ToHashSet();
            return [.. news.Items
                .Where(n => !n.Hidden && n.Symbols.Contains(symbol) && days.Contains(MarketTime.NewYorkDate(n.At)))
                .OrderByDescending(n => n.At)
                .Take(HeadlinesPerItem)
                .Select(n => new HeadlineModel(n.Headline, n.Source, n.At, n.Url))];
        }

        // ---- The lines around the items

        private static string? PricesLine(BriefingFacts facts)
        {
            var investments = facts.Investments;
            if (investments.Holdings.Count == 0 && investments.Watch.Count == 0) return null;
            if (investments.Market.IsOpen)
            {
                return investments.PricesAsOf is DateTimeOffset at ? $"Prices are as of {Time(TimeOnly.FromDateTime(MarketTime.ToNewYork(at)))} ET." : null;
            }
            var day = investments.Market.SessionDate;
            return day == facts.Today ? "Prices are today's close."
                : day >= facts.Today.AddDays(-6) ? $"Prices are {Weekday(day)}'s close."
                : $"Prices are from {Short(day, facts.Today)}.";
        }

        private static List<string> Notes(BriefingFacts facts, ComposeContext context)
        {
            var notes = new List<string>();
            var today = context.Today;
            if (MarketCalendar.ClosesEarlyOn(today) != null)
            {
                notes.Add($"The market closes at 1 PM ET today ({MarketCalendar.EarlyCloses[today]}).");
            }
            // A closing nobody planned for: the provider says closed on a day the calendar says open
            if (facts.Investments.Market.Holiday is string holiday && MarketCalendar.IsMarketDay(today) && facts.Investments.Market.Known)
            {
                notes.Add($"Finnhub says the market is closed today ({holiday}).");
            }
            if (facts.Investments.Market.IsOpen && context.Rules.Has(BriefingSections.Moves))
            {
                notes.Add("The market is open: price moves are told after the close.");
            }
            return notes;
        }

        private static (string Title, List<ComingModel> Items) Coming(BriefingFacts facts, ComposeContext context)
        {
            var today = context.Today;
            var week = context.FirstOfWeek;
            var until = week ? BriefingSchedule.WeekStart(today).AddDays(4) : today.AddDays(ComingUpDays);
            var stocks = BriefingEvents.Stocks(facts.Investments);
            var coming = new List<(DateOnly Date, int Order, string Text)>();
            bool InRange(DateOnly d) => d >= today && d <= until;

            for (var day = today; day <= until; day = day.AddDays(1))
            {
                if (MarketCalendar.HolidayOn(day) is string holiday) coming.Add((day, 0, $"Market closed ({holiday})"));
                else if (MarketCalendar.EarlyCloses.TryGetValue(day, out var why)) coming.Add((day, 0, $"Market closes at 1 PM ET ({why})"));
            }
            if (context.Rules.Has(BriefingSections.Economy))
            {
                foreach (var report in facts.Economy?.Coming ?? [])
                {
                    if (report.Date is not DateOnly d || !InRange(d)) continue;
                    if (d == today && report.Key != EconomyReports.Fed && context.BuiltAt >= BriefingSchedule.At(d, BriefingEvents.ReportTime)) continue;
                    var time = report.Key == EconomyReports.Fed ? "2:00 PM ET" : "8:30 AM ET";
                    coming.Add((d, 1, $"{report.Name}, {time}"));
                }
            }
            if (context.Rules.Has(BriefingSections.Earnings))
            {
                foreach (var report in facts.Earnings?.Upcoming ?? [])
                {
                    if (!InRange(report.Date) || !stocks.ContainsKey(report.Symbol)) continue;
                    var hour = Hour(report.Hour);
                    var who = report.Owned ? $"{report.Name} ({report.Symbol})" : $"{report.Name} ({report.Symbol}, watch list)";
                    coming.Add((report.Date, 2, $"{who} reports{(hour == null ? "" : $" {hour}")}"));
                }
            }
            if (context.Rules.Has(BriefingSections.Dividends))
            {
                foreach (var d in facts.Dividends)
                {
                    if (!InRange(d.ExDividendDate) || d.ExDividendDate == today || stocks.GetValueOrDefault(d.Symbol)?.Owned != true) continue;
                    coming.Add((d.ExDividendDate, 3, $"{d.Symbol} goes ex-dividend ({PerShare(d.CashAmount)} a share)"));
                }
            }
            var most = week ? ThisWeekMost : ComingUpMost;
            return (week ? "This week" : "Coming up",
                [.. coming.OrderBy(c => c.Date).ThenBy(c => c.Order).ThenBy(c => c.Text, StringComparer.Ordinal).Take(most).Select(c => new ComingModel(c.Date, c.Text))]);
        }

        /// <summary>What wasn't checked, by source and time: never said as "nothing found"</summary>
        private static List<string> NotChecked(BriefingFacts facts, BriefingRules rules)
        {
            var at = $"{Time(TimeOnly.FromDateTime(MarketTime.ToNewYork(facts.GatheredAt)))} ET";
            var lines = new List<string>();
            if (facts.Investments.ProviderDown)
            {
                lines.Add(facts.Investments.PricesAsOf is DateTimeOffset prices
                    ? $"prices (Finnhub didn't answer at {at}; these are from {Short(MarketTime.NewYorkDate(prices), facts.Today)})"
                    : $"prices (Finnhub didn't answer at {at})");
            }
            else if (facts.Investments.Pending.Contains(PendingParts.Quotes))
            {
                lines.Add("some prices (still waiting for Finnhub)");
            }
            if (rules.Has(BriefingSections.Filings) && facts.Filings is { } filings)
            {
                if (filings.ProviderDown) lines.Add($"SEC filings (SEC EDGAR didn't answer at {at})");
                else if (filings.Pending) lines.Add("SEC filings for some stocks (still waiting for SEC EDGAR)");
            }
            if (rules.Has(BriefingSections.Earnings) && facts.Earnings?.Pending == true)
            {
                lines.Add("earnings dates for some stocks (still waiting for Finnhub)");
            }
            if (rules.Has(BriefingSections.Insiders))
            {
                if (facts.InsidersProviderFailed) lines.Add($"insider trades (Finnhub didn't answer at {at})");
                else if (facts.InsidersNotChecked.Count > 0) lines.Add($"insider trades for {Plural(facts.InsidersNotChecked.Count, "stock", "stocks")} (still waiting for Finnhub)");
            }
            if (rules.Has(BriefingSections.Economy) && facts.Economy is { } economy)
            {
                if (economy.ProviderDown) lines.Add($"the economy (FRED didn't answer at {at})");
                else if (economy.Stale && economy.SavedAt is DateTimeOffset saved) lines.Add($"the economy (FRED didn't answer; the figures are from {Short(MarketTime.NewYorkDate(saved), facts.Today)})");
            }
            if (rules.Has(BriefingSections.Congress) && facts.CongressLicensed)
            {
                if (facts.CongressAsOf is not DateTimeOffset read) lines.Add("Congress trades (the first read is still under way)");
                else if (read < facts.GatheredAt.AddDays(-2)) lines.Add($"Congress trades (last read {Short(MarketTime.NewYorkDate(read), facts.Today)})");
            }
            if (rules.Has(BriefingSections.Headlines) && facts.News is { } news && (news.ProviderDown || news.Pending))
            {
                lines.Add(news.ProviderDown ? $"news headlines (Finnhub didn't answer at {at})" : "news headlines for some stocks (still waiting for Finnhub)");
            }
            return lines;
        }

        /// <summary>
        /// "As if you held them all week": today's shares at last week's first and last closes, the three that moved the
        /// whole portfolio most, in percentage points
        /// </summary>
        private static List<string> LastWeek(LastWeekFacts? week, DateOnly today)
        {
            if (week?.StartWorth is not decimal start || start <= 0) return [];
            var moved = week.Moves
                .Select(m => (Move: m, Points: m.Shares * (m.EndClose - m.StartClose) / start * 100m))
                .Where(m => decimal.Round(m.Points, 1, MidpointRounding.AwayFromZero) != 0)
                .OrderByDescending(m => Math.Abs(m.Points)).ThenBy(m => m.Move.Symbol, StringComparer.Ordinal)
                .Take(LastWeekMost)
                .ToList();
            if (moved.Count == 0) return [];
            var lines = new List<string>
            {
                $"The holdings that moved your portfolio most from {Day(week.From, today)} to {Day(week.To, today)}, as if you held today's shares all week:",
            };
            foreach (var (move, points) in moved)
            {
                var size = $"{Points(points)} percentage {(decimal.Round(Math.Abs(points), 1, MidpointRounding.AwayFromZero) == 1.0m ? "point" : "points")}";
                var change = move.ChangePercent is decimal c ? $"; it {RoseFell(c)}" : "";
                lines.Add($"{move.Name} ({move.Symbol}) {(points >= 0 ? $"added {size} to" : $"took {size} off")} the portfolio{change}.");
            }
            return lines;
        }

        private static List<string> Sources(List<BriefingItemModel> items, bool closes)
        {
            var text = string.Join(" ", items.SelectMany(i => i.Lines).Select(l => l.Source));
            var sources = new List<string>();
            if (text.Contains("SEC", StringComparison.Ordinal)) sources.Add("SEC EDGAR");
            if (text.Contains("Finnhub", StringComparison.Ordinal) || items.Any(i => i.Then != null)) sources.Add("Finnhub");
            if (text.Contains("Massive", StringComparison.Ordinal) || closes) sources.Add("Massive");
            if (text.Contains("FRED", StringComparison.Ordinal)) sources.Add("FRED");
            if (text.Contains("Bargo", StringComparison.Ordinal)) sources.Add("Bargo");
            return sources;
        }

        // ---- Subject and preview: templates, never a stock's name

        public static string Subject(DateOnly today, int updates) => $"Market briefing · {SubjectDay(today)} · {Plural(updates, "update", "updates")}";

        private static string SubjectDay(DateOnly today) => today.ToString("ddd, MMM d", System.Globalization.CultureInfo.GetCultureInfo("en-US"));

        public static string Preview(IReadOnlyList<BriefingLineModel> lines, DateOnly today)
        {
            var phrases = new List<string>();
            foreach (var group in lines.GroupBy(PhraseKind))
            {
                var phrase = Phrase(group.Key, group.ToList(), today);
                if (phrase != null && !phrases.Contains(phrase)) phrases.Add(phrase);
            }
            if (phrases.Count == 0) return "What's new in your stocks.";
            var shown = phrases.Take(4).ToList();
            if (phrases.Count > 4) shown.Add("more");
            return Capital(And(shown, serial: true)) + ".";
        }

        private static string PhraseKind(BriefingLineModel line) => line.Kind switch
        {
            BriefingEventKinds.NewHigh or BriefingEventKinds.NewLow => "52w",
            BriefingEventKinds.OverLimit or BriefingEventKinds.BackUnderLimit => "limit",
            BriefingEventKinds.EconomyOut or BriefingEventKinds.EconomySoon => $"{line.Kind}:{line.Key[..line.Key.IndexOf(':')]}",
            _ => line.Kind,
        };

        private static string? Phrase(string kind, List<BriefingLineModel> lines, DateOnly today)
        {
            var many = lines.Count > 1;
            string When(DateOnly d) => d == today.AddDays(1) ? "tomorrow" : Weekday(d);
            return kind switch
            {
                BriefingEventKinds.Filing => many ? "filings" : "a filing",
                BriefingEventKinds.EarningsResult => "earnings",
                BriefingEventKinds.EarningsSoon => "earnings coming up",
                BriefingEventKinds.BigMove => many ? "big moves" : "a big move",
                "52w" => many ? "new 52-week highs or lows" : lines[0].Kind == BriefingEventKinds.NewHigh ? "a new 52-week high" : "a new 52-week low",
                BriefingEventKinds.InsiderBuy => many ? "insider purchases" : "an insider purchase",
                BriefingEventKinds.InsidersSeveral => "several insiders buying",
                BriefingEventKinds.DividendSpecial => "a special dividend",
                BriefingEventKinds.DividendChanged => "a dividend change",
                BriefingEventKinds.DividendDeclared => many ? "dividends" : "a dividend",
                BriefingEventKinds.ExDividendSoon => "an ex-dividend date",
                BriefingEventKinds.CongressTrades => "Congress trades",
                "limit" => "a portfolio limit",
                "economy-out:cpi" => "CPI",
                "economy-out:jobs" => "the jobs report",
                "economy-out:fed" => "the Fed's decision",
                "economy-soon:cpi-soon" => $"CPI {When(lines[0].Date)}",
                "economy-soon:jobs-soon" => $"the jobs report {When(lines[0].Date)}",
                "economy-soon:fed-soon" => $"the Fed {When(lines[0].Date)}",
                _ => null,
            };
        }
    }
}
