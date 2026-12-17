namespace Elysian.Application.Features.CongressTrades.Models
{
    /// <summary>A member as a trade names them: matched to a member of Congress (Bioguide set) or not yet</summary>
    /// <param name="Chamber">"house" or "senate": the chamber when they traded</param>
    public record TradeMemberModel(string Slug, string Name, string? Bioguide, string Chamber, string State, int? District, string? Party);

    /// <summary>
    /// What a trade is linked to, in one of three states that never look alike: "links" (one or more), "none"
    /// (everything was checked and nothing was found) or "notChecked" (with why: something it needs isn't there).
    /// </summary>
    public record RelatedModel(string State, string? Reason, List<TradeLinkModel> Links)
    {
        public const string HasLinks = "links";
        public const string NothingFound = "none";
        public const string NotChecked = "notChecked";

        public static RelatedModel Unchecked(string reason) => new(NotChecked, reason, []);
    }

    /// <param name="Kind">"lobbying" (the company's lobbying report names a bill the member voted on) or "committee"
    /// (the member sat on a committee that covers the company's industry on the trade date)</param>
    /// <param name="Basis">The facts behind it, in words, e.g. "Example Corp's Q3 2026 lobbying report names H.R. 1234 among 3 bills"</param>
    /// <param name="BillsInReport">How many bills the report names: the fewer, the stronger the link</param>
    /// <param name="DaysFromVote">Days between the trade and the vote when within 30, negative when the trade came first</param>
    public record TradeLinkModel(string Kind, string Basis, string? Bill, string? BillTitle, string? BillUrl, int? BillsInReport,
        string? ReportUrl, string? Committee, VoteRefModel? Vote, int? DaysFromVote, string? Note);

    /// <summary>A roll call vote and how the member voted on it</summary>
    /// <param name="Cast">"Yes", "No", "Present" or "Not voting"</param>
    public record VoteRefModel(string Chamber, int Congress, int Session, int Number, DateOnly Date, string Question, string? Result,
        string? Cast, string? Url);

    /// <param name="AmountLow">The reported range's low end in dollars, when the filing gave one; a range is never an amount</param>
    public record TradeModel(int Id, string Ticker, string Asset, string Type, string AmountRange, DateOnly TransactionDate,
        DateOnly DisclosureDate, int DaysToDisclose, int Count, bool Held, bool Watching, RelatedModel Related,
        long? AmountLow = null, long? AmountHigh = null);

    /// <summary>One member's trades disclosed on one day: the page shows the first and "and N more"</summary>
    public record TradeGroupModel(TradeMemberModel Member, DateOnly DisclosureDate, List<TradeModel> Trades);

    /// <summary>One trade and who made it, for the table a page of trades at a time</summary>
    /// <param name="FilingTrades">How many trades the member disclosed that day, this one included, whatever the filters</param>
    public record TradeRowModel(TradeMemberModel Member, TradeModel Trade, int FilingTrades);

    public class TradeListModel
    {
        /// <summary>The site is covered by the trade data licence; when it isn't, the list is empty and nothing was checked</summary>
        public bool Licensed { get; set; }

        public List<TradeGroupModel> Groups { get; set; } = [];
        public bool More { get; set; }
        public int Page { get; set; }

        /// <summary>A page of trades, one row each, when asked for by page size (Groups is empty then)</summary>
        public List<TradeRowModel> Rows { get; set; } = [];

        /// <summary>How many trades match, when asked for by page size; null for members' disclosure days</summary>
        public int? Total { get; set; }

        public int? PageSize { get; set; }

        /// <summary>The earliest trade date saved: the provider serves 3 months, so anything before is unknown, not "none"</summary>
        public DateOnly? SavedFrom { get; set; }

        /// <summary>When each source was last read in full: Trades is null while the first read of the 3 months is under way</summary>
        public AsOfModel AsOf { get; set; } = new(null, null, null, null, null, null);
    }

    /// <summary>A member of Congress a name could mean, with the newest term</summary>
    public record FoundMemberModel(string Bioguide, string Name, bool Current, string? Chamber, string? State, int? District, string? Party);

    /// <summary>
    /// Trades made between two dates, counted by the member's party on the trade date. Counts only, every party with
    /// trades and both major parties always, so no party is left out by having none.
    /// </summary>
    public class TradeCountsModel
    {
        public bool Licensed { get; set; }
        public DateOnly From { get; set; }
        public DateOnly To { get; set; }
        public int Trades { get; set; }
        public int Purchases { get; set; }
        public int Sales { get; set; }
        public List<PartyCountModel> ByParty { get; set; } = [];

        /// <summary>Disclosed within the law's 45 days, or later</summary>
        public OnTimeModel OnTime { get; set; } = new(0, 0, 0, 45);

        /// <summary>The middle of the days from trade to disclosure; null with no trades</summary>
        public int? MedianDaysToDisclose { get; set; }

        public DateOnly? SavedFrom { get; set; }
        public DateTimeOffset? CompleteAsOf { get; set; }
    }

    /// <param name="Party">As the member's term gives it, or "Not matched to a member yet"</param>
    public record PartyCountModel(string Party, int Members, int Trades, int Purchases, int Sales);

    /// <summary>When each source was last read in full; null when never</summary>
    public record AsOfModel(DateTimeOffset? Trades, DateTimeOffset? Members, DateTimeOffset? HouseVotes, DateTimeOffset? SenateVotes,
        DateTimeOffset? Committees, DateTimeOffset? Lobbying);

    /// <param name="Members">How many different members traded it: the ranking is by this, never by a member</param>
    public record MostTradedModel(string Ticker, string Asset, int Members, int Trades, int Purchases, int Sales, bool Held, bool Watching);

    /// <summary>Trades disclosed in the last 90 days, by whether they came within the law's 45 days. Counts only.</summary>
    public record OnTimeModel(int Disclosed, int OnTime, int Late, int LimitDays);

    /// <summary>A bill about members trading stock, its key votes, and how the members with trades here voted</summary>
    public record StockBillModel(string Bill, string Title, string? Url, string? Status, List<StockBillVoteModel> Votes);

    public record StockBillVoteModel(VoteRefModel Vote, int Yes, int No, List<MemberCastModel> Members);

    public record MemberCastModel(string Bioguide, string Name, string Chamber, string State, int? District, string? Party, string Cast);

    /// <summary>A recent roll call vote, linked to its bill when it was on one</summary>
    public record LatestVoteModel(VoteRefModel Vote, string? Bill, string? BillTitle, string? BillUrl, int Yes, int No);

    public class CongressTradesPageModel
    {
        /// <summary>False when this site isn't covered by the trade data licence: the page says so and shows nothing</summary>
        public bool Licensed { get; set; }

        public AsOfModel AsOf { get; set; } = new(null, null, null, null, null, null);

        /// <summary>Trades a held or watched stock, disclosed in the last 90 days</summary>
        public List<TradeGroupModel> Owned { get; set; } = [];

        /// <summary>Held or watched stocks at all: "none of yours" differs from "you hold nothing"</summary>
        public bool HasStocks { get; set; }

        public List<MostTradedModel> MostTraded { get; set; } = [];

        public OnTimeModel OnTime { get; set; } = new(0, 0, 0, 45);

        /// <summary>Links between trades and votes, strongest first</summary>
        public List<TradeLinkRowModel> Links { get; set; } = [];

        public List<StockBillModel> StockTradingBills { get; set; } = [];

        public List<LatestVoteModel> LatestVotes { get; set; } = [];

        /// <summary>Names and companies waiting for the person to choose</summary>
        public int Waiting { get; set; }

        /// <summary>How links are made: each industry and the committees that cover it</summary>
        public List<CoverageModel> Coverage { get; set; } = [];
    }

    /// <summary>A link with the trade and member it's about, for the page's "Where trades and votes meet"</summary>
    public record TradeLinkRowModel(TradeMemberModel Member, TradeModel Trade, TradeLinkModel Link);

    public record CoverageModel(string Industry, List<string> Committees);

    public class CongressMemberModel
    {
        public string Bioguide { get; set; } = "";
        public string Name { get; set; } = "";
        public bool Current { get; set; }
        public List<TermModel> Terms { get; set; } = [];
        public List<TradeModel> Trades { get; set; } = [];

        /// <summary>The trades' links, strongest first</summary>
        public List<TradeLinkRowModel> Links { get; set; } = [];

        /// <summary>Votes on bills that any of the member's traded companies lobbied on, and the newest others</summary>
        public List<VoteRefModel> Votes { get; set; } = [];

        public List<CommitteeModel> Committees { get; set; } = [];

        /// <summary>The 30 days to now: trades and votes on one line of dates</summary>
        public List<TimelineDayModel> Timeline { get; set; } = [];

        public AsOfModel AsOf { get; set; } = new(null, null, null, null, null, null);

        /// <summary>The earliest trade date saved for anyone: before it, this member's trades are unknown, not none</summary>
        public DateOnly? SavedFrom { get; set; }
    }

    public record TermModel(string Chamber, string State, int? District, string? Party, DateOnly Start, DateOnly End);

    /// <param name="Since">The first day the seat was seen (dates start when the data began to be read)</param>
    /// <param name="Until">The last day it was seen, or null while it's current</param>
    public record CommitteeModel(string ThomasId, string Name, string? Parent, string? Title, DateOnly Since, DateOnly? Until, string? Url);

    public record TimelineDayModel(DateOnly Date, List<TradeModel> Trades, List<VoteRefModel> Votes);

    /// <summary>What waits for the person</summary>
    public class CongressReviewModel
    {
        public List<MemberReviewModel> Members { get; set; } = [];
        public List<ClientReviewModel> Clients { get; set; } = [];
        public List<BillCheckModel> BillChecks { get; set; } = [];

        /// <summary>Names the person chose a member for, or said are no member, newest first, so a choice can be changed</summary>
        public List<DecidedMemberModel> DecidedMembers { get; set; } = [];
    }

    /// <summary>A name from the trades no single member fits, with those who could be meant</summary>
    /// <param name="FirstTraded">The first and last trade dates under this name</param>
    public record MemberReviewModel(string Slug, string Name, string Chamber, string State, int? District, int Trades,
        List<ReviewCandidateModel> Candidates, DateOnly? FirstTraded = null, DateOnly? LastTraded = null);

    /// <summary>A member a name could mean: their seat when the name last traded, and the years they've served</summary>
    /// <param name="FirstYear">The year their first term began</param>
    /// <param name="LastYear">The year their last term ended, or null while they serve</param>
    public record ReviewCandidateModel(string Slug, string Name, string? Bioguide, string Chamber, string State, int? District, string? Party,
        int? FirstYear = null, int? LastYear = null);

    /// <summary>A name the person decided: the member they chose, or null for "not a member of Congress"</summary>
    public record DecidedMemberModel(string Slug, string Name, int Trades, ReviewCandidateModel? Chosen, DateTimeOffset DecidedAt);

    /// <summary>A lobbying client a ticker could be, waiting for Approve or Reject</summary>
    /// <param name="Records">How many of LDA's client records carry this name (one per lobbying firm)</param>
    /// <param name="Exact">The name is the company's own once "Inc.", "Corp." and the like are set aside: the usual case</param>
    /// <param name="Trades">Members' trades in the company: what the choice decides links for</param>
    public record ClientReviewModel(string Ticker, string Company, string ClientName, int Records, string Status,
        bool Exact = false, bool Held = false, bool Watching = false, int Trades = 0, DateTimeOffset? DecidedAt = null);

    /// <summary>A bill number in a lobbying report whose title doesn't fit it: shown, never linked</summary>
    public record BillCheckModel(string Client, string Period, string BillWritten, string? TitleWritten, string? ActualTitle, string Check);
}
