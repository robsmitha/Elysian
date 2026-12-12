using Elysian.Domain.Seedwork;
using Finbuckle.MultiTenant;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Elysian.Domain.Data
{
    /// <summary>
    /// One person the photographer deals with: someone who wrote in, booked a session or was given a gallery.
    /// There is one per email address in a site, so everything about a person can be found from one place.
    /// Their bookings and galleries are found by that address; nothing on those rows points here.
    ///
    /// It holds a client's contact details and the photographer's private notes. Never log them, and never
    /// return them outside the admin API.
    /// </summary>
    public class StudioContact : AuditableEntity
    {
        public const int MaxNameLength = 100;
        public const int MaxEmailLength = 320;
        public const int MaxPhoneLength = 30;
        public const int MaxNotesLength = 4000;
        public const int MaxTagsLength = 600;

        public Guid ContactId { get; set; }

        /// <summary>
        /// Set by the tenant filter on save
        /// </summary>
        public string TenantId { get; set; }

        public string Name { get; set; }

        /// <summary>
        /// Trimmed and in lower case, so the same person typed two ways is one contact
        /// </summary>
        public string Email { get; set; }

        public string? Phone { get; set; }

        /// <summary>
        /// One of <see cref="Constants.StudioContactStatuses"/>
        /// </summary>
        public string Status { get; set; }

        /// <summary>
        /// The photographer's own notes. Never shown to the client.
        /// </summary>
        public string? Notes { get; set; }

        /// <summary>
        /// The photographer's labels, one per line
        /// </summary>
        public string? Tags { get; set; }

        /// <summary>
        /// One of <see cref="Constants.StudioContactSources"/>: how they first came to be known
        /// </summary>
        public string Source { get; set; }

        /// <summary>
        /// When they last wrote in or booked. Null for someone added by hand who never has.
        /// </summary>
        public DateTimeOffset? LastHeardAt { get; set; }

        /// <summary>
        /// Goes up to sign the person out of anything they proved their address for
        /// </summary>
        public int AccessVersion { get; set; }

        public class Configuration : AuditableEntityConfiguration<StudioContact>
        {
            public override void Configure(EntityTypeBuilder<StudioContact> builder)
            {
                base.Configure(builder);

                builder.HasKey(k => k.ContactId);
                builder.Property(e => e.ContactId).ValueGeneratedNever();

                builder.Property(e => e.Name).IsRequired().HasMaxLength(MaxNameLength);
                builder.Property(e => e.Email).IsRequired().HasMaxLength(MaxEmailLength);
                builder.Property(e => e.Phone).HasMaxLength(MaxPhoneLength);
                builder.Property(e => e.Status).IsRequired().HasMaxLength(16);
                builder.Property(e => e.Notes).HasMaxLength(MaxNotesLength);
                builder.Property(e => e.Tags).HasMaxLength(MaxTagsLength);
                builder.Property(e => e.Source).IsRequired().HasMaxLength(16);
                builder.Property(e => e.AccessVersion).HasDefaultValue(0);

                // One contact per address in a site. A removed contact doesn't stop the address being used again.
                builder.HasIndex(["Email", "TenantId"])
                    .IsUnique()
                    .HasDatabaseName("AK_StudioContact_Email")
                    .HasFilter($"[{nameof(IsDeleted)}] = 0");

                builder.IsMultiTenant();
                builder.ToTable("StudioContact");
            }
        }
    }
}
