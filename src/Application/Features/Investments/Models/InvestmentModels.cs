namespace Elysian.Application.Features.Investments.Models
{
    // What the Investments page shows (robsmitha.com docs/investments-plan.md). Amounts are dollars; a null means
    // "not known" and is shown as a dash, never as zero.

    public static class PriceSources
    {
        /// <summary>A price from the market data provider, as fresh as the rules allow</summary>
        public const string Live = "live";

        /// <summary>The last price saved, because a newer one couldn't be had</summary>
        public const string LastKnown = "last-known";

        /// <summary>The brokerage's own price, from its last sync through Plaid</summary>
        public const string Bank = "bank";
    }

    public static class EarningsHours
    {
        public const string BeforeOpen = "before-open";
        public const string AfterClose = "after-close";
    }

    public static class HoldingKinds
    {
        public const string Stock = "stock";
        public const string Fund = "fund";
        public const string MutualFund = "mutual-fund";
        public const string Cash = "cash";
        public const string Other = "other";
    }

    /// <param name="Session">The provider's session name, or null when worked out from the clock</param>
    /// <param name="SessionDate">The New York trading day the prices' "today" belongs to</param>
    /// <param name="Known">False when the provider couldn't be asked and this is a guess from the clock</param>
    public record MarketStateModel(bool IsOpen, string? Session, string? Holiday, DateOnly SessionDate, bool Known);

    public record SharesAsOfModel(string Institution, DateTimeOffset SyncedAt);

    public record HoldingAccountModel(string Name, string? Mask, decimal Shares, decimal Worth);

    /// <param name="At">Where the price sits, 0 at the low to 100 at the high</param>
    /// <param name="CostAt">Where the average cost sits, when it is inside the range</param>
    public record RangeModel(decimal Low, decimal High, decimal At, decimal? CostAt);

    public record HoldingRowModel
    {
        public string? Symbol { get; init; }
        public string Name { get; init; } = "";
        public string Kind { get; init; } = HoldingKinds.Other;
        public decimal Shares { get; init; }
        public decimal? Price { get; init; }
        public string PriceSource { get; init; } = PriceSources.Bank;
        public DateTimeOffset? PriceAsOf { get; init; }

        /// <summary>For a price from the bank: the day the bank priced it</summary>
        public DateOnly? BankPriceAsOf { get; init; }

        /// <summary>Why a holding isn't priced live, in words for the page</summary>
        public string? Note { get; init; }

        public decimal? DayChange { get; init; }
        public decimal? DayChangePercent { get; init; }
        public decimal Worth { get; init; }
        public decimal? CostBasis { get; init; }
        public decimal? Gain { get; init; }
        public decimal? GainPercent { get; init; }
        public decimal WeightPercent { get; init; }

        /// <summary>Where the price sits in its 52-week range; null until the page has it</summary>
        public RangeModel? Range52 { get; init; }

        public List<HoldingAccountModel> Accounts { get; init; } = [];
    }

    public record ForeignHoldingModel(string Name, decimal Value, string Currency);

    public record InvestmentTotalsModel
    {
        public decimal Worth { get; init; }

        /// <summary>Rows counted in Worth (holdings and other holdings)</summary>
        public int Count { get; init; }

        public decimal? DayChange { get; init; }
        public decimal? DayChangePercent { get; init; }

        /// <summary>Holdings that moved today but have no live price, so aren't in DayChange</summary>
        public List<string> DayLeavesOut { get; init; } = [];

        public decimal? SpyChangePercent { get; init; }

        /// <summary>DayChangePercent minus SpyChangePercent, in percentage points</summary>
        public decimal? VersusSpyPoints { get; init; }

        public decimal? Gain { get; init; }
        public decimal? GainPercent { get; init; }

        /// <summary>Holdings left out of Gain because what was paid for them isn't known</summary>
        public List<string> GainLeavesOut { get; init; } = [];

        /// <summary>Holdings in another currency, which can't be added to dollars</summary>
        public List<ForeignHoldingModel> LeftOutForeign { get; init; } = [];
    }

    public record InvestmentsModel
    {
        public MarketStateModel Market { get; init; } = null!;
        public DateTimeOffset? PricesAsOf { get; init; }
        public List<SharesAsOfModel> SharesAsOf { get; init; } = [];
        public InvestmentTotalsModel Totals { get; init; } = new();

        /// <summary>Holdings priced live, biggest first (the page re-sorts)</summary>
        public List<HoldingRowModel> Holdings { get; init; } = [];

        /// <summary>Cash and holdings counted at the bank's value</summary>
        public List<HoldingRowModel> Other { get; init; } = [];

        /// <summary>Stocks and funds being watched, in the order they were added</summary>
        public List<WatchRowModel> Watch { get; init; } = [];

        /// <summary>The stocks the person has written a reason for owning or watching (docs/market-daily-plan.md, Release 2)</summary>
        public List<string> ReasonsWritten { get; init; } = [];

        /// <summary>At most five things worth a look, most important first</summary>
        public List<AlertModel> Alerts { get; init; } = [];

        /// <summary>Parts still being fetched: "quotes", "ranges", "earnings"</summary>
        public List<string> Pending { get; init; } = [];

        /// <summary>When to ask again for the pending parts</summary>
        public int? RetryAfterSeconds { get; init; }

        /// <summary>How often to refresh while the page is open; null while the market is closed</summary>
        public int? RefreshAfterSeconds { get; init; }

        /// <summary>True when the market data provider didn't answer, so some prices are older than they should be</summary>
        public bool ProviderDown { get; init; }
    }

    public static class PendingParts
    {
        public const string Quotes = "quotes";
        public const string Ranges = "ranges";
        public const string Earnings = "earnings";
        public const string Filings = "filings";
    }

    public record WatchRowModel
    {
        public string Symbol { get; init; } = "";
        public string Name { get; init; } = "";

        /// <summary>"stock" or "fund"</summary>
        public string Kind { get; init; } = HoldingKinds.Stock;

        public decimal? Price { get; init; }
        public string PriceSource { get; init; } = PriceSources.LastKnown;
        public DateTimeOffset? PriceAsOf { get; init; }
        public decimal? DayChangePercent { get; init; }

        /// <summary>Change over 52 weeks to the last close</summary>
        public decimal? YearChangePercent { get; init; }

        public RangeModel? Range52 { get; init; }

        /// <summary>Also held in a linked brokerage, so it is in Holdings too</summary>
        public bool Owned { get; init; }

        /// <summary>Why there is no price, in words for the page</summary>
        public string? Note { get; init; }
    }

    public static class AlertKinds
    {
        public const string NewLow = "new-low";
        public const string NewHigh = "new-high";
        public const string Reported = "reported";
        public const string NearHigh = "near-high";
        public const string BigMove = "big-move";
        public const string Filing = "filing";
    }

    /// <summary>
    /// Something worth a look about one symbol. The page writes the sentence from these numbers.
    /// </summary>
    /// <param name="Percent">new-low, new-high and big-move: today's change. near-high: how far below the 52-week high.</param>
    /// <param name="ReportedOn">reported: the day the report came out</param>
    /// <remarks>filing: Percent is today's change, and <see cref="Filing"/> says what was filed</remarks>
    public record AlertModel(string Symbol, string Kind, bool Owned, decimal? Price, decimal? Percent, decimal? EpsActual,
        decimal? EpsExpected, DateOnly? ReportedOn)
    {
        /// <summary>filing: the 8-K, its most important item first</summary>
        public FilingModel? Filing { get; init; }

        /// <summary>reported: revenue and analysts' estimate of it, in dollars, when Finnhub has them</summary>
        public decimal? RevenueActual { get; init; }
        public decimal? RevenueExpected { get; init; }
    }

    /// <param name="Text">What it says, to follow the symbol: "had a director or officer leave or join"</param>
    public record FilingItemModel(string Code, string Text);

    /// <summary>An 8-K with something to say. <paramref name="Url"/> is its document on sec.gov.</summary>
    /// <param name="Amended">An 8-K/A: it corrects or adds to an earlier one</param>
    public record FilingModel(DateOnly FiledOn, string Form, bool Amended, List<FilingItemModel> Items, string Url);

    /// <summary>One 8-K in the Markets News page's list of filings</summary>
    /// <param name="Symbols">The stocks it's about: share classes of one company (GOOG and GOOGL) file once for both</param>
    /// <param name="Owned">One of them is held, not only watched</param>
    public record FilingListItemModel(List<string> Symbols, bool Owned, FilingModel Filing);

    /// <summary>The 8-Ks of every stock someone holds or watches (funds don't file them), newest first</summary>
    public record FilingListModel
    {
        public List<FilingListItemModel> Items { get; init; } = [];

        /// <summary>Some companies' filings couldn't be asked for yet</summary>
        public bool Pending { get; init; }
        public int? RetryAfterSeconds { get; init; }
        public bool ProviderDown { get; init; }
    }

    /// <param name="Hour">"before-open", "after-close", or null when not given</param>
    public record UpcomingEarningsModel(string Symbol, string Name, bool Owned, DateOnly Date, string? Hour, decimal? EpsExpected);

    public record EarningsModel
    {
        /// <summary>Reports in the next 90 days, soonest first</summary>
        public List<UpcomingEarningsModel> Upcoming { get; init; } = [];

        /// <summary>Stocks with no report date in the next 90 days</summary>
        public List<string> NoDate { get; init; } = [];

        /// <summary>Some calendars couldn't be asked for yet</summary>
        public bool Pending { get; init; }

        public int? RetryAfterSeconds { get; init; }
    }

    public record SymbolResultModel(string Symbol, string Name, string Kind, bool Owned, bool Watching);

    public record SymbolSearchModel
    {
        public List<SymbolResultModel> Results { get; init; } = [];

        /// <summary>Set when the search couldn't be made yet because of the rate limit</summary>
        public int? RetryAfterSeconds { get; init; }

        public bool ProviderDown { get; init; }
    }

    public static class NewsFilters
    {
        public const string All = "all";
        public const string Holdings = "holdings";
        public const string Watch = "watch";
    }

    /// <param name="At">When it was published</param>
    /// <param name="Symbols">The asked-for symbols it is about</param>
    /// <param name="Hidden">One of the hidden phrases is in its headline</param>
    public record NewsItemModel(long Id, string Headline, string Source, DateTimeOffset At, string Url, List<string> Symbols, bool Hidden);

    /// <param name="UsingDefaults">No phrases of the person's own are saved</param>
    public record NewsFilterModel(List<string> Phrases, bool UsingDefaults, bool ShowHidden);

    public record NewsModel
    {
        /// <summary>Newest first, the hidden ones included and marked</summary>
        public List<NewsItemModel> Items { get; init; } = [];
        public NewsFilterModel Filter { get; init; } = new([], true, false);
        public int HiddenCount { get; init; }

        /// <summary>Some symbols' headlines couldn't be asked for yet</summary>
        public bool Pending { get; init; }
        public int? RetryAfterSeconds { get; init; }
        public bool ProviderDown { get; init; }
    }

    public static class InsiderKinds
    {
        public const string Purchase = "purchase";
        public const string Sale = "sale";
        public const string Award = "award";
        public const string OptionsUsed = "options-used";
        public const string TaxWithheld = "tax-withheld";
        public const string Gift = "gift";
        public const string Other = "other";
    }

    public static class KeyNumberUnits
    {
        public const string Dollars = "dollars";
        public const string Percent = "percent";
        public const string Ratio = "ratio";
    }

    /// <summary>The parts of a stock's page that can be waiting on Finnhub's limit</summary>
    public static class StockParts
    {
        public const string Quote = "quote";
        public const string Returns = "returns";
        public const string Profile = "profile";
        public const string Eps = "eps";
        public const string Ratings = "ratings";
        public const string Insiders = "insiders";
        public const string Earnings = "earnings";
        public const string Filings = "filings";
    }

    /// <param name="Source">live or last-known</param>
    public record StockQuoteModel(decimal Price, decimal? Change, decimal? ChangePercent, decimal? Low, decimal? High, DateTimeOffset At, string Source);

    /// <summary>What the person holds of it, worked out the same way as their row on the Investments page</summary>
    /// <param name="WeightPercent">Its share of everything in their linked brokerages</param>
    /// <param name="Note">Why it is at the brokerage's price, when it is</param>
    public record StockPositionModel(decimal Shares, decimal Worth, decimal WeightPercent, decimal? DayChange, decimal? CostBasis, decimal? Gain,
        decimal? GainPercent, decimal? AverageCost, string PriceSource, string? Note, List<HoldingAccountModel> Accounts,
        /// <summary>For a price from the bank: the day the bank priced it</summary>
        DateOnly? BankPriceAsOf = null);

    /// <param name="Label">5 days, 13 weeks, 26 weeks, This year or 52 weeks</param>
    /// <param name="Own">The stock's change in percent to the last close</param>
    /// <param name="Spy">The S&amp;P 500's (SPY's) over the same time</param>
    public record ReturnModel(string Label, decimal? Own, decimal? Spy);

    public record CloseModel(DateOnly Date, decimal Close);

    /// <summary>Trading days between these two closes that weren't saved</summary>
    public record CloseGapModel(DateOnly From, DateOnly To);

    /// <param name="Factor">4 for a 4-for-1 split; closes before it are divided by it</param>
    public record SplitModel(DateOnly Date, decimal Factor);

    /// <param name="State">ready, loading, not-on-massive, not-tracked or unavailable (see HistoryStates)</param>
    /// <param name="ReadyInMinutes">While loading, about how long until two years of closes are filled in</param>
    public record HistoryModel(string State, int? ReadyInMinutes);

    /// <param name="Amount">A share, as paid</param>
    /// <param name="Frequency">Times a year: 1, 2, 4 or 12; 0 or null when it isn't regular</param>
    /// <param name="Special">A one-off rather than a regular dividend</param>
    public record DividendModel(DateOnly ExDate, DateOnly? PayDate, decimal Amount, string Currency, int? Frequency, bool Special);

    public record EpsModel(DateOnly Period, decimal? Expected, decimal? Actual, decimal? SurprisePercent);

    public record NextReportModel(DateOnly Date, string? Hour, decimal? EpsExpected);

    /// <summary>Analysts' counts for a month, strong buy counted in buy and strong sell in sell</summary>
    public record RatingModel(DateOnly Period, int Buy, int Hold, int Sell);

    /// <param name="Before">The month 3 months before <paramref name="Now"/>, when Finnhub has it</param>
    public record RatingsModel(RatingModel Now, RatingModel? Before);

    public record KeyNumberModel(string Label, decimal? Value, string Unit);

    /// <param name="Shares">How many changed hands, always positive; <paramref name="Kind"/> says which way</param>
    public record InsiderTradeModel(string Name, string Kind, decimal Shares, decimal? Price, DateOnly Date);

    public record StockModel
    {
        public string Symbol { get; init; } = "";
        public string Name { get; init; } = "";
        public string? Exchange { get; init; }
        public string? Industry { get; init; }

        /// <summary>stock or fund. A fund has no EPS, ratings, key numbers or insiders.</summary>
        public string Kind { get; init; } = HoldingKinds.Stock;
        public MarketStateModel Market { get; init; } = new(false, null, null, default, false);
        public StockQuoteModel? Quote { get; init; }
        public decimal? SpyChangePercent { get; init; }
        public StockPositionModel? Position { get; init; }
        public bool Watching { get; init; }
        public List<ReturnModel> Returns { get; init; } = [];
        public RangeModel? Range52 { get; init; }

        /// <summary>Split-adjusted, oldest first, up to two years: from Massive, and Finnhub's for today until Massive's is in</summary>
        public List<CloseModel> Closes { get; init; } = [];
        public List<CloseGapModel> Gaps { get; init; } = [];
        public List<SplitModel> Splits { get; init; } = [];

        /// <summary>Whether two years of closes are in, or on their way</summary>
        public HistoryModel History { get; init; } = new(Interfaces.HistoryStates.Ready, null);

        /// <summary>The newest dividend that has gone ex-dividend, and a declared one still to; null when it pays none</summary>
        public DividendModel? LastDividend { get; init; }
        public DividendModel? NextDividend { get; init; }

        /// <summary>A stock's 8-Ks of the last 90 days that say something, newest first, from SEC EDGAR; null for a fund</summary>
        public List<FilingModel>? Filings { get; init; }

        /// <summary>Newest quarter first; null for a fund</summary>
        public List<EpsModel>? Eps { get; init; }
        public NextReportModel? NextReport { get; init; }
        public RatingsModel? Ratings { get; init; }
        public List<KeyNumberModel>? KeyNumbers { get; init; }

        /// <summary>Newest first, trades of shares only (not options)</summary>
        public List<InsiderTradeModel>? Insiders { get; init; }

        /// <summary>Shares insiders bought less shares they sold in the last 90 days</summary>
        public decimal? InsiderNet90Days { get; init; }

        public List<string> Pending { get; init; } = [];
        public int? RetryAfterSeconds { get; init; }
        public int? RefreshAfterSeconds { get; init; }
        public bool ProviderDown { get; init; }
    }

    /// <param name="SetOn">The day the range last changed</param>
    /// <param name="SetBefore">When no change was found in the days read back, the oldest of them</param>
    /// <param name="AsOf">FRED's newest day for the range: until it is past a decision, whether the range changed isn't known</param>
    public record FedRateModel(decimal Low, decimal High, DateOnly? SetOn, DateOnly? SetBefore, DateOnly? AsOf = null);

    /// <param name="Date">Its newest business day</param>
    /// <param name="YearEarlier">FRED's value on the same day a year before, or the business day before it</param>
    public record TreasuryModel(decimal Value, DateOnly Date, decimal? YearEarlier);

    /// <param name="Value">Percent against the same month a year before, as FRED works it out (units pc1)</param>
    /// <param name="Month">The first of the month it is for</param>
    /// <param name="ReleasedOn">The day the report with it came out</param>
    /// <param name="Core">Without food and energy, for the same month</param>
    public record InflationModel(decimal Value, DateOnly Month, DateOnly? ReleasedOn, decimal? Core);

    public record UnemploymentModel(decimal Value, DateOnly Month, DateOnly? ReleasedOn);

    /// <param name="ChangeThousands">Jobs added (or, below zero, lost) in the month, in thousands, as FRED works it out (units chg)</param>
    public record PayrollsModel(decimal ChangeThousands, DateOnly Month, DateOnly? ReleasedOn);

    /// <param name="Rate">Real GDP's change from the quarter before, at an annual rate, in percent (BEA's own figure)</param>
    /// <param name="Quarter">The first day of the quarter it is for</param>
    public record GdpModel(decimal Rate, DateOnly Quarter, DateOnly? ReleasedOn);

    /// <param name="Rate">The Atlanta Fed's GDPNow model estimate of real GDP growth for the quarter, at an annual rate</param>
    /// <param name="FetchedAt">When FRED gave it: GDPNow changes several times a month, and FRED's date is the quarter's</param>
    public record GdpNowModel(decimal Rate, DateOnly Quarter, DateTimeOffset FetchedAt);

    /// <summary>One figure as FRED gives it, with the one before (the week or day before) and a year before when kept</summary>
    /// <param name="Date">The day, or the week's end, it is for</param>
    public record EconomyFigureModel(decimal Value, DateOnly Date, decimal? Previous, DateOnly? PreviousDate, decimal? YearEarlier);

    public static class EconomyReports
    {
        public const string Cpi = "cpi";
        public const string Jobs = "jobs";
        public const string Pce = "pce";
        public const string Gdp = "gdp";
        public const string Fed = "fed";
    }

    /// <param name="Key">cpi, jobs, pce, gdp or fed</param>
    /// <param name="Date">Its next date; null when it isn't posted yet</param>
    public record EconomyReportModel(string Key, string Name, DateOnly? Date);

    /// <summary>The economy panel on the Investments page: every figure is one FRED gave, with its date</summary>
    public record EconomyModel
    {
        public FedRateModel? FedRate { get; init; }
        public TreasuryModel? Treasury10 { get; init; }
        public InflationModel? Inflation { get; init; }
        public UnemploymentModel? Unemployment { get; init; }

        // Phase 6 of the market briefings (robsmitha.com docs/market-briefings-review.md): for the digest and topics.
        // The Investments page doesn't show them yet.

        /// <summary>Payrolls: the jobs report's other figure</summary>
        public PayrollsModel? Payrolls { get; init; }

        /// <summary>PCE inflation, with core PCE as Core</summary>
        public InflationModel? Pce { get; init; }

        public GdpModel? Gdp { get; init; }
        public GdpNowModel? GdpNow { get; init; }

        /// <summary>The 2-year Treasury yield, in percent</summary>
        public TreasuryModel? Treasury2 { get; init; }

        /// <summary>First-time jobless claims for a week, seasonally adjusted (people)</summary>
        public EconomyFigureModel? JoblessClaims { get; init; }

        /// <summary>The 30-year fixed mortgage rate, Freddie Mac's weekly survey (percent)</summary>
        public EconomyFigureModel? Mortgage30 { get; init; }

        /// <summary>West Texas Intermediate crude oil, dollars a barrel</summary>
        public EconomyFigureModel? Oil { get; init; }

        /// <summary>Regular gasoline, the US average, dollars a gallon (weekly)</summary>
        public EconomyFigureModel? Gasoline { get; init; }

        /// <summary>Soonest first, dated ones first; always all five</summary>
        public List<EconomyReportModel> Coming { get; init; } = [];

        /// <summary>When the oldest figure shown was fetched</summary>
        public DateTimeOffset? SavedAt { get; init; }

        /// <summary>FRED isn't answering; these are the figures saved</summary>
        public bool Stale { get; init; }

        /// <summary>FRED isn't answering and nothing is saved</summary>
        public bool ProviderDown { get; init; }
        public int? RetryAfterSeconds { get; init; }
    }

    /// <summary>
    /// One symbol's moves between two dates (GetPriceMovesQuery). Percents are percents with their sign. Only the
    /// measures asked for are set; <see cref="Indexed"/> is for a chart and never goes to the model.
    /// </summary>
    public record SymbolMovesModel
    {
        public string Symbol { get; init; } = "";
        /// <summary>Its history was fetched for this question: nobody held or watched it</summary>
        public bool FetchedNow { get; init; }
        /// <summary>ok, not-kept, loading, or a WindowProblems value</summary>
        public string State { get; init; } = "";
        public int? ReadyInMinutes { get; init; }
        /// <summary>The first close read (the first saved, when the window starts before history)</summary>
        public DateOnly? HistoryStarts { get; init; }
        public DateOnly? LastSaved { get; init; }
        /// <summary>The closes the window actually starts and ends on</summary>
        public PriceWindow? Window { get; init; }
        /// <summary>Where the end close came from: "massive" (the official close) or Finnhub's quote, until Massive's arrives</summary>
        public string? EndSource { get; init; }
        public decimal? ChangePercent { get; init; }
        /// <summary>With dividends bought back in; null when none went ex in the window</summary>
        public decimal? TotalReturnPercent { get; init; }
        public decimal? DividendsPerShare { get; init; }
        public List<DayMove>? BestDays { get; init; }
        public List<DayMove>? WorstDays { get; init; }
        public Drawdown? BiggestDrop { get; init; }
        public Swings? Swings { get; init; }
        /// <summary>-1 to 1</summary>
        public decimal? MovesTogetherWithSpy { get; init; }
        /// <summary>Splits after the window's start, which the closes are adjusted for</summary>
        public List<SplitModel> SplitsAdjusted { get; init; } = [];
        public List<CloseModel> Indexed { get; init; } = [];
        /// <summary>SPY on the same days, from 100 at its own start, for a second line; null for SPY itself</summary>
        public List<decimal?>? SpyIndexed { get; init; }
    }

    /// <summary>
    /// What today's holdings would have done between two dates: today's shares at each date's close. It isn't what the
    /// account did, since shares bought or sold in between aren't known.
    /// </summary>
    public record PortfolioMoveModel(DateOnly From, DateOnly To, decimal? StartWorth, decimal? EndWorth, decimal? Change, decimal? ChangePercent,
        List<string> Included, List<string> LeftOut, decimal? SpyChangePercent);

    /// <param name="Today">The New York trading day it was worked out on</param>
    public record PriceMovesModel(DateOnly Today, List<SymbolMovesModel> Symbols, PortfolioMoveModel? Portfolio);

    /// <param name="Industry">Finnhub's industry; null for a fund, or when it isn't known yet</param>
    public record SymbolProfileModel(string Symbol, string? Name, string? Industry, bool IsFund);

    /// <param name="Waiting">Symbols whose profile couldn't be asked for yet, because of the rate limit</param>
    public record SymbolProfilesModel(List<SymbolProfileModel> Profiles, List<string> Waiting);
}
