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

        /// <summary>Everyone who is coming, children too</summary>
        public int Guests { get; set; }

        /// <summary>How many of them are children. 0 where nobody said.</summary>
        public int Children { get; set; }

        /// <summary>A service animal isn't one, and is never counted</summary>
        public int Pets { get; set; }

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
        /// When what the stay is waiting for runs out and its nights go back: the guest's payment (held), the
        /// owner's answer (requested), or the approved guest's payment (approved). Null once the stay is
        /// confirmed, and on a stay that never waited for anything.
        /// </summary>
        public DateTimeOffset? HoldEndsAt { get; set; }

        public DateTimeOffset? ConfirmedAt { get; set; }

        /// <summary>How it was to be confirmed, as the site was set when it was made: "instant" or "request". Null on a stay the owner entered.</summary>
        public string? ConfirmMode { get; set; }

        /// <summary>When the owner said yes to a request</summary>
        public DateTimeOffset? ApprovedAt { get; set; }

        /// <summary>
        /// What the first payment is, in cents, when the stay is paid in two parts; the whole total when it is
        /// paid at once. 0 on a stay the owner entered.
        /// </summary>
        public long DueNowCents { get; set; }

        /// <summary>
        /// The day the rest is due, where the property is, when the stay is paid in two parts. Null when it
        /// is paid at once. A first payment made on or after this day is for everything.
        /// </summary>
        public DateOnly? BalanceDueOn { get; set; }

        /// <summary>When the guest was first emailed the link to pay the rest</summary>
        public DateTimeOffset? BalanceRemindedAt { get; set; }

        /// <summary>When the rest was found unpaid after its day, and the guest and the owner were told. Cleared when it is paid.</summary>
        public DateTimeOffset? BalanceOverdueAt { get; set; }

        /// <summary>
        /// Made up by the guest's browser for one press of the button, so a request sent twice (a retry after a
        /// timeout) is the same stay and never a second one. Unique per tenant.
        /// </summary>
        public string? ClientRequestId { get; set; }

        /// <summary>
        /// A test stay: booked through the site's test link while its payments were in sandbox. Its nights are
        /// held like any other's while it lasts, so the owner sees the whole of it, but it is paid with a test
        /// card in Stripe's sandbox and never reaches another site's calendar.
        /// </summary>
        public bool IsTest { get; set; }

        /// <summary>What has been paid towards it so far, in cents, by card or as the owner recorded</summary>
        public long PaidCents { get; set; }

        /// <summary>How much of that the owner recorded as paid some other way. The rest was paid by card, and only that can be given back here.</summary>
        public long OtherPaidCents { get; set; }

        /// <summary>
        /// The security deposit this stay asks for, as the property had it when the stay was made. Not part of
        /// <see cref="TotalCents"/>: it is taken with the last payment and given back after the guest leaves.
        /// </summary>
        public long SecurityDepositCents { get; set; }

        /// <summary>How much of the security deposit has been paid, by card. Never counted in <see cref="PaidCents"/>.</summary>
        public long DepositPaidCents { get; set; }

        /// <summary>The day the security deposit goes back by itself, where the property is: some days after check-out</summary>
        public DateOnly? DepositReturnOn { get; set; }

        /// <summary>When the security deposit was given back, or what was left of it after <see cref="DepositKeptCents"/></summary>
        public DateTimeOffset? DepositReturnedAt { get; set; }

        /// <summary>What the owner keeps of the security deposit. 0 unless they said so before it went back.</summary>
        public long DepositKeptCents { get; set; }

        /// <summary>Why, in the owner's words. The guest is sent it.</summary>
        public string? DepositKeptNote { get; set; }

        /// <summary>
        /// Set when the security deposit couldn't be given back without the owner: Stripe wouldn't take the
        /// refund, or shows money already returned that wasn't sent from here. Nothing more is tried until the
        /// owner returns it themselves.
        /// </summary>
        public DateTimeOffset? DepositNeedsOwnerAt { get; set; }

        /// <summary>The name of the cancellation terms this stay was made under: one of the site's policies as it was that day</summary>
        public string? CancelPolicy { get; set; }

        /// <summary>
        /// Those terms themselves, as JSON: a list of "this many days before check-in, this much back". Copied
        /// here so that changing the site's policy later changes nothing a guest already agreed to. Read through the stays feature.
        /// </summary>
        public string? CancelTermsJson { get; set; }

        /// <summary>Who called it off: "guest" or "owner". Null on a stay that wasn't cancelled.</summary>
        public string? CancelledBy { get; set; }

        public DateTimeOffset? PaidAt { get; set; }

        /// <summary>One of <see cref="StayPaidMethods"/>; null while nothing has been paid</summary>
        public string? PaidMethod { get; set; }

        /// <summary>How much of what was paid by card has been given back, in cents; null when none</summary>
        public long? RefundedCents { get; set; }

        public DateTimeOffset? RefundedAt { get; set; }

        /// <summary>
        /// Lines of <see cref="StayCharge"/> that ask for more after the stay was agreed, in cents. Part of
        /// <see cref="TotalCents"/>, and never a reason to keep a guest from the door code.
        /// </summary>
        public long LaterCents { get; set; }

        /// <summary>
        /// What was given back while the stay stands: a shorter stay, a broken heater. No longer paid towards it,
        /// so what is owed and what comes back on cancelling are worked out without it.
        /// </summary>
        public long ReturnedCents { get; set; }

        /// <summary>The code used to book it</summary>
        public Guid? StayCodeId { get; set; }

        /// <summary>This guest's own way in, in place of the property's code. As private as that is.</summary>
        public string? DoorCode { get; set; }

        /// <summary>When the guest says they will arrive, on the property's own clock</summary>
        public TimeOnly? ArrivingAt { get; set; }

        /// <summary>When the guest was told how to get in is on their page</summary>
        public DateTimeOffset? ArrivalToldAt { get; set; }

        /// <summary>When the guest was asked for a review, so they are asked once</summary>
        public DateTimeOffset? ReviewAskedAt { get; set; }

        /// <summary>When its dates, guests or property last changed</summary>
        public DateTimeOffset? ChangedAt { get; set; }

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
                builder.Property(e => e.ClientRequestId).HasMaxLength(64);
                builder.Property(e => e.PaidMethod).HasMaxLength(16);
                builder.Property(e => e.ConfirmMode).HasMaxLength(16);
                builder.Property(e => e.DepositKeptNote).HasMaxLength(500);
                builder.Property(e => e.CancelPolicy).HasMaxLength(16);
                builder.Property(e => e.CancelTermsJson).HasMaxLength(400);
                builder.Property(e => e.CancelledBy).HasMaxLength(16);
                builder.Property(e => e.DoorCode).HasMaxLength(60);

                builder.HasIndex(["TenantId", nameof(Reference)]).IsUnique().HasDatabaseName("AK_StayBooking_Reference");
                builder.HasIndex(["TenantId", nameof(StayPropertyId), nameof(CheckIn)]).HasDatabaseName("IX_StayBooking_Property");
                builder.HasIndex(["TenantId", nameof(CheckOut)]).HasDatabaseName("IX_StayBooking_CheckOut");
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

        /// <summary>A guest asked for the dates and the owner has not answered. The nights are kept until <see cref="StayBooking.HoldEndsAt"/>.</summary>
        public const string Requested = "requested";

        /// <summary>The owner said yes and the guest has not paid yet. The nights are kept until <see cref="StayBooking.HoldEndsAt"/>.</summary>
        public const string Approved = "approved";

        /// <summary>The owner said no, or never answered. Its nights are free again.</summary>
        public const string Declined = "declined";

        public static readonly IReadOnlyList<string> All = [Held, Requested, Approved, Confirmed, Cancelled, Declined, Expired];

        /// <summary>The statuses in which a stay has its nights</summary>
        public static readonly IReadOnlyList<string> HasNights = [Held, Requested, Approved, Confirmed];

        /// <summary>The statuses that end by themselves when <see cref="StayBooking.HoldEndsAt"/> passes</summary>
        public static readonly IReadOnlyList<string> Waiting = [Held, Requested, Approved];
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
        public const int MaxUidLength = 300;
        public const string FeedIndex = "AK_StayBlock_Feed_Uid";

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

        /// <summary>The calendar it was read from, when another site's reservation closed these nights</summary>
        public Guid? StayFeedId { get; set; }

        /// <summary>That calendar's own name for the reservation: how it is found again the next time the calendar is read</summary>
        public string? ExternalUid { get; set; }

        /// <summary>
        /// Set while a stay booked here has any of these nights too: the same nights were sold twice, here and
        /// on the other site. The block has whichever of its nights were free. Cleared when it has them all.
        /// </summary>
        public DateTimeOffset? ConflictAt { get; set; }

        /// <summary>When the owner was emailed about it, so they are told once</summary>
        public DateTimeOffset? ConflictToldAt { get; set; }

        /// <summary>What a reservation from another site brought in, as its owner typed it: that site's calendar never says</summary>
        public long? EarnedCents { get; set; }

        public class Configuration : AuditableEntityConfiguration<StayBlock>
        {
            public override void Configure(EntityTypeBuilder<StayBlock> builder)
            {
                base.Configure(builder);

                builder.HasKey(k => k.StayBlockId);
                builder.Property(e => e.StayBlockId).ValueGeneratedNever();
                builder.Property(e => e.Note).HasMaxLength(MaxNoteLength);
                builder.Property(e => e.Source).IsRequired().HasMaxLength(16);

                builder.Property(e => e.ExternalUid).HasMaxLength(MaxUidLength);

                builder.HasIndex(["TenantId", nameof(StayPropertyId), nameof(Start)]).HasDatabaseName("IX_StayBlock_Property");
                // Checked as it is saved: of two reads of a calendar at once, one tells the owner of a double booking
                builder.Property(e => e.ConflictToldAt).IsConcurrencyToken();
                // One block for each of a calendar's reservations, however many reads run at once
                builder.HasIndex(["TenantId", nameof(StayFeedId), nameof(ExternalUid)]).IsUnique().HasFilter("[StayFeedId] IS NOT NULL AND [IsDeleted] = 0")
                    .HasDatabaseName(FeedIndex);

                builder.IsMultiTenant();
                builder.ToTable("StayBlock");
            }
        }
    }

    public static class StayBlockSources
    {
        public const string Owner = "owner";

        /// <summary>Read from another site's calendar</summary>
        public const string Feed = "feed";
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

        /// <summary>
        /// Nobody sleeps here this night: it is kept free after the stay or reservation it belongs to. A guest
        /// can't have it; the owner and another site's reservation can.
        /// </summary>
        public bool IsGap { get; set; }

        /// <summary>Held for a change of the stay that hasn't been paid for yet. The stay has it only once it has.</summary>
        public Guid? StayChangeId { get; set; }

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
