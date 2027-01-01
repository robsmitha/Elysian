using Elysian.Domain.Seedwork;
using Finbuckle.MultiTenant;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Elysian.Domain.Data
{
    /// <summary>What an owner asks for one night, in place of the season's or the usual price. One for each date of a property.</summary>
    public class StayNightPrice
    {
        public const string UniqueIndex = "AK_StayNightPrice_Night";

        public Guid StayNightPriceId { get; set; }

        /// <summary>Set by the tenant filter on save</summary>
        public string TenantId { get; set; }

        public Guid StayPropertyId { get; set; }

        public DateOnly Night { get; set; }

        public long Cents { get; set; }

        public class Configuration : IEntityTypeConfiguration<StayNightPrice>
        {
            public void Configure(EntityTypeBuilder<StayNightPrice> builder)
            {
                builder.HasKey(k => k.StayNightPriceId);
                builder.Property(e => e.StayNightPriceId).ValueGeneratedNever();
                builder.HasIndex(["TenantId", nameof(StayPropertyId), nameof(Night)]).IsUnique().HasDatabaseName(UniqueIndex);
                builder.IsMultiTenant();
                builder.ToTable("StayNightPrice");
            }
        }
    }

    /// <summary>
    /// A stay changed after it was booked: its dates, who is coming, or which property. One the guest has to
    /// pay for first waits here with its extra nights held; one a guest asked for waits here for the owner.
    /// </summary>
    public class StayChange : AuditableEntity
    {
        public const string WaitingIndex = "AK_StayChange_Waiting";
        public const int MaxNoteLength = 1000;

        public Guid StayChangeId { get; set; }

        /// <summary>Set by the tenant filter on save</summary>
        public string TenantId { get; set; }

        public Guid StayBookingId { get; set; }

        /// <summary>One of <see cref="StayChangeStatuses"/>. Checked on every save: of two things that settle it at once, one does.</summary>
        public string Status { get; set; }

        /// <summary>The guest asked for it on their page, rather than the owner starting it</summary>
        public bool AskedByGuest { get; set; }

        /// <summary>Where the stay goes to</summary>
        public Guid StayPropertyId { get; set; }

        public DateOnly CheckIn { get; set; }
        public DateOnly CheckOut { get; set; }
        public int Adults { get; set; }
        public int Children { get; set; }
        public int Pets { get; set; }

        /// <summary>What the stay was before, for the record: "Jan 4 to Jan 8, 2 guests, The Lake Cabin"</summary>
        public string Before { get; set; }

        /// <summary>The price of the stay as it will be. Null on one a guest asked for, which has no price until the owner makes it.</summary>
        public string? QuoteJson { get; set; }

        /// <summary>What is still to pay before it happens, in cents. 0 unless it waits for the guest's payment.</summary>
        public long PayCents { get; set; }

        /// <summary>The guest's words when they asked, or the owner's to the guest. Untrusted either way: encoded wherever shown.</summary>
        public string? Note { get; set; }

        /// <summary>When the nights held for it go back if it isn't paid for</summary>
        public DateTimeOffset? ExpiresAt { get; set; }

        public DateTimeOffset? SettledAt { get; set; }

        public class Configuration : AuditableEntityConfiguration<StayChange>
        {
            public override void Configure(EntityTypeBuilder<StayChange> builder)
            {
                base.Configure(builder);
                builder.HasKey(k => k.StayChangeId);
                builder.Property(e => e.StayChangeId).ValueGeneratedNever();
                builder.Property(e => e.Status).IsRequired().HasMaxLength(16).IsConcurrencyToken();
                builder.Property(e => e.Before).IsRequired().HasMaxLength(300);
                builder.Property(e => e.Note).HasMaxLength(MaxNoteLength);

                builder.HasIndex(["TenantId", nameof(StayBookingId)]).HasDatabaseName("IX_StayChange_Booking");
                // One at a time waits for a guest's payment: two would each hold nights the other needs
                builder.HasIndex(["TenantId", nameof(StayBookingId), nameof(Status)]).IsUnique().HasFilter("[Status] IN (N'waiting', N'asked')").HasDatabaseName(WaitingIndex);

                builder.IsMultiTenant();
                builder.ToTable("StayChange");
            }
        }
    }

    public static class StayChangeStatuses
    {
        /// <summary>A guest asked for it and the owner hasn't answered. No nights are held.</summary>
        public const string Asked = "asked";

        /// <summary>Its extra nights are held until the guest pays the difference</summary>
        public const string Waiting = "waiting";

        /// <summary>The stay is changed</summary>
        public const string Made = "made";

        /// <summary>The owner said no to a guest who asked</summary>
        public const string Declined = "declined";

        /// <summary>Called off, or never paid for: the stay is as it was</summary>
        public const string Gone = "gone";
    }

    /// <summary>
    /// A line added to a stay's price after it was booked: something extra, a change of dates the owner collects
    /// for, or money given back (less than zero). A stay's total is always its quote and these lines.
    /// </summary>
    public class StayCharge : AuditableEntity
    {
        public const int MaxLabelLength = 120;
        public const int MaxPerStay = 50;

        public Guid StayChargeId { get; set; }

        /// <summary>Set by the tenant filter on save</summary>
        public string TenantId { get; set; }

        public Guid StayBookingId { get; set; }

        /// <summary>One of <see cref="StayChargeKinds"/></summary>
        public string Kind { get; set; }

        /// <summary>The owner's words: "Firewood". The guest sees them.</summary>
        public string Label { get; set; }

        public long Cents { get; set; }

        public class Configuration : AuditableEntityConfiguration<StayCharge>
        {
            public override void Configure(EntityTypeBuilder<StayCharge> builder)
            {
                base.Configure(builder);
                builder.HasKey(k => k.StayChargeId);
                builder.Property(e => e.StayChargeId).ValueGeneratedNever();
                builder.Property(e => e.Kind).IsRequired().HasMaxLength(16);
                builder.Property(e => e.Label).IsRequired().HasMaxLength(MaxLabelLength);
                builder.HasIndex(["TenantId", nameof(StayBookingId)]).HasDatabaseName("IX_StayCharge_Booking");
                builder.IsMultiTenant();
                builder.ToTable("StayCharge");
            }
        }
    }

    public static class StayChargeKinds
    {
        /// <summary>Something extra the guest is asked to pay for. It never keeps the door code from them.</summary>
        public const string Extra = "extra";

        /// <summary>What a change of the stay added, where the owner changed it without waiting to be paid. Nor does this.</summary>
        public const string Change = "change";

        /// <summary>Given back without calling the stay off. Less than zero.</summary>
        public const string Refund = "refund";

        /// <summary>What was agreed differs from the usual price: a price of the owner's own, or a difference let go or kept</summary>
        public const string Agreed = "agreed";
    }

    /// <summary>A message about a stay, between the guest on their booking's page and the owner in the admin app</summary>
    public class StayMessage
    {
        public const int MaxBodyLength = 4000;

        public Guid StayMessageId { get; set; }

        /// <summary>Set by the tenant filter on save</summary>
        public string TenantId { get; set; }

        public Guid StayBookingId { get; set; }

        /// <summary>The guest wrote it. Their words are untrusted: encoded wherever they are shown.</summary>
        public bool FromGuest { get; set; }

        public string Body { get; set; }

        public DateTimeOffset SentAt { get; set; }

        /// <summary>When the owner first opened it. Only ever set on a guest's.</summary>
        public DateTimeOffset? ReadAt { get; set; }

        /// <summary>The email about it left. False on one that couldn't be sent, which the owner is shown.</summary>
        public bool Emailed { get; set; }

        public class Configuration : IEntityTypeConfiguration<StayMessage>
        {
            public void Configure(EntityTypeBuilder<StayMessage> builder)
            {
                builder.HasKey(k => k.StayMessageId);
                builder.Property(e => e.StayMessageId).ValueGeneratedNever();
                builder.Property(e => e.Body).IsRequired().HasMaxLength(MaxBodyLength);
                builder.HasIndex(["TenantId", nameof(StayBookingId), nameof(SentAt)]).HasDatabaseName("IX_StayMessage_Booking");
                builder.HasIndex("TenantId").HasFilter("[FromGuest] = 1 AND [ReadAt] IS NULL").HasDatabaseName("IX_StayMessage_Unread");
                builder.IsMultiTenant();
                builder.ToTable("StayMessage");
            }
        }
    }

    /// <summary>Something a guest can add when they book: firewood, a late checkout</summary>
    public class StayExtra : AuditableEntity
    {
        public const int MaxPerSite = 30;
        public const int MaxNameLength = 60;
        public const int MaxNoteLength = 200;

        public Guid StayExtraId { get; set; }

        /// <summary>Set by the tenant filter on save</summary>
        public string TenantId { get; set; }

        /// <summary>The one property it is for; null for every one</summary>
        public Guid? StayPropertyId { get; set; }

        public string Name { get; set; }
        public string? Note { get; set; }
        public long Cents { get; set; }

        /// <summary>One of <see cref="StayPer"/></summary>
        public string Per { get; set; }

        /// <summary>Kept, and not offered</summary>
        public bool IsOff { get; set; }

        public int SortOrder { get; set; }

        public class Configuration : AuditableEntityConfiguration<StayExtra>
        {
            public override void Configure(EntityTypeBuilder<StayExtra> builder)
            {
                base.Configure(builder);
                builder.HasKey(k => k.StayExtraId);
                builder.Property(e => e.StayExtraId).ValueGeneratedNever();
                builder.Property(e => e.Name).IsRequired().HasMaxLength(MaxNameLength);
                builder.Property(e => e.Note).HasMaxLength(MaxNoteLength);
                builder.Property(e => e.Per).IsRequired().HasMaxLength(8);
                builder.HasIndex(["TenantId", nameof(SortOrder)]).HasDatabaseName("IX_StayExtra_Order");
                builder.IsMultiTenant();
                builder.ToTable("StayExtra");
            }
        }
    }

    /// <summary>What a fee is charged by</summary>
    public static class StayPer
    {
        public const string Stay = "stay";
        public const string Night = "night";
        public const string Guest = "guest";
        public const string Pet = "pet";
    }

    /// <summary>A code a guest types for money off the nights of a stay</summary>
    public class StayCode : AuditableEntity
    {
        public const int MaxPerSite = 100;
        public const int MaxCodeLength = 40;
        public const string UniqueIndex = "AK_StayCode_Code";

        public Guid StayCodeId { get; set; }

        /// <summary>Set by the tenant filter on save</summary>
        public string TenantId { get; set; }

        /// <summary>In capitals: "FALL10"</summary>
        public string Code { get; set; }

        /// <summary>1 to 100; null where it is an amount</summary>
        public int? Percent { get; set; }

        /// <summary>Null where it is a percentage</summary>
        public long? Cents { get; set; }

        /// <summary>The one property it is for; null for every one</summary>
        public Guid? StayPropertyId { get; set; }

        /// <summary>The first and last day it can be used to book; either may be open</summary>
        public DateOnly? FirstDay { get; set; }
        public DateOnly? LastDay { get; set; }

        public int? MinNights { get; set; }

        /// <summary>How many stays can be made with it; null for any number. Counted from the stays that have it.</summary>
        public int? MostUses { get; set; }

        public bool IsOff { get; set; }

        public class Configuration : AuditableEntityConfiguration<StayCode>
        {
            public override void Configure(EntityTypeBuilder<StayCode> builder)
            {
                base.Configure(builder);
                builder.HasKey(k => k.StayCodeId);
                builder.Property(e => e.StayCodeId).ValueGeneratedNever();
                builder.Property(e => e.Code).IsRequired().HasMaxLength(MaxCodeLength);
                builder.HasIndex(["TenantId", nameof(Code)]).IsUnique().HasFilter("[IsDeleted] = 0").HasDatabaseName(UniqueIndex);
                builder.IsMultiTenant();
                builder.ToTable("StayCode");
            }
        }
    }

    /// <summary>What a guest said after a stay, or a review the owner brought in from another site</summary>
    public class StayReview : AuditableEntity
    {
        public const int MaxTextLength = 4000;
        public const int MaxReplyLength = 1000;
        public const int MaxPerProperty = 300;
        public const string BookingIndex = "AK_StayReview_Booking";

        public Guid StayReviewId { get; set; }

        /// <summary>Set by the tenant filter on save</summary>
        public string TenantId { get; set; }

        public Guid StayPropertyId { get; set; }

        /// <summary>The stay it is about; null on one brought in</summary>
        public Guid? StayBookingId { get; set; }

        /// <summary>A first name, as the site shows it</summary>
        public string Name { get; set; }

        /// <summary>1 to 5; null on one brought in without any</summary>
        public int? Stars { get; set; }

        /// <summary>Untrusted: encoded wherever it is shown. Never edited here.</summary>
        public string Text { get; set; }

        /// <summary>The first day of the month they stayed</summary>
        public DateOnly StayedOn { get; set; }

        /// <summary>One of <see cref="StayReviewSources"/></summary>
        public string Source { get; set; }

        /// <summary>One of <see cref="StayReviewStatuses"/></summary>
        public string Status { get; set; }

        public string? Reply { get; set; }

        public class Configuration : AuditableEntityConfiguration<StayReview>
        {
            public override void Configure(EntityTypeBuilder<StayReview> builder)
            {
                base.Configure(builder);
                builder.HasKey(k => k.StayReviewId);
                builder.Property(e => e.StayReviewId).ValueGeneratedNever();
                builder.Property(e => e.Name).IsRequired().HasMaxLength(60);
                builder.Property(e => e.Text).IsRequired().HasMaxLength(MaxTextLength);
                builder.Property(e => e.Reply).HasMaxLength(MaxReplyLength);
                builder.Property(e => e.Source).IsRequired().HasMaxLength(16);
                builder.Property(e => e.Status).IsRequired().HasMaxLength(16);
                builder.HasIndex(["TenantId", nameof(StayPropertyId), nameof(Status)]).HasDatabaseName("IX_StayReview_Property");
                // One for each stay, however many times it is sent
                builder.HasIndex(["TenantId", nameof(StayBookingId)]).IsUnique().HasFilter("[StayBookingId] IS NOT NULL").HasDatabaseName(BookingIndex);
                builder.IsMultiTenant();
                builder.ToTable("StayReview");
            }
        }
    }

    public static class StayReviewSources
    {
        /// <summary>Written by a guest who stayed, from the link in their email</summary>
        public const string Guest = "guest";
        public const string Airbnb = "airbnb";
        public const string Vrbo = "vrbo";
        public const string Google = "google";
        public const string Other = "other";

        /// <summary>The ones an owner can bring in. Never "guest": only a guest makes that one.</summary>
        public static readonly IReadOnlyList<string> Brought = [Airbnb, Vrbo, Google, Other];
    }

    public static class StayReviewStatuses
    {
        /// <summary>The owner hasn't looked. It goes on the site by itself after a week.</summary>
        public const string Waiting = "waiting";
        public const string Shown = "shown";

        /// <summary>Left off by the owner. While any guest's is, no average is shown.</summary>
        public const string Off = "off";
    }
}
