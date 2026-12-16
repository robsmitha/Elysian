using Finbuckle.MultiTenant;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Elysian.Domain.Data
{
    /// <summary>
    /// A stock trade a member of Congress reported, as the trade data provider gave it (robsmitha.com
    /// docs/congress-trades-plan.md). The provider licenses its data to one person, so trades are tenant rows under
    /// strict row-level security, never shared market data: no other site can read them, and deleting the site
    /// deletes them.
    ///
    /// Only the reported facts are kept. The provider's prices, performance and "outcome" fields are dropped as each
    /// row arrives: they would read as a judgement about the trade.
    /// </summary>
    public class CongressTrade
    {
        public int CongressTradeId { get; set; }

        /// <summary>
        /// SHA-256 (hex) of the fields that make a trade: member, ticker, asset, type, amount range, trade and
        /// disclosure dates. The provider has no row id, so this is how a trade seen again is recognized.
        /// </summary>
        public string Fingerprint { get; set; } = "";

        /// <summary>The provider's stable id for the member, e.g. "jane-q-example"</summary>
        public string MemberSlug { get; set; } = "";

        /// <summary>The member's name as the provider wrote it</summary>
        public string MemberName { get; set; } = "";

        /// <summary>"house" or "senate": the chamber the member was in when they traded, as reported</summary>
        public string Chamber { get; set; } = "";

        /// <summary>Two-letter state</summary>
        public string State { get; set; } = "";

        /// <summary>The House district (0 for an at-large seat); null for a senator</summary>
        public int? District { get; set; }

        public string Ticker { get; set; } = "";

        /// <summary>The asset as the filing named it</summary>
        public string Asset { get; set; } = "";

        /// <summary>"purchase", "sale" or "exchange"</summary>
        public string Type { get; set; } = "";

        /// <summary>The reported range's low end in dollars; the filing gives a range, never an amount</summary>
        public long? AmountLow { get; set; }

        public long? AmountHigh { get; set; }

        /// <summary>The range as written, e.g. "$1,001 - $15,000"</summary>
        public string AmountRange { get; set; } = "";

        public DateOnly TransactionDate { get; set; }

        public DateOnly DisclosureDate { get; set; }

        /// <summary>
        /// How many trades this is. A filing can list two identical lines (the same purchase in two family members'
        /// accounts: the provider doesn't say whose), and they come back as two identical rows in one answer, so
        /// this is the most times the fingerprint appeared in any one answer. A row seen again on another page or
        /// day is the same trade and doesn't add to it.
        /// </summary>
        public int Count { get; set; } = 1;

        /// <summary>The member's bioguide id once matched (docs/congress-trades-plan.md, "Matching rules"); null until then</summary>
        public string? Bioguide { get; set; }

        /// <summary>
        /// What the last link check found for this trade: "links", "none" (everything checked, nothing found) or
        /// "notChecked" (something it needs isn't there; <see cref="RelatedReason"/> says what). Null before the first check.
        /// </summary>
        public string? RelatedState { get; set; }

        public string? RelatedReason { get; set; }

        public DateTimeOffset? RelatedAt { get; set; }

        public List<CongressTradeLink> Links { get; set; } = [];

        public DateTimeOffset FirstSeenAt { get; set; }

        public DateTimeOffset LastSeenAt { get; set; }

        public class Configuration : IEntityTypeConfiguration<CongressTrade>
        {
            public void Configure(EntityTypeBuilder<CongressTrade> builder)
            {
                builder.HasKey(t => t.CongressTradeId);
                builder.Property(t => t.Fingerprint).HasMaxLength(64).IsRequired();
                builder.Property(t => t.MemberSlug).HasMaxLength(100).IsRequired();
                builder.Property(t => t.MemberName).HasMaxLength(200).IsRequired();
                builder.Property(t => t.Chamber).HasMaxLength(16).IsRequired();
                builder.Property(t => t.State).HasMaxLength(2).IsRequired();
                builder.Property(t => t.Ticker).HasMaxLength(16).IsRequired();
                builder.Property(t => t.Asset).HasMaxLength(300).IsRequired();
                builder.Property(t => t.Type).HasMaxLength(16).IsRequired();
                builder.Property(t => t.AmountRange).HasMaxLength(64).IsRequired();
                builder.Property(t => t.Bioguide).HasMaxLength(16);
                builder.Property(t => t.RelatedState).HasMaxLength(16);
                builder.Property(t => t.RelatedReason).HasMaxLength(300);
                builder.HasMany(t => t.Links).WithOne().HasForeignKey(l => l.CongressTradeId).OnDelete(DeleteBehavior.Cascade);
                builder.ToTable("CongressTrade").IsMultiTenant();
                builder.HasIndex(["TenantId", nameof(Fingerprint)]).IsUnique().HasDatabaseName("AK_CongressTrade_Tenant_Fingerprint");
                builder.HasIndex(["TenantId", nameof(DisclosureDate)]).HasDatabaseName("IX_CongressTrade_Tenant_Disclosure");
                builder.HasIndex(["TenantId", nameof(MemberSlug)]).HasDatabaseName("IX_CongressTrade_Tenant_Member");
                builder.HasIndex(["TenantId", nameof(Ticker)]).HasDatabaseName("IX_CongressTrade_Tenant_Ticker");
            }
        }
    }

    /// <summary>
    /// A fact that ties a trade to what its member did in Congress (robsmitha.com docs/congress-trades-plan.md,
    /// "Rules for linking"): the company's lobbying report names a bill the member voted on, or the member sat on a
    /// committee that covers the company's industry on the trade date. Facts and dates only: no score, no motive.
    /// Worked out by the daily job and replaced each time; a tenant row, because the trade is.
    /// </summary>
    public class CongressTradeLink
    {
        public const string Lobbying = "lobbying";
        public const string Committee = "committee";

        public int CongressTradeLinkId { get; set; }
        public int CongressTradeId { get; set; }

        /// <summary><see cref="Lobbying"/> or <see cref="Committee"/></summary>
        public string Kind { get; set; } = "";

        /// <summary>Lower ranks first: lobbying before committee, then reports naming fewer bills, then newer</summary>
        public int Rank { get; set; }

        /// <summary>The facts in words, e.g. "Example Corp's Q3 2026 lobbying report names H.R. 1234 among 3 bills"</summary>
        public string Basis { get; set; } = "";

        public int? BillCongress { get; set; }
        public string? BillType { get; set; }
        public int? BillNumber { get; set; }

        /// <summary>The lobbying report's filing</summary>
        public string? FilingUuid { get; set; }

        public int? BillsInReport { get; set; }

        public string? CommitteeId { get; set; }

        /// <summary>The vote on the bill nearest the trade, when the member cast one</summary>
        public int? CongressVoteId { get; set; }

        public string? Cast { get; set; }

        /// <summary>Days from the vote to the trade when within 30 (negative: the trade came first)</summary>
        public int? DaysFromVote { get; set; }

        /// <summary>A plain note, e.g. that the report named the bill under an earlier number</summary>
        public string? Note { get; set; }

        public class Configuration : IEntityTypeConfiguration<CongressTradeLink>
        {
            public void Configure(EntityTypeBuilder<CongressTradeLink> builder)
            {
                builder.HasKey(l => l.CongressTradeLinkId);
                builder.Property(l => l.Kind).HasMaxLength(16).IsRequired();
                builder.Property(l => l.Basis).HasMaxLength(500).IsRequired();
                builder.Property(l => l.BillType).HasMaxLength(10);
                builder.Property(l => l.FilingUuid).HasMaxLength(64);
                builder.Property(l => l.CommitteeId).HasMaxLength(16);
                builder.Property(l => l.Cast).HasMaxLength(16);
                builder.Property(l => l.Note).HasMaxLength(300);
                builder.ToTable("CongressTradeLink").IsMultiTenant();
            }
        }
    }

    /// <summary>
    /// Where the daily trade job is: one row per site. The provider serves the last 3 months of trades, by trade
    /// date, within a daily allowance of calls and rows, so the job sweeps those 3 months a week at a time, newest
    /// first, and picks up where it stopped when the allowance runs out.
    /// </summary>
    public class CongressTradeSync
    {
        public int CongressTradeSyncId { get; set; }

        /// <summary>The last trade date of the next week to ask for; null when no sweep is under way</summary>
        public DateOnly? NextWindowEnd { get; set; }

        /// <summary>When the current (or last) sweep began</summary>
        public DateTimeOffset? SweepStartedAt { get; set; }

        /// <summary>When a sweep last reached the oldest week: the trades are complete as of then</summary>
        public DateTimeOffset? LastFullSweepAt { get; set; }

        public DateTimeOffset? LastRunAt { get; set; }

        /// <summary>How the last run ended, in a word: done, partial, waiting, refused, failed</summary>
        public string? LastOutcome { get; set; }

        /// <summary>After the provider said the day's allowance is used up: no call before this</summary>
        public DateTimeOffset? BlockedUntil { get; set; }

        /// <summary>The provider's remaining calls and rows for the day, as of the last answer</summary>
        public int? RequestsLeft { get; set; }

        public int? RowsLeft { get; set; }

        public class Configuration : IEntityTypeConfiguration<CongressTradeSync>
        {
            public void Configure(EntityTypeBuilder<CongressTradeSync> builder)
            {
                builder.HasKey(s => s.CongressTradeSyncId);
                builder.Property(s => s.LastOutcome).HasMaxLength(32);
                builder.ToTable("CongressTradeSync").IsMultiTenant();
                builder.HasIndex(["TenantId"]).IsUnique().HasDatabaseName("AK_CongressTradeSync_Tenant");
            }
        }
    }
}
