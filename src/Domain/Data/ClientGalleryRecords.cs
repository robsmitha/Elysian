using Elysian.Domain.Constants;
using Elysian.Domain.Seedwork;
using Finbuckle.MultiTenant;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Elysian.Domain.Data
{
    /// <summary>
    /// Something that happened in a client gallery, for the photographer's feed. Only ever added to, and kept
    /// small on purpose: not a row per view, and one "downloaded" row per visitor per day for single photos.
    /// </summary>
    public class ClientGalleryActivity : AuditableEntity
    {
        public long ActivityId { get; set; }

        public Guid GalleryId { get; set; }
        public ClientGallery? Gallery { get; set; }

        /// <summary>One of <see cref="ClientGalleryActivityKinds"/></summary>
        public string Kind { get; set; }

        public Guid? VisitorId { get; set; }
        public string? Email { get; set; }

        /// <summary>
        /// Small JSON, e.g. {"kind":"gallery","size":"original","photos":412} or {"count":3}. Never a code,
        /// a PIN or anything else a visitor typed to get in.
        /// </summary>
        public string? Detail { get; set; }

        public DateTimeOffset At { get; set; }

        public class Configuration : AuditableEntityConfiguration<ClientGalleryActivity>
        {
            public override void Configure(EntityTypeBuilder<ClientGalleryActivity> builder)
            {
                base.Configure(builder);

                builder.IsMultiTenant();

                builder.HasKey(k => k.ActivityId);
                builder.Property(e => e.ActivityId).ValueGeneratedOnAdd();

                builder.Property(e => e.Kind).IsRequired().HasMaxLength(24);
                builder.Property(e => e.Email).HasMaxLength(320);
                builder.Property(e => e.Detail).HasMaxLength(400);

                builder.HasIndex(["GalleryId", "ActivityId"]).HasDatabaseName("IX_ClientGalleryActivity_Gallery_ActivityId");
                // The feed across every gallery of a site
                builder.HasIndex(["TenantId", "ActivityId"]).HasDatabaseName("IX_ClientGalleryActivity_Tenant_Activity");

                builder.HasOne(b => b.Gallery)
                    .WithMany()
                    .HasForeignKey(b => b.GalleryId)
                    .OnDelete(DeleteBehavior.Restrict);

                builder.ToTable("ClientGalleryActivity");
            }
        }
    }

    /// <summary>
    /// A gallery's views and new visitors on one UTC day. Views are counted here, not in the activity feed.
    /// Changed only by "add one" statements in the database, so two views at the same moment both count.
    /// </summary>
    public class ClientGalleryDailyStat : AuditableEntity
    {
        public long StatId { get; set; }

        public Guid GalleryId { get; set; }
        public ClientGallery? Gallery { get; set; }

        /// <summary>UTC</summary>
        public DateOnly Day { get; set; }

        /// <summary>Page loads that got as far as the photos</summary>
        public int Views { get; set; }

        /// <summary>Visitors seen for the first time that day</summary>
        public int Visitors { get; set; }

        public class Configuration : AuditableEntityConfiguration<ClientGalleryDailyStat>
        {
            public override void Configure(EntityTypeBuilder<ClientGalleryDailyStat> builder)
            {
                base.Configure(builder);

                builder.IsMultiTenant();

                builder.HasKey(k => k.StatId);
                builder.Property(e => e.StatId).ValueGeneratedOnAdd();

                builder.HasIndex(["GalleryId", "Day"]).IsUnique().HasDatabaseName("AK_ClientGalleryDailyStat_Gallery_Day");

                builder.HasOne(b => b.Gallery)
                    .WithMany()
                    .HasForeignKey(b => b.GalleryId)
                    .OnDelete(DeleteBehavior.Restrict);

                builder.ToTable("ClientGalleryDailyStat");
            }
        }
    }
}
