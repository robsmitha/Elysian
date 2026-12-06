using System.Text.Json;
using Elysian.Domain.Seedwork;
using Finbuckle.MultiTenant;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Elysian.Domain.Data
{
    /// <summary>
    /// A client gallery's settings kept under a name, to start new galleries with or to copy onto one that
    /// exists. It holds the five settings groups and the language as a gallery holds them, plus three things
    /// only a new gallery takes: how long it stays open, whether it gets an access code, and the sets it starts
    /// with. It never holds a title, link, code, PIN, cover, contact or photo: each gallery makes its own code
    /// and PIN. At most one preset of a site is its default, held by a filtered unique index.
    ///
    /// Kept as written for months, so a value may no longer be offered when it is used; it is cleaned then,
    /// never refused.
    /// </summary>
    public class ClientGalleryPreset : AuditableEntity
    {
        public const int MaxName = 60;
        public const int MaxSetNames = 20;
        public const int MaxExpiryDays = 3650;

        public Guid PresetId { get; set; }

        public string Name { get; set; }

        /// <summary>New galleries start with this preset when nothing else is chosen</summary>
        public bool IsDefault { get; set; }

        public ClientGalleryDesign Design { get; set; } = ClientGalleryDesign.Default;
        public ClientGalleryPrivacy Privacy { get; set; } = ClientGalleryPrivacy.ForNewGallery;

        /// <summary>The download settings without a PIN and without per-set switches</summary>
        public ClientGalleryDownloads Downloads { get; set; } = ClientGalleryDownloads.ForNewGallery;
        public ClientGalleryFavorites Favorites { get; set; } = ClientGalleryFavorites.ForNewGallery;
        public ClientGalleryReminder Reminder { get; set; } = ClientGalleryReminder.ForNewGallery;

        public string Language { get; set; } = "en";

        /// <summary>A new gallery closes this many days after it is made, or never when null</summary>
        public int? ExpiryDays { get; set; }

        /// <summary>A new gallery gets a generated access code</summary>
        public bool AccessCode { get; set; } = true;

        /// <summary>The sets a new gallery starts with, in order: 1 to <see cref="MaxSetNames"/> names</summary>
        public List<string> SetNames { get; set; } = [];

        public class Configuration : AuditableEntityConfiguration<ClientGalleryPreset>
        {
            private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

            public override void Configure(EntityTypeBuilder<ClientGalleryPreset> builder)
            {
                base.Configure(builder);

                builder.IsMultiTenant();

                builder.HasKey(k => k.PresetId);
                builder.Property(e => e.PresetId).ValueGeneratedNever();

                builder.Property(e => e.Name).IsRequired().HasMaxLength(MaxName);
                builder.Property(e => e.Language).IsRequired().HasMaxLength(16);

                // One default a site, whoever makes one at the same moment
                builder.HasIndex(["TenantId"])
                    .IsUnique()
                    .HasDatabaseName("AK_ClientGalleryPreset_Default")
                    .HasFilter($"[{nameof(IsDefault)}] = 1 AND [{nameof(IsDeleted)}] = 0");

                // The gallery's own converters, so a preset reads exactly as a gallery does
                builder.Property(e => e.Design)
                    .HasConversion(design => design.ToJson(), json => ClientGalleryDesign.FromJson(json))
                    .IsRequired()
                    .HasMaxLength(2000);
                builder.Property(e => e.Privacy)
                    .HasConversion(privacy => privacy.ToJson(), json => ClientGalleryPrivacy.FromJson(json))
                    .IsRequired()
                    .HasMaxLength(2000);
                builder.Property(e => e.Downloads)
                    .HasConversion(downloads => downloads.ToJson(), json => ClientGalleryDownloads.FromJson(json),
                        new ValueComparer<ClientGalleryDownloads>((a, b) => a!.ToJson() == b!.ToJson(), v => v.ToJson().GetHashCode(), v => v))
                    .IsRequired()
                    .HasMaxLength(2000);
                builder.Property(e => e.Favorites)
                    .HasConversion(favorites => favorites.ToJson(), json => ClientGalleryFavorites.FromJson(json))
                    .IsRequired()
                    .HasMaxLength(2000);
                builder.Property(e => e.Reminder)
                    .HasConversion(reminder => reminder.ToJson(), json => ClientGalleryReminder.FromJson(json))
                    .IsRequired()
                    .HasMaxLength(2000);
                builder.Property(e => e.SetNames)
                    .HasConversion(names => JsonSerializer.Serialize(names, JsonOptions),
                        json => string.IsNullOrWhiteSpace(json) ? new List<string>() : JsonSerializer.Deserialize<List<string>>(json, JsonOptions) ?? new List<string>(),
                        new ValueComparer<List<string>>((a, b) => a!.SequenceEqual(b!), v => string.Join("\n", v).GetHashCode(), v => v.ToList()))
                    .IsRequired()
                    .HasMaxLength(2000);

                builder.ToTable("ClientGalleryPreset");
            }
        }
    }
}
