using Elysian.Domain.Seedwork;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Elysian.Domain.Data
{
    /// <summary>
    /// A place an owner rents out by the night on a stays site: its own page, photos, amenities, house rules,
    /// guest limit and location. Listed properties are written to the edge with the site's content, so their
    /// pages are drawn there with no request here (elysian-platform docs/plans/short-term-stays.md).
    /// </summary>
    public class StayProperty : AuditableEntity
    {
        public const int MaxNameLength = 120;
        public const int MaxSlugLength = 120;
        public const int MaxSummaryLength = 200;
        public const int MaxDescriptionLength = 8000;
        public const int MaxRulesLength = 4000;
        public const int MaxInstructionsLength = 4000;
        public const int MaxLineLength = 200;

        /// <summary>The most photos one property shows. Keeps its page, and what the edge holds, small.</summary>
        public const int MaxPhotos = 40;

        /// <summary>The most properties one site has, listed or not</summary>
        public const int MaxPerSite = 50;

        /// <summary>More than any house sleeps; a number past it is a slip of the finger</summary>
        public const int MaxGuestsLimit = 50;

        public Guid StayPropertyId { get; set; }

        /// <summary>
        /// Set by the tenant filter on save
        /// </summary>
        public string TenantId { get; set; }

        /// <summary>
        /// The last part of the property's address on the site. Unique per tenant, and fixed once the
        /// property has been listed: a guest may have saved the link.
        /// </summary>
        public string Slug { get; set; }

        public string Name { get; set; }

        /// <summary>A line under the name, on its page and on the list of properties. Optional.</summary>
        public string? Summary { get; set; }

        /// <summary>About the place, in plain paragraphs. Never HTML.</summary>
        public string? Description { get; set; }

        /// <summary>The kind of place, one of the keys of the stays feature's own list ("cabin", "apartment"); null when unsaid</summary>
        public string? PropertyType { get; set; }

        /// <summary>The most people a booking may be for</summary>
        public int MaxGuests { get; set; }

        public int Bedrooms { get; set; }

        public int Beds { get; set; }

        /// <summary>Halves count: 1.5 is a bathroom and a powder room</summary>
        public decimal Bathrooms { get; set; }

        /// <summary>Keys of the stays feature's own list of amenities ("wifi", "hot-tub"), in no particular order</summary>
        public List<string> Amenities { get; set; } = [];

        /// <summary>The house rules, one to a line. Shown on the property's page and again before a guest pays.</summary>
        public string? HouseRules { get; set; }

        /// <summary>
        /// Where it is. The street address is never on the public page: a guest is given it once their stay
        /// is confirmed. The city and region are public.
        /// </summary>
        public string? AddressLine1 { get; set; }

        public string? AddressLine2 { get; set; }

        public string? City { get; set; }

        public string? Region { get; set; }

        public string? PostalCode { get; set; }

        /// <summary>Two letters: "US"</summary>
        public string? Country { get; set; }

        /// <summary>
        /// The IANA time zone the property is in ("America/New_York"). A night there is a calendar date in
        /// this zone, whatever zone the guest or the server is in.
        /// </summary>
        public string TimeZone { get; set; }

        /// <summary>The earliest a guest may arrive, on the property's own clock</summary>
        public TimeOnly CheckInTime { get; set; }

        /// <summary>The latest a guest may leave. Another guest may arrive the same day.</summary>
        public TimeOnly CheckOutTime { get; set; }

        /// <summary>How to get in and what to know on arrival. Private: sent to a guest whose stay is confirmed, never drawn on a page.</summary>
        public string? CheckInInstructions { get; set; }

        /// <summary>
        /// What a night costs, in cents. Null until its owner has set one: the property can be looked at and
        /// asked about, and not booked.
        /// </summary>
        public long? NightlyRateCents { get; set; }

        /// <summary>What a weekend night costs, when that is different</summary>
        public long? WeekendRateCents { get; set; }

        /// <summary>Which nights are weekend nights, as days of the week (0 is Sunday): Friday and Saturday to begin with</summary>
        public List<int> WeekendNights { get; set; } = [5, 6];

        /// <summary>Charged once per stay</summary>
        public long CleaningFeeCents { get; set; }

        /// <summary>
        /// Taken with a stay's last payment and given back after the guest leaves, unless the owner keeps part
        /// of it. 0 for none. Not part of what the stay costs.
        /// </summary>
        public long SecurityDepositCents { get; set; }

        /// <summary>
        /// The secret in the address other calendars read this property's taken dates from. Null until the
        /// owner asks for an address; changed, the old address stops working. Kept as it is rather than as a
        /// hash so the owner can be shown the address again: what it opens is which nights are taken, which
        /// the property's own page already shows anyone.
        /// </summary>
        public string? FeedKey { get; set; }

        /// <summary>The taxes added to a stay, as JSON: a name, a percentage, and whether it applies to the cleaning fee too. Read through the stays feature.</summary>
        public string? TaxesJson { get; set; }

        public int MinNights { get; set; } = 1;

        public int MaxNights { get; set; } = 30;

        /// <summary>How many days ahead a stay has to be booked: 0 lets a guest arrive today, 1 tomorrow</summary>
        public int MinNoticeDays { get; set; } = 1;

        /// <summary>How far ahead the calendar is open: a stay ends within this many days of today</summary>
        public int MaxAdvanceDays { get; set; } = 365;

        /// <summary>The days of the week a stay may start on (0 is Sunday). Empty for any day.</summary>
        public List<int> CheckInDays { get; set; } = [];

        /// <summary>One of <see cref="StayPropertyStatuses"/></summary>
        public string Status { get; set; }

        /// <summary>
        /// Its photos are a row on the site's Gallery page and it is nowhere else: no card, no page of its own,
        /// no dates. For photos that belong to no one place to stay (the grounds, the town). It is listed and
        /// hidden as any other is.
        /// </summary>
        public bool GalleryOnly { get; set; }

        /// <summary>When it was first put on the site. From then on its <see cref="Slug"/> never changes.</summary>
        public DateTimeOffset? ListedAt { get; set; }

        /// <summary>Where it comes on the site's list of properties, lowest first</summary>
        public int SortOrder { get; set; }

        public List<StayPropertyPhoto> Photos { get; set; } = [];

        public class Configuration : AuditableEntityConfiguration<StayProperty>
        {
            public override void Configure(EntityTypeBuilder<StayProperty> builder)
            {
                base.Configure(builder);

                builder.HasKey(k => k.StayPropertyId);
                builder.Property(e => e.StayPropertyId).ValueGeneratedNever();

                builder.Property(e => e.Slug).IsRequired().HasMaxLength(MaxSlugLength);
                builder.Property(e => e.Name).IsRequired().HasMaxLength(MaxNameLength);
                builder.Property(e => e.Summary).HasMaxLength(MaxSummaryLength);
                builder.Property(e => e.PropertyType).HasMaxLength(32);
                builder.Property(e => e.Bathrooms).HasPrecision(4, 1);
                builder.Property(e => e.AddressLine1).HasMaxLength(MaxLineLength);
                builder.Property(e => e.AddressLine2).HasMaxLength(MaxLineLength);
                builder.Property(e => e.City).HasMaxLength(100);
                builder.Property(e => e.Region).HasMaxLength(100);
                builder.Property(e => e.PostalCode).HasMaxLength(20);
                builder.Property(e => e.Country).HasMaxLength(2);
                builder.Property(e => e.TimeZone).IsRequired().HasMaxLength(64);
                builder.Property(e => e.Status).IsRequired().HasMaxLength(16);

                // Among the properties that are still there: a deleted one gives its address back
                builder.HasIndex(["TenantId", nameof(Slug)]).IsUnique().HasFilter("[IsDeleted] = 0").HasDatabaseName("AK_StayProperty_Slug");
                builder.HasIndex(["TenantId", nameof(Status), nameof(SortOrder)]).HasDatabaseName("IX_StayProperty_Status");
                builder.Property(e => e.FeedKey).HasMaxLength(64);
                builder.HasIndex(["TenantId", nameof(FeedKey)]).HasFilter("[FeedKey] IS NOT NULL").HasDatabaseName("IX_StayProperty_FeedKey");

                builder.HasMany(e => e.Photos).WithOne(p => p.Property).HasForeignKey(p => p.StayPropertyId).OnDelete(DeleteBehavior.Cascade);

                builder.IsMultiTenant();
                builder.ToTable("StayProperty");
            }
        }
    }

    public static class StayPropertyStatuses
    {
        /// <summary>Being written. Only its owner sees it.</summary>
        public const string Draft = "draft";

        /// <summary>On the site</summary>
        public const string Listed = "listed";

        /// <summary>Taken off the site by its owner, and kept</summary>
        public const string Hidden = "hidden";

        public static readonly IReadOnlyList<string> All = [Draft, Listed, Hidden];
    }

    /// <summary>
    /// One of the site's photos shown on a property's page, in the order they are shown. The first is the
    /// property's cover. The photo itself is the library's (<see cref="Photo"/>): this row only says where it
    /// is used, so removing it from a property never deletes a file.
    /// </summary>
    public class StayPropertyPhoto
    {
        public Guid StayPropertyPhotoId { get; set; }

        /// <summary>
        /// Set by the tenant filter on save
        /// </summary>
        public string TenantId { get; set; }

        public Guid StayPropertyId { get; set; }

        public StayProperty Property { get; set; }

        public Guid PhotoId { get; set; }

        public int SortOrder { get; set; }

        public class Configuration : IEntityTypeConfiguration<StayPropertyPhoto>
        {
            public void Configure(EntityTypeBuilder<StayPropertyPhoto> builder)
            {
                builder.HasKey(k => k.StayPropertyPhotoId);
                builder.Property(e => e.StayPropertyPhotoId).ValueGeneratedNever();

                builder.HasIndex(["TenantId", nameof(StayPropertyId), nameof(PhotoId)]).IsUnique().HasDatabaseName("AK_StayPropertyPhoto_Photo");
                builder.HasIndex(["TenantId", nameof(PhotoId)]).HasDatabaseName("IX_StayPropertyPhoto_Photo");

                builder.IsMultiTenant();
                builder.ToTable("StayPropertyPhoto");
            }
        }
    }
}
