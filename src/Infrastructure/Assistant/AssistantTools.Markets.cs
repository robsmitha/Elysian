using System.Globalization;
using System.Text.RegularExpressions;
using Elysian.Application.Exceptions;
using Elysian.Application.Features.Assistant.Models;
using Elysian.Application.Features.Investments;
using Elysian.Application.Features.Investments.Models;
using Elysian.Application.Features.Investments.Queries;
using Elysian.Application.Interfaces;
using Elysian.Domain.Platforms;
using MediatR;

namespace Elysian.Infrastructure.Assistant
{
    /// <summary>
    /// The market tools (robsmitha.com docs/markets-assistant-review.md, Phase 1). Each sends the same MediatR queries
    /// the Markets pages send, so the same sign-in, budget.read and investments module checks run, and each reads only:
    /// there is no propose_* for markets. Every number goes to the model as a fact, { label, value, unit } with where it
    /// came from and when; series stay on the server for the chart.
    /// </summary>
    public partial class AssistantTools
    {
        public static readonly IReadOnlySet<string> MarketToolNames = new HashSet<string>(StringComparer.Ordinal)
            { "get_portfolio", "get_stock", "get_price_moves", "get_market_updates", "get_economy", CompanyFiguresTool, FilingsTool, CongressTool, BriefingTool,
              SignalsTool, SignalTool, ScannerRecordTool };

        /// <summary>Written like a ticker: capitals, with digits, dots or dashes after the first</summary>
        [GeneratedRegex(@"^[A-Z][A-Z0-9.\-]{0,9}$")]
        private static partial Regex SymbolLike();

        /// <summary>Facts' units</summary>
        private static class Units
        {
            public const string Usd = "usd", Percent = "percent", Shares = "shares", Ratio = "ratio", Count = "count", Days = "days";
        }

        /// <summary>Where a figure came from, shown beside it</summary>
        private static class From
        {
            public const string Finnhub = "finnhub", Massive = "massive", Sec = "sec", Fred = "fred", Bank = "bank", Bargo = "bargo", Lda = "lda";
        }

        /// <summary>FRED's terms ask for this notice wherever its data is shown</summary>
        public const string FredNotice = "This product uses the FRED® API but is not endorsed or certified by the Federal Reserve Bank of St. Louis.";

        private const int MaxHoldings = 15;
        private const int MaxUpdates = 20;
        private const int MaxHeadlines = 8;
        private const int MaxSinceDays = 90;

        private static IReadOnlyList<ToolDefinition> MarketDefinitions() =>
        [
            Def("get_portfolio",
                "The person's investments now, beside SPY: total worth, today's change, gain on what was paid, and each holding's worth, share, move and gain. group_by adds totals by industry, kind or account. from (and to) adds what today's holdings did between those dates.",
                """
                "group_by": { "type": "string", "enum": ["none", "industry", "kind", "account"] },
                "from": { "type": "string", "description": "YYYY-MM-DD, for a change between dates." },
                "to": { "type": "string", "description": "YYYY-MM-DD. Default: today." }
                """),
            Def("get_stock",
                "One stock or fund by symbol or company name: price and its time, returns (5 days to 52 weeks) beside SPY's, 52-week range, the person's position, key numbers (company value, P/E, margins), the last 4 quarters' EPS against estimates, the next report (near it: what's expected, and how far the price moved on past results), analysts' ratings, insiders' trades, dividends, splits and 8-Ks. A name matching several companies returns candidates.",
                """
                "symbol": { "type": "string", "description": "e.g. AAPL" },
                "company": { "type": "string", "description": "A company name to look up when the symbol isn't known." }
                """),
            Def("get_price_moves",
                "How symbols moved between two dates, from split-adjusted daily closes, beside SPY: change, total_return (dividends reinvested), best_worst_days, biggest_drop, swings (average daily move, days of 2% or more) and moves_together (with SPY, -1 to 1). Closes are kept for what the person holds or watches, and SPY; one other symbol's two years can be fetched a question. portfolio adds today's holdings.",
                """
                "symbols": { "type": "array", "items": { "type": "string" }, "description": "Up to 3 symbols." },
                "from": { "type": "string", "description": "YYYY-MM-DD" },
                "to": { "type": "string", "description": "YYYY-MM-DD. Default: today." },
                "measures": { "type": "array", "items": { "type": "string", "enum": ["change", "total_return", "best_worst_days", "biggest_drop", "swings", "moves_together"] }, "description": "Default: change." },
                "portfolio": { "type": "boolean", "description": "Also today's holdings over the same dates." }
                """, "\"from\""),
            Def("get_market_updates",
                "What's new, dated, for the person's stocks (scope mine) or one symbol: 8-Ks and their items (2.02 is an earnings release), earnings reported and coming, new highs, lows and big moves, insiders' trades, dividends, and headlines (last 3 days only).",
                """
                "scope": { "type": "string", "description": "mine (default), or one symbol." },
                "since": { "type": "string", "description": "YYYY-MM-DD. Default: 7 days ago; at most 90." }
                """),
            Def("get_economy",
                "From FRED: the Fed's target range and when it was set, the 10-year Treasury yield, inflation (CPI and core) and unemployment with their month, and the next CPI, jobs, PCE, GDP and Fed dates.",
                ""),
            CompanyFiguresDefinition(),
            FilingsDefinition(),
            .. SignalDefinitions(),
        ];

        /// <summary>Notices this call's result needs, from the providers of what it shows; cleared before each call</summary>
        private readonly List<AssistantCredit> credits = [];

        /// <summary>A provider's notice for the answer, once</summary>
        private void Credit(AssistantCredit credit)
        {
            if (!credits.Any(c => c.Kind == credit.Kind)) credits.Add(credit);
        }

        public static readonly AssistantCredit FredCredit = new("fred", FredNotice, "https://fred.stlouisfed.org/");

        private static IReadOnlyList<ToolDefinition>? withMarkets;

        /// <summary>The drawer's tools for a tenant with the investments module</summary>
        public static IReadOnlyList<ToolDefinition> DefinitionsWithMarkets => withMarkets ??= [.. Definitions, .. MarketDefinitions(), .. BriefingDefinitions()];

        private bool? marketsOn;

        /// <summary>Whether this tenant's drawer has the market tools: the investments module, and a sender for their queries</summary>
        public async Task<bool> MarketsOnAsync(CancellationToken cancellationToken)
        {
            marketsOn ??= sender != null && modules != null && await modules.IsEnabledAsync(ModuleNames.Investments, cancellationToken);
            return marketsOn.Value;
        }

        private static IReadOnlyList<ToolDefinition>? withCongress;

        /// <summary>The drawer's tools for a tenant with the investments module whose site may show members' trades</summary>
        public static IReadOnlyList<ToolDefinition> DefinitionsWithCongress => withCongress ??= [.. DefinitionsWithMarkets, CongressDefinition()];

        private bool? congressOn;

        /// <summary>Whether this tenant's drawer has get_congress: the market tools, and a site CongressTrades:Tenants lists</summary>
        public async Task<bool> CongressOnAsync(CancellationToken cancellationToken)
        {
            congressOn ??= congress?.IsLicensed == true && await MarketsOnAsync(cancellationToken);
            return congressOn.Value;
        }

        private static IReadOnlyList<ToolDefinition>? withMarketsAndWeb, withCongressAndWeb;

        /// <summary>With search_web last, for a drawer with Assistant__WebSearch on</summary>
        public static IReadOnlyList<ToolDefinition> DefinitionsWithMarketsAndWeb => withMarketsAndWeb ??= [.. DefinitionsWithMarkets, WebSearchDefinition()];
        public static IReadOnlyList<ToolDefinition> DefinitionsWithCongressAndWeb => withCongressAndWeb ??= [.. DefinitionsWithCongress, WebSearchDefinition()];

        /// <summary>The tools this tenant's drawer offers. The same list on every request (for the same settings), so it's cached.</summary>
        public async Task<IReadOnlyList<ToolDefinition>> DefinitionsForAsync(CancellationToken cancellationToken)
        {
            var webOn = await WebOnAsync(cancellationToken);
            if (await CongressOnAsync(cancellationToken)) return webOn ? DefinitionsWithCongressAndWeb : DefinitionsWithCongress;
            if (await MarketsOnAsync(cancellationToken)) return webOn ? DefinitionsWithMarketsAndWeb : DefinitionsWithMarkets;
            return Definitions;
        }

        private async Task<(object, string, AssistantChart?)> MarketAsync(ModelToolCall call, DateOnly today, ToolInput input, CancellationToken ct)
        {
            if (!await MarketsOnAsync(ct)) throw new ToolInputException($"There's no tool called {call.Name}.");
            return call.Name switch
            {
                "get_portfolio" => await PortfolioAsync(today, input, ct),
                "get_stock" => await StockAsync(input, ct),
                "get_price_moves" => await PriceMovesAsync(today, input, ct),
                "get_market_updates" => await UpdatesAsync(today, input, ct),
                "get_economy" => await EconomyAsync(ct),
                CompanyFiguresTool => await CompanyFiguresAsync(input, ct),
                FilingsTool => await FilingsAsync(input, ct),
                CongressTool => await CongressAsync(today, input, ct),
                BriefingTool => await BriefingAsync(input, ct),
                SignalsTool => await SignalsAsync(input, ct),
                SignalTool => await SignalAsync(input, ct),
                ScannerRecordTool => await ScannerRecordAsync(input, ct),
                _ => throw new ToolInputException($"There's no tool called {call.Name}.")
            };
        }

        /// <summary>A page's query through MediatR, so its checks run; what it refuses goes back to the model as a plain error</summary>
        private async Task<T> AskAsync<T>(IRequest<T> query, CancellationToken ct)
        {
            try
            {
                return await sender!.Send(query, ct);
            }
            catch (ModuleNotEnabledException)
            {
                throw new ToolInputException("Investments aren't set up for this site.");
            }
            catch (CustomValidationException ex)
            {
                throw new ToolInputException(string.Join(" ", ex.Errors.SelectMany(e => e.Value)));
            }
            catch (ConflictException ex)
            {
                throw new ToolInputException(ex.Message);
            }
            catch (NotFoundException ex)
            {
                throw new ToolInputException(ex.Message);
            }
            catch (Exception ex) when (ex is ForbiddenAccessException or UnauthorizedAccessException)
            {
                throw new ToolInputException("This person can't see investments.");
            }
        }

        // ---- the portfolio ----

        private async Task<(object, string, AssistantChart?)> PortfolioAsync(DateOnly today, ToolInput input, CancellationToken ct)
        {
            var groupBy = input.Str("group_by") ?? "none";
            if (groupBy is not ("none" or "industry" or "kind" or "account")) throw new ToolInputException("group_by must be none, industry, kind or account.");
            var from = input.Date("from");
            var to = input.Date("to") ?? today;
            if (from != null && from >= to) throw new ToolInputException("from must be before to.");

            var m = await AskAsync(new GetInvestmentsQuery(), ct);
            var rows = m.Holdings.Concat(m.Other).OrderByDescending(r => r.Worth).ToList();
            if (rows.Count == 0)
            {
                return (new { holdings = 0, note = "No brokerage is linked, or none has synced its holdings yet. The Accounts page links one.", link = "/accounts" }, "Your investments", null);
            }

            var t = m.Totals;
            var anyLive = rows.Any(r => r.PriceSource != PriceSources.Bank);
            object? groups = groupBy == "none" ? null : await GroupsAsync(rows, t.Worth, groupBy, ct);
            object? period = null;
            if (from is DateOnly f)
            {
                var moves = await AskAsync(new GetPriceMovesQuery([], f, to, [PriceMeasures.Change], Portfolio: true), ct);
                period = PortfolioPeriod(moves.Portfolio);
            }

            var notes = new List<string>();
            if (!m.Market.IsOpen) notes.Add($"The market is closed{(m.Market.Holiday != null ? $" for {m.Market.Holiday}" : "")}: live prices are {Day(m.Market.SessionDate)}'s close.");
            if (rows.Count > MaxHoldings) notes.Add($"Only the {MaxHoldings} largest holdings are listed; totals include all {rows.Count}.");
            if (t.DayLeavesOut.Count > 0) notes.Add($"Today's change leaves out {string.Join(", ", t.DayLeavesOut)}: no live price.");
            if (t.GainLeavesOut.Count > 0) notes.Add($"The gain leaves out {string.Join(", ", t.GainLeavesOut)}: what was paid isn't known.");
            if (t.LeftOutForeign.Count > 0) notes.Add($"Left out of the totals, in another currency: {string.Join(", ", t.LeftOutForeign.Select(x => $"{x.Name} ({x.Currency})"))}.");
            if (anyLive && rows.Any(r => r.PriceSource == PriceSources.Bank)) notes.Add("Cash and holdings with no live price are counted at the bank's value from its last sync.");
            if (m.Pending.Count > 0 || m.ProviderDown) notes.Add("Some prices couldn't be refreshed just now; those are the last ones saved.");

            return (new
            {
                as_of = m.PricesAsOf is DateTimeOffset p ? Et(p) : null,
                provider = anyLive ? From.Finnhub : From.Bank,
                market = new { open = m.Market.IsOpen, session = m.Market.Session, trading_day = Day(m.Market.SessionDate) },
                shares_as_of = m.SharesAsOf.Select(s => new { institution = s.Institution, synced = Et(s.SyncedAt) }).ToList(),
                totals = new
                {
                    facts = Facts(
                        F("Worth", t.Worth, Units.Usd),
                        F("Today", t.DayChange, Units.Usd),
                        F("Today", Round2(t.DayChangePercent), Units.Percent),
                        F("SPY today", Round2(t.SpyChangePercent), Units.Percent),
                        F("Today against SPY, in points", Round2(t.VersusSpyPoints), Units.Ratio),
                        F("Gain on what was paid", t.Gain, Units.Usd),
                        F("Gain on what was paid", Round2(t.GainPercent), Units.Percent),
                        F("Holdings counted", t.Count, Units.Count)),
                },
                holdings = rows.Take(MaxHoldings).Select(r => new
                {
                    symbol = r.Symbol,
                    name = r.Name,
                    kind = r.Kind,
                    provider = r.PriceSource == PriceSources.Bank ? From.Bank : From.Finnhub,
                    as_of = r.PriceSource == PriceSources.Bank ? (r.BankPriceAsOf is DateOnly b ? Day(b) : null) : r.PriceAsOf is DateTimeOffset at ? Et(at) : null,
                    price_is = r.PriceSource,
                    note = r.Note,
                    facts = Facts(
                        F("Worth", r.Worth, Units.Usd),
                        F("Share of portfolio", Round2(r.WeightPercent), Units.Percent),
                        F("Shares", r.Shares, Units.Shares),
                        F("Price", r.Price, Units.Usd),
                        F("Today", Round2(r.DayChangePercent), Units.Percent),
                        F("Gain", r.Gain, Units.Usd),
                        F("Gain", Round2(r.GainPercent), Units.Percent)),
                }).ToList(),
                groups,
                between_dates = period,
                notes,
                link = "/markets",
            }, "Your investments", null);
        }

        private async Task<object> GroupsAsync(List<HoldingRowModel> rows, decimal total, string groupBy, CancellationToken ct)
        {
            List<(string Name, decimal Worth)> parts;
            if (groupBy == "account")
            {
                parts = [.. rows.SelectMany(r => r.Accounts.Select(a => ($"{a.Name}{(a.Mask != null ? " ••" + a.Mask : "")}", a.Worth)))];
            }
            else if (groupBy == "kind")
            {
                parts = [.. rows.Select(r => (KindName(r.Kind), r.Worth))];
            }
            else
            {
                var stocks = rows.Where(r => r.Kind == HoldingKinds.Stock && r.Symbol != null).Select(r => r.Symbol!).Distinct().ToList();
                var profiles = stocks.Count == 0 ? new SymbolProfilesModel([], [])
                    : await AskAsync(new GetSymbolProfilesQuery([.. stocks.Take(GetSymbolProfilesQueryValidator.MaxSymbols)]), ct);
                var industry = profiles.Profiles.ToDictionary(p => p.Symbol, p => p.Industry);
                parts = [.. rows.Select(r => (r.Kind switch
                {
                    HoldingKinds.Stock => r.Symbol != null && industry.GetValueOrDefault(r.Symbol) is { Length: > 0 } i ? i : "Industry not known yet",
                    HoldingKinds.Fund or HoldingKinds.MutualFund => "Funds (what they hold isn't known)",
                    HoldingKinds.Cash => "Cash",
                    _ => "Other",
                }, r.Worth))];
            }
            return parts.GroupBy(p => p.Name).Select(g => (Name: g.Key, Worth: g.Sum(p => p.Worth), Count: g.Count()))
                .OrderByDescending(g => g.Worth)
                .Select(g => new
                {
                    name = g.Name,
                    facts = Facts(
                        F("Worth", g.Worth, Units.Usd),
                        F("Share of portfolio", total > 0 ? Math.Round(g.Worth / total * 100m, 2, MidpointRounding.AwayFromZero) : null, Units.Percent),
                        F("Holdings", g.Count, Units.Count)),
                }).ToList();
        }

        private static string KindName(string kind) => kind switch
        {
            HoldingKinds.Stock => "Stocks",
            HoldingKinds.Fund => "Funds (ETFs)",
            HoldingKinds.MutualFund => "Mutual funds",
            HoldingKinds.Cash => "Cash",
            _ => "Other",
        };

        private static object? PortfolioPeriod(PortfolioMoveModel? p) => p == null ? null : new
        {
            from = Day(p.From),
            to = Day(p.To),
            provider = From.Massive,
            facts = Facts(
                F($"Worth at {Day(p.From)}'s close", p.StartWorth, Units.Usd, Day(p.From)),
                F($"Worth at {Day(p.To)}'s close", p.EndWorth, Units.Usd, Day(p.To)),
                F("Change", p.Change, Units.Usd, $"{Day(p.From)}..{Day(p.To)}"),
                F("Change", p.ChangePercent, Units.Percent, $"{Day(p.From)}..{Day(p.To)}"),
                F("SPY, same dates", p.SpyChangePercent, Units.Percent, $"{Day(p.From)}..{Day(p.To)}")),
            included = p.Included,
            left_out = p.LeftOut.Count == 0 ? null : p.LeftOut,
            note = "Today's shares at each date's close. Units.Shares bought or sold in between aren't known, so this isn't what the account itself did.",
        };

        // ---- one stock ----

        /// <summary>The symbol asked about, by symbol or company name; or, instead, what to answer: candidates, or none found</summary>
        private async Task<(string Symbol, object? Instead)> SymbolAsync(ToolInput input, CancellationToken ct)
        {
            var symbol = input.Str("symbol")?.Trim();
            if (!string.IsNullOrEmpty(symbol)) return (symbol, null);
            var company = Clean(input.Str("company")) ?? throw new ToolInputException("Give a symbol or a company name.");
            var found = await AskAsync(new SearchInvestmentSymbolsQuery(company), ct);
            if (found.Results.Count == 0 && SymbolLike().IsMatch(company))
            {
                // "ACME" is as likely a symbol as a name: when no name matches, try it as one
                return (company.ToUpperInvariant(), null);
            }
            if (found.Results.Count == 0)
            {
                if (found.RetryAfterSeconds != null) throw new ToolInputException("The symbol search is busy; try again in a minute, or give the symbol.");
                return ("", new { found = 0, note = $"No US stock or fund matches “{company}”." });
            }
            var exact = found.Results.FirstOrDefault(r => string.Equals(r.Symbol, company, StringComparison.OrdinalIgnoreCase));
            if (exact == null && found.Results.Count > 1)
            {
                return ("", new
                {
                    candidates = found.Results.Take(5).Select(r => new { symbol = r.Symbol, name = r.Name, kind = r.Kind, held = r.Owned ? true : (bool?)null, watched = r.Watching ? true : (bool?)null }).ToList(),
                    note = "Several match. Use the likeliest and say which, or ask.",
                });
            }
            return ((exact ?? found.Results[0]).Symbol, null);
        }

        private async Task<(object, string, AssistantChart?)> StockAsync(ToolInput input, CancellationToken ct)
        {
            var (symbol, instead) = await SymbolAsync(input, ct);
            if (instead != null) return (instead, "A company search", null);

            var s = await AskAsync(new GetInvestmentStockQuery(symbol), ct);
            var isStock = s.Kind == HoldingKinds.Stock;
            var notes = new List<string>();
            if (!s.Market.IsOpen) notes.Add($"The market is closed{(s.Market.Holiday != null ? $" for {s.Market.Holiday}" : "")}; the price is the last close.");
            if (s.Quote == null) notes.Add("There's no live price for it.");
            if (!isStock) notes.Add("A fund: no earnings, ratings, key numbers or insiders, and what it holds isn't known.");
            if (s.Pending.Count > 0) notes.Add($"Still waiting on: {string.Join(", ", s.Pending)}.");
            if (s.ProviderDown) notes.Add("Finnhub isn't answering properly; some of this is the last saved.");
            var q = s.Quote;
            var p = s.Position;
            var trades = s.Insiders ?? [];
            var report = isStock ? await ReportAsync(s.Symbol, ct) : null;
            // The last close: today's once the session is over, otherwise the trading day before
            var lastClose = Day(s.Market.IsOpen || s.Market.Session == "pre-market" ? MarketTime.PreviousWeekday(s.Market.SessionDate) : s.Market.SessionDate);

            return (new
            {
                symbol = s.Symbol,
                name = s.Name,
                kind = s.Kind,
                exchange = s.Exchange,
                industry = s.Industry,
                held = p != null,
                watched = s.Watching,
                market = new { open = s.Market.IsOpen, session = s.Market.Session, trading_day = Day(s.Market.SessionDate) },
                quote = q == null ? null : new
                {
                    provider = From.Finnhub,
                    as_of = Et(q.At),
                    price_is = q.Source,
                    facts = Facts(F("Price", q.Price, Units.Usd), F("Today", q.Change, Units.Usd), F("Today", q.ChangePercent, Units.Percent),
                        F("Day's low", q.Low, Units.Usd), F("Day's high", q.High, Units.Usd), F("SPY today", Round2(s.SpyChangePercent), Units.Percent)),
                },
                returns = s.Returns.Count == 0 ? null : new
                {
                    provider = From.Finnhub,
                    as_of = lastClose,
                    note = "Each to the last close",
                    facts = Facts([.. s.Returns.SelectMany(r => new[] { F(r.Label, Round2(r.Own), Units.Percent), F($"{r.Label}, SPY", Round2(r.Spy), Units.Percent) })]),
                },
                range_52_weeks = s.Range52 == null ? null : new
                {
                    provider = From.Finnhub,
                    as_of = lastClose,
                    facts = Facts(F("52-week low", s.Range52.Low, Units.Usd), F("52-week high", s.Range52.High, Units.Usd),
                        F("Where the price sits, 0 at the low to 100 at the high", Round2(s.Range52.At), Units.Ratio)),
                },
                position = p == null ? null : new
                {
                    provider = p.PriceSource == PriceSources.Bank ? From.Bank : From.Finnhub,
                    as_of = p.PriceSource == PriceSources.Bank ? (p.BankPriceAsOf is DateOnly b ? Day(b) : null) : q != null ? Et(q.At) : lastClose,
                    price_is = p.PriceSource,
                    note = p.Note,
                    facts = Facts(F("Shares", p.Shares, Units.Shares), F("Worth", p.Worth, Units.Usd),
                        // With no live price, the bank's price a share is the only price there is
                        F("Bank's price a share", p.PriceSource == PriceSources.Bank && p.Shares != 0 ? Math.Round(p.Worth / p.Shares, 2) : null, Units.Usd),
                        F("Share of portfolio", Round2(p.WeightPercent), Units.Percent),
                        F("Today", p.DayChange, Units.Usd), F("Paid", p.CostBasis, Units.Usd), F("Gain", p.Gain, Units.Usd), F("Gain", Round2(p.GainPercent), Units.Percent),
                        F("Average paid per share", p.AverageCost, Units.Usd)),
                    accounts = p.Accounts.Select(a => a.Name).Distinct().ToList(),
                },
                key_numbers = s.KeyNumbers == null ? null : new
                {
                    provider = From.Finnhub,
                    as_of = Day(s.Market.SessionDate),
                    note = "Finnhub's latest, over the last 12 months where that applies",
                    facts = Facts([.. s.KeyNumbers.Select(k => F(k.Label, k.Value, k.Unit switch
                    {
                        KeyNumberUnits.Dollars => Units.Usd,
                        KeyNumberUnits.Percent => Units.Percent,
                        _ => Units.Ratio,
                    }))]),
                },
                eps = s.Eps == null || s.Eps.Count == 0 ? null : new
                {
                    provider = From.Finnhub,
                    quarters = s.Eps.Select(e => new
                    {
                        date = Day(e.Period),
                        quarter_ended = Day(e.Period),
                        facts = Facts(F("EPS expected", e.Expected, Units.Usd), F("EPS reported", e.Actual, Units.Usd), F("Surprise", e.SurprisePercent, Units.Percent)),
                    }).ToList(),
                },
                next_report = s.NextReport == null ? null : new
                {
                    provider = From.Finnhub,
                    date = Day(s.NextReport.Date),
                    when = s.NextReport.Hour switch { EarningsHours.BeforeOpen => "before the open", EarningsHours.AfterClose => "after the close", _ => "time not given" },
                    facts = Facts(F("EPS expected", s.NextReport.EpsExpected, Units.Usd)),
                },
                report,
                analysts = s.Ratings == null ? null : new
                {
                    provider = From.Finnhub,
                    note = "Analysts' published ratings, counted; strong buy is in buy and strong sell in sell",
                    now = Ratings(s.Ratings.Now),
                    three_months_before = s.Ratings.Before == null ? null : Ratings(s.Ratings.Before),
                },
                insiders = s.Insiders == null ? null : new
                {
                    provider = From.Finnhub,
                    as_of = Day(s.Market.SessionDate),
                    note = "From insiders' SEC filings: trades of shares in the last 90 days, newest first",
                    facts = Facts(F("Shares bought less shares sold, 90 days", s.InsiderNet90Days, Units.Shares), F("Trades", trades.Count, Units.Count), F("Window", 90, Units.Days)),
                    latest = trades.Take(5).Select(i => new
                    {
                        date = Day(i.Date),
                        name = i.Name,
                        kind = i.Kind,
                        facts = Facts(F("Shares", i.Shares, Units.Shares), F("Price", i.Price, Units.Usd)),
                    }).ToList(),
                },
                dividends = s.LastDividend == null && s.NextDividend == null ? null : new
                {
                    provider = From.Massive,
                    last = Dividend(s.LastDividend),
                    next = Dividend(s.NextDividend),
                },
                splits = s.Splits.Count == 0 ? null : s.Splits.Select(x => new { date = Day(x.Date), split = PriceMath.SplitLabel(x.Factor) }).ToList(),
                filings = s.Filings?.Take(5).Select(Filing).ToList(),
                closes_kept = s.History.State switch
                {
                    HistoryStates.Ready => "two years, for get_price_moves",
                    HistoryStates.Loading => $"being filled in{(s.History.ReadyInMinutes is int min ? $", in about {min} minutes" : "")}",
                    HistoryStates.NotOnMassive => "only the closes saved each evening (no history for this one)",
                    _ => "none: it isn't held or watched",
                },
                notes,
                link = $"/markets/stocks/{s.Symbol}",
            }, $"{s.Symbol}'s page", null);
        }

        private static object Ratings(RatingModel r) => new
        {
            date = r.Period.ToString("yyyy-MM", CultureInfo.InvariantCulture),
            month = r.Period.ToString("MMMM yyyy", CultureInfo.InvariantCulture),
            facts = Facts(F("Buy", r.Buy, Units.Count), F("Hold", r.Hold, Units.Count), F("Sell", r.Sell, Units.Count)),
        };

        private static object? Dividend(DividendModel? d) => d == null ? null : new
        {
            ex_date = Day(d.ExDate),
            date = Day(d.ExDate),
            pay_date = d.PayDate is DateOnly pay ? Day(pay) : null,
            special = d.Special ? true : (bool?)null,
            facts = Facts(F("Per share", d.Amount, Units.Usd), F("Times a year", d.Frequency, Units.Count)),
        };

        private static object Filing(FilingModel f) => new
        {
            provider = From.Sec,
            date = Day(f.FiledOn),
            form = f.Form,
            amended = f.Amended ? true : (bool?)null,
            items = f.Items.Select(i => $"{i.Code} {i.Text}").ToList(),
            earnings_release = f.Items.Any(i => i.Code == "2.02") ? true : (bool?)null,
            url = f.Url,
        };

        // ---- moves between dates ----

        private async Task<(object, string, AssistantChart?)> PriceMovesAsync(DateOnly today, ToolInput input, CancellationToken ct)
        {
            var from = input.Date("from") ?? throw new ToolInputException("from is needed: the first day, YYYY-MM-DD.");
            var to = input.Date("to") ?? today;
            var symbols = input.StrList("symbols") ?? [];
            var measures = input.StrList("measures") ?? [PriceMeasures.Change];
            var portfolio = input.Bool("portfolio") == true;
            var usedBefore = historyFetched;
            var m = await AskAsync(new GetPriceMovesQuery(symbols, from, to, measures, portfolio, FetchIfMissing: !usedBefore), ct);
            historyFetched |= m.Symbols.Any(x => x.FetchedNow);
            // Not kept, after an earlier call in this question used its one fetch
            if (usedBefore) m = m with { Symbols = [.. m.Symbols.Select(x => x.State == MoveStates.NotKept ? x with { State = MoveStates.OneAtATime } : x)] };

            var shown = m.Symbols.Select(SymbolMoves).ToList();
            var first = m.Symbols.FirstOrDefault(x => x.Symbol != InvestmentMath.MarketSymbol && x.Indexed.Count >= 2)
                ?? m.Symbols.FirstOrDefault(x => x.Indexed.Count >= 2);
            AssistantChart? chart = null;
            if (first != null)
            {
                var spySecond = first.Symbol != InvestmentMath.MarketSymbol ? first.SpyIndexed : null;
                var longSpan = first.Indexed[^1].Date.DayNumber - first.Indexed[0].Date.DayNumber > 300;
                chart = new AssistantChart("line", spySecond != null ? $"{first.Symbol} and SPY, from 100" : $"{first.Symbol}, from 100",
                    [.. first.Indexed.Select(c => c.Date.ToString(longSpan ? "MMM yyyy" : "MMM d", CultureInfo.InvariantCulture))],
                    [.. first.Indexed.Select(c => c.Close)], false, null, first.Symbol, spySecond != null ? "SPY" : null, spySecond);
            }
            var names = string.Join(", ", m.Symbols.Select(x => x.Symbol));
            return (new
            {
                as_of = Day(m.Today),
                symbols = shown,
                portfolio = PortfolioPeriod(m.Portfolio),
                note = "SPY stands in for the S&P 500. Closes are split-adjusted. A start or end on a day without a close uses the trading day before.",
                chart = chart != null ? "available" : null,
            }, $"Price moves: {names}", chart);
        }

        private static object SymbolMoves(SymbolMovesModel x)
        {
            var problem = x.State switch
            {
                MoveStates.Ok => null,
                MoveStates.NotKept => $"Closes aren't kept for {x.Symbol}: it's neither held nor watched. get_stock has its returns over fixed periods.",
                MoveStates.OneAtATime => $"Closes aren't kept for {x.Symbol}, and only one symbol's closes are fetched a question, already used: say {x.Symbol} can be asked about next. get_stock has its returns over fixed periods.",
                MoveStates.Loading => $"{x.Symbol}'s closes are being filled in{(x.ReadyInMinutes is int min ? $"; ready in about {min} minute{(min == 1 ? "" : "s")}, ask again then" : "")}. Don't use other figures in their place.",
                WindowProblems.Future => "A date asked for is after today; there's no figure for the future.",
                WindowProblems.BeforeHistory => $"The saved closes start on {(x.HistoryStarts is DateOnly h ? Day(h) : "a later date")}; the start date is before that.",
                WindowProblems.NoHistory => $"No closes are saved for {x.Symbol}.",
                WindowProblems.TooShort => "There's no trading day between those dates.",
                _ => x.State,
            };
            if (x.Window is not { } w) return new { symbol = x.Symbol, figures = false, why = problem };

            // From.Massive's bar is the official close; until it arrives overnight, the day's close is From.Finnhub's
            var endProvider = x.EndSource is null or Domain.Data.MarketClose.FromMassive ? From.Massive : From.Finnhub;
            return new
            {
                symbol = x.Symbol,
                from = Day(w.From),
                to = Day(w.To),
                provider = From.Massive,
                facts = Facts(
                    F($"Close on {Day(w.From)}", w.StartClose, Units.Usd, Day(w.From)),
                    F($"Close on {Day(w.To)}", w.EndClose, Units.Usd, Day(w.To), endProvider),
                    F("Change", x.ChangePercent, Units.Percent, $"{Day(w.From)}..{Day(w.To)}", endProvider),
                    F("Total return, dividends reinvested", x.TotalReturnPercent, Units.Percent, $"{Day(w.From)}..{Day(w.To)}"),
                    F("Dividends per share", x.DividendsPerShare, Units.Usd, $"{Day(w.From)}..{Day(w.To)}"),
                    F("Moves together with SPY, -1 to 1", x.MovesTogetherWithSpy, Units.Ratio, $"{Day(w.From)}..{Day(w.To)}")),
                best_days = x.BestDays?.Select(d => new { date = Day(d.Date), facts = Facts(F("Change that day", d.Percent, Units.Percent)) }).ToList(),
                worst_days = x.WorstDays?.Select(d => new { date = Day(d.Date), facts = Facts(F("Change that day", d.Percent, Units.Percent)) }).ToList(),
                biggest_drop = x.BiggestDrop is not { } b ? null : new
                {
                    high_on = Day(b.PeakOn),
                    low_on = Day(b.LowOn),
                    back_to_the_high_on = b.RecoveredOn is DateOnly r ? Day(r) : "not yet",
                    facts = Facts(F("Drop from the high", b.Percent, Units.Percent, $"{Day(b.PeakOn)}..{Day(b.LowOn)}"),
                        F("High", b.Peak, Units.Usd, Day(b.PeakOn)), F("Low", b.Low, Units.Usd, Day(b.LowOn))),
                },
                swings = x.Swings is not { } s ? null : new
                {
                    facts = Facts(F("Average daily move, up or down", s.AverageMove, Units.Percent), F("Trading days", s.Days, Units.Count),
                        F("Days up", s.UpDays, Units.Count), F("Days down", s.DownDays, Units.Count), F($"Days moving {PriceMath.BigDay}% or more", s.BigDays, Units.Count)),
                },
                splits_adjusted_for = x.SplitsAdjusted.Count == 0 ? null
                    : x.SplitsAdjusted.Select(sp => new { date = Day(sp.Date), split = PriceMath.SplitLabel(sp.Factor) }).ToList(),
            };
        }

        // ---- what's new ----

        private async Task<(object, string, AssistantChart?)> UpdatesAsync(DateOnly today, ToolInput input, CancellationToken ct)
        {
            var scope = input.Str("scope")?.Trim() is { Length: > 0 } sc ? sc : "mine";
            var since = input.Date("since") ?? today.AddDays(-7);
            if (since > today) throw new ToolInputException("since is after today.");
            if (today.DayNumber - since.DayNumber > MaxSinceDays) since = today.AddDays(-MaxSinceDays);

            var items = new List<(DateOnly Date, object Item)>();
            var notes = new List<string> { "Headlines cover the last 3 days only." };
            NewsModel news;
            string step;
            string link;
            if (string.Equals(scope, "mine", StringComparison.OrdinalIgnoreCase))
            {
                var page = await AskAsync(new GetInvestmentsQuery(), ct);
                foreach (var a in page.Alerts)
                {
                    items.Add((page.Market.SessionDate, Alert(a, page.Market.SessionDate)));
                }
                var filings = await AskAsync(new GetInvestmentFilingsQuery(), ct);
                foreach (var f in filings.Items.Where(f => f.Filing.FiledOn >= since))
                {
                    items.Add((f.Filing.FiledOn, new { kind = "filing", symbols = f.Symbols, held = f.Owned, filing = Filing(f.Filing) }));
                }
                if (filings.Pending) notes.Add("Some companies' filings couldn't be checked yet.");
                var earnings = await AskAsync(new GetInvestmentEarningsQuery(), ct);
                foreach (var e in earnings.Upcoming.Where(e => e.Date <= today.AddDays(14)))
                {
                    items.Add((e.Date, new
                    {
                        kind = "earnings coming",
                        date = Day(e.Date),
                        symbol = e.Symbol,
                        held = e.Owned,
                        when = e.Hour switch { EarningsHours.BeforeOpen => "before the open", EarningsHours.AfterClose => "after the close", _ => "time not given" },
                        provider = From.Finnhub,
                        facts = Facts(F("EPS expected", e.EpsExpected, Units.Usd)),
                    }));
                }
                news = await AskAsync(new GetInvestmentNewsQuery(NewsFilters.Holdings), ct);
                items.AddRange(await CongressUpdatesAsync(null, since, ct));
                notes.Add("Insiders' trades and dividends are per stock: ask get_market_updates with one symbol, or get_stock.");
                step = "What's new in your stocks";
                link = "/markets/news";
            }
            else
            {
                var s = await AskAsync(new GetInvestmentStockQuery(scope), ct);
                foreach (var f in (s.Filings ?? []).Where(f => f.FiledOn >= since))
                {
                    items.Add((f.FiledOn, new { kind = "filing", symbols = new[] { s.Symbol }, filing = Filing(f) }));
                }
                foreach (var i in (s.Insiders ?? []).Where(i => i.Date >= since))
                {
                    items.Add((i.Date, new { kind = "insider trade", date = Day(i.Date), name = i.Name, trade = i.Kind, provider = From.Finnhub, facts = Facts(F("Shares", i.Shares, Units.Shares), F("Price", i.Price, Units.Usd)) }));
                }
                foreach (var d in new[] { s.LastDividend, s.NextDividend }.OfType<DividendModel>().Where(d => d.ExDate >= since))
                {
                    items.Add((d.ExDate, new { kind = d.ExDate > today ? "dividend coming" : "dividend", provider = From.Massive, dividend = Dividend(d) }));
                }
                foreach (var e in (s.Eps ?? []).Where(e => e.Period >= since.AddDays(-100)).Take(1))
                {
                    notes.Add($"Its last reported quarter ended {Day(e.Period)}; get_stock has the EPS.");
                }
                if (s.NextReport is { } next && next.Date <= today.AddDays(30))
                {
                    items.Add((next.Date, new { kind = "earnings coming", date = Day(next.Date), symbol = s.Symbol, provider = From.Finnhub, facts = Facts(F("EPS expected", next.EpsExpected, Units.Usd)) }));
                }
                news = await AskAsync(new GetInvestmentNewsQuery(Symbol: s.Symbol), ct);
                items.AddRange(await CongressUpdatesAsync(s.Symbol, since, ct));
                step = $"What's new in {s.Symbol}";
                link = $"/markets/stocks/{s.Symbol}";
            }

            var headlines = news.Items.Where(n => !n.Hidden && MarketTime.NewYorkDate(n.At) >= since).Take(MaxHeadlines)
                .Select(n => (MarketTime.NewYorkDate(n.At), (object)new
                {
                    kind = "headline",
                    at = Et(n.At),
                    symbols = n.Symbols,
                    source = n.Source,
                    headline = n.Headline,
                    news_url = n.Url,
                }));
            items.AddRange(headlines);
            if (news.Pending) notes.Add("Some headlines couldn't be asked for yet.");

            return (new
            {
                as_of = Day(today),
                since = Day(since),
                items = items.OrderByDescending(i => i.Date).Take(MaxUpdates).Select(i => i.Item).ToList(),
                nothing_found = items.Count == 0 ? true : (bool?)null,
                notes,
                link,
            }, step, null);
        }

        private static object Alert(AlertModel a, DateOnly day) => new
        {
            kind = a.Kind switch
            {
                AlertKinds.NewLow => "new 52-week low",
                AlertKinds.NewHigh => "new 52-week high",
                AlertKinds.NearHigh => "near its 52-week high",
                AlertKinds.BigMove => "big move today",
                AlertKinds.Reported => "reported earnings",
                AlertKinds.Filing => "filed an 8-K today",
                _ => a.Kind,
            },
            date = Day(a.ReportedOn ?? day),
            symbol = a.Symbol,
            held = a.Owned,
            provider = From.Finnhub,
            facts = Facts(F("Price", a.Price, Units.Usd), F("Change", Round2(a.Percent), Units.Percent), F("EPS reported", a.EpsActual, Units.Usd), F("EPS expected", a.EpsExpected, Units.Usd)),
            filing = a.Filing == null ? null : Filing(a.Filing),
        };

        // ---- the economy ----

        private async Task<(object, string, AssistantChart?)> EconomyAsync(CancellationToken ct)
        {
            var e = await AskAsync(new GetEconomyQuery(), ct);
            if (e.ProviderDown) return (new { provider = From.Fred, note = "FRED isn't answering and nothing is saved yet." }, "The economy", null);
            Credit(FredCredit);
            var notes = new List<string>();
            if (e.Stale) notes.Add($"FRED isn't answering; these are the figures saved{(e.SavedAt is DateTimeOffset at ? $" on {Day(MarketTime.NewYorkDate(at))}" : "")}.");
            return (new
            {
                provider = From.Fred,
                fed_target_range = e.FedRate == null ? null : new
                {
                    as_of = e.SavedAt is DateTimeOffset fetched ? Day(MarketTime.NewYorkDate(fetched)) : null,
                    set_on = e.FedRate.SetOn is DateOnly on ? Day(on) : null,
                    unchanged_since_before = e.FedRate.SetOn == null && e.FedRate.SetBefore is DateOnly before ? Day(before) : null,
                    facts = Facts(F("Low end", e.FedRate.Low, Units.Percent), F("High end", e.FedRate.High, Units.Percent)),
                },
                treasury_10_year = e.Treasury10 == null ? null : new
                {
                    date = Day(e.Treasury10.Date),
                    facts = Facts(F("Yield", e.Treasury10.Value, Units.Percent), F("A year before", e.Treasury10.YearEarlier, Units.Percent, Day(e.Treasury10.Date.AddYears(-1)))),
                },
                inflation = e.Inflation == null ? null : new
                {
                    date = e.Inflation.Month.ToString("yyyy-MM", CultureInfo.InvariantCulture),
                    month = e.Inflation.Month.ToString("MMMM yyyy", CultureInfo.InvariantCulture),
                    released_on = e.Inflation.ReleasedOn is DateOnly r ? Day(r) : null,
                    facts = Facts(F("Prices against a year before (CPI)", e.Inflation.Value, Units.Percent), F("Without food and energy (core CPI)", e.Inflation.Core, Units.Percent)),
                },
                unemployment = e.Unemployment == null ? null : new
                {
                    date = e.Unemployment.Month.ToString("yyyy-MM", CultureInfo.InvariantCulture),
                    month = e.Unemployment.Month.ToString("MMMM yyyy", CultureInfo.InvariantCulture),
                    released_on = e.Unemployment.ReleasedOn is DateOnly r2 ? Day(r2) : null,
                    facts = Facts(F("Unemployment rate", e.Unemployment.Value, Units.Percent)),
                },
                coming = e.Coming.Select(c => new { report = c.Name, date = c.Date is DateOnly d ? Day(d) : "not posted yet" }).ToList(),
                notes,
                link = "/markets/calendar",
            }, "The economy, from FRED", null);
        }

        // ---- facts ----

        /// <summary>One figure for the model: the only numbers a market answer may use</summary>
        /// <param name="Range">"low" or "high" for one end of a reported range: the answer checks want the two said together</param>
        private sealed record Fact(string Label, decimal Value, string Unit, string? Date = null, string? Provider = null, string? Range = null);

        private static Fact? F(string label, decimal? value, string unit, string? date = null, string? provider = null) =>
            value is decimal v ? new Fact(label, v, unit, date, provider) : null;

        private static List<Fact> Facts(params Fact?[] facts) => [.. facts.OfType<Fact>()];

        private static string Day(DateOnly d) => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

        private static string Et(DateTimeOffset at) => MarketTime.ToNewYork(at).ToString("yyyy-MM-dd h:mm tt", CultureInfo.InvariantCulture) + " ET";

        private static decimal? Round2(decimal? value) => value is decimal v ? Math.Round(v, 2, MidpointRounding.AwayFromZero) : null;
    }
}
