using Elysian.Domain.Seedwork;
using Finbuckle.MultiTenant;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Elysian.Domain.Data
{
    /// <summary>
    /// A few words an owner adds to one of the emails their site always sends, such as "stay confirmed" or
    /// "order received". The rest of those emails is fixed. Plain text, encoded wherever it is written.
    /// </summary>
    public class EmailNote : AuditableEntity
    {
        public const int MaxTextLength = 500;

        public Guid EmailNoteId { get; set; }

        /// <summary>
        /// Set by the tenant filter on save
        /// </summary>
        public string TenantId { get; set; }

        /// <summary>One of <see cref="Constants.NotedEmails"/></summary>
        public string Email { get; set; }

        /// <summary>
        /// The one property or location it is for, or null for all of them. A place with a note of its own
        /// has that one and not the general one.
        /// </summary>
        public Guid? PlaceId { get; set; }

        public string Text { get; set; }

        public class Configuration : AuditableEntityConfiguration<EmailNote>
        {
            public override void Configure(EntityTypeBuilder<EmailNote> builder)
            {
                base.Configure(builder);

                builder.HasKey(k => k.EmailNoteId);
                builder.Property(e => e.EmailNoteId).ValueGeneratedNever();

                builder.Property(e => e.Email).IsRequired().HasMaxLength(32);
                builder.Property(e => e.Text).IsRequired().HasMaxLength(MaxTextLength);

                // One for all places, and one for each: SQL Server counts two nulls as the same
                builder.HasIndex(["TenantId", nameof(Email), nameof(PlaceId)]).IsUnique().HasFilter("[IsDeleted] = 0").HasDatabaseName("AK_EmailNote_Place");

                builder.IsMultiTenant();
                builder.ToTable("EmailNote");
            }
        }
    }
}

namespace Elysian.Domain.Constants
{
    /// <summary>The emails a site always sends that take a note of the owner's</summary>
    public static class NotedEmails
    {
        public const string StayConfirmed = "stay-confirmed";
        public const string OrderReceived = "order-received";

        /// <summary>Ready to collect, on its way, or sent</summary>
        public const string OrderReady = "order-ready";
        public const string AppointmentBooked = "appointment-booked";

        /// <summary>The day before an appointment</summary>
        public const string AppointmentReminder = "appointment-reminder";
    }
}
