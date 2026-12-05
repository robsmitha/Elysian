using Elysian.Domain.Constants;
using Elysian.Domain.Seedwork;
using Finbuckle.MultiTenant;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Elysian.Domain.Data
{
    /// <summary>
    /// One download from a client gallery. Only ever added to. Written when a link is issued, which is the
    /// last thing this backend sees of a download.
    /// </summary>
    public class ClientGalleryDownload : AuditableEntity
    {
        public long DownloadId { get; set; }

        public Guid GalleryId { get; set; }
        public ClientGallery? Gallery { get; set; }

        public Guid? VisitorId { get; set; }

        /// <summary>Copied from the visitor at the time; what a download limit counts by</summary>
        public string? Email { get; set; }

        /// <summary>One of <see cref="ClientGalleryDownloadKinds"/></summary>
        public string Kind { get; set; }

        /// <summary>One of <see cref="ClientGalleryDownloadSizes"/></summary>
        public string Size { get; set; }

        // The one that fits the kind. Not keys: a photo, a set or a ZIP may be deleted first.
        public Guid? MediaId { get; set; }
        public Guid? SetId { get; set; }
        public Guid? ArchiveId { get; set; }

        /// <summary>The photo's or the ZIP's name, as given to the browser</summary>
        public string? FileName { get; set; }

        /// <summary>1 for a photo</summary>
        public int Photos { get; set; }

        /// <summary>0 for a web-size photo, which is not measured per file</summary>
        public long Bytes { get; set; }

        public DateTimeOffset At { get; set; }

        public class Configuration : AuditableEntityConfiguration<ClientGalleryDownload>
        {
            public override void Configure(EntityTypeBuilder<ClientGalleryDownload> builder)
            {
                base.Configure(builder);

                builder.IsMultiTenant();

                builder.HasKey(k => k.DownloadId);
                builder.Property(e => e.DownloadId).ValueGeneratedOnAdd();

                builder.Property(e => e.Email).HasMaxLength(320);
                builder.Property(e => e.Kind).IsRequired().HasMaxLength(16);
                builder.Property(e => e.Size).IsRequired().HasMaxLength(16);
                builder.Property(e => e.FileName).HasMaxLength(256);

                builder.HasIndex(["GalleryId", "DownloadId"]).HasDatabaseName("IX_ClientGalleryDownload_Gallery_DownloadId");
                // What a limit counts: the distinct photos an address has downloaded one at a time
                builder.HasIndex(["GalleryId", "Email", "Kind"])
                    .HasDatabaseName("IX_ClientGalleryDownload_Gallery_Email_Kind")
                    .IncludeProperties(nameof(MediaId));

                builder.HasOne(b => b.Gallery)
                    .WithMany()
                    .HasForeignKey(b => b.GalleryId)
                    .OnDelete(DeleteBehavior.Restrict);

                builder.ToTable("ClientGalleryDownload");
            }
        }
    }

    /// <summary>
    /// Extra downloads given to an email address in one gallery, on top of the gallery's limit
    /// </summary>
    public class ClientGalleryDownloadGrant : AuditableEntity
    {
        public const int MaxCount = 10000;

        public Guid GrantId { get; set; }

        public Guid GalleryId { get; set; }
        public ClientGallery? Gallery { get; set; }

        public string Email { get; set; }
        public int Count { get; set; }

        /// <summary>One of <see cref="ClientGalleryGrantSources"/></summary>
        public string Source { get; set; } = ClientGalleryGrantSources.Gift;

        /// <summary>The photographer's note; a payment id later</summary>
        public string? Reference { get; set; }

        public class Configuration : AuditableEntityConfiguration<ClientGalleryDownloadGrant>
        {
            public override void Configure(EntityTypeBuilder<ClientGalleryDownloadGrant> builder)
            {
                base.Configure(builder);

                builder.IsMultiTenant();

                builder.HasKey(k => k.GrantId);
                builder.Property(e => e.GrantId).ValueGeneratedNever();

                builder.Property(e => e.Email).IsRequired().HasMaxLength(320);
                builder.Property(e => e.Source).IsRequired().HasMaxLength(16);
                builder.Property(e => e.Reference).HasMaxLength(200);

                builder.HasIndex(["GalleryId", "Email"]).HasDatabaseName("IX_ClientGalleryDownloadGrant_Gallery_Email");

                builder.HasOne(b => b.Gallery)
                    .WithMany()
                    .HasForeignKey(b => b.GalleryId)
                    .OnDelete(DeleteBehavior.Restrict);

                builder.ToTable("ClientGalleryDownloadGrant");
            }
        }
    }

    /// <summary>
    /// One ZIP of a set, of a whole gallery or of a list of favorites, in one or more parts. Its id is also its folder in the
    /// archives container. Reused for as long as the gallery's content has not changed.
    /// </summary>
    public class ClientGalleryArchive : AuditableEntity
    {
        public Guid ArchiveId { get; set; }

        public Guid GalleryId { get; set; }
        public ClientGallery? Gallery { get; set; }

        /// <summary>One of <see cref="ClientGalleryArchiveScopes"/></summary>
        public string Scope { get; set; }
        public Guid? SetId { get; set; }

        /// <summary>The list of favorites, when <see cref="Scope"/> is <see cref="ClientGalleryArchiveScopes.List"/>. Not a key: a list may be deleted first.</summary>
        public Guid? ListId { get; set; }

        /// <summary>The list's <see cref="ClientGalleryFavoriteList.Version"/> when the ZIP was asked for</summary>
        public int? ListVersion { get; set; }

        /// <summary>
        /// Asked for in the admin app. Holds every photo of the list, whatever the download settings say,
        /// and is never handed to a visitor.
        /// </summary>
        public bool ForOwner { get; set; }

        /// <summary>
        /// Who the photos were chosen as listed to: one of <see cref="ClientGalleryAudiences"/>. A guest's ZIP
        /// and a contact's of the same photos are two ZIPs, and each is handed only to its own audience.
        /// Every ZIP made before this existed was made from what a guest is listed, which is the default.
        /// </summary>
        public string Audience { get; set; } = ClientGalleryAudiences.Guest;

        /// <summary>One of <see cref="ClientGalleryDownloadSizes"/></summary>
        public string Size { get; set; }

        /// <summary>The gallery's content version when the ZIP was asked for</summary>
        public int ContentVersion { get; set; }

        /// <summary>One of <see cref="ClientGalleryArchiveStatuses"/></summary>
        public string Status { get; set; }

        public int Parts { get; set; }
        public int PartsDone { get; set; }
        public int Photos { get; set; }

        /// <summary>Of the parts written so far</summary>
        public long Bytes { get; set; }

        /// <summary>Without ".zip" and without the part number</summary>
        public string FileName { get; set; }

        /// <summary>Who asked first</summary>
        public Guid? RequestedByVisitorId { get; set; }

        public DateTimeOffset? ReadyAt { get; set; }

        /// <summary>When the ZIP is deleted, and its emailed link stops working</summary>
        public DateTimeOffset ExpiresAt { get; set; }

        public string? Error { get; set; }

        public class Configuration : AuditableEntityConfiguration<ClientGalleryArchive>
        {
            public override void Configure(EntityTypeBuilder<ClientGalleryArchive> builder)
            {
                base.Configure(builder);

                builder.IsMultiTenant();

                builder.HasKey(k => k.ArchiveId);
                builder.Property(e => e.ArchiveId).ValueGeneratedNever();

                builder.Property(e => e.Scope).IsRequired().HasMaxLength(16);
                builder.Property(e => e.Size).IsRequired().HasMaxLength(16);
                builder.Property(e => e.Status).IsRequired().HasMaxLength(16);
                builder.Property(e => e.FileName).IsRequired().HasMaxLength(200);
                builder.Property(e => e.Error).HasMaxLength(512);

                builder.HasIndex(["GalleryId", "Scope", "SetId", "Size", "ContentVersion"]).HasDatabaseName("IX_ClientGalleryArchive_Gallery_Scope_Set_Size_Version");
                builder.HasIndex(["GalleryId", "ListId", "Size", "ListVersion"]).HasDatabaseName("IX_ClientGalleryArchive_Gallery_List");
                builder.HasIndex(["TenantId", "ExpiresAt"]).HasDatabaseName("IX_ClientGalleryArchive_Tenant_ExpiresAt");

                builder.Property(e => e.ForOwner).HasDefaultValue(false);
                builder.Property(e => e.Audience).IsRequired().HasMaxLength(8).HasDefaultValue(ClientGalleryAudiences.Guest);

                builder.HasOne(b => b.Gallery)
                    .WithMany()
                    .HasForeignKey(b => b.GalleryId)
                    .OnDelete(DeleteBehavior.Restrict);

                builder.ToTable("ClientGalleryArchive");
            }
        }
    }
}
