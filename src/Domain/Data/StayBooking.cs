using Elysian.Domain.Seedwork;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Elysian.Domain.Data
{
    /// <summary>
    /// A stay at a property: who, which nights, and what was agreed. Its nights are rows of
    /// <see cref="StayNight"/>, saved with it in one transaction, which is what stops two stays sharing a night.
    /// A stay is never deleted: a cancelled one gives its nights back and stays here.
    /// </summary>
    public class StayBooking : AuditableEntity
    {
        public const int MaxNights = 365;
        public const int MaxNoteLength = 2000;

        public Guid StayBookingId { get; set; }

        /// <summary>
        /// Set by the tenant filter on save
        /// </summary>
        public string TenantId { get; set; }

        /// <summary>What an owner and a guest call it by: "S7K2M9QX". Unique per tenant.</summary>
        public string Reference { get; set; }

        public Guid StayPropertyId { get; set; }

        /// <summary>The property's name and address on the site as they were, so the stay still reads right if the property is renamed or deleted</summary>
        public string PropertyName { get; set; }

        public string PropertySlug { get; set; }

        /// <summary>The day the guest arrives. The first night taken.</summary>
        public DateOnly CheckIn { get; set; }

        /// <summary>The day the guest leaves. Its night is not taken, so another guest can arrive that day.</summary>
        public DateOnly CheckOut { get; set; }

        public int Guests { get; set; }

        public string GuestName { get; set; }

        public string? GuestEmail { get; set; }

        public string? GuestPhone { get; set; }

        /// <summary>What the guest wrote when booking. Untrusted: encoded wherever it is shown.</summary>
        public string? GuestNote { get; set; }

        /// <summary>The owner's own note. Never shown to the guest.</summary>
        public string? OwnerNote { get; set; }

        /// <summary>One of <see cref="StayBookingStatuses"/>. Checked on every save, so two changes at once can't both win.</summary>
        public string Status { get; set; }

        /// <summary>One of <see cref="StayBookingSources"/></summary>
        public string Source { get; set; }

        /// <summary>The price as it was worked out when the stay was made, night by night, as JSON. Null for a stay an owner entered at a price of their own.</summary>
        public string? QuoteJson { get; set; }

        /// <summary>Everything the stay costs, in cents</summary>
        public long TotalCents { get; set; }

        /// <summary>Lower case, three letters: "usd"</summary>
        public string Currency { get; set; }

        public DateTimeOffset? CancelledAt { get; set; }

        public string? CancelReason { get; set; }

        /// <summary>
        /// While a guest is paying: when their page at Stripe stops taking payment and the nights go back.
        /// Null once the stay is confirmed, and on a stay that never waited for a payment.
        /// </summary>
        public DateTimeOffset? HoldEndsAt { get; set; }

        public DateTimeOffset? ConfirmedAt { get; set; }

        /// <summary>
        /// The hash of the token the guest's browser holds while they book and pay. The token itself is never kept.
        /// </summary>
        public string? LinkTokenHash { get; set; }

        /// <summary>The hash of the token in the link the guest is emailed, which outlives the browser's</summary>
        public string? MailTokenHash { get; set; }

        /// <summary>
        /// Made up by the guest's browser for one press of the button, so a request sent twice (a retry after a
        /// timeout) is the same stay and never a second one. Unique per tenant.
        /// </summary>
        public string? ClientRequestId { get; set; }

        /// <summary>What has been paid towards it so far, in cents, by card or as the owner recorded</summary>
        public long PaidCents { get; set; }

        public DateTimeOffset? PaidAt { get; set; }

        /// <summary>One of <see cref="StayPaidMethods"/>; null while nothing has been paid</summary>
        public string? PaidMethod { get; set; }

        /// <summary>How much of what was paid by card has been given back, in cents; null when none</summary>
        public long? RefundedCents { get; set; }

        public DateTimeOffset? RefundedAt { get; set; }

        public class Configuration : AuditableEntityConfiguration<StayBooking>
        {
            public const string RequestIndex = "AK_StayBooking_Request";

            public override void Configure(EntityTypeBuilder<StayBooking> builder)
            {
                base.Configure(builder);
                ConfigureColumns(builder);

                builder.IsMultiTenant();
            }

            /// <summary>
            /// Shared with PlatformContext, which maps the same table without the tenant filter
            /// </summary>
            public static void ConfigureColumns(EntityTypeBuilder<StayBooking> builder)
            {
                builder.Property(e => e.TenantId).IsRequired().HasMaxLength(64);
                builder.HasKey(k => k.StayBookingId);
                builder.Property(e => e.StayBookingId).ValueGeneratedNever();

                builder.Property(e => e.Reference).IsRequired().HasMaxLength(16);
                builder.Property(e => e.PropertyName).IsRequired().HasMaxLength(StayProperty.MaxNameLength);
                builder.Property(e => e.PropertySlug).IsRequired().HasMaxLength(StayProperty.MaxSlugLength);
                builder.Property(e => e.GuestName).IsRequired().HasMaxLength(120);
                builder.Property(e => e.GuestEmail).HasMaxLength(254);
                builder.Property(e => e.GuestPhone).HasMaxLength(40);
                builder.Property(e => e.GuestNote).HasMaxLength(MaxNoteLength);
                builder.Property(e => e.OwnerNote).HasMaxLength(MaxNoteLength);
                builder.Property(e => e.Status).IsRequired().HasMaxLength(16).IsConcurrencyToken();
                builder.Property(e => e.Source).IsRequired().HasMaxLength(16);
                builder.Property(e => e.Currency).IsRequired().HasMaxLength(3);
                builder.Property(e => e.CancelReason).HasMaxLength(500);
                builder.Property(e => e.LinkTokenHash).HasMaxLength(64);
                builder.Property(e => e.MailTokenHash).HasMaxLength(64);
                builder.Property(e => e.ClientRequestId).HasMaxLength(64);
                builder.Property(e => e.PaidMethod).HasMaxLength(16);

                builder.HasIndex(["TenantId", nameof(Reference)]).IsUnique().HasDatabaseName("AK_StayBooking_Reference");
                builder.HasIndex(["TenantId", nameof(StayPropertyId), nameof(CheckIn)]).HasDatabaseName("IX_StayBooking_Property");
                builder.HasIndex(["TenantId", nameof(CheckOut)]).HasDatabaseName("IX_StayBooking_CheckOut");
                builder.HasIndex(e => e.LinkTokenHash).HasDatabaseName("IX_StayBooking_LinkToken");
                builder.HasIndex(e => e.MailTokenHash).HasDatabaseName("IX_StayBooking_MailToken");
                // One stay per press of the button, however many times the request arrives
                builder.HasIndex(["TenantId", nameof(ClientRequestId)]).IsUnique().HasFilter("[ClientRequestId] IS NOT NULL").HasDatabaseName(RequestIndex);
                // The sweep, outside any tenant: which sites have a hold that has run out
                builder.HasIndex(e => new { e.Status, e.HoldEndsAt }).HasDatabaseName("IX_StayBooking_Hold");

                builder.ToTable("StayBooking");
            }
        }
    }

    public static class StayBookingStatuses
    {
        /// <summary>A guest is paying for it right now. The nights are kept for them until <see cref="StayBooking.HoldEndsAt"/>.</summary>
        public const string Held = "held";

        /// <summary>The nights are the guest's</summary>
        public const string Confirmed = "confirmed";

        /// <summary>Called off. Its nights are free again.</summary>
        public const string Cancelled = "cancelled";

        /// <summary>The guest never paid and the hold ran out. Its nights are free again. Not shown in any list.</summary>
        public const string Expired = "expired";

        public static readonly IReadOnlyList<string> All = [Held, Confirmed, Cancelled, Expired];

        /// <summary>The statuses in which a stay has its nights</summary>
        public static readonly IReadOnlyList<string> HasNights = [Held, Confirmed];
    }

    public static class StayPaidMethods
    {
        /// <summary>By card on the site, through Stripe</summary>
        public const string Card = "card";

        /// <summary>Some other way, as the owner recorded: cash, a cheque, a transfer</summary>
        public const string Other = "other";
    }

    public static class StayBookingSources
    {
        /// <summary>Entered by the owner: a stay taken by phone, or one for family</summary>
        public const string Owner = "owner";

        /// <summary>Booked by a guest on the site</summary>
        public const string Site = "site";
    }

    /// <summary>
    /// A seasonal rate: a run of nights with its own price, and optionally its own shortest stay. Where two
    /// cover a night, the one that starts later is the one that counts.
    /// </summary>
    public class StayRate
    {
        public const int MaxNameLength = 60;
        public const int MaxPerProperty = 50;

        public Guid StayRateId { get; set; }

        /// <summary>
        /// Set by the tenant filter on save
        /// </summary>
        public string TenantId { get; set; }

        public Guid StayPropertyId { get; set; }

        /// <summary>What the owner calls it: "Summer", "Christmas week"</summary>
        public string Name { get; set; }

        public DateOnly FirstNight { get; set; }

        /// <summary>The last night it covers, which is the night before the last morning</summary>
        public DateOnly LastNight { get; set; }

        public long NightlyRateCents { get; set; }

        public long? WeekendRateCents { get; set; }

        /// <summary>The shortest stay that starts in it; null for the property's own</summary>
        public int? MinNights { get; set; }

        public class Configuration : IEntityTypeConfiguration<StayRate>
        {
            public void Configure(EntityTypeBuilder<StayRate> builder)
            {
                builder.HasKey(k => k.StayRateId);
                builder.Property(e => e.StayRateId).ValueGeneratedNever();
                builder.Property(e => e.Name).IsRequired().HasMaxLength(MaxNameLength);

                builder.HasIndex(["TenantId", nameof(StayPropertyId), nameof(FirstNight)]).HasDatabaseName("IX_StayRate_Property");
                builder.HasOne<StayProperty>().WithMany().HasForeignKey(e => e.StayPropertyId).OnDelete(DeleteBehavior.Cascade);

                builder.IsMultiTenant();
                builder.ToTable("StayRate");
            }
        }
    }

    /// <summary>
    /// Nights an owner closed: for their own use, for repairs, or because the place is let elsewhere. It takes
    /// its nights exactly as a stay does, so a block and a stay can never cross.
    /// </summary>
    public class StayBlock : AuditableEntity
    {
        public const int MaxNights = 731;
        public const int MaxNoteLength = 200;

        public Guid StayBlockId { get; set; }

        /// <summary>
        /// Set by the tenant filter on save
        /// </summary>
        public string TenantId { get; set; }

        public Guid StayPropertyId { get; set; }

        /// <summary>The first night closed</summary>
        public DateOnly Start { get; set; }

        /// <summary>The day it opens again: a guest can arrive that day</summary>
        public DateOnly End { get; set; }

        public string? Note { get; set; }

        /// <summary>One of <see cref="StayBlockSources"/></summary>
        public string Source { get; set; }

        public class Configuration : AuditableEntityConfiguration<StayBlock>
        {
            public override void Configure(EntityTypeBuilder<StayBlock> builder)
            {
                base.Configure(builder);

                builder.HasKey(k => k.StayBlockId);
                builder.Property(e => e.StayBlockId).ValueGeneratedNever();
                builder.Property(e => e.Note).HasMaxLength(MaxNoteLength);
                builder.Property(e => e.Source).IsRequired().HasMaxLength(16);

                builder.HasIndex(["TenantId", nameof(StayPropertyId), nameof(Start)]).HasDatabaseName("IX_StayBlock_Property");

                builder.IsMultiTenant();
                builder.ToTable("StayBlock");
            }
        }
    }

    public static class StayBlockSources
    {
        public const string Owner = "owner";
    }

    /// <summary>
    /// One night at one property, and the stay or block that has it. The unique index on the pair is the
    /// whole of how double bookings are prevented: whatever two requests do at once, the database lets only one
    /// of them have a night. A row is deleted when its night is given back, so this table is never
    /// soft-deleted: a row that was only marked deleted would still hold its night.
    /// </summary>
    public class StayNight
    {
        public long StayNightId { get; set; }

        /// <summary>
        /// Set by the tenant filter on save
        /// </summary>
        public string TenantId { get; set; }

        public Guid StayPropertyId { get; set; }

        public DateOnly Night { get; set; }

        /// <summary>The stay that has it, or null when a block does</summary>
        public Guid? StayBookingId { get; set; }

        public Guid? StayBlockId { get; set; }

        public class Configuration : IEntityTypeConfiguration<StayNight>
        {
            public const string UniqueIndex = "AK_StayNight_Property_Night";

            public void Configure(EntityTypeBuilder<StayNight> builder)
            {
                builder.HasKey(k => k.StayNightId);

                builder.HasIndex(["TenantId", nameof(StayPropertyId), nameof(Night)]).IsUnique().HasDatabaseName(UniqueIndex);
                builder.HasIndex(["TenantId", nameof(StayBookingId)]).HasDatabaseName("IX_StayNight_Booking");
                builder.HasIndex(["TenantId", nameof(StayBlockId)]).HasDatabaseName("IX_StayNight_Block");

                builder.IsMultiTenant();
                builder.ToTable("StayNight");
            }
        }
    }
}
