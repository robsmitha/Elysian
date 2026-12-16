namespace Elysian.Application.Interfaces
{
    /// <summary>How a read of a public Congress source ended</summary>
    public enum CongressSourceOutcome
    {
        Ok,

        /// <summary>The ETag still matches: nothing changed since the last read</summary>
        NotModified,

        /// <summary>Refused (401/403) or a key that isn't set: retrying won't help until something changes</summary>
        Refused,

        /// <summary>Anything else: a timeout, a 5xx, an answer that couldn't be read</summary>
        Failed,
    }

    public record CongressSourceResult<T>(CongressSourceOutcome Outcome, T? Value = null, string? ETag = null) where T : class
    {
        public static CongressSourceResult<T> Ok(T value, string? etag = null) => new(CongressSourceOutcome.Ok, value, etag);
        public static CongressSourceResult<T> Not(CongressSourceOutcome outcome) => new(outcome);
    }

    /// <summary>
    /// The public-domain congress-legislators data (https://github.com/unitedstates/congress-legislators), as JSON
    /// from its GitHub Pages site. No key.
    /// </summary>
    public interface ILegislatorsSource
    {
        /// <summary>Members serving now</summary>
        Task<CongressSourceResult<IReadOnlyList<Legislator>>> GetCurrentAsync(string? etag, CancellationToken cancellationToken);

        /// <summary>
        /// Members no longer serving, kept only when their last term ended on or after <paramref name="endedSince"/>:
        /// the full file goes back to 1789
        /// </summary>
        Task<CongressSourceResult<IReadOnlyList<Legislator>>> GetHistoricalAsync(DateOnly endedSince, string? etag, CancellationToken cancellationToken);

        /// <summary>Every committee and subcommittee: thomas id, name, chamber</summary>
        Task<CongressSourceResult<IReadOnlyList<CommitteeInfo>>> GetCommitteesAsync(string? etag, CancellationToken cancellationToken);

        /// <summary>Who sits on each committee and subcommittee today (the data has no history: dates come from reading it daily)</summary>
        Task<CongressSourceResult<IReadOnlyList<CommitteeSeatInfo>>> GetCommitteeMembershipAsync(string? etag, CancellationToken cancellationToken);
    }

    public record Legislator(string Bioguide, string? Lis, string FirstName, string LastName, string? Nickname, string? Suffix,
        string OfficialName, IReadOnlyList<LegislatorTerm> Terms);

    /// <param name="Chamber">"house" or "senate"</param>
    /// <param name="District">The House district, 0 at large; null for a senator</param>
    public record LegislatorTerm(string Chamber, string State, int? District, string? Party, DateOnly Start, DateOnly End);

    /// <param name="ThomasId">e.g. "HSAS"; a subcommittee's is its parent's followed by its own, e.g. "HSAS28"</param>
    /// <param name="ParentId">The parent committee's thomas id, for a subcommittee</param>
    /// <param name="Chamber">"house", "senate" or "joint"</param>
    public record CommitteeInfo(string ThomasId, string Name, string Chamber, string? ParentId, string? Url);

    public record CommitteeSeatInfo(string ThomasId, string Bioguide, string? Title, int? Rank);
}

namespace Elysian.Application.Interfaces
{
    /// <summary>Congress.gov's API (House roll call votes and bills), on the platform's Congress.gov key</summary>
    public interface ICongressGov
    {
        /// <summary>Every House roll call vote on legislation in a session (Congress.gov lists only those), in no set order</summary>
        Task<CongressSourceResult<IReadOnlyList<HouseVoteSummary>>> GetHouseVotesAsync(int congress, int session, CancellationToken cancellationToken);

        /// <summary>One House vote's question and how each member voted</summary>
        Task<CongressSourceResult<HouseVoteMembers>> GetHouseVoteMembersAsync(int congress, int session, int number, CancellationToken cancellationToken);

        /// <summary>A bill's title, sponsor and date. A bill Congress.gov doesn't have comes back Ok with Found false.</summary>
        Task<CongressSourceResult<BillInfo>> GetBillAsync(int congress, string type, int number, CancellationToken cancellationToken);
    }

    /// <summary>The Senate's roll call votes, from senate.gov's XML. No key.</summary>
    public interface ISenateVotes
    {
        /// <summary>The session's votes, newest first, without how anyone voted</summary>
        Task<CongressSourceResult<IReadOnlyList<SenateVoteSummary>>> GetMenuAsync(int congress, int session, CancellationToken cancellationToken);

        /// <summary>One vote and each senator's vote (by the Senate's own lis id)</summary>
        Task<CongressSourceResult<SenateVoteDetail>> GetVoteAsync(int congress, int session, int number, CancellationToken cancellationToken);
    }

    /// <param name="BillType">Congress.gov's lower-case bill type, when the vote was on a bill</param>
    public record HouseVoteSummary(int Congress, int Session, int Number, DateOnly Date, string? Result, string? BillType, int? BillNumber,
        string? SourceUrl);

    /// <param name="Casts">Bioguide id → "Yes", "No", "Present" or "NotVoting"</param>
    public record HouseVoteMembers(string? Question, string? Result, IReadOnlyDictionary<string, string> Casts);

    public record BillInfo(bool Found, string Title, string? SponsorBioguide, DateOnly? IntroducedOn);

    public record SenateVoteSummary(int Number, DateOnly Date, string? Issue, string? Question, string? Result, string? Title, int Yes, int No);

    /// <param name="Casts">The Senate's lis id → "Yes", "No", "Present" or "NotVoting"</param>
    public record SenateVoteDetail(int Number, DateOnly Date, string? Question, string? Result, string? Title, string? BillType, int? BillNumber,
        int Yes, int No, IReadOnlyDictionary<string, string> Casts);

    /// <summary>LDA.gov's lobbying disclosures</summary>
    public interface ILobbyingSource
    {
        /// <summary>Client records whose name contains <paramref name="name"/>, every page</summary>
        Task<CongressSourceResult<IReadOnlyList<LobbyingClientInfo>>> SearchClientsAsync(string name, CancellationToken cancellationToken);

        /// <summary>Quarterly reports (LD-2) filed for clients whose name contains <paramref name="clientName"/>, for one quarter, every page</summary>
        Task<CongressSourceResult<IReadOnlyList<LobbyingFiling>>> GetFilingsAsync(string clientName, int year, string period, CancellationToken cancellationToken);
    }

    public record LobbyingClientInfo(int Id, string Name);

    /// <param name="Descriptions">Each lobbying activity's free text: the only place bills are named</param>
    public record LobbyingFiling(string FilingUuid, int ClientId, string ClientName, string? Registrant, int Year, string Period, string FilingType,
        string? DocumentUrl, decimal? Income, decimal? Expenses, DateTimeOffset? PostedAt, IReadOnlyList<string> Descriptions);
}
