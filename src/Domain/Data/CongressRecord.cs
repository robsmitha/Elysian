using Finbuckle.MultiTenant;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Elysian.Domain.Data
{
    /// <summary>
    /// A bill or resolution, from Congress.gov: what votes and lobbying reports point at (robsmitha.com
    /// docs/congress-trades-plan.md). Shared public facts.
    /// </summary>
    public class CongressBill
    {
        public int Congress { get; set; }

        /// <summary>Congress.gov's lower-case type: hr, s, hres, sres, hjres, sjres, hconres, sconres</summary>
        public string Type { get; set; } = "";

        public int Number { get; set; }

        public string Title { get; set; } = "";

        public string? SponsorBioguide { get; set; }

        public DateOnly? IntroducedOn { get; set; }

        /// <summary>
        /// Bills that are the same bill under another number share this: same Congress, same title and same sponsor
        /// (the farm bill was H.R. 7567, then H.R. 11270). Null until checked.
        /// </summary>
        public string? FamilyKey { get; set; }

        public DateTimeOffset FetchedAt { get; set; }

        /// <summary>False when Congress.gov had no such bill: a number a lobbying report got wrong, say</summary>
        public bool Found { get; set; } = true;

        public class Configuration : IEntityTypeConfiguration<CongressBill>
        {
            public void Configure(EntityTypeBuilder<CongressBill> builder)
            {
                builder.HasKey(b => new { b.Congress, b.Type, b.Number });
                builder.Property(b => b.Type).HasMaxLength(10);
                builder.Property(b => b.Title).HasMaxLength(1000).IsRequired();
                builder.Property(b => b.SponsorBioguide).HasMaxLength(16);
                builder.Property(b => b.FamilyKey).HasMaxLength(64);
                builder.HasIndex(b => b.FamilyKey).HasDatabaseName("IX_CongressBill_Family");
                builder.ToTable("CongressBill");
            }
        }
    }

    /// <summary>A roll call vote in either chamber. House votes from Congress.gov, Senate votes from senate.gov.</summary>
    public class CongressVote
    {
        public int CongressVoteId { get; set; }

        /// <summary>"house" or "senate"</summary>
        public string Chamber { get; set; } = "";

        public int Congress { get; set; }
        public int Session { get; set; }

        /// <summary>The roll call number within the session</summary>
        public int Number { get; set; }

        public DateOnly Date { get; set; }

        public string Question { get; set; } = "";
        public string? Result { get; set; }

        /// <summary>The bill voted on, when it was on one</summary>
        public string? BillType { get; set; }
        public int? BillNumber { get; set; }

        /// <summary>What the vote's own record calls it, e.g. "Motion to Invoke Cloture: Motion to Proceed to H.R. 11270; ..."</summary>
        public string? Title { get; set; }

        public int Yes { get; set; }
        public int No { get; set; }

        /// <summary>The official record (the Clerk's or the Senate's page)</summary>
        public string? Url { get; set; }

        public List<CongressVoteCast> Casts { get; set; } = [];

        public class Configuration : IEntityTypeConfiguration<CongressVote>
        {
            public void Configure(EntityTypeBuilder<CongressVote> builder)
            {
                builder.HasKey(v => v.CongressVoteId);
                builder.Property(v => v.Chamber).HasMaxLength(16).IsRequired();
                builder.Property(v => v.Question).HasMaxLength(300).IsRequired();
                builder.Property(v => v.Result).HasMaxLength(100);
                builder.Property(v => v.BillType).HasMaxLength(10);
                builder.Property(v => v.Title).HasMaxLength(1000);
                builder.Property(v => v.Url).HasMaxLength(300);
                builder.HasMany(v => v.Casts).WithOne().HasForeignKey(c => c.CongressVoteId).OnDelete(DeleteBehavior.Cascade);
                builder.HasIndex(v => new { v.Chamber, v.Congress, v.Session, v.Number }).IsUnique().HasDatabaseName("AK_CongressVote_Roll");
                builder.HasIndex(v => new { v.Congress, v.BillType, v.BillNumber }).HasDatabaseName("IX_CongressVote_Bill");
                builder.HasIndex(v => v.Date).HasDatabaseName("IX_CongressVote_Date");
                builder.ToTable("CongressVote");
            }
        }
    }

    /// <summary>How one member voted. The House says "Aye"/"Yea", the Senate "Yea": both are <see cref="Yes"/>.</summary>
    public class CongressVoteCast
    {
        public const string Yes = "Yes";
        public const string No = "No";
        public const string Present = "Present";
        public const string NotVoting = "NotVoting";

        public int CongressVoteId { get; set; }
        public string Bioguide { get; set; } = "";
        public string Cast { get; set; } = "";

        public class Configuration : IEntityTypeConfiguration<CongressVoteCast>
        {
            public void Configure(EntityTypeBuilder<CongressVoteCast> builder)
            {
                builder.HasKey(c => new { c.CongressVoteId, c.Bioguide });
                builder.Property(c => c.Bioguide).HasMaxLength(16);
                builder.Property(c => c.Cast).HasMaxLength(16).IsRequired();
                builder.HasIndex(c => c.Bioguide).HasDatabaseName("IX_CongressVoteCast_Member");
                builder.ToTable("CongressVoteCast");
            }
        }
    }

    /// <summary>A committee or subcommittee, from the congress-legislators data</summary>
    public class CongressCommittee
    {
        /// <summary>e.g. "HSAS"; a subcommittee's is its parent's with its own after, e.g. "HSAS28"</summary>
        public string ThomasId { get; set; } = "";

        public string Name { get; set; } = "";

        /// <summary>"house", "senate" or "joint"</summary>
        public string Chamber { get; set; } = "";

        public string? ParentId { get; set; }
        public string? Url { get; set; }

        public class Configuration : IEntityTypeConfiguration<CongressCommittee>
        {
            public void Configure(EntityTypeBuilder<CongressCommittee> builder)
            {
                builder.HasKey(c => c.ThomasId);
                builder.Property(c => c.ThomasId).HasMaxLength(16);
                builder.Property(c => c.Name).HasMaxLength(300).IsRequired();
                builder.Property(c => c.Chamber).HasMaxLength(16).IsRequired();
                builder.Property(c => c.ParentId).HasMaxLength(16);
                builder.Property(c => c.Url).HasMaxLength(300);
                builder.ToTable("CongressCommittee");
            }
        }
    }

    /// <summary>
    /// A member's seat on a committee, with the days it was seen. The source has only today's seats, so dates come
    /// from reading it every day: a seat is opened the first day it appears and closed the first day it doesn't.
    /// Before the first reading nothing is known, and the page says so.
    /// </summary>
    public class CongressCommitteeSeat
    {
        public int CongressCommitteeSeatId { get; set; }
        public string ThomasId { get; set; } = "";
        public string Bioguide { get; set; } = "";
        public string? Title { get; set; }
        public int? Rank { get; set; }

        /// <summary>The Congress the seat was seen in: a new Congress means new committees</summary>
        public int Congress { get; set; }

        public DateOnly FirstSeen { get; set; }

        /// <summary>The last day it was seen, once it's gone; null while it's still there</summary>
        public DateOnly? LastSeen { get; set; }

        public class Configuration : IEntityTypeConfiguration<CongressCommitteeSeat>
        {
            public void Configure(EntityTypeBuilder<CongressCommitteeSeat> builder)
            {
                builder.HasKey(s => s.CongressCommitteeSeatId);
                builder.Property(s => s.ThomasId).HasMaxLength(16).IsRequired();
                builder.Property(s => s.Bioguide).HasMaxLength(16).IsRequired();
                builder.Property(s => s.Title).HasMaxLength(100);
                builder.HasIndex(s => new { s.Bioguide, s.ThomasId }).HasDatabaseName("IX_CongressCommitteeSeat_Member");
                builder.ToTable("CongressCommitteeSeat");
            }
        }
    }

    /// <summary>
    /// A quarterly lobbying report (LD-2) from LDA.gov: who paid whom to lobby, and on what. Public, shared. Bill
    /// numbers are only in the report's free text, so they're read out of it (LobbyingReportBill).
    /// </summary>
    public class LobbyingReport
    {
        public string FilingUuid { get; set; } = "";

        /// <summary>LDA's id for this client record (each lobbying firm files under its own record for a client)</summary>
        public int ClientId { get; set; }

        public string ClientName { get; set; } = "";

        /// <summary>The client name normalized ("MICROSOFT CORPORATION" → "MICROSOFT"): what an approval names</summary>
        public string ClientKey { get; set; } = "";

        public string? Registrant { get; set; }
        public int Year { get; set; }

        /// <summary>LDA's period: first_quarter … fourth_quarter</summary>
        public string Period { get; set; } = "";

        /// <summary>"Q3" and so on, or the filing type for others</summary>
        public string FilingType { get; set; } = "";

        public string? DocumentUrl { get; set; }
        public decimal? Income { get; set; }
        public decimal? Expenses { get; set; }

        /// <summary>How many different bills the report names: the fewer, the stronger a link through it</summary>
        public int BillsNamed { get; set; }

        public DateTimeOffset? PostedAt { get; set; }
        public DateTimeOffset FetchedAt { get; set; }

        public List<LobbyingReportBill> Bills { get; set; } = [];

        public class Configuration : IEntityTypeConfiguration<LobbyingReport>
        {
            public void Configure(EntityTypeBuilder<LobbyingReport> builder)
            {
                builder.HasKey(r => r.FilingUuid);
                builder.Property(r => r.FilingUuid).HasMaxLength(64);
                builder.Property(r => r.ClientName).HasMaxLength(300).IsRequired();
                builder.Property(r => r.ClientKey).HasMaxLength(300).IsRequired();
                builder.Property(r => r.Registrant).HasMaxLength(300);
                builder.Property(r => r.Period).HasMaxLength(32).IsRequired();
                builder.Property(r => r.FilingType).HasMaxLength(16).IsRequired();
                builder.Property(r => r.DocumentUrl).HasMaxLength(400);
                builder.Property(r => r.Income).HasPrecision(18, 2);
                builder.Property(r => r.Expenses).HasPrecision(18, 2);
                builder.HasMany(r => r.Bills).WithOne().HasForeignKey(b => b.FilingUuid).OnDelete(DeleteBehavior.Cascade);
                builder.HasIndex(r => new { r.ClientKey, r.Year, r.Period }).HasDatabaseName("IX_LobbyingReport_Client_Period");
                builder.ToTable("LobbyingReport");
            }
        }
    }

    /// <summary>A bill a lobbying report names, and whether the number fits the title written next to it</summary>
    public class LobbyingReportBill
    {
        public const string Matches = "matches";

        /// <summary>The title written beside the number is another bill's: never linked</summary>
        public const string TitleDisagrees = "title-disagrees";

        /// <summary>No title beside the number to check it against: not linked</summary>
        public const string NoTitle = "no-title";

        /// <summary>Congress.gov has no bill with that number</summary>
        public const string NotFound = "not-found";

        public int LobbyingReportBillId { get; set; }
        public string FilingUuid { get; set; } = "";

        /// <summary>As the report wrote it, e.g. "H.R. 8880"</summary>
        public string Written { get; set; } = "";

        /// <summary>The words next to it, used for the check</summary>
        public string? TitleWritten { get; set; }

        public int Congress { get; set; }
        public string Type { get; set; } = "";
        public int Number { get; set; }

        /// <summary><see cref="Matches"/>, <see cref="TitleDisagrees"/>, <see cref="NoTitle"/> or <see cref="NotFound"/></summary>
        public string Check { get; set; } = "";

        public class Configuration : IEntityTypeConfiguration<LobbyingReportBill>
        {
            public void Configure(EntityTypeBuilder<LobbyingReportBill> builder)
            {
                builder.HasKey(b => b.LobbyingReportBillId);
                builder.Property(b => b.FilingUuid).HasMaxLength(64).IsRequired();
                builder.Property(b => b.Written).HasMaxLength(40).IsRequired();
                builder.Property(b => b.TitleWritten).HasMaxLength(300);
                builder.Property(b => b.Type).HasMaxLength(10).IsRequired();
                builder.Property(b => b.Check).HasMaxLength(20).IsRequired();
                builder.HasIndex(b => new { b.Congress, b.Type, b.Number }).HasDatabaseName("IX_LobbyingReportBill_Bill");
                builder.ToTable("LobbyingReportBill");
            }
        }
    }

    /// <summary>Which quarters of a client's lobbying reports were read, so "not loaded" can be told from "none filed"</summary>
    public class LobbyingFetch
    {
        public string ClientKey { get; set; } = "";
        public int Year { get; set; }
        public string Period { get; set; } = "";
        public int Reports { get; set; }
        public DateTimeOffset FetchedAt { get; set; }

        public class Configuration : IEntityTypeConfiguration<LobbyingFetch>
        {
            public void Configure(EntityTypeBuilder<LobbyingFetch> builder)
            {
                builder.HasKey(f => new { f.ClientKey, f.Year, f.Period });
                builder.Property(f => f.ClientKey).HasMaxLength(300);
                builder.Property(f => f.Period).HasMaxLength(32);
                builder.ToTable("LobbyingFetch");
            }
        }
    }

    /// <summary>
    /// A lobbying client a stock could be, and the person's decision. LDA lists clients by name, and a name finds
    /// more than the company ("Apple" finds the U.S. Apple Association too), so nothing is used until approved.
    /// A tenant row: the person's choices.
    /// </summary>
    public class LobbyingClientMatch
    {
        public const string Suggested = "suggested";
        public const string Approved = "approved";
        public const string Rejected = "rejected";

        public int LobbyingClientMatchId { get; set; }
        public string Ticker { get; set; } = "";

        /// <summary>The company's name the suggestion came from</summary>
        public string Company { get; set; } = "";

        /// <summary>The normalized client name (LobbyingReport.ClientKey) approved or rejected</summary>
        public string ClientKey { get; set; } = "";

        /// <summary>One of the names as LDA writes it, for the page</summary>
        public string ClientName { get; set; } = "";

        /// <summary>How many LDA client records carry the name</summary>
        public int Records { get; set; }

        public string Status { get; set; } = Suggested;

        public DateTimeOffset? DecidedAt { get; set; }
        public DateTimeOffset UpdatedAt { get; set; }

        public class Configuration : IEntityTypeConfiguration<LobbyingClientMatch>
        {
            public void Configure(EntityTypeBuilder<LobbyingClientMatch> builder)
            {
                builder.HasKey(m => m.LobbyingClientMatchId);
                builder.Property(m => m.Ticker).HasMaxLength(16).IsRequired();
                builder.Property(m => m.Company).HasMaxLength(200).IsRequired();
                builder.Property(m => m.ClientKey).HasMaxLength(300).IsRequired();
                builder.Property(m => m.ClientName).HasMaxLength(300).IsRequired();
                builder.Property(m => m.Status).HasMaxLength(16).IsRequired();
                builder.ToTable("LobbyingClientMatch").IsMultiTenant();
                builder.HasIndex(["TenantId", nameof(Ticker), nameof(ClientKey)]).IsUnique().HasDatabaseName("AK_LobbyingClientMatch_Tenant_Ticker_Client");
            }
        }
    }
}
