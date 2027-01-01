using Elysian.Application.Features.CongressTrades.Models;
using Elysian.Application.Features.Investments.Models;
using Elysian.Application.Features.Investments.Queries;
using Elysian.Application.Features.Scanners;
using Elysian.Application.Interfaces;

namespace Elysian.Application.Features.Briefings.Models
{
    // Market briefings (robsmitha.com docs/market-briefings-review.md). Code finds every event and writes every word;
    // a briefing is saved as it was built and never rewritten.

    /// <summary>What a digest can hold, each a switch on the settings page</summary>
    public static class BriefingSections
    {
        public const string Filings = "filings";
        public const string Earnings = "earnings";
        /// <summary>Big moves, close to close, and new 52-week highs and lows</summary>
        public const string Moves = "moves";
        public const string Insiders = "insiders";

        /// <summary>
        /// Large open-market sales by insiders in stocks someone holds, from the SEC's Form 4s, and not under a
        /// pre-planned trading plan (Phase 6). Off at first.
        /// </summary>
        public const string InsiderSales = "insider-sales";
        public const string Dividends = "dividends";
        public const string Economy = "economy";
        public const string Congress = "congress";
        /// <summary>One stock over the person's limit</summary>
        public const string Limits = "limits";
        /// <summary>Headlines published the same day as another item for the stock; off at first</summary>
        public const string Headlines = "headlines";

        /// <summary>
        /// A vote on passage of a bill a held company's own lobbying report names, in the first digest of a week (Phase 6,
        /// row 36). Off at first.
        /// </summary>
        public const string Lobbying = "lobbying";

        /// <summary>
        /// The person's scanner signals, new and closed (docs/market-daily-plan.md, Release 1). Off at first, and only on
        /// a site with scanners. A block of its own, not items: see <see cref="BriefingContent.Signals"/>.
        /// </summary>
        public const string Signals = "signals";

        /// <summary>
        /// The person's own checks on a stock, when one is met, and their days to look again (docs/market-daily-plan.md,
        /// Release 2). Off at first. A block of its own: see <see cref="BriefingContent.Reasons"/>.
        /// </summary>
        public const string Reasons = "reasons";

        public static readonly IReadOnlyList<string> All =
            [Filings, Earnings, Moves, Insiders, InsiderSales, Dividends, Economy, Congress, Lobbying, Limits, Headlines, Signals, Reasons];

        /// <summary>The starting set: everything but headlines</summary>
        public static readonly IReadOnlyList<string> Default = [Filings, Earnings, Moves, Insiders, Dividends, Economy, Congress, Limits];

        public static List<string> Parse(string? saved) =>
            [.. (saved ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Where(All.Contains).Distinct()];

        public static string Join(IEnumerable<string> sections) => string.Join(",", All.Where(sections.Contains));

        /// <summary>The sections that are about one stock: each can be left out for one stock ("stop telling me about ACME's moves")</summary>
        public static readonly IReadOnlyList<string> PerStock =
            [Filings, Earnings, Moves, Insiders, InsiderSales, Dividends, Lobbying, Limits, Headlines, Signals, Reasons];

        /// <summary>The section a line's kind belongs to</summary>
        public static string Of(string eventKind) => eventKind switch
        {
            BriefingEventKinds.Filing => Filings,
            BriefingEventKinds.EarningsResult or BriefingEventKinds.EarningsSoon => Earnings,
            BriefingEventKinds.BigMove or BriefingEventKinds.NewHigh or BriefingEventKinds.NewLow or BriefingEventKinds.IntradayMove => Moves,
            BriefingEventKinds.InsiderBuy or BriefingEventKinds.InsidersSeveral => Insiders,
            BriefingEventKinds.InsiderSale => InsiderSales,
            BriefingEventKinds.DividendDeclared or BriefingEventKinds.DividendChanged or BriefingEventKinds.DividendSpecial
                or BriefingEventKinds.ExDividendSoon or BriefingEventKinds.SplitSoon or BriefingEventKinds.SplitDay => Dividends,
            BriefingEventKinds.EconomyOut or BriefingEventKinds.EconomySoon => Economy,
            BriefingEventKinds.CongressTrades => Congress,
            BriefingEventKinds.LobbyingVote => Lobbying,
            BriefingEventKinds.OverLimit or BriefingEventKinds.BackUnderLimit => Limits,
            _ => Filings,
        };

        /// <summary>A section in words, as in "ACME's price moves"</summary>
        public static string Words(string section) => section switch
        {
            Filings => "8-K filings",
            Earnings => "earnings",
            Moves => "price moves and 52-week highs and lows",
            Insiders => "insider purchases",
            InsiderSales => "insider sales",
            Dividends => "dividends and splits",
            Limits => "portfolio limit",
            Headlines => "headlines",
            Economy => "economy",
            Congress => "Congress trades",
            Lobbying => "lobbying votes",
            Signals => "scanner signals",
            Reasons => "your reasons",
            _ => section,
        };
    }

    /// <summary>Why a briefing was skipped, late or not emailed</summary>
    public static class BriefingReasons
    {
        public const string NothingNew = "nothing-new";
        /// <summary>The person can't read their investments any more: no membership, no policy, or the module is off</summary>
        public const string NoAccess = "no-access";
        /// <summary>The sign-in address isn't the one that was confirmed</summary>
        public const string AddressChanged = "address-changed";
        /// <summary>Email is on, but no address has been confirmed</summary>
        public const string NotConfirmed = "not-confirmed";
        /// <summary>The site has no sender of its own, or no address for its links</summary>
        public const string NoSender = "no-sender";
        /// <summary>Email is off: page only</summary>
        public const string PageOnly = "page-only";
        /// <summary>Ready after its send-by time</summary>
        public const string TooLate = "too-late";
        /// <summary>Resend refused it, or the send couldn't be confirmed within 24 hours</summary>
        public const string SendFailed = "send-failed";
        public const string TurnedOff = "turned-off";
        public const string Failed = "build-failed";
        /// <summary>An alert past the person's most a day: on the page, and its events in the next digest</summary>
        public const string AlertCap = "alert-cap";
        /// <summary>A second alert about a stock already alerted that day: on the page, and its events in the next digest</summary>
        public const string SameStock = "same-stock";
    }

    /// <summary>
    /// The kinds of alert (docs/market-briefings-review.md, Part 2 §5), each a switch on the settings page. Alerts are
    /// only ever about a stock the person holds, and code writes every word of them.
    /// </summary>
    public static class BriefingAlertKinds
    {
        /// <summary>A serious 8-K: bankruptcy, a cybersecurity incident, a delisting notice, results that can't be relied on, a change in control</summary>
        public const string Filings = "filings";

        /// <summary>A move of 8% or more from the last close, and more than 3 times SPY's, while the market is open</summary>
        public const string Moves = "moves";

        /// <summary>Two or more insiders buying on the open market within 14 days, the newest filed today</summary>
        public const string Insiders = "insiders";

        public static readonly IReadOnlyList<string> All = [Filings, Moves, Insiders];
        public static readonly IReadOnlyList<string> Default = [Filings, Moves];

        /// <summary>The move from the last close that makes an alert, in percent, either way</summary>
        public const decimal MovePercent = 8m;

        /// <summary>…and how many times SPY's move it must be</summary>
        public const decimal TimesMarket = 3m;

        public static List<string> Parse(string? saved) =>
            [.. (saved ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Where(All.Contains).Distinct()];

        public static string Join(IEnumerable<string> kinds) => string.Join(",", All.Where(kinds.Contains));

        /// <summary>"serious filings", for "you get alerts for serious filings and …"</summary>
        public static string Words(string kind) => kind switch
        {
            Filings => "serious filings",
            Moves => "moves of 8% or more in a day",
            Insiders => "several insiders buying",
            _ => kind,
        };

        /// <summary>The digest section an alert kind's events belong to, for the person's mutes</summary>
        public static string Section(string kind) => kind switch
        {
            Moves => BriefingSections.Moves,
            Insiders => BriefingSections.Insiders,
            _ => BriefingSections.Filings,
        };
    }

    /// <summary>
    /// Everything a digest is built from, gathered as the person by the pages' own queries, so every check they make
    /// ran for this person this time. Lives only while a briefing is built; never saved.
    /// </summary>
    public record BriefingFacts
    {
        /// <summary>The New York date the briefing is for</summary>
        public DateOnly Today { get; init; }
        public DateTimeOffset GatheredAt { get; init; }

        /// <summary>From the investments page, with every alert rule each stock matches</summary>
        public InvestmentsModel Investments { get; init; } = new();
        public FilingListModel? Filings { get; init; }
        public EarningsModel? Earnings { get; init; }
        public EconomyModel? Economy { get; init; }

        /// <summary>False when the site isn't covered by the trade data licence: no Congress section and no "not checked" line</summary>
        public bool CongressLicensed { get; init; }

        /// <summary>Trades in held or watched stocks disclosed since the briefing's start. Only counts and tickers are kept.</summary>
        public List<TradeModel> CongressTrades { get; init; } = [];

        /// <summary>When the trades were last read in full; null while the first read is under way</summary>
        public DateTimeOffset? CongressAsOf { get; init; }

        /// <summary>Insiders' trades in held and watched stocks, newest first</summary>
        public Dictionary<string, IReadOnlyList<InsiderTrade>> Insiders { get; init; } = [];

        /// <summary>Stocks whose insider trades couldn't be refreshed: Finnhub's limit, or no answer</summary>
        public List<string> InsidersNotChecked { get; init; } = [];
        public bool InsidersProviderFailed { get; init; }

        /// <summary>Saved dividends of held and watched stocks going ex within about a year either side, oldest first</summary>
        public List<CorporateDividend> Dividends { get; init; } = [];

        /// <summary>Each big mover's sector fund and its change on the same session, when known (Phase 6, row 22)</summary>
        public Dictionary<string, SectorMove> SectorMoves { get; init; } = [];

        /// <summary>Votes on passage of bills held companies' lobbying reports name, last week's, for the first digest of a week (Phase 6)</summary>
        public List<LobbyingVoteModel> LobbyingVotes { get; init; } = [];

        /// <summary>Insiders' own Form 4s as the market-watch job read them, by symbol: roles, the pre-planned box and sales (Phase 6)</summary>
        public Dictionary<string, IReadOnlyList<InsiderForm>> InsiderForms { get; init; } = [];

        /// <summary>Splits still to come (or today's), as the actions job last saw them, by symbol (Phase 6)</summary>
        public Dictionary<string, IReadOnlyList<CorporateSplit>> AnnouncedSplits { get; init; } = [];

        /// <summary>Held stocks' headlines, when the headlines section is on</summary>
        public NewsModel? News { get; init; }

        /// <summary>Scanner signals found or closed lately; null when the section is off or the site has no scanners</summary>
        public BriefingSignalFacts? Signals { get; init; }

        /// <summary>What code found in the person's notes on their stocks; null when the section is off</summary>
        public IReadOnlyList<StockReasonFact>? Reasons { get; init; }

        /// <summary>Last week's moves of today's holdings, for the first digest of a week</summary>
        public LastWeekFacts? LastWeek { get; init; }
    }

    /// <param name="Unfinished">The last market day's scan should be done by now and isn't</param>
    public record BriefingSignalFacts(IReadOnlyList<BriefingSignalFact> Signals, bool Unfinished);

    /// <param name="FoundOn">The New York date the scan wrote it</param>
    /// <param name="ClosedOn">The New York date the scan closed it; null while it's open</param>
    /// <param name="MarketChangePercent">SPY's change over the days it was held</param>
    /// <param name="Record">Its scanner's live record</param>
    public record BriefingSignalFact(SignalLineModel Line, DateOnly FoundOn, DateOnly? ClosedOn, decimal? MarketChangePercent, ScanRecordModel? Record);

    /// <param name="Moves">Each held symbol's closes at the week's ends (split-adjusted) and today's shares</param>
    /// <param name="StartWorth">Today's holdings at the start's closes</param>
    public record LastWeekFacts(DateOnly From, DateOnly To, decimal? StartWorth, List<LastWeekMove> Moves, List<string> LeftOut);

    public record LastWeekMove(string Symbol, string Name, decimal Shares, decimal StartClose, decimal EndClose, decimal? ChangePercent);

    /// <summary>
    /// What an alert check reads, gathered as the person: what they hold at live prices (only their own holdings and SPY
    /// are priced, not the watch list), the 8-Ks saved for the stocks they hold, and the insiders' trades saved for them.
    /// Lives only while the check runs; never saved.
    /// </summary>
    public record BriefingAlertFacts
    {
        public DateOnly Today { get; init; }
        public DateTimeOffset GatheredAt { get; init; }

        /// <summary>The holdings with their weights and today's change, the market's state and SPY's change; no watch list</summary>
        public InvestmentsModel Investments { get; init; } = new();

        /// <summary>Held stocks that split today: their change from the last close isn't a move</summary>
        public IReadOnlySet<string> SplitToday { get; init; } = new HashSet<string>();

        /// <summary>Each held stock's saved 8-Ks, with the time EDGAR accepted each when it's known</summary>
        public Dictionary<string, IReadOnlyList<CompanyFiling>> Filings { get; init; } = [];

        /// <summary>Each held stock's saved insider trades, newest first</summary>
        public Dictionary<string, IReadOnlyList<InsiderTrade>> Insiders { get; init; } = [];
    }

    /// <summary>"Stop telling me about this": a section left out for one stock, as "moves:ACME"</summary>
    public static class BriefingMutes
    {
        public static string Key(string section, string symbol) => $"{section}:{symbol}";
    }

    /// <summary>The kind of thing a line tells, for the preview text, the page's grouping and the ledger</summary>
    public static class BriefingEventKinds
    {
        public const string Filing = "filing";
        public const string EarningsResult = "earnings-result";
        public const string EarningsSoon = "earnings-soon";
        public const string BigMove = "big-move";
        public const string NewHigh = "new-high";
        public const string NewLow = "new-low";
        public const string InsiderBuy = "insider-buy";
        public const string InsidersSeveral = "insiders-several";
        public const string DividendDeclared = "dividend-declared";
        public const string DividendChanged = "dividend-changed";
        public const string DividendSpecial = "dividend-special";
        public const string ExDividendSoon = "ex-dividend-soon";

        /// <summary>A vote on passage of a bill the company's lobbying report names (Phase 6, row 36)</summary>
        public const string LobbyingVote = "lobbying-vote";

        /// <summary>A large open-market sale, from the SEC's Form 4 (Phase 6)</summary>
        public const string InsiderSale = "insider-sale";

        /// <summary>A split still to come, told once; and on its day (Phase 6)</summary>
        public const string SplitSoon = "split-soon";
        public const string SplitDay = "split-day";
        public const string EconomySoon = "economy-soon";
        public const string EconomyOut = "economy-out";
        public const string CongressTrades = "congress-trades";
        public const string OverLimit = "over-limit";
        public const string BackUnderLimit = "under-limit";

        /// <summary>An alert: a held stock 8% or more from its last close while the market is open</summary>
        public const string IntradayMove = "intraday-move";
    }

    public static class BriefingTopics
    {
        public const string Stock = "stock";
        public const string Portfolio = "portfolio";
        public const string Economy = "economy";
        public const string Congress = "congress";
    }

    /// <summary>"Update:" when an event's facts changed since it was told; "Corrected:" when a source changed them</summary>
    public static class BriefingMarks
    {
        public const string Update = "Update";
        public const string Corrected = "Corrected";
    }

    /// <summary>
    /// The frozen briefing, saved as JSON on its row: every item with its facts as words, sources and links, and the
    /// lines around them. The email and the page are both made from it, so they can't disagree.
    /// </summary>
    public record BriefingContent
    {
        public const int CurrentVersion = 1;

        public int Version { get; init; } = CurrentVersion;
        public string Kind { get; init; } = "";

        /// <summary>The New York date it is for</summary>
        public DateOnly Date { get; init; }
        public DateTimeOffset CoversFrom { get; init; }
        public DateTimeOffset CoversTo { get; init; }
        public DateTimeOffset BuiltAt { get; init; }

        /// <summary>The trading day the prices are from</summary>
        public DateOnly? PricesFrom { get; init; }

        /// <summary>"Prices are Monday's close."</summary>
        public string? PricesLine { get; init; }

        /// <summary>Lines at the top: an early close, a market closed today</summary>
        public List<string> Notes { get; init; } = [];

        /// <summary>Every item, in order; the first <see cref="EmailCount"/> are in the email</summary>
        public List<BriefingItemModel> Items { get; init; } = [];
        public int EmailCount { get; init; }

        /// <summary>The first digest of a week: the three holdings that moved the portfolio most last week</summary>
        public List<string> LastWeek { get; init; } = [];

        /// <summary>"This week" on the first digest of a week, otherwise "Coming up"</summary>
        public string ComingTitle { get; init; } = "Coming up";
        public List<ComingModel> Coming { get; init; } = [];

        /// <summary>What couldn't be checked, by source and time: never "nothing found"</summary>
        public List<string> NotChecked { get; init; } = [];

        /// <summary>The sources it used, for the credits line</summary>
        public List<string> Sources { get; init; } = [];

        /// <summary>It holds Congress trade data: the provider's credit goes at the top and beside the item</summary>
        public bool CongressCredit { get; init; }

        /// <summary>It holds figures from FRED: the notice FRED asks for goes at the foot</summary>
        public bool FredNotice { get; init; }

        /// <summary>The one-line "nothing new" briefing: no items</summary>
        public string? NothingNewLine { get; init; }

        public string Subject { get; init; } = "";
        public string Preview { get; init; } = "";

        /// <summary>The assistant's one line at the top, checked against the emailed items' facts; null when code wrote it</summary>
        public string? Summary { get; init; }

        /// <summary>Which version went out: <see cref="BriefingWriters"/>; null for one with no items, or from before Phase 3</summary>
        public string? WrittenBy { get; init; }

        /// <summary>Why code wrote it when the assistant could have: <see cref="BriefingWritingNotes"/></summary>
        public string? WritingNote { get; init; }

        /// <summary>
        /// An alert's "why you got this": the kinds that are on, which alert of the day it is, and what the next digest
        /// does with it. Written by code; null for a digest.
        /// </summary>
        public string? Why { get; init; }

        /// <summary>An alert held back (past the day's most, or a second about the same stock): why it wasn't emailed</summary>
        public string? HeldLine { get; init; }

        /// <summary>A topic's run (Phase 5): its update, story and threads. Null for a digest or an alert.</summary>
        public TopicRunContent? Topic { get; init; }

        /// <summary>A digest's topic updates: runs for the digest, and runs whose own email couldn't go, each carried once</summary>
        public List<TopicCarryModel> TopicUpdates { get; init; } = [];

        /// <summary>
        /// A digest's scanner signals, written by code. Beside the items and never in them: the writer is sent only items,
        /// so nothing here reaches the model.
        /// </summary>
        public SignalsBlockModel? Signals { get; init; }

        /// <summary>The person's checks met since the last digest, and days to look again: beside the items for the same reason</summary>
        public ReasonsBlockModel? Reasons { get; init; }

        /// <summary>The night's scanner results, when this is a scanner briefing: written by code, and never sent to the writer</summary>
        public ScanBriefingModel? Scan { get; init; }
    }

    /// <summary>
    /// The numbers a digest's blocks go by when they're marked Useful or Not useful, as items go by theirs. Far above any
    /// item's: a digest has one item a stock.
    /// </summary>
    public static class BriefingBlocks
    {
        public const int Signals = 191;
        public const int Reasons = 192;
    }

    public record ReasonsBlockModel(List<BriefingReasonModel> Items);

    /// <param name="Text">What code found. Never the person's own words: a digest is emailed.</param>
    /// <param name="Hash">The day it was first known</param>
    public record BriefingReasonModel(string Symbol, string Text, string Key, string Hash);

    public record SignalsBlockModel
    {
        public List<BriefingSignalModel> New { get; init; } = [];
        public int MoreNew { get; init; }
        public List<BriefingSignalModel> Closed { get; init; } = [];
        public int MoreClosed { get; init; }

        /// <summary>"Last night's scan hasn't finished …"</summary>
        public string? Note { get; init; }

        /// <summary>What the digest records as told, the ones only counted included</summary>
        public List<string> Keys { get; init; } = [];

        public int Count => New.Count + MoreNew + Closed.Count + MoreClosed;
    }

    /// <param name="Text">The signal in one line, with its scanner's record when it's new</param>
    public record BriefingSignalModel(int SignalId, string Symbol, string Text);

    /// <summary>A topic's update as a digest carries it: its title, what's new, and its first items, linking to its own page</summary>
    public record TopicCarryModel
    {
        /// <summary>Its most items in a digest's email; the rest are on its page</summary>
        public const int MostLines = 3;

        public string Id { get; init; } = "";
        public int TopicId { get; init; }
        public string Title { get; init; } = "";
        public int NewCount { get; init; }
        public DateOnly Date { get; init; }

        /// <summary>"New: …", "Changed: …", as the run's checked items say them</summary>
        public List<string> Lines { get; init; } = [];
        public int More { get; init; }
        public bool WebUsed { get; init; }

        /// <summary>What a digest records to carry it once: "topic-run:{its public id}"</summary>
        public string Key => $"topic-run:{Id}";
    }

    /// <summary>Who wrote a briefing's short text</summary>
    public static class BriefingWriters
    {
        public const string Assistant = "assistant";
        public const string Code = "code";
    }

    /// <summary>Why a digest went out as code wrote it</summary>
    public static class BriefingWritingNotes
    {
        /// <summary>The person turned it off, or the host did</summary>
        public const string Off = "off";

        /// <summary>The person's monthly limit was reached</summary>
        public const string Limit = "limit";

        /// <summary>The site's monthly limit was reached</summary>
        public const string SiteLimit = "site-limit";

        /// <summary>The assistant's version failed a check, twice</summary>
        public const string Checks = "checks";

        /// <summary>The model declined to write it</summary>
        public const string Refused = "refused";

        /// <summary>It took too long</summary>
        public const string Time = "time";

        /// <summary>The model couldn't be reached</summary>
        public const string Error = "error";
    }

    /// <param name="Date">Its date</param>
    /// <param name="Text">"CPI, 8:30 AM ET", "Fabrikam Software (FBKM, watch list) reports after the close"</param>
    public record ComingModel(DateOnly Date, string Text);

    /// <summary>
    /// One item: one stock, the economy, Congress or the portfolio, with a line for each event. The heading and the
    /// relation come from code, as every word here does.
    /// </summary>
    public record BriefingItemModel
    {
        public int Number { get; init; }

        /// <summary>1 serious, 2 an event, 3 a reminder</summary>
        public int Tier { get; init; }
        public string Topic { get; init; } = BriefingTopics.Stock;
        public string? Symbol { get; init; }
        public string? Name { get; init; }

        /// <summary>"ACME", "Northwind Bank, NWBK", "Economy", "Congress"</summary>
        public string Heading { get; init; } = "";

        /// <summary>"you hold it, 12% of your portfolio", "on your watch list"; null for the economy and Congress</summary>
        public string? Relation { get; init; }
        public bool Owned { get; init; }
        public List<BriefingLineModel> Lines { get; init; } = [];

        /// <summary>Where to read more: sec.gov, the stock's page, the calendar, the Congress page</summary>
        public List<BriefingLinkModel> Links { get; init; } = [];

        /// <summary>The stock as it was when the briefing was built, for "then and now" on the page</summary>
        public StockThenModel? Then { get; init; }

        /// <summary>Headlines about the stock published the same day as one of its lines; untrusted text, shown in quotes</summary>
        public List<HeadlineModel> Headlines { get; init; } = [];

        /// <summary>Tickers in a Congress item, with how many newly disclosed trades each</summary>
        public List<TickerCountModel> Tickers { get; init; } = [];

        /// <summary>
        /// The assistant's short version of the lines (up to 60 words), checked against this item's own facts; null when
        /// code wrote it. The email shows it in place of the lines, and the page shows both.
        /// </summary>
        public string? Written { get; init; }
    }

    /// <summary>One event, told in words code wrote</summary>
    /// <param name="Key">The event, for the ledger: "8k:000123456727000012"</param>
    /// <param name="Hash">Its facts as told</param>
    /// <param name="Text">The sentence on its own</param>
    /// <param name="Also">The sentence after another line of the same day: "it closed down 4.1%, while SPY rose 0.3%"</param>
    /// <param name="Source">"8-K, filed Jan 11. SEC EDGAR."</param>
    /// <param name="Mark">Update or Corrected, or null</param>
    public record BriefingLineModel(string Key, string Hash, string Kind, DateOnly Date, string Text, string? Also, string Source, string? Mark = null)
    {
        public int Tier { get; init; } = 2;

        /// <summary>A reminder of something to come: never the reason a digest is sent</summary>
        public bool Reminder { get; init; }

        /// <summary>A small item: held up to 3 market days for a digest that's sent anyway</summary>
        public bool Small { get; init; }

        /// <summary>What a correction corrects: the briefing and item that told it, and what it said</summary>
        public CorrectionRefModel? Corrects { get; init; }

        /// <summary>More events the line tells, such as each newly disclosed trade in a Congress line, told with it</summary>
        public List<string> MoreKeys { get; init; } = [];

        /// <summary>Every event the line tells</summary>
        public IEnumerable<string> Keys => MoreKeys.Prepend(Key);
    }

    public record CorrectionRefModel(int BriefingId, int ItemNumber, string Was);

    /// <summary>A vote on passage of a bill a company's own lobbying report named</summary>
    /// <param name="Client">The client's name as LDA writes it</param>
    /// <param name="Quarter">The report's quarter, "Q3 2026"</param>
    /// <param name="Bill">"H.R. 1234"</param>
    /// <param name="ReportUrl">The report on LDA.gov</param>
    public record LobbyingVoteModel(string Symbol, string Client, string Quarter, string Bill, string Chamber, DateOnly Date, string Question, string? Result,
        int Yes, int No, string? VoteUrl, string? ReportUrl, int VoteId);

    /// <param name="Href">A path on the site ("/markets/stocks/ACME") or a full https address (sec.gov)</param>
    public record BriefingLinkModel(string Label, string Href);

    /// <param name="Price">The last price when it was built</param>
    /// <param name="PriceDate">Its trading day</param>
    /// <param name="Shares">The person's shares then; null when not held. Only on the page, or in an email with amounts on.</param>
    public record StockThenModel(decimal? Price, DateOnly? PriceDate, decimal? DayChangePercent, decimal? Shares, decimal? Worth, decimal? WeightPercent);

    public record HeadlineModel(string Headline, string Site, DateTimeOffset At, string Url);

    public record TickerCountModel(string Ticker, int Trades);

    // ---- The pages

    /// <summary>The Briefings settings page</summary>
    public record BriefingSettingsModel
    {
        /// <summary>The site is set up for briefings (Briefings:Tenants)</summary>
        public bool Available { get; init; }

        public bool On { get; init; }
        public bool EmailOn { get; init; }

        /// <summary>"mon" to "fri"</summary>
        public List<string> Days { get; init; } = [];

        /// <summary>"07:30", New York time</summary>
        public string SendAt { get; init; } = "07:30";
        public string TimeZone { get; init; } = "America/New_York";
        public List<string> Sections { get; init; } = [];

        /// <summary>5 (short) or 8 (normal) items in an email</summary>
        public int Length { get; init; } = 8;
        public bool NothingNewLine { get; init; }
        public bool ShowAmounts { get; init; }
        public decimal HoldingMovePercent { get; init; }
        public decimal WatchMovePercent { get; init; }
        public decimal InsiderMinDollars { get; init; }
        public decimal InsiderMinPercent { get; init; }
        public decimal StockLimitPercent { get; init; }

        /// <summary>The sign-in address, masked: "y•••@example.com"; null when the account has none</summary>
        public string? Address { get; init; }

        /// <summary>The sign-in address is the one a code confirmed</summary>
        public bool Confirmed { get; init; }
        public DateTimeOffset? ConfirmedAt { get; init; }

        /// <summary>An address was confirmed, but the sign-in address has changed since: email stopped until it's confirmed again</summary>
        public bool AddressChanged { get; init; }

        /// <summary>A code is waiting, until then</summary>
        public DateTimeOffset? CodeExpiresAt { get; init; }

        /// <summary>The site has its own sender and an address for links: without them nothing is emailed</summary>
        public bool CanEmail { get; init; }

        public DateTimeOffset? NextDueAt { get; init; }

        /// <summary>When the 5-minute sweep last looked at this person</summary>
        public DateTimeOffset? CheckedAt { get; init; }

        /// <summary>Why briefings stopped by themselves ("no-access"), until turned on again</summary>
        public string? PausedReason { get; init; }

        /// <summary>The newest first, up to 30</summary>
        public List<PastBriefingModel> Past { get; init; } = [];

        /// <summary>Sections left out for one stock, newest first</summary>
        public List<BriefingMuteModel> Mutes { get; init; } = [];

        /// <summary>This month, New York time</summary>
        public int MonthBriefings { get; init; }
        public int MonthEmailed { get; init; }

        /// <summary>The assistant writes the digest's short text (the person's switch)</summary>
        public bool AiWriting { get; init; }

        /// <summary>The host lets the assistant write digests at all (Briefings:Writing)</summary>
        public bool WritingAvailable { get; init; }

        /// <summary>The person's monthly limit for the assistant's writing, in dollars, and the choices for it</summary>
        public decimal MonthlyLimit { get; init; }
        public List<decimal> LimitChoices { get; init; } = [];

        /// <summary>What the assistant's writing has cost the person this month, from the ledger</summary>
        public decimal MonthSpent { get; init; }

        /// <summary>The person's limit is reached: digests are written by code until <see cref="LimitResetsOn"/></summary>
        public bool LimitReached { get; init; }

        /// <summary>The site's limit is reached, which stops everyone's writing this month</summary>
        public bool SiteLimitReached { get; init; }

        /// <summary>The 1st of next month, New York time</summary>
        public DateOnly LimitResetsOn { get; init; }

        /// <summary>This month's digests written by the assistant, and those that went out as code wrote them when it could have written them</summary>
        public int MonthWritten { get; init; }
        public int MonthFallbacks { get; init; }

        /// <summary>Alerts are emailed (Phase 4)</summary>
        public bool AlertsOn { get; init; }

        /// <summary>The kinds on, from <see cref="BriefingAlertKinds"/></summary>
        public List<string> AlertKinds { get; init; } = [];

        /// <summary>The most emailed in a day, 1 to 5</summary>
        public int AlertsPerDay { get; init; } = 3;

        /// <summary>"21:00" and "07:00", New York time, and the choices for each</summary>
        public string QuietFrom { get; init; } = "21:00";
        public string QuietTo { get; init; } = "07:00";
        public List<string> QuietFromChoices { get; init; } = [];
        public List<string> QuietToChoices { get; init; } = [];

        /// <summary>The night's scanner results are emailed</summary>
        public bool ScansOn { get; init; }

        /// <summary>Scanners run for this site, so there are results to email</summary>
        public bool ScansAvailable { get; init; }

        /// <summary>The person has a scanner turned on: with none, there is nothing to email</summary>
        public bool AnyScannerOn { get; init; }

        /// <summary>Alerts emailed today (New York), and this month; and those held back this month</summary>
        public int AlertsToday { get; init; }
        public int MonthAlerts { get; init; }
        public int MonthAlertsHeld { get; init; }
    }

    /// <param name="Id">The briefing's public id, for its page; null for one with no page (skipped)</param>
    /// <param name="Items">Its updates</param>
    /// <param name="Useful">Items the person marked Useful, and Not useful</param>
    public record PastBriefingModel(string? Id, string Kind, string Period, DateOnly Date, string State, string? Reason, int Items,
        DateTimeOffset? DeliveredAt, DateTimeOffset? BuiltAt, int Useful = 0, int NotUseful = 0);

    /// <param name="Words">"ACME's price moves and 52-week highs and lows"</param>
    public record BriefingMuteModel(string Section, string Symbol, string Words, DateTimeOffset CreatedAt);

    /// <summary>The full briefing page: the briefing as it was sent, and what has changed since</summary>
    public record BriefingPageModel
    {
        public string Id { get; init; } = "";
        public string Kind { get; init; } = "";
        public string State { get; init; } = "";
        public string? Reason { get; init; }
        public DateTimeOffset? DeliveredAt { get; init; }

        /// <summary>It went by email</summary>
        public bool Emailed { get; init; }
        public BriefingContent Content { get; init; } = new();

        /// <summary>Corrections made after it was sent, beside the items they correct</summary>
        public List<CorrectionModel> Corrections { get; init; } = [];

        /// <summary>Prices now, for "then and now"; null when they couldn't be had</summary>
        public NowModel? Now { get; init; }

        /// <summary>The person's marks, by item</summary>
        public List<BriefingMarkModel> Marks { get; init; } = [];

        /// <summary>Questions to ask about the whole briefing, and about each item, written by code from what the items are</summary>
        public List<string> Starters { get; init; } = [];
        public List<ItemStartersModel> ItemStarters { get; init; } = [];

        /// <summary>Kept conversations asked from this briefing, newest first; only when the person keeps their history</summary>
        public List<BriefingQuestionModel> Questions { get; init; } = [];

        /// <summary>An alert's page: the person's other alerts that day, emailed or held back, oldest first</summary>
        public List<PastBriefingModel> SameDay { get; init; } = [];
    }

    public record BriefingMarkModel(int Item, bool Useful);

    public record ItemStartersModel(int Item, List<string> Questions);

    /// <param name="Id">The kept conversation, to open in the drawer</param>
    public record BriefingQuestionModel(Guid Id, string Title, DateTimeOffset LastAt);

    public record CorrectionModel(int ItemNumber, DateTimeOffset CorrectedAt, string Was, string Now);

    /// <param name="At">When the prices are from</param>
    public record NowModel(DateTimeOffset? At, List<NowPriceModel> Prices);

    /// <summary>
    /// A stock's price now, beside the briefing's. No change between the two is worked out here: a split in between
    /// would make it wrong, and the page shows both prices with their dates.
    /// </summary>
    public record NowPriceModel(string Symbol, decimal Price, decimal? DayChangePercent, decimal? Worth);

    /// <summary>What a stop link may do: say which emails it stops, and nothing else</summary>
    /// <param name="Kind">"digest"; null when the link isn't known</param>
    public record BriefingStopModel(string? Kind, bool Stopped);
}
