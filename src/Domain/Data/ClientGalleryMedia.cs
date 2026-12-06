using Elysian.Domain.Constants;
using Elysian.Domain.Seedwork;
using Finbuckle.MultiTenant;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Elysian.Domain.Data
{
    /// <summary>
    /// One photo in a client gallery: the file the photographer uploaded, kept byte for byte for download,
    /// and the display sizes made from it.
    /// </summary>
    public class ClientGalleryMedia : AuditableEntity
    {
        /// <summary>
        /// Also the storage folder for the original and its display sizes, so it must never be reused.
        /// Random, and only ever listed to a visitor allowed to see the photo.
        /// </summary>
        public Guid MediaId { get; set; }

        public Guid GalleryId { get; set; }
        public ClientGallery? Gallery { get; set; }

        public Guid SetId { get; set; }
        public ClientGallerySet? Set { get; set; }

        /// <summary>
        /// One of <see cref="ClientGalleryMediaTypes"/>
        /// </summary>
        public string MediaType { get; set; } = ClientGalleryMediaTypes.Photo;

        public int SortOrder { get; set; }

        public string OriginalFileName { get; set; }
        public string OriginalBlobName { get; set; }

        /// <summary>
        /// What the browser said the file's size was when it asked for an upload link. Only used to hold
        /// room in the allowance until the real file has been measured.
        /// </summary>
        public long DeclaredSize { get; set; }

        /// <summary>
        /// The original's size as measured in storage; 0 until it has been processed
        /// </summary>
        public long OriginalSize { get; set; }

        /// <summary>
        /// The display sizes made from the original, in bytes
        /// </summary>
        public long DerivedSize { get; set; }

        /// <summary>
        /// What the file really is, decided from its contents, e.g. "image/jpeg"
        /// </summary>
        public string? MimeType { get; set; }

        /// <summary>
        /// Oriented pixel dimensions of the original, known once processing completes
        /// </summary>
        public int? Width { get; set; }
        public int? Height { get; set; }

        /// <summary>
        /// When the camera says the photo was taken. A camera that doesn't record its time zone gives the
        /// time on its clock, which is kept as if it were UTC.
        /// </summary>
        public DateTimeOffset? CapturedAt { get; set; }

        /// <summary>
        /// The photo's average color as "#rrggbb", shown in its place while it loads
        /// </summary>
        public string? Color { get; set; }

        /// <summary>
        /// The version folder the display sizes are in; goes up on every processing so no address is overwritten
        /// </summary>
        public int Version { get; set; }

        /// <summary>
        /// CRC-32 of the original's bytes, kept so a ZIP can be written without reading the file twice
        /// </summary>
        public long? OriginalCrc32 { get; set; }

        public ClientGalleryMediaStatus Status { get; set; }
        public string? ProcessingError { get; set; }

        /// <summary>
        /// Only for the client the gallery was made for; never listed to other visitors
        /// </summary>
        public bool IsClientPrivate { get; set; }

        /// <summary>
        /// Kept in the gallery but shown to no visitor
        /// </summary>
        public bool IsHidden { get; set; }

        /// <summary>
        /// Set while this row is a new file on its way to take another photo's place: the photo it replaces.
        /// Such a row is listed to nobody, not even the photographer as a photo of its own; when its display
        /// sizes are made it takes the other's place in one save and this goes back to null. Deliberately not a
        /// foreign key, for the reason <see cref="ClientGallery.CoverMediaId"/> is not.
        /// </summary>
        public Guid? ReplacesMediaId { get; set; }

        /// <summary>
        /// Set while this row is a copy on its way from another photo of the site (in this gallery or another):
        /// the photo it is copied from. The copy job writes the files under this row's own id and then, in one
        /// save, makes it ready and sets this back to null. Not a foreign key, for the reason
        /// <see cref="ClientGallery.CoverMediaId"/> is not.
        /// </summary>
        public Guid? CopyOfMediaId { get; set; }

        /// <summary>
        /// With <see cref="CopyOfMediaId"/>: the copy is a move, so the photo it is copied from is deleted in the
        /// same save that makes this one ready
        /// </summary>
        public bool MovesSource { get; set; }

        /// <summary>
        /// The newest watermark version whose marked files exist for this photo's current <see cref="Version"/>,
        /// under "{galleryId}/m{MarkedVersion}/{mediaId}/v{Version}/"; null when none do
        /// </summary>
        public int? MarkedVersion { get; set; }

        /// <summary>Bytes of that marked set. Counted in the gallery's StoredBytes.</summary>
        public long MarkedSize { get; set; }

        public class Configuration : AuditableEntityConfiguration<ClientGalleryMedia>
        {
            public override void Configure(EntityTypeBuilder<ClientGalleryMedia> builder)
            {
                base.Configure(builder);

                builder.IsMultiTenant();

                builder.HasKey(k => k.MediaId);
                builder.Property(e => e.MediaId).ValueGeneratedNever();

                builder.Property(e => e.MediaType).IsRequired().HasMaxLength(16);
                builder.Property(e => e.OriginalFileName).IsRequired().HasMaxLength(256);
                builder.Property(e => e.OriginalBlobName).IsRequired().HasMaxLength(512);
                builder.Property(e => e.MimeType).HasMaxLength(64);
                builder.Property(e => e.Color).HasMaxLength(7);
                builder.Property(e => e.Status).HasConversion<string>().HasMaxLength(16);
                builder.Property(e => e.ProcessingError).HasMaxLength(2048);

                builder.HasIndex(["GalleryId", "SetId", "SortOrder"]).HasDatabaseName("IX_ClientGalleryMedia_GalleryId_SetId_SortOrder");
                // The allowance sums what is still arriving across a site, and the sweep looks for uploads left behind
                builder.HasIndex(["TenantId", "Status"]).HasDatabaseName("IX_ClientGalleryMedia_Tenant_Status");

                builder.Property(e => e.MovesSource).HasDefaultValue(false);
                builder.Property(e => e.MarkedSize).HasDefaultValue(0L);

                // Every side is soft-deleted, so neither key cascades
                builder.HasOne(b => b.Gallery)
                    .WithMany()
                    .HasForeignKey(b => b.GalleryId)
                    .OnDelete(DeleteBehavior.Restrict);

                builder.HasOne(b => b.Set)
                    .WithMany()
                    .HasForeignKey(b => b.SetId)
                    .OnDelete(DeleteBehavior.Restrict);

                builder.ToTable("ClientGalleryMedia");
            }
        }
    }
}
