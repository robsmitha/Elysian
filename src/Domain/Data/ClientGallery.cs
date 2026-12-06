using System.Text.Json;
using Elysian.Domain.Constants;
using Elysian.Domain.Seedwork;
using Finbuckle.MultiTenant;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Elysian.Domain.Data
{
    /// <summary>
    /// How a client gallery's public page looks. Kept as one JSON value so a preset can copy it whole. Each
    /// value is a key the gallery page knows how to draw, from the lists in <see cref="ClientGalleryDesigns"/>.
    /// The last three were added later: a row stored before them holds only the first four, and reads as
    /// "regular", "regular", "bar", which is the grid and the menu that row always had.
    /// </summary>
    public sealed record ClientGalleryDesign(string Cover = "center", string Palette = "light", string Font = "sans", string Grid = "masonry",
        string Size = "regular", string Spacing = "regular", string Nav = "bar")
    {
        private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

        public static readonly ClientGalleryDesign Default = new();

        public string ToJson() => JsonSerializer.Serialize(this, JsonOptions);

        /// <summary>
        /// A value missing from what was stored takes its default, so a look added later needs no migration
        /// </summary>
        public static ClientGalleryDesign FromJson(string? json) =>
            string.IsNullOrWhiteSpace(json) ? Default : JsonSerializer.Deserialize<ClientGalleryDesign>(json, JsonOptions) ?? Default;
    }

    /// <summary>
    /// A private gallery a photographer delivers to a client by link: sets of photos behind an optional
    /// access code, open until it expires. Not a portfolio category, which is also called a gallery elsewhere.
    /// </summary>
    public class ClientGallery : AuditableEntity
    {
        /// <summary>
        /// Also the storage folder for everything the gallery holds, so it must never be reused
        /// </summary>
        public Guid GalleryId { get; set; }

        public string Title { get; set; }

        /// <summary>
        /// The end of the gallery's public address (/g/{slug}), unique per tenant. Random by default, so an
        /// address can't be guessed from a client's name.
        /// </summary>
        public string Slug { get; set; }

        public DateOnly? EventDate { get; set; }
        public ClientGalleryStatus Status { get; set; }

        /// <summary>
        /// First time the gallery was published
        /// </summary>
        public DateTimeOffset? PublishedAt { get; set; }

        /// <summary>
        /// One of this gallery's photos, or null for no cover. Deliberately not a foreign key: photos point at
        /// their gallery, and a second key pointing back would leave neither table deletable first when a
        /// site's rows are erased. The handlers that delete photos clear it.
        /// </summary>
        public Guid? CoverMediaId { get; set; }

        /// <summary>
        /// Where the cover's subject is, 0..1 from the top-left; the page keeps this point in view
        /// </summary>
        public double CoverFocusX { get; set; } = 0.5;
        public double CoverFocusY { get; set; } = 0.5;

        /// <summary>
        /// Goes up each time a different photo becomes the cover, so a cover address is never overwritten
        /// </summary>
        public int CoverVersion { get; set; }

        /// <summary>
        /// What a visitor types to get in, or null when the link alone is enough. Kept readable, not hashed,
        /// on purpose: the photographer has to be able to see it again and copy it into a message to a client.
        /// It protects photos, not an account, and is never logged or sent to the edge.
        /// </summary>
        public string? AccessCode { get; set; }

        /// <summary>
        /// When the gallery closes to visitors, or null for never
        /// </summary>
        public DateTimeOffset? ExpiresAt { get; set; }

        public string Language { get; set; } = "en";

        /// <summary>
        /// Goes up when photos or sets change; visitors' photo lists are cached by it
        /// </summary>
        public int ContentVersion { get; set; }

        /// <summary>
        /// Goes up when the access code or the download PIN changes. A visitor's token names the version it was issued for, so
        /// changing either signs everyone out (and what they had proven of the PIN goes with it).
        /// </summary>
        public int AccessVersion { get; set; }

        /// <summary>
        /// Goes up when anything the edge draws the cover screen from changes
        /// </summary>
        public int HeadVersion { get; set; }

        /// <summary>
        /// Measured bytes of everything kept for the gallery: originals and the display sizes made from them
        /// </summary>
        public long StoredBytes { get; set; }

        public ClientGalleryDesign Design { get; set; } = ClientGalleryDesign.Default;

        /// <summary>
        /// Wrong access codes tried since <see cref="WrongCodeWindowStart"/>. Counted here, in the database,
        /// so the ceiling holds across every instance of the host.
        /// </summary>
        public int WrongCodeCount { get; set; }
        public DateTimeOffset? WrongCodeWindowStart { get; set; }

        /// <summary>
        /// What a visitor types before their first download when <see cref="ClientGalleryDownloads.RequirePin"/>
        /// is on: 4 to 8 digits. Kept readable for the same reason as <see cref="AccessCode"/>; never logged,
        /// never sent to the edge.
        /// </summary>
        public string? DownloadPin { get; set; }

        public ClientGalleryDownloads Downloads { get; set; } = ClientGalleryDownloads.Off;

        public ClientGalleryPrivacy Privacy { get; set; } = ClientGalleryPrivacy.Default;

        /// <summary>Favorites and comments. Off until the photographer switches them on, or the gallery is made with them on.</summary>
        public ClientGalleryFavorites Favorites { get; set; } = ClientGalleryFavorites.Off;

        /// <summary>
        /// Wrong PINs tried since <see cref="WrongPinWindowStart"/>, counted in the database like wrong codes.
        /// A 4-digit PIN is only safe with this ceiling.
        /// </summary>
        public int WrongPinCount { get; set; }
        public DateTimeOffset? WrongPinWindowStart { get; set; }

        /// <summary>
        /// A mark the photographer gives a gallery to find it again. It belongs to the site: everyone who manages
        /// the galleries sees the same stars. Nothing a visitor sees depends on it.
        /// </summary>
        public bool IsStarred { get; set; }

        /// <summary>The email to the contacts before the gallery closes. Off ("{}") for every gallery made before it existed.</summary>
        public ClientGalleryReminder Reminder { get; set; } = ClientGalleryReminder.Off;

        /// <summary>
        /// The folder the photographer put the gallery in, or null for none. Deliberately not a foreign key, for
        /// the reason <see cref="CoverMediaId"/> is not; deleting a folder clears it on its galleries in the same save.
        /// </summary>
        public Guid? FolderId { get; set; }

        /// <summary>
        /// The watermark version visitors are shown ("{galleryId}/m{MarkVersion}/..."), or null for the clean
        /// set. Only the switch-over once every photo is drawn, switching the watermark off and removing the
        /// site's watermark change it.
        /// </summary>
        public int? MarkVersion { get; set; }

        /// <summary>When a drawing job for the gallery was last queued or ran; the sweep notices a stalled one by it</summary>
        public DateTimeOffset? MarkQueuedAt { get; set; }

        public List<ClientGallerySet> Sets { get; set; } = [];

        public class Configuration : AuditableEntityConfiguration<ClientGallery>
        {
            public override void Configure(EntityTypeBuilder<ClientGallery> builder)
            {
                base.Configure(builder);

                builder.IsMultiTenant();

                builder.HasKey(k => k.GalleryId);
                builder.Property(e => e.GalleryId).ValueGeneratedNever();

                builder.Property(e => e.Title).IsRequired().HasMaxLength(160);
                builder.Property(e => e.Slug).IsRequired().HasMaxLength(64);
                builder.HasIndex(["Slug", "TenantId"])
                    .IsUnique()
                    .HasDatabaseName("AK_ClientGallery_Slug")
                    .HasFilter($"[{nameof(IsDeleted)}] = 0");
                builder.HasIndex(["TenantId", "CreatedAt"]).HasDatabaseName("IX_ClientGallery_Tenant_CreatedAt");

                builder.Property(e => e.Status).HasConversion<string>().HasMaxLength(16);
                builder.Property(e => e.AccessCode).HasMaxLength(32);
                builder.Property(e => e.Language).IsRequired().HasMaxLength(16);
                builder.Property(e => e.Design)
                    .HasConversion(design => design.ToJson(), json => ClientGalleryDesign.FromJson(json))
                    .IsRequired()
                    .HasMaxLength(2000);

                builder.Property(e => e.DownloadPin).HasMaxLength(8);

                // Compared and copied as their JSON: a list inside has no value equality of its own.
                // The column default is what a gallery made before these settings existed reads: everything off.
                builder.Property(e => e.Downloads)
                    .HasConversion(downloads => downloads.ToJson(), json => ClientGalleryDownloads.FromJson(json),
                        new ValueComparer<ClientGalleryDownloads>((a, b) => a!.ToJson() == b!.ToJson(), v => v.ToJson().GetHashCode(), v => v))
                    .IsRequired()
                    .HasMaxLength(2000)
                    .HasDefaultValueSql("N'{}'");
                builder.Property(e => e.Privacy)
                    .HasConversion(privacy => privacy.ToJson(), json => ClientGalleryPrivacy.FromJson(json))
                    .IsRequired()
                    .HasMaxLength(2000)
                    .HasDefaultValueSql("N'{}'");
                builder.Property(e => e.WrongPinCount).HasDefaultValue(0);

                // The column default is what a gallery made before favorites existed reads: both off
                builder.Property(e => e.Favorites)
                    .HasConversion(favorites => favorites.ToJson(), json => ClientGalleryFavorites.FromJson(json))
                    .IsRequired()
                    .HasMaxLength(2000)
                    .HasDefaultValueSql("N'{}'");

                builder.Property(e => e.IsStarred).HasDefaultValue(false);

                // The column default is what a gallery made before reminders existed reads: no reminder
                builder.Property(e => e.Reminder)
                    .HasConversion(reminder => reminder.ToJson(), json => ClientGalleryReminder.FromJson(json))
                    .IsRequired()
                    .HasMaxLength(2000)
                    .HasDefaultValueSql("N'{}'");

                // The galleries list by folder, and the folder's shared page
                builder.HasIndex(["TenantId", "FolderId"]).HasDatabaseName("IX_ClientGallery_Tenant_FolderId");

                builder.ToTable("ClientGallery");
            }
        }
    }
}
