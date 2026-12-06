using Elysian.Domain.Seedwork;
using Finbuckle.MultiTenant;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Elysian.Domain.Data
{
    /// <summary>
    /// One version of a site's watermark (docs/gallery-delivery/PLAN.md, "Phase 6 contract"). A row is added
    /// on every change, removing the watermark included, and never edited afterwards apart from
    /// <see cref="Problem"/>: galleries and storage paths (m{Version}) name a version, so an old one can still
    /// be drawn for as long as a gallery shows it. The current watermark is the row with the highest version.
    /// </summary>
    public class ClientGalleryWatermark : AuditableEntity
    {
        public const int MaxText = 60;

        public Guid WatermarkId { get; set; }

        /// <summary>1, 2, 3... per site; unique per site</summary>
        public int Version { get; set; }

        /// <summary>"logo", "text" or "none" (the watermark was removed)</summary>
        public string Kind { get; set; }

        /// <summary>For text: what was typed, so the form can show it again</summary>
        public string? Text { get; set; }

        /// <summary>For text: "white" or "black"</summary>
        public string? TextColor { get; set; }

        /// <summary>
        /// The PNG the server made from the upload, in gallery-originals: "{tenant}/watermarks/{imageId}.png".
        /// Several versions share one when only the position, size or opacity changed. Null for "none".
        /// </summary>
        public string? ImageName { get; set; }

        public int? ImageWidth { get; set; }
        public int? ImageHeight { get; set; }

        /// <summary>The image has no transparent pixel, so it is drawn as a box</summary>
        public bool ImageOpaque { get; set; }

        public string Position { get; set; }

        /// <summary>The mark's longer side as a share of the photo's shorter side, 5 to 80</summary>
        public int SizePercent { get; set; }

        /// <summary>10 to 100</summary>
        public int OpacityPercent { get; set; }

        /// <summary>Set by a job that couldn't read the image; shown on the Watermark page</summary>
        public string? Problem { get; set; }

        public class Configuration : AuditableEntityConfiguration<ClientGalleryWatermark>
        {
            public override void Configure(EntityTypeBuilder<ClientGalleryWatermark> builder)
            {
                base.Configure(builder);

                builder.IsMultiTenant();

                builder.HasKey(k => k.WatermarkId);
                builder.Property(e => e.WatermarkId).ValueGeneratedNever();

                // Two saves made from the same version collide here, and the second is told to reload
                builder.HasIndex(["Version", "TenantId"])
                    .IsUnique()
                    .HasDatabaseName("AK_ClientGalleryWatermark_Version");

                builder.Property(e => e.Kind).IsRequired().HasMaxLength(8);
                builder.Property(e => e.Text).HasMaxLength(MaxText);
                builder.Property(e => e.TextColor).HasMaxLength(8);
                builder.Property(e => e.ImageName).HasMaxLength(256);
                builder.Property(e => e.ImageOpaque).HasDefaultValue(false);
                builder.Property(e => e.Position).IsRequired().HasMaxLength(16);
                builder.Property(e => e.Problem).HasMaxLength(512);

                builder.ToTable("ClientGalleryWatermark");
            }
        }
    }
}
