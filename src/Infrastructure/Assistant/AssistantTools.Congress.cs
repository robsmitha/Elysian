using System.Globalization;
using Elysian.Application.Features.Assistant.Models;
using Elysian.Application.Features.CongressTrades.Models;
using Elysian.Application.Features.CongressTrades.Queries;
using Elysian.Application.Features.Investments;
using Elysian.Application.Features.Investments.Queries;

namespace Elysian.Infrastructure.Assistant
{
    /// <summary>
    /// get_congress (robsmitha.com docs/markets-assistant-review.md, Phase 2): members' reported trades, through the
    /// same queries the Congress pages send, so budget.read, the investments module and the trade licence are all
    /// checked. Facts and dates only: each amount is the range as reported, sent as its two ends; a link carries its
    /// basis; "not checked" and "nothing found" stay apart; and nothing orders members. At most 25 trades a call, the
    /// ones the question asks for. The only assistant code that reads members' trades (a test holds it to that).
    /// </summary>
    public partial class AssistantTools
    {
        public const string CongressTool = "get_congress";

        /// <summary>Bargo's terms ask for this, clickable, wherever its data shows</summary>
        public static readonly AssistantCredit BargoCredit = new("bargo", "Data via Bargo", "https://www.bargo.ai");

        /// <summary>LDA.gov's terms ask for the retrieval date and this statement, word for word</summary>
        public const string LdaStatement = "Senate Office of Public Records cannot vouch for the data or analyses derived from these data after the data have been retrieved from LDA.gov.";

        private const int MaxTrades = 25;
        private const int MaxCommittees = 15;
        private const int MaxLatestVotes = 5;
        private const int MaxCongressUpdates = 10;
        private const int CongressDays = 90;

        private static ToolDefinition CongressDefinition() =>
            Def(CongressTool,
                "Stock trades members of Congress reported (from Bargo; about the last 3 months are saved), facts and dates only. mode mine: trades in stocks the person holds or watches, each with the company's next earnings release after it. trades: filter by ticker, member, chamber, type, committee (trades linked to it) and trade dates. member: one member's term, committees, trades and latest votes. counts: trades between dates by party, and how many were disclosed within 45 days. Amounts are reported ranges.",
                """
                "mode": { "type": "string", "enum": ["mine", "trades", "member", "counts"] },
                "ticker": { "type": "string" },
                "member": { "type": "string", "description": "A member's name or Bioguide id." },
                "chamber": { "type": "string", "enum": ["house", "senate"] },
                "type": { "type": "string", "enum": ["purchase", "sale"] },
                "committee": { "type": "string", "description": "Words of a committee's name, e.g. Armed Services." },
                "from": { "type": "string", "description": "First trade date, YYYY-MM-DD. Default: 90 days ago." },
                "to": { "type": "string", "description": "Last trade date, YYYY-MM-DD. Default: today." }
                """, "\"mode\"");

        private async Task<(object, string, AssistantChart?)> CongressAsync(DateOnly today, ToolInput input, CancellationToken ct)
        {
            if (!await CongressOnAsync(ct)) throw new ToolInputException($"There's no tool called {CongressTool}.");
            Credit(BargoCredit);
            return (input.Str("mode")?.Trim().ToLowerInvariant() ?? "trades") switch
            {
                "mine" => await CongressMineAsync(today, input, ct),
                "trades" => await CongressTradesAsync(today, input, ct),
                "member" => await CongressMemberAsync(input, ct),
                "counts" => await CongressCountsAsync(today, input, ct),
                _ => throw new ToolInputException("mode is mine, trades, member or counts."),
            };
        }

        // ---- trades in the person's stocks ----

        private async Task<(object, string, AssistantChart?)> CongressMineAsync(DateOnly today, ToolInput input, CancellationToken ct)
        {
            var (from, to) = CongressDates(today, input);
            var list = await AskAsync(new GetCongressTradesQuery(null, null, 1, From: from, To: to, Mine: true), ct);
            var trades = Flatten(list);

            // The first earnings release (an 8-K with item 2.02) each company filed on or after the trade date
            var filings = await AskAsync(new GetInvestmentFilingsQuery(), ct);
            var releases = filings.Items.Where(f => f.Filing.Items.Any(i => i.Code == "2.02"))
                .SelectMany(f => f.Symbols.Select(s => (Symbol: s.ToUpperInvariant(), f.Filing)))
                .ToList();
            var shown = trades.Take(MaxTrades).Select(t =>
            {
                var release = releases.Where(r => r.Symbol == t.Trade.Ticker && r.Filing.FiledOn >= t.Trade.TransactionDate)
                    .OrderBy(r => r.Filing.FiledOn).Select(r => r.Filing).FirstOrDefault();
                return new
                {
                    trade = TradeFacts(t.Member, t.Trade, list.AsOf.Lobbying),
                    earnings_release_after_trade = release == null ? null : new
                    {
                        provider = From.Sec,
                        date = Day(release.FiledOn),
                        url = release.Url,
                        facts = Facts(F("Days from the trade to the release", release.FiledOn.DayNumber - t.Trade.TransactionDate.DayNumber, Units.Days)),
                    },
                };
            }).ToList();

            var notes = CongressNotes(list.SavedFrom, list.AsOf.Trades, from);
            notes.Add("Earnings releases are 8-Ks with item 2.02 filed in the last 100 days; none listed doesn't mean none came.");
            if (filings.Pending) notes.Add("Some companies' filings couldn't be checked yet.");
            return (new
            {
                provider = From.Bargo,
                from = Day(from),
                to = Day(to ?? today),
                saved_trades_start = SavedStart(list.SavedFrom),
                trades = shown,
                more = trades.Count > MaxTrades || list.More ? true : (bool?)null,
                nothing_found = trades.Count == 0 ? "No trades by members in stocks the person holds or watches, in these dates." : null,
                notes,
                link = "/markets/congress",
            }, "Congress trades in your stocks", null);
        }

        // ---- trades by stock, member, committee or date ----

        private async Task<(object, string, AssistantChart?)> CongressTradesAsync(DateOnly today, ToolInput input, CancellationToken ct)
        {
            var (from, to) = CongressDates(today, input);
            var ticker = input.Str("ticker")?.Trim() is { Length: > 0 } t ? t.ToUpperInvariant() : null;
            var member = input.Str("member")?.Trim() is { Length: > 0 } m ? m : null;
            var committee = input.Str("committee")?.Trim() is { Length: > 0 } c ? c : null;
            var list = await AskAsync(new GetCongressTradesQuery(input.Str("chamber"), input.Str("type"), 1, ticker, member, from, to, null, false, committee), ct);
            var trades = Flatten(list);
            var complete = trades.Count <= MaxTrades && !list.More;
            var shown = trades.Take(MaxTrades).ToList();

            var notes = CongressNotes(list.SavedFrom, list.AsOf.Trades, from);
            if (!complete) notes.Add($"Only the newest {MaxTrades} are listed: narrow by ticker, member or dates for the rest.");
            if (committee != null) notes.Add("A committee link means the member sat on that committee, and it covers the company's industry, on the trade date. Seats are known from when the data began to be read.");
            return (new
            {
                provider = From.Bargo,
                from = Day(from),
                to = Day(to ?? today),
                saved_trades_start = SavedStart(list.SavedFrom),
                trades = shown.Select(x => TradeFacts(x.Member, x.Trade, list.AsOf.Lobbying)).ToList(),
                totals = complete ? Totals(shown.Select(x => x.Trade).ToList()) : null,
                more = complete ? (bool?)null : true,
                nothing_found = trades.Count == 0 ? "No saved trades match." : null,
                notes,
                link = "/markets/congress",
            }, ticker != null ? $"Congress trades in {ticker}" : "Congress trades", null);
        }

        // ---- one member ----

        private async Task<(object, string, AssistantChart?)> CongressMemberAsync(ToolInput input, CancellationToken ct)
        {
            var who = input.Str("member")?.Trim() is { Length: > 0 } w ? w : throw new ToolInputException("member is needed: a name or a Bioguide id.");
            string bioguide;
            if (GetCongressMemberQueryValidator.BioguidePattern().IsMatch(who))
            {
                bioguide = who;
            }
            else
            {
                var found = await AskAsync(new FindCongressMembersQuery(who), ct);
                if (found.Count == 0) return (new { provider = From.Bargo, found = false, note = $"No member of Congress matches \"{who}\"." }, "Looking for a member", null);
                var words = CongressReader.NameWords(who);
                var exact = found.Where(f => CongressReader.NameWords(f.Name).Count == words.Count).ToList();
                if (found.Count > 1 && exact.Count != 1)
                {
                    return (new
                    {
                        provider = From.Bargo,
                        candidates = found.Select(f => new { name = f.Name, bioguide = f.Bioguide, current = f.Current, chamber = f.Chamber, state = f.State, party = f.Party }).ToList(),
                        note = "Several members match: use the likeliest and say which, offering the others, or ask.",
                    }, "Looking for a member", null);
                }
                bioguide = (exact.Count == 1 ? exact[0] : found[0]).Bioguide;
            }

            var model = await AskAsync(new GetCongressMemberQuery(bioguide), ct);
            var term = model.Terms.FirstOrDefault();
            var self = new TradeMemberModel("", model.Name, model.Bioguide, term?.Chamber ?? "", term?.State ?? "", term?.District, term?.Party);
            var shown = model.Trades.Take(MaxTrades).ToList();
            var complete = model.Trades.Count <= MaxTrades;
            var notes = CongressNotes(model.SavedFrom, model.AsOf.Trades, null);
            if (!complete) notes.Add($"Only the newest {MaxTrades} trades are listed; the member's page has them all.");
            notes.Add("Committee seats are known from when the data began to be read; earlier seats aren't recorded.");
            return (new
            {
                provider = From.Bargo,
                member = model.Name,
                bioguide = model.Bioguide,
                current = model.Current,
                term = term == null ? null : new { chamber = term.Chamber, state = term.State, district = term.District, party = term.Party, from = Day(term.Start), to = Day(term.End) },
                committees = model.Committees.Where(c => c.Until == null).Take(MaxCommittees)
                    .Select(c => new { committee = c.Parent != null ? $"{c.Parent}: {c.Name}" : c.Name, title = c.Title, seen_since = Day(c.Since) }).ToList(),
                saved_trades_start = SavedStart(model.SavedFrom),
                trades = shown.Select(t => TradeFacts(self, t, model.AsOf.Lobbying, withMember: false)).ToList(),
                totals = complete ? Totals(shown) : null,
                nothing_found = model.Trades.Count == 0 ? "No trades by this member are saved." : null,
                latest_votes = model.Votes.Take(MaxLatestVotes).Select(VoteFacts).ToList(),
                notes,
                link = $"/markets/congress/members/{model.Bioguide}",
            }, $"Congress: {model.Name}", null);
        }

        // ---- counts ----

        private async Task<(object, string, AssistantChart?)> CongressCountsAsync(DateOnly today, ToolInput input, CancellationToken ct)
        {
            var (from, to) = CongressDates(today, input);
            var end = to ?? today;
            var c = await AskAsync(new GetCongressTradeCountsQuery(from, end), ct);
            var span = $"{Day(from)}..{Day(end)}";
            var notes = CongressNotes(c.SavedFrom, c.CompleteAsOf, from);
            notes.Add("Counts only, by each member's party on the trade date, every party alike. Members aren't ranked.");
            return (new
            {
                provider = From.Bargo,
                from = Day(from),
                to = Day(end),
                date = span,
                saved_trades_start = SavedStart(c.SavedFrom),
                facts = Facts(F("Trades", c.Trades, Units.Count), F("Purchases", c.Purchases, Units.Count), F("Sales", c.Sales, Units.Count),
                    F($"Disclosed within {c.OnTime.LimitDays} days of the trade", c.OnTime.OnTime, Units.Count),
                    F($"Disclosed more than {c.OnTime.LimitDays} days after the trade", c.OnTime.Late, Units.Count),
                    F("Middle of the days from trade to disclosure", c.MedianDaysToDisclose, Units.Days)),
                by_party = c.ByParty.Select(p => new
                {
                    party = p.Party,
                    facts = Facts(F("Members", p.Members, Units.Count), F("Trades", p.Trades, Units.Count), F("Purchases", p.Purchases, Units.Count), F("Sales", p.Sales, Units.Count)),
                }).ToList(),
                notes,
                link = "/markets/congress",
            }, "Congress trades, counted", null);
        }

        // ---- in get_market_updates ----

        /// <summary>Trades disclosed since a date, in the person's stocks or one symbol, as dated items for "what's new"</summary>
        private async Task<List<(DateOnly Date, object Item)>> CongressUpdatesAsync(string? symbol, DateOnly since, CancellationToken ct)
        {
            if (!await CongressOnAsync(ct)) return [];
            var list = await AskAsync(new GetCongressTradesQuery(null, null, 1, Ticker: symbol, DisclosedSince: since, Mine: symbol == null), ct);
            var items = Flatten(list).OrderByDescending(t => t.Trade.DisclosureDate).Take(MaxCongressUpdates)
                .Select(t => (t.Trade.DisclosureDate, (object)new { kind = "trade by a member of Congress, disclosed", provider = From.Bargo, trade = TradeFacts(t.Member, t.Trade, list.AsOf.Lobbying) }))
                .ToList();
            if (items.Count > 0) Credit(BargoCredit);
            return items;
        }

        // ---- shared ----

        private static (DateOnly From, DateOnly? To) CongressDates(DateOnly today, ToolInput input)
        {
            var from = input.Date("from") ?? today.AddDays(-CongressDays);
            var to = input.Date("to");
            if (to is DateOnly end && end < from) throw new ToolInputException("to is before from.");
            return (from, to);
        }

        private static List<(TradeMemberModel Member, TradeModel Trade)> Flatten(TradeListModel list) =>
            [.. list.Groups.SelectMany(g => g.Trades.Select(t => (g.Member, t))).OrderByDescending(x => x.t.TransactionDate).ThenByDescending(x => x.t.DisclosureDate)];

        private static string SavedStart(DateOnly? savedFrom) => savedFrom is DateOnly s ? Day(s) : "no trades saved yet";

        private static List<string> CongressNotes(DateOnly? savedFrom, DateTimeOffset? completeAsOf, DateOnly? from)
        {
            var notes = new List<string> { "Amounts are the ranges members reported, never exact amounts." };
            if (savedFrom is DateOnly saved && from is DateOnly asked && asked < saved)
            {
                notes.Add($"Trades before {Day(saved)} aren't saved (the data covers about the last 3 months): unknown, not none.");
            }
            if (completeAsOf == null) notes.Add("The first full read of the last 3 months hasn't finished, so some trades may be missing.");
            notes.Add("A trade can be disclosed up to 45 days after it was made, so recent trades may not be reported yet.");
            return notes;
        }

        /// <summary>One trade: who, what, the range as two facts, the dates, and what it's linked to</summary>
        private object TradeFacts(TradeMemberModel m, TradeModel t, DateTimeOffset? lobbyingAt, bool withMember = true) => new
        {
            member = withMember ? m.Name : null,
            bioguide = withMember ? m.Bioguide : null,
            party_on_trade_date = withMember ? m.Party : null,
            chamber = withMember ? m.Chamber : null,
            state = withMember ? m.State : null,
            ticker = t.Ticker,
            asset = t.Asset,
            type = t.Type,
            date = Day(t.TransactionDate),
            traded_on = Day(t.TransactionDate),
            disclosed_on = Day(t.DisclosureDate),
            amount_as_reported = t.AmountRange,
            you_hold = t.Held ? true : (bool?)null,
            you_watch = t.Watching ? true : (bool?)null,
            facts = Facts([.. RangeFacts("Reported range", t.AmountLow, t.AmountHigh),
                F("Days from the trade to its disclosure", t.DaysToDisclose, Units.Days),
                t.Count > 1 ? F("Times the filing lists this same trade", t.Count, Units.Count) : null]),
            related = Related(t.Related, lobbyingAt),
            link = withMember && m.Bioguide != null ? $"/markets/congress/members/{m.Bioguide}" : null,
        };

        /// <summary>A range's two ends, each marked, so the answer checks want them said together</summary>
        private static Fact?[] RangeFacts(string label, decimal? low, decimal? high) =>
        [
            low is decimal l ? new Fact($"{label}, low end", l, Units.Usd, Range: high != null ? "low" : null) : null,
            high is decimal h ? new Fact($"{label}, high end", h, Units.Usd, Range: low != null ? "high" : null) : null,
        ];

        /// <summary>Purchases' and sales' ranges added up, low ends and high ends apart, when two or more have both</summary>
        private static object? Totals(List<TradeModel> trades)
        {
            object? Of(List<TradeModel> kind, string label) => kind.Count < 2 || kind.Any(t => t.AmountLow == null || t.AmountHigh == null) ? null : new
            {
                facts = Facts([F(label, kind.Sum(t => t.Count), Units.Count),
                    .. RangeFacts($"{label}, reported ranges added up", kind.Sum(t => t.AmountLow!.Value * t.Count), kind.Sum(t => t.AmountHigh!.Value * t.Count))]),
            };
            var purchases = Of([.. trades.Where(t => GetCongressTradesPageQueryHandler.IsPurchase(t.Type))], "Purchases listed");
            var sales = Of([.. trades.Where(t => GetCongressTradesPageQueryHandler.IsSale(t.Type))], "Sales listed");
            return purchases == null && sales == null ? null : new { purchases, sales };
        }

        private object Related(RelatedModel r, DateTimeOffset? lobbyingAt) => r.State switch
        {
            RelatedModel.HasLinks => new { state = "linked", links = r.Links.Select(l => LinkFacts(l, lobbyingAt)).ToList() },
            RelatedModel.NothingFound => new { state = "nothing found", note = "Every check ran: no lobbying report or committee seat ties this trade to the member's work." },
            _ => (object)new { state = "not checked", why = r.Reason },
        };

        private object LinkFacts(TradeLinkModel l, DateTimeOffset? lobbyingAt)
        {
            var lobbying = l.Kind == "lobbying";
            if (lobbying)
            {
                var retrieved = lobbyingAt is DateTimeOffset at ? $"retrieved {MarketTime.NewYorkDate(at).ToString("MMM d, yyyy", CultureInfo.InvariantCulture)}" : "not retrieved yet";
                Credit(new AssistantCredit("lda", $"Lobbying reports from LDA.gov, {retrieved}. {LdaStatement}", "https://lda.gov"));
            }
            return new
            {
                kind = lobbying ? "the company's lobbying report names a bill the member voted on" : "the member sat on a committee covering the company's industry on the trade date",
                basis = l.Basis,
                bill = l.Bill == null ? null : new { number = l.Bill, title = l.BillTitle, url = l.BillUrl },
                lobbying_report = !lobbying ? null : new { provider = From.Lda, url = l.ReportUrl, facts = Facts(F("Bills the report names", l.BillsInReport, Units.Count)) },
                committee = l.Committee,
                vote = l.Vote == null ? null : VoteFacts(l.Vote),
                timing = l.DaysFromVote switch
                {
                    null => null,
                    0 => "traded the day of the vote",
                    int d => $"traded {Math.Abs(d)} day{(Math.Abs(d) == 1 ? "" : "s")} {(d < 0 ? "before" : "after")} the vote",
                },
                facts = Facts(F("Days between the trade and the vote", l.DaysFromVote is int days ? Math.Abs(days) : null, Units.Days)),
                note = l.Note,
            };
        }

        private static object VoteFacts(VoteRefModel v) => new
        {
            date = Day(v.Date),
            chamber = v.Chamber,
            question = v.Question,
            result = v.Result,
            how_the_member_voted = v.Cast,
            url = v.Url,
        };
    }
}
