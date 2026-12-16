using Finbuckle.MultiTenant;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Elysian.Domain.Data
{
    /// <summary>
    /// A member of Congress, from the public-domain congress-legislators data (robsmitha.com
    /// docs/congress-trades-plan.md). Public facts, the same for every site: shared, with no tenant.
    /// </summary>
    public class CongressMember
    {
        /// <summary>The Biographical Directory id, e.g. "A000055": what Congress.gov's House votes name members by</summary>
        public string Bioguide { get; set; } = "";

        /// <summary>The Senate's own id, e.g. "S428": what the Senate's roll call files name senators by</summary>
        public string? Lis { get; set; }

        public string FirstName { get; set; } = "";
        public string LastName { get; set; } = "";
        public string? Nickname { get; set; }
        public string? Suffix { get; set; }

        /// <summary>The name the member goes by officially, e.g. "Ada Example"</summary>
        public string OfficialName { get; set; } = "";

        /// <summary>In the current Congress, as of the last time the data was read</summary>
        public bool Current { get; set; }

        public DateTimeOffset SeenAt { get; set; }

        public List<CongressMemberTerm> Terms { get; set; } = [];

        public class Configuration : IEntityTypeConfiguration<CongressMember>
        {
            public void Configure(EntityTypeBuilder<CongressMember> builder)
            {
                builder.HasKey(m => m.Bioguide);
                builder.Property(m => m.Bioguide).HasMaxLength(16);
                builder.Property(m => m.Lis).HasMaxLength(16);
                builder.Property(m => m.FirstName).HasMaxLength(100).IsRequired();
                builder.Property(m => m.LastName).HasMaxLength(100).IsRequired();
                builder.Property(m => m.Nickname).HasMaxLength(100);
                builder.Property(m => m.Suffix).HasMaxLength(20);
                builder.Property(m => m.OfficialName).HasMaxLength(200).IsRequired();
                builder.HasMany(m => m.Terms).WithOne().HasForeignKey(t => t.Bioguide).OnDelete(DeleteBehavior.Cascade);
                builder.HasIndex(m => m.Lis).HasDatabaseName("IX_CongressMember_Lis");
                builder.ToTable("CongressMember");
            }
        }
    }

    /// <summary>One term in one chamber: a seat, a party and dates. A member who moved chambers has terms in both.</summary>
    public class CongressMemberTerm
    {
        public int CongressMemberTermId { get; set; }
        public string Bioguide { get; set; } = "";

        /// <summary>"house" or "senate"</summary>
        public string Chamber { get; set; } = "";

        public string State { get; set; } = "";

        /// <summary>The House district, 0 at large; null for a senator</summary>
        public int? District { get; set; }

        /// <summary>As the data names it, e.g. "Democrat", "Republican", "Independent"</summary>
        public string? Party { get; set; }

        public DateOnly Start { get; set; }

        /// <summary>The day the term ends: a member who changed chambers ends one term the day the next starts</summary>
        public DateOnly End { get; set; }

        public class Configuration : IEntityTypeConfiguration<CongressMemberTerm>
        {
            public void Configure(EntityTypeBuilder<CongressMemberTerm> builder)
            {
                builder.HasKey(t => t.CongressMemberTermId);
                builder.Property(t => t.Bioguide).HasMaxLength(16).IsRequired();
                builder.Property(t => t.Chamber).HasMaxLength(16).IsRequired();
                builder.Property(t => t.State).HasMaxLength(2).IsRequired();
                builder.Property(t => t.Party).HasMaxLength(40);
                builder.HasIndex(t => new { t.Chamber, t.State, t.End }).HasDatabaseName("IX_CongressMemberTerm_Seat");
                builder.ToTable("CongressMemberTerm");
            }
        }
    }

    /// <summary>
    /// When each public Congress source was last read, and whether it worked: what the page's "as of" dates come
    /// from, and how a job knows a source is fresh enough to skip. Shared, with no tenant.
    /// </summary>
    public class CongressSourceRun
    {
        /// <summary>e.g. "legislators-current", "house-votes", "senate-votes", "committees", "lobbying"</summary>
        public string Source { get; set; } = "";

        public DateTimeOffset? LastTriedAt { get; set; }

        /// <summary>The last time it was read in full: the data is complete as of then</summary>
        public DateTimeOffset? LastGoodAt { get; set; }

        /// <summary>How the last try ended, in a word</summary>
        public string? Outcome { get; set; }

        /// <summary>The source's ETag, to ask "has it changed?" next time</summary>
        public string? ETag { get; set; }

        /// <summary>Where the source's own walk is, when it has one (e.g. the newest vote read)</summary>
        public string? Cursor { get; set; }

        public class Configuration : IEntityTypeConfiguration<CongressSourceRun>
        {
            public void Configure(EntityTypeBuilder<CongressSourceRun> builder)
            {
                builder.HasKey(r => r.Source);
                builder.Property(r => r.Source).HasMaxLength(40);
                builder.Property(r => r.Outcome).HasMaxLength(40);
                builder.Property(r => r.ETag).HasMaxLength(200);
                builder.Property(r => r.Cursor).HasMaxLength(200);
                builder.ToTable("CongressSourceRun");
            }
        }
    }

    /// <summary>
    /// Which member of Congress a name in the trade data is (robsmitha.com docs/congress-trades-plan.md, "Matching
    /// rules"). The trade data names members by its own slug, without a bioguide id, so a slug is matched by seat
    /// and name: automatically only when exactly one member fits, otherwise it waits for the person to choose. A
    /// choice the person made is never overwritten. A tenant row: it's about the site's licensed trades.
    /// </summary>
    public class CongressMemberMatch
    {
        public const string Auto = "auto";
        public const string User = "user";

        public const string Matched = "matched";
        public const string NeedsReview = "review";

        /// <summary>The person said the name isn't a member of Congress (or not one this data knows)</summary>
        public const string NotAMember = "not-member";

        public int CongressMemberMatchId { get; set; }

        public string MemberSlug { get; set; } = "";

        /// <summary>Null unless matched</summary>
        public string? Bioguide { get; set; }

        /// <summary><see cref="Auto"/> or <see cref="User"/></summary>
        public string Source { get; set; } = Auto;

        /// <summary><see cref="Matched"/>, <see cref="NeedsReview"/> or <see cref="NotAMember"/></summary>
        public string Status { get; set; } = NeedsReview;

        /// <summary>The bioguide ids that fit when it couldn't be decided, comma separated, for the review</summary>
        public string? Candidates { get; set; }

        public DateTimeOffset UpdatedAt { get; set; }

        public class Configuration : IEntityTypeConfiguration<CongressMemberMatch>
        {
            public void Configure(EntityTypeBuilder<CongressMemberMatch> builder)
            {
                builder.HasKey(m => m.CongressMemberMatchId);
                builder.Property(m => m.MemberSlug).HasMaxLength(100).IsRequired();
                builder.Property(m => m.Bioguide).HasMaxLength(16);
                builder.Property(m => m.Source).HasMaxLength(16).IsRequired();
                builder.Property(m => m.Status).HasMaxLength(16).IsRequired();
                builder.Property(m => m.Candidates).HasMaxLength(400);
                builder.ToTable("CongressMemberMatch").IsMultiTenant();
                builder.HasIndex(["TenantId", nameof(MemberSlug)]).IsUnique().HasDatabaseName("AK_CongressMemberMatch_Tenant_Slug");
            }
        }
    }
}
