using Elysian.Domain.Seedwork;
using Finbuckle.MultiTenant;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Elysian.Domain.Data
{
    /// <summary>
    /// Another site's calendar for one property (Airbnb, Vrbo), read every few minutes so that a night
    /// reserved there is closed here. The address is one the owner pasted in: it is only ever fetched through
    /// the guarded reader, which refuses anything that isn't a public https address.
    /// </summary>
    public class StayFeed : AuditableEntity
    {
        public const int MaxNameLength = 60;
        public const int MaxUrlLength = 1000;
        public const int MaxPerProperty = 5;

        public Guid StayFeedId { get; set; }

        /// <summary>
        /// Set by the tenant filter on save
        /// </summary>
        public string TenantId { get; set; }

        public Guid StayPropertyId { get; set; }

        /// <summary>What the owner calls it: "Airbnb"</summary>
        public string Name { get; set; }

        /// <summary>The address of the calendar. Holds the other site's own secret, so it is never logged and never sent to a browser whole.</summary>
        public string Url { get; set; }

        public DateTimeOffset? LastFetchedAt { get; set; }

        public DateTimeOffset? LastSucceededAt { get; set; }

        /// <summary>Why the last read failed, in words for the owner; null when it worked</summary>
        public string? LastError { get; set; }

        /// <summary>How many reservations the last good read held, from today on</summary>
        public int EventCount { get; set; }

        /// <summary>When the owner was emailed that it has stopped being readable, so they are told once per outage</summary>
        public DateTimeOffset? ToldFailingAt { get; set; }

        public class Configuration : AuditableEntityConfiguration<StayFeed>
        {
            public override void Configure(EntityTypeBuilder<StayFeed> builder)
            {
                base.Configure(builder);
                builder.HasKey(k => k.StayFeedId);
                builder.Property(e => e.StayFeedId).ValueGeneratedNever();
                builder.Property(e => e.Name).IsRequired().HasMaxLength(MaxNameLength);
                builder.Property(e => e.Url).IsRequired().HasMaxLength(MaxUrlLength);
                builder.Property(e => e.LastError).HasMaxLength(300);
                // Checked as it is saved: of two reads at once, one tells the owner the calendar has stopped answering
                builder.Property(e => e.ToldFailingAt).IsConcurrencyToken();

                builder.HasIndex(["TenantId", nameof(StayPropertyId)]).HasDatabaseName("IX_StayFeed_Property");
                builder.HasOne<StayProperty>().WithMany().HasForeignKey(e => e.StayPropertyId).OnDelete(DeleteBehavior.Cascade);

                builder.IsMultiTenant();
                builder.ToTable("StayFeed");
            }
        }
    }
}
