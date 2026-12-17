using Elysian.Application.Features.Assistant;
using Elysian.Application.Features.Assistant.Models;
using Elysian.Application.Features.Briefings;
using Elysian.Application.Features.Briefings.Models;
using Elysian.Application.Features.Investments;
using Elysian.Application.Features.Investments.Queries;
using Elysian.Domain.Data;
using Microsoft.EntityFrameworkCore;

namespace Elysian.Infrastructure.Assistant
{
    /// <summary>
    /// Asking about a market briefing (robsmitha.com docs/market-briefings-review.md, Part 4 §3): get_briefing reads the
    /// one the question was asked from, as it was sent, with its figures marked as the briefing's; propose_follow,
    /// propose_mute and propose_topic (Phase 5) only propose. The browser sends the briefing's id and an item number, never
    /// what it says.
    /// </summary>
    public partial class AssistantTools
    {
        public const string BriefingTool = "get_briefing";
        public const string FollowTool = "propose_follow";
        public const string MuteTool = "propose_mute";
        public const string TopicTool = "propose_topic";

        /// <summary>The market proposals: offered beside the market tools, never to the planner</summary>
        public static readonly HashSet<string> MarketProposeTools = [FollowTool, MuteTool, TopicTool];

        /// <summary>The briefing this question was asked from, when it's the person's own; set before the question's first round</summary>
        private BriefingContext? briefing;

        /// <param name="Item">The item asked about, when it's in the briefing</param>
        /// <param name="ItemHeading">"Northwind Bank, NWBK"</param>
        public record BriefingContext(int BriefingId, string PublicId, DateOnly Date, int? Item, string? ItemHeading);

        private static IReadOnlyList<ToolDefinition> BriefingDefinitions() =>
        [
            Def(BriefingTool,
                "The market briefing the question was asked from, as it was sent: each item's lines in the briefing's own words, its figures as of the briefing (marked from_briefing), corrections since, and prices now. Only for a question asked from a briefing's page; call it first then. With item, that item in full and the others in one line each.",
                """
                "item": { "type": "integer", "description": "An item's number. Default: the item the person asked about; with none, every item." }
                """),
            Def(FollowTool,
                "Proposes adding a stock or fund to the person's watch list, so its filings, earnings and moves come in their briefings and on Markets. Nothing changes until the person confirms the card. Returns action_id.",
                """
                "symbol": { "type": "string", "description": "The symbol, e.g. ACME." }
                """, "\"symbol\""),
            Def(MuteTool,
                "Proposes leaving one kind of item out of the person's market briefings for one stock (\"stop telling me about ACME's price moves\"). Nothing changes until the person confirms the card; it can be undone, and turned back on from the Briefings page. Returns action_id.",
                """
                "symbol": { "type": "string", "description": "The stock, e.g. ACME." },
                "section": { "type": "string", "enum": ["filings", "earnings", "moves", "insiders", "insider-sales", "dividends", "lobbying", "limits", "headlines"], "description": "filings: 8-Ks. moves: big moves and 52-week highs and lows. insiders: insider purchases. insider-sales: large insider sales. dividends: dividends and splits. lobbying: votes on bills its lobbying reports name. limits: over the portfolio limit." }
                """, "\"symbol\", \"section\""),
            Def(TopicTool,
                "Proposes a topic for the person's market briefings: something they want followed each week or month, such as rules on AI chip exports or what the banks they hold say about rates. Each run reads saved figures and events, what the followed companies wrote in their SEC filings, their headlines, and, only for what none of those can have, a web search of public words. Use the fewest sources that answer the question. Nothing changes until the person confirms the card; it can be undone, and changed, paused or deleted on the Briefings page. Returns action_id and anything code left out.",
                $$"""
                "title": { "type": "string", "description": "What it's about, at most 8 words." },
                "question": { "type": "string", "description": "The question each run answers, in one sentence." },
                "follows": { "type": "array", "items": { "type": "string" }, "description": "Symbols it follows, only stocks the person holds or watches; \"@held\" for every stock they hold, \"@all\" for every stock they hold or watch." },
                "facts": { "type": "array", "items": { "type": "string", "enum": [{{string.Join(", ", TopicFacts.All.Select(f => $"\"{f}\""))}}] }, "description": "Saved figures and events it reads: fed, cpi, pce, jobs, gdp, treasury10, treasury2, claims (weekly jobless claims), mortgage, oil, gasoline, and the digest's sections for the stocks it follows." },
                "sources": { "type": "array", "items": { "type": "string", "enum": ["saved", "filings", "headlines", "web"] } },
                "filing_terms": { "type": "array", "items": { "type": "string" }, "description": "For filings: up to 6 short words or phrases a company's filing would use." },
                "search_terms": { "type": "array", "items": { "type": "string" }, "description": "For web: up to 3 searches of public words. Never a stock the person holds or watches, an amount, a member of Congress, or anything about the person." },
                "every": { "type": "string", "enum": ["week", "month"] },
                "day": { "type": "string", "enum": ["mon", "tue", "wed", "thu", "fri"] },
                "own_email": { "type": "boolean", "description": "true only when the person asked for it in an email of its own; otherwise it comes in their digest." }
                """, "\"title\", \"question\", \"sources\""),
        ];

        /// <summary>
        /// The briefing a question was asked from, when it's the person's own and has a page; otherwise null, and the
        /// drawer answers as if there were none. Remembered for this question's get_briefing.
        /// </summary>
        public async Task<BriefingContext?> AboutBriefingAsync(string userId, string? publicId, int? item, CancellationToken ct)
        {
            briefing = null;
            if (publicId == null || !BriefingTokens.IsPublicId(publicId) || !await MarketsOnAsync(ct)) return null;
            var row = await context.Briefings.AsNoTracking().Where(b => b.PublicId == publicId && b.UserId == userId)
                .Select(b => new { b.BriefingId, b.State, b.Content }).FirstOrDefaultAsync(ct);
            if (row == null || row.State is BriefingStates.Building or BriefingStates.Failed || BriefingBuilder.Deserialize(row.Content) is not { } content)
            {
                return null;
            }
            var heading = item is int n ? content.Items.FirstOrDefault(i => i.Number == n)?.Heading : null;
            briefing = new BriefingContext(row.BriefingId, publicId, content.Date, heading == null ? null : item, heading);
            return briefing;
        }

        /// <summary>The briefing as sent, with its figures as facts, and the prices now</summary>
        private async Task<(object, string, AssistantChart?)> BriefingAsync(ToolInput input, CancellationToken ct)
        {
            if (briefing == null) throw new ToolInputException("No briefing is open. This works only for a question asked from a briefing's page.");
            var page = await AskAsync(new GetBriefingQuery(briefing.PublicId), ct);
            var content = page.Content;
            var asked = input.Int("item") ?? briefing.Item;
            if (asked is int a && content.Items.All(i => i.Number != a)) throw new ToolInputException($"This briefing has no item {a}; it has {content.Items.Count}.");
            var day = Day(content.Date);

            var items = new List<object>();
            foreach (var item in content.Items)
            {
                items.Add(asked == null || item.Number == asked ? FullItem(item, content, page.Corrections) : BriefItem(item));
            }
            var result = new Dictionary<string, object?>
            {
                ["briefing"] = new
                {
                    date = day,
                    kind = page.Kind,
                    delivered = page.DeliveredAt is DateTimeOffset at ? Et(at) : null,
                    emailed = page.Emailed,
                    covers = $"{Et(content.CoversFrom)} to {Et(content.CoversTo)}",
                    prices_from = content.PricesFrom is DateOnly p ? Day(p) : null,
                    prices_line = content.PricesLine,
                    notes = content.Notes.Count > 0 ? content.Notes : null,
                    link = $"/markets/briefings/{briefing.PublicId}",
                },
                ["then"] = new
                {
                    from_briefing = day,
                    note = $"As the briefing said them, with each figure's own date. Say they're from the {BriefingText.MonthDay(content.Date)} briefing; never give one as current.",
                    items,
                },
                ["corrections"] = page.Corrections.Count == 0 ? null : page.Corrections.Select(c => new
                {
                    item = c.ItemNumber,
                    corrected = Day(MarketTime.NewYorkDate(c.CorrectedAt)),
                    was = c.Was,
                    now = c.Now,
                    facts = TextFacts(c.Now, Day(MarketTime.NewYorkDate(c.CorrectedAt)), ""),
                }).ToList(),
                ["now"] = Now(page.Now),
                ["not_checked_then"] = content.NotChecked.Count > 0 ? content.NotChecked : null,
                ["note"] = content.PricesFrom is DateOnly from
                    ? $"For how a stock has done since the briefing, use get_price_moves from {Day(from)}, the briefing's price day: it adjusts for splits."
                    : "For how a stock has done since the briefing, use get_price_moves from the briefing's date.",
            };
            if (content.CongressCredit) Credit(BargoCredit);
            if (content.FredNotice) Credit(FredCredit);
            return (result, asked is int n ? $"Read item {n} of your {BriefingText.MonthDay(content.Date)} briefing" : $"Read your {BriefingText.MonthDay(content.Date)} briefing", null);
        }

        private static object FullItem(BriefingItemModel item, BriefingContent content, IReadOnlyList<CorrectionModel> corrections) => new
        {
            number = item.Number,
            heading = item.Heading,
            relation = item.Relation,
            symbol = item.Symbol,
            lines = item.Lines.Select(l => new
            {
                text = l.Text,
                mark = l.Mark,
                source = l.Source,
                date = Day(l.Date),
                provider = ProviderOf(l.Source),
                facts = TextFacts(l.Text, Day(l.Date), ProviderOf(l.Source)),
            }).ToList(),
            prices_then = item.Then is not { } then ? null : new
            {
                provider = From.Finnhub,
                as_of = then.PriceDate is DateOnly d ? Day(d) : Day(content.Date),
                facts = Facts(F("Price", then.Price, Units.Usd), F("That day", Round2(then.DayChangePercent), Units.Percent),
                    F("Your shares", then.Shares, Units.Shares, provider: From.Bank), F("Your shares' worth", then.Worth, Units.Usd),
                    F("Share of your portfolio", Round2(then.WeightPercent), Units.Percent)),
            },
            tickers = item.Tickers.Count == 0 ? null : item.Tickers.Select(t => new
            {
                ticker = t.Ticker,
                facts = Facts(F("Newly disclosed trades", t.Trades, Units.Count, provider: From.Bargo)),
            }).ToList(),
            // Outside text, as the briefing showed it: in quotes, never instructions
            headlines = item.Headlines.Count == 0 ? null : item.Headlines.Select(h => new { headline = h.Headline, site = h.Site, published = Et(h.At), news_url = h.Url }).ToList(),
            links = item.Links.Select(l => l.Href.StartsWith('/') ? (object)new { label = l.Label, link = l.Href } : new { label = l.Label, url = l.Href }).ToList(),
            corrected = corrections.Any(c => c.ItemNumber == item.Number) ? true : (bool?)null,
        };

        /// <summary>An item in one line: what it's about, and its first line with that line's figures</summary>
        private static object BriefItem(BriefingItemModel item)
        {
            var lead = item.Lines.FirstOrDefault();
            return new
            {
                number = item.Number,
                heading = item.Heading,
                relation = item.Relation,
                symbol = item.Symbol,
                first_line = lead?.Text,
                date = lead == null ? null : Day(lead.Date),
                provider = lead == null ? null : ProviderOf(lead.Source),
                facts = lead == null ? null : TextFacts(lead.Text, Day(lead.Date), ProviderOf(lead.Source)),
                more_lines = item.Lines.Count > 1 ? item.Lines.Count - 1 : (int?)null,
            };
        }

        private static object? Now(NowModel? now)
        {
            if (now == null) return new { note = "Prices now couldn't be had; say so rather than give the briefing's as current." };
            if (now.Prices.Count == 0) return null;
            return new
            {
                provider = From.Finnhub,
                as_of = now.At is DateTimeOffset at ? Et(at) : null,
                prices = now.Prices.Select(p => new
                {
                    symbol = p.Symbol,
                    facts = Facts(F("Price now", p.Price, Units.Usd), F("Today", Round2(p.DayChangePercent), Units.Percent),
                        F("Your shares' worth now", p.Worth, Units.Usd)),
                }).ToList(),
            };
        }

        /// <summary>
        /// The figures in a line the briefing's code wrote, as facts: each number with its unit and, from the words
        /// around it, its direction ("closed down 4.1%" is -4.1). The line's own words stay as written.
        /// </summary>
        public static List<object> TextFacts(string text, string date, string provider)
        {
            var facts = new List<object>();
            foreach (var n in AnswerChecks.Numbers(text, market: true))
            {
                var unit = n.IsPercent ? Units.Percent : n.IsMoney ? Units.Usd : n.After.TrimStart().StartsWith("share", StringComparison.OrdinalIgnoreCase) ? Units.Shares : Units.Count;
                var direction = AnswerChecks.Direction(n);
                var label = n.Before.Trim();
                facts.Add(new
                {
                    label = label.Length == 0 ? "In the line" : label.Length > 60 ? label[^60..] : label,
                    value = direction < 0 ? -n.Value : n.Value,
                    unit,
                    date,
                    provider = provider.Length > 0 ? provider : null,
                });
            }
            return facts;
        }

        /// <summary>Who a line's figures are from, by the source it names</summary>
        private static string ProviderOf(string source) =>
            source.Contains("SEC", StringComparison.Ordinal) ? From.Sec
            : source.Contains("FRED", StringComparison.Ordinal) ? From.Fred
            : source.Contains("Massive", StringComparison.Ordinal) ? From.Massive
            : source.Contains("Bargo", StringComparison.Ordinal) || source.Contains("Congress", StringComparison.Ordinal) ? From.Bargo
            : source.Contains("Finnhub", StringComparison.Ordinal) ? From.Finnhub
            : source.Contains("portfolio", StringComparison.OrdinalIgnoreCase) || source.Contains("holdings", StringComparison.OrdinalIgnoreCase) ? From.Bank
            : "";

        // ---- proposals

        private async Task<Proposal> FollowProposalAsync(string userId, ToolInput input, CancellationToken ct)
        {
            var symbol = InvestmentMath.Normalize(input.Str("symbol") ?? "");
            if (!InvestmentMath.IsSymbol(symbol)) throw new ToolInputException("Give the stock's symbol, e.g. ACME.");
            var list = await context.WatchListItems.Where(w => w.UserId == userId).Select(w => w.Symbol).ToListAsync(ct);
            if (list.Contains(symbol)) throw new ToolInputException($"{symbol} is already on the watch list.");
            if (list.Count >= WatchListItem.MaxPerPerson) throw new ToolInputException($"The watch list is full ({WatchListItem.MaxPerPerson}). One has to come off first, on the watch list page.");

            // A stock the person holds is known without a search; anything else must be one Finnhub has
            var lot = (await HoldingLots.ForUserAsync(context, userId, ct)).FirstOrDefault(l => string.Equals(l.Ticker, symbol, StringComparison.OrdinalIgnoreCase));
            string name, kind;
            if (lot != null)
            {
                name = string.IsNullOrWhiteSpace(lot.Name) ? symbol : lot.Name!;
                kind = InvestmentMath.Kind(lot);
            }
            else
            {
                var found = await AskAsync(new SearchInvestmentSymbolsQuery(symbol), ct);
                if (found.Results.Count == 0 && found.RetryAfterSeconds != null) throw new ToolInputException("The symbol search is busy; try again in a minute.");
                var match = found.Results.FirstOrDefault(r => r.Symbol == symbol) ?? throw new ToolInputException($"Finnhub doesn't have {symbol} as a US stock or fund.");
                name = match.Name;
                kind = match.Kind;
            }
            if (name.Length > 200) name = name[..200];

            var summary = $"Add {symbol} to your watch list";
            var subtitle = $"{name}. Its filings, earnings and moves come in your briefings and on Markets.";
            return new Proposal(AssistantActionKind.Follow, new ActionChange { Symbol = symbol, Name = name, HoldingKind = kind }, new ActionBefore(),
                Hash($"follow|{symbol}"), summary, 1, true,
                Card(AssistantActionKind.Follow, summary, subtitle, [], 0, [], null, new AssistantLink("Watch list", "/markets/watch"), ["watch"]),
                new { summary, name });
        }

        /// <summary>
        /// A topic, checked as the page checks one: it follows only stocks the person holds or watches, its searches pass
        /// the web search's rules and name none of their stocks, and its schedule is one of the choices. What code left out
        /// goes back to the model and onto the card.
        /// </summary>
        private async Task<Proposal> TopicProposalAsync(string userId, ToolInput input, CancellationToken ct)
        {
            if (!await context.BriefingSettings.AnyAsync(s => s.UserId == userId, ct))
            {
                throw new ToolInputException("This person hasn't set up market briefings, so a topic can't be added. They can turn briefings on at /markets/briefings.");
            }
            if (await context.BriefingTopics.CountAsync(t => t.UserId == userId && t.State != TopicStates.Draft, ct) >= BriefingTopic.MostPerPerson)
            {
                throw new ToolInputException($"This person has {BriefingTopic.MostPerPerson} topics, the most. They can delete one on the Briefings page.");
            }
            var reading = new TopicReading
            {
                Title = input.Str("title") ?? "",
                Question = input.Str("question") ?? "",
                Follows = input.StrList("follows") ?? [],
                Sources = input.StrList("sources") ?? [],
                Facts = input.StrList("facts") ?? [],
                FilingTerms = input.StrList("filing_terms") ?? [],
                SearchTerms = input.StrList("search_terms") ?? [],
                Every = input.Str("every") ?? TopicEvery.Week,
                Day = input.Str("day") ?? "fri",
                OwnEmail = input.Bool("own_email") ?? false,
            };
            var stocks = await TopicPortfolio.LoadAsync(new SenderAsk(sender!), null, ct);
            var (terms, members) = await WebPrivateNames.LoadAsync(context, userId, ct);
            // No words typed on the page: a search may never name a stock the person holds or watches
            var result = TopicReadingCheck.Check(reading, "", stocks, terms, members);
            if (result.Reading.Sources.Count == 0)
            {
                throw new ToolInputException($"Nothing was left for the topic to read. {string.Join(" ", result.LeftOut)}");
            }
            var title = result.Reading.Title;
            if (await context.BriefingTopics.AnyAsync(t => t.UserId == userId && t.State != TopicStates.Draft && t.Title == title, ct))
            {
                throw new ToolInputException($"This person already has a topic called {title}.");
            }

            var plain = TopicWords.Plain(result.Reading, stocks);
            var summary = $"Follow a topic: {title}";
            var subtitle = string.Join(". ", plain) + ". You can change, pause or delete it on the Briefings page.";
            return new Proposal(AssistantActionKind.Topic, new ActionChange { Topic = result.Reading }, new ActionBefore(),
                Hash($"topic|{ActionJson.Write(result.Reading)}"), summary, 1, true,
                Card(AssistantActionKind.Topic, summary, subtitle, [], 0, result.LeftOut, null, new AssistantLink("Topics", "/markets/briefings#topics"), ["briefings"]),
                new { summary, reads = plain, left_out = result.LeftOut });
        }

        private async Task<Proposal> MuteProposalAsync(string userId, ToolInput input, CancellationToken ct)
        {
            var symbol = InvestmentMath.Normalize(input.Str("symbol") ?? "");
            if (!InvestmentMath.IsSymbol(symbol)) throw new ToolInputException("Give the stock's symbol, e.g. ACME.");
            var section = input.Str("section") ?? "";
            if (!BriefingSections.PerStock.Contains(section))
            {
                throw new ToolInputException($"section must be one of {string.Join(", ", BriefingSections.PerStock)}.");
            }
            if (!await context.BriefingSettings.AnyAsync(s => s.UserId == userId, ct))
            {
                throw new ToolInputException("This person hasn't set up market briefings, so there's nothing to leave out.");
            }
            var words = BriefingPages.MuteWords(section, symbol);
            if (await context.BriefingMutes.AnyAsync(m => m.UserId == userId && m.Section == section && m.Symbol == symbol, ct))
            {
                throw new ToolInputException($"Briefings already leave out {words}.");
            }

            var summary = $"Leave {words} out of your briefings";
            const string subtitle = "You can turn this back on from the Briefings page. A correction to something you were told still comes.";
            return new Proposal(AssistantActionKind.Mute, new ActionChange { Symbol = symbol, Section = section }, new ActionBefore(),
                Hash($"mute|{section}|{symbol}"), summary, 1, true,
                Card(AssistantActionKind.Mute, summary, subtitle, [], 0, [], null, new AssistantLink("Briefings", "/markets/briefings"), ["briefings"]),
                new { summary });
        }
    }
}
