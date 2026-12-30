using Elysian.Domain.Seedwork;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Elysian.Domain.Data
{
    /// <summary>
    /// One place a local business trades from: its address, phone number, opening hours, the dates it is closed
    /// or keeps other hours, and the area it serves. A business with one shop has one; a business with three
    /// has three, each with its own hours. Shown locations are written to the edge with the site's content, so
    /// the pages that show them are drawn there with no request here (elysian-platform docs/plans/local-shops.md).
    /// Where the site takes orders, stock, time slots and orders each belong to one of these.
    /// </summary>
    public class BusinessLocation : AuditableEntity
    {
        public const int MaxNameLength = 120;
        public const int MaxSlugLength = 120;
        public const int MaxLineLength = 200;
        public const int MaxPhoneLength = 40;
        public const int MaxEmailLength = 320;
        public const int MaxServiceAreaLength = 300;
        public const int MaxNoteLength = 600;

        /// <summary>The most places one site has, shown or not. Keeps what the edge holds, and a page that lists them, small.</summary>
        public const int MaxPerSite = 10;

        /// <summary>The most separate stretches a place is open in one day: a morning and an evening, with room to spare</summary>
        public const int MaxWindowsPerDay = 3;

        /// <summary>The most dates with their own hours a place keeps on file</summary>
        public const int MaxSpecialDays = 60;

        public Guid BusinessLocationId { get; set; }

        /// <summary>
        /// Set by the tenant filter on save
        /// </summary>
        public string TenantId { get; set; }

        /// <summary>
        /// The last part of the place's address on the site. Unique per tenant among the places that are
        /// still there.
        /// </summary>
        public string Slug { get; set; }

        /// <summary>What the place is called on the site: "Downtown", "The Mill Street bakery"</summary>
        public string Name { get; set; }

        public string? AddressLine1 { get; set; }

        public string? AddressLine2 { get; set; }

        public string? City { get; set; }

        public string? Region { get; set; }

        public string? PostalCode { get; set; }

        /// <summary>Two letters: "US"</summary>
        public string? Country { get; set; }

        /// <summary>As its owner typed it, for a visitor to read and to call</summary>
        public string? Phone { get; set; }

        /// <summary>An address visitors may write to, when the owner wants one shown. Not where the site's own notices go.</summary>
        public string? Email { get; set; }

        /// <summary>
        /// The IANA time zone the place is in ("America/New_York"). Its hours are wall-clock times in this
        /// zone, whatever zone a visitor or the server is in.
        /// </summary>
        public string TimeZone { get; set; }

        /// <summary>
        /// When it is open in an ordinary week, as JSON: a list of { day, open, close }, where day 0 is Sunday
        /// and the times are "09:00". A day with no entry is closed; a day may have more than one. Read and
        /// written through the business feature's own hours type, never by hand.
        /// </summary>
        public string? HoursJson { get; set; }

        /// <summary>
        /// Dates that differ from the ordinary week, as JSON: a list of { date, closed, windows, note }.
        /// A holiday it is shut, or a day it keeps shorter hours.
        /// </summary>
        public string? SpecialDaysJson { get; set; }

        /// <summary>Where it serves, in the owner's words: "Deliveries across Orlando and Winter Park". Optional.</summary>
        public string? ServiceArea { get; set; }

        /// <summary>Something a visitor should know about finding it: "Parking is behind the building". Optional.</summary>
        public string? Note { get; set; }

        /// <summary>Kept, and not on the site: a place that is closed for the season, or not open yet</summary>
        public bool IsHidden { get; set; }

        /// <summary>Where it comes in the site's list of places, lowest first. The first shown one is the site's main place.</summary>
        public int SortOrder { get; set; }

        public class Configuration : AuditableEntityConfiguration<BusinessLocation>
        {
            public override void Configure(EntityTypeBuilder<BusinessLocation> builder)
            {
                base.Configure(builder);

                builder.HasKey(k => k.BusinessLocationId);
                builder.Property(e => e.BusinessLocationId).ValueGeneratedNever();

                builder.Property(e => e.Slug).IsRequired().HasMaxLength(MaxSlugLength);
                builder.Property(e => e.Name).IsRequired().HasMaxLength(MaxNameLength);
                builder.Property(e => e.AddressLine1).HasMaxLength(MaxLineLength);
                builder.Property(e => e.AddressLine2).HasMaxLength(MaxLineLength);
                builder.Property(e => e.City).HasMaxLength(100);
                builder.Property(e => e.Region).HasMaxLength(100);
                builder.Property(e => e.PostalCode).HasMaxLength(20);
                builder.Property(e => e.Country).HasMaxLength(2);
                builder.Property(e => e.Phone).HasMaxLength(MaxPhoneLength);
                builder.Property(e => e.Email).HasMaxLength(MaxEmailLength);
                builder.Property(e => e.TimeZone).IsRequired().HasMaxLength(64);
                builder.Property(e => e.ServiceArea).HasMaxLength(MaxServiceAreaLength);
                builder.Property(e => e.Note).HasMaxLength(MaxNoteLength);

                // Among the places that are still there: a deleted one gives its address back
                builder.HasIndex(["TenantId", nameof(Slug)]).IsUnique().HasFilter("[IsDeleted] = 0").HasDatabaseName("AK_BusinessLocation_Slug");
                builder.HasIndex(["TenantId", nameof(SortOrder)]).HasDatabaseName("IX_BusinessLocation_Order");

                builder.IsMultiTenant();
                builder.ToTable("BusinessLocation");
            }
        }
    }
}
