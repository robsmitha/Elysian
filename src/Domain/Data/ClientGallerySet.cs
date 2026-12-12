using Elysian.Domain.Constants;
using Elysian.Domain.Seedwork;
using Finbuckle.MultiTenant;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Elysian.Domain.Data
{
    /// <summary>
    /// A named group of photos inside a client gallery, e.g. "Ceremony". Every gallery has at least one.
    /// </summary>
    public class ClientGallerySet : AuditableEntity
    {
        public Guid SetId { get; set; }

        public Guid GalleryId { get; set; }
        public ClientGallery? Gallery { get; set; }

        public string Name { get; set; }
        public string? Description { get; set; }
        public int SortOrder { get; set; }

        /// <summary>
        /// Only <see cref="ClientGallerySetVisibility.Public"/> sets are shown to visitors
        /// </summary>
        public ClientGallerySetVisibility Visibility { get; set; }

        public bool CanDownload { get; set; } = true;

        /// <summary>
        /// The most photos of this set one favorites list may hold, 1 to 2,000, or null for no limit of the
        /// set's own. The gallery's own limits still apply.
        /// </summary>
        public int? FavoriteLimit { get; set; }

        public class Configuration : AuditableEntityConfiguration<ClientGallerySet>
        {
            public override void Configure(EntityTypeBuilder<ClientGallerySet> builder)
            {
                base.Configure(builder);

                builder.IsMultiTenant();

                builder.HasKey(k => k.SetId);
                builder.Property(e => e.SetId).ValueGeneratedNever();

                builder.Property(e => e.Name).IsRequired().HasMaxLength(120);
                builder.Property(e => e.Description).HasMaxLength(1000);
                builder.Property(e => e.Visibility).HasConversion<string>().HasMaxLength(16);
                builder.HasIndex(["GalleryId", "SortOrder"]).HasDatabaseName("IX_ClientGallerySet_GalleryId_SortOrder");

                // Both sides are soft-deleted, so the key never cascades
                builder.HasOne(b => b.Gallery)
                    .WithMany(g => g.Sets)
                    .HasForeignKey(b => b.GalleryId)
                    .OnDelete(DeleteBehavior.Restrict);

                builder.ToTable("ClientGallerySet");
            }
        }
    }
}
