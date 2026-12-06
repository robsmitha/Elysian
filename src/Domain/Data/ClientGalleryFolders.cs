using Elysian.Domain.Seedwork;
using Finbuckle.MultiTenant;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Elysian.Domain.Data
{
    /// <summary>
    /// A name the photographer gives to a group of client galleries, to find them again and, when they choose,
    /// to share them on one page. A gallery is in one folder or none; folders are one level deep.
    ///
    /// The shared page (/g/f/{slug}) lists the title, date and cover of each published gallery in the folder
    /// that has not closed: nothing each gallery's own link does not already show before its code. Every
    /// gallery still asks for its own code. The folder has no code of its own.
    /// </summary>
    public class ClientGalleryFolder : AuditableEntity
    {
        public const int MaxName = 120;

        public Guid FolderId { get; set; }

        public string Name { get; set; }

        /// <summary>
        /// The end of the shared page's address, ten random characters made as a gallery's are, unique per
        /// site. A new link is a new slug: the old address stops answering at once.
        /// </summary>
        public string Slug { get; set; }

        /// <summary>Off until the photographer switches it on: until then the page answers nowhere</summary>
        public bool IsShared { get; set; }

        /// <summary>Goes up on every change to what the shared page draws, so the edge's copy names its version</summary>
        public int HeadVersion { get; set; }

        public class Configuration : AuditableEntityConfiguration<ClientGalleryFolder>
        {
            public override void Configure(EntityTypeBuilder<ClientGalleryFolder> builder)
            {
                base.Configure(builder);

                builder.IsMultiTenant();

                builder.HasKey(k => k.FolderId);
                builder.Property(e => e.FolderId).ValueGeneratedNever();

                builder.Property(e => e.Name).IsRequired().HasMaxLength(MaxName);
                builder.Property(e => e.Slug).IsRequired().HasMaxLength(64);
                builder.HasIndex(["Slug", "TenantId"])
                    .IsUnique()
                    .HasDatabaseName("AK_ClientGalleryFolder_Slug")
                    .HasFilter($"[{nameof(IsDeleted)}] = 0");

                builder.Property(e => e.IsShared).HasDefaultValue(false);
                builder.Property(e => e.HeadVersion).HasDefaultValue(0);

                builder.ToTable("ClientGalleryFolder");
            }
        }
    }
}
