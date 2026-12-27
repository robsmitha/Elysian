using Elysian.Domain.Seedwork;
using Finbuckle.MultiTenant;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Elysian.Domain.Data
{
    /// <summary>
    /// A session a client booked through the site: who they are, what they booked and when. The calendar event
    /// (<see cref="CalendarEventId"/>) is still what blocks the time and what the photographer edits; this is
    /// the record of the request itself, which the calendar alone can't give back once an event is changed
    /// or removed.
    ///
    /// It holds a client's contact details. Never log them, and never return them outside the admin API.
    /// </summary>
    public class SessionBooking : AuditableEntity
    {
        public Guid SessionBookingId { get; set; }

        /// <summary>
        /// Set by the tenant filter on save
        /// </summary>
        public string TenantId { get; set; }

        /// <summary>
        /// The session product booked. Not a foreign key: the booking keeps its own copy of what was booked
        /// (<see cref="SessionSlug"/>, <see cref="SessionName"/>), so it reads the same after the session is
        /// renamed, repriced or removed.
        /// </summary>
        public int ProductId { get; set; }
        public string SessionSlug { get; set; }
        public string SessionName { get; set; }
        public int DurationMinutes { get; set; }

        /// <summary>
        /// The session's price when it was booked, in cents. Null when the session had none.
        /// </summary>
        public int? PriceCents { get; set; }

        /// <summary>
        /// <see cref="PriceCents"/> was a starting price ("$400+")
        /// </summary>
        public bool IsPriceFrom { get; set; }

        /// <summary>
        /// When the session starts and ends, as booked. The photographer may since have moved the calendar event.
        /// </summary>
        public DateTimeOffset Start { get; set; }
        public DateTimeOffset End { get; set; }

        public string ClientName { get; set; }
        public string ClientEmail { get; set; }
        public string? ClientPhone { get; set; }
        public string? Message { get; set; }
        public string? ReferralSource { get; set; }

        /// <summary>
        /// The client's Instagram or Facebook as they typed it, when the site asks for one
        /// </summary>
        public string? SocialHandle { get; set; }

        /// <summary>
        /// The client's IANA time zone, when their browser gave one
        /// </summary>
        public string? ClientTimeZone { get; set; }

        /// <summary>
        /// One of <see cref="Constants.SessionBookingStatuses"/>
        /// </summary>
        public string Status { get; set; }

        /// <summary>
        /// The Google Calendar event holding the time. Derived from the booking itself, so the same booking
        /// submitted twice has the same id and makes one row.
        /// </summary>
        public string CalendarEventId { get; set; }

        /// <summary>
        /// The deposit asked for when it was booked, in cents. Null for a booking made without one.
        /// </summary>
        public int? DepositCents { get; set; }

        /// <summary>
        /// When an unpaid hold is let go. On a booking approved first (<see cref="ApprovedAt"/>) nothing is
        /// let go: it is when the page the client is paying on stops taking payment, so the sweep knows to
        /// ask Stripe about it. Null for a booking that never had a page to pay on.
        /// </summary>
        public DateTimeOffset? HoldEndsAt { get; set; }

        /// <summary>
        /// When the photographer approved the request and the client was first sent a link to pay
        /// </summary>
        public DateTimeOffset? ApprovedAt { get; set; }

        /// <summary>
        /// When the photographer said the deposit was paid some other way (cash, a transfer): the booking is
        /// confirmed and nothing was taken online
        /// </summary>
        public DateTimeOffset? PaidOutsideAt { get; set; }

        /// <summary>
        /// SHA-256, in hex, of the token in the address the client is sent back to after paying, or is
        /// emailed to pay at. The token itself is never stored: whoever holds it can see this booking, pay
        /// its deposit, and nothing else.
        /// </summary>
        public string? LinkTokenHash { get; set; }

        /// <summary>
        /// When the calendar event was last made to match <see cref="Status"/>. Null on a booking that is
        /// approved, confirmed, declined or expired means the calendar still has to be updated, and the
        /// sweep tries again.
        /// </summary>
        public DateTimeOffset? CalendarSyncedAt { get; set; }

        /// <summary>
        /// Made through the site's payments preview link, while the site's visitors weren't yet asked for
        /// deposits. It is a real booking in every way; this is why it could take a deposit when the site
        /// itself didn't, and why approving it still can.
        /// </summary>
        public bool IsPreview { get; set; }

        /// <summary>
        /// A test booking: made through the site's test link while its payments were in sandbox. Nothing about
        /// it is real. Any payment on it is made in Stripe's sandbox with a test card, and it is left out of
        /// everything that counts or follows up real bookings.
        /// </summary>
        public bool IsTest { get; set; }

        public class Configuration : AuditableEntityConfiguration<SessionBooking>
        {
            public override void Configure(EntityTypeBuilder<SessionBooking> builder)
            {
                base.Configure(builder);
                ConfigureColumns(builder);

                builder.IsMultiTenant();
            }

            /// <summary>
            /// Shared with PlatformContext, which maps the same table without the tenant filter
            /// </summary>
            public static void ConfigureColumns(EntityTypeBuilder<SessionBooking> builder)
            {
                builder.HasKey(k => k.SessionBookingId);
                builder.Property(e => e.TenantId).IsRequired().HasMaxLength(64);
                builder.Property(e => e.SessionBookingId).ValueGeneratedNever();

                builder.Property(e => e.SessionSlug).IsRequired().HasMaxLength(200);
                builder.Property(e => e.SessionName).IsRequired().HasMaxLength(200);
                builder.Property(e => e.ClientName).IsRequired().HasMaxLength(100);
                builder.Property(e => e.ClientEmail).IsRequired().HasMaxLength(320);
                builder.Property(e => e.ClientPhone).HasMaxLength(30);
                builder.Property(e => e.Message).HasMaxLength(5000);
                builder.Property(e => e.ReferralSource).HasMaxLength(200);
                builder.Property(e => e.SocialHandle).HasMaxLength(100);
                builder.Property(e => e.ClientTimeZone).HasMaxLength(64);
                // Two things can settle a payment at the same moment (Stripe's event and the client's own
                // page). The status is checked on every update, so only one of them makes the change and
                // sends the emails; the other finds it already made.
                builder.Property(e => e.Status).IsRequired().HasMaxLength(32).IsConcurrencyToken();
                builder.Property(e => e.LinkTokenHash).HasMaxLength(64);
                builder.Property(e => e.CalendarEventId).IsRequired().HasMaxLength(128);

                builder.HasIndex(["CalendarEventId", "TenantId"])
                    .IsUnique()
                    .HasDatabaseName("AK_SessionBooking_CalendarEvent");

                // The admin list reads a tenant's bookings by when they start
                builder.HasIndex(["TenantId", "Start"]).HasDatabaseName("IX_SessionBooking_Start");

                builder.HasIndex(["LinkTokenHash", "TenantId"])
                    .HasDatabaseName("IX_SessionBooking_LinkToken")
                    .HasFilter("[LinkTokenHash] IS NOT NULL");

                // The sweep looks across tenants for holds past their end
                builder.HasIndex([nameof(Status), nameof(HoldEndsAt)])
                    .HasDatabaseName("IX_SessionBooking_Hold")
                    .HasFilter("[HoldEndsAt] IS NOT NULL");

                builder.ToTable("SessionBooking");
            }
        }
    }
}
