using Elysian.Domain.Seedwork;
using Finbuckle.MultiTenant;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Elysian.Domain.Data
{
    /// <summary>
    /// What one client owes the photographer: lines that add up to a total, and when it is to be paid (one
    /// <see cref="InvoicePayment"/>, or several for a payment plan). While it is a draft it can change. Sending
    /// it freezes its lines and its plan: from then on only what has been paid is written.
    /// Money is whole cents of US dollars.
    /// </summary>
    public class Invoice : AuditableEntity
    {
        public const int MaxTitleLength = 150;
        public const int MaxNotesLength = 2000;
        public const int MaxLines = 30;
        public const int MaxLineLength = 200;
        public const int MaxQuantity = 999;
        public const long MaxUnitAmount = 10_000_000;
        public const int MaxPayments = 12;

        /// <summary>Days an invoice's link works from when it was last emailed</summary>
        public const int DaysLinkWorks = 365;

        /// <summary>The most tax a rate can be: 25%</summary>
        public const int MaxTaxBasisPoints = 2500;

        public Guid InvoiceId { get; set; }

        /// <summary>
        /// Set by the tenant filter on save
        /// </summary>
        public string TenantId { get; set; }

        /// <summary>Counts up from 1 within a site. What the client and the photographer both call it.</summary>
        public int Number { get; set; }

        /// <summary>
        /// A test invoice: made while the site's payments were in sandbox, for its owner to send to themselves
        /// and pay with a test card. Counted apart from real invoices ("Test 1"), so real numbers have no gaps.
        /// </summary>
        public bool IsTest { get; set; }

        public Guid ContactId { get; set; }

        /// <summary>The booking it is about, if any</summary>
        public Guid? BookingId { get; set; }

        public string Title { get; set; }

        /// <summary>Shown to the client under the lines: how to pay, a thank you. Plain text.</summary>
        public string? Notes { get; set; }

        /// <summary>The lines as JSON: description, quantity and the price of one, in cents</summary>
        public string LinesJson { get; set; }

        /// <summary>What the client owes in all, in cents: the lines, and the tax on them</summary>
        public long Total { get; set; }

        /// <summary>
        /// The tax the photographer charges on the lines, in hundredths of a percent (825 is 8.25%). 0, the
        /// default, is no tax. They type the rate; nothing here knows what any place charges.
        /// </summary>
        public int TaxBasisPoints { get; set; }

        // ---- A shop's invoice only. It has a TaxRate, and is added up as the shop's cart is.

        /// <summary>
        /// The tax a shop charges, as a percentage: 6.5 is 6.5%. Null on a photographer's invoice, which uses
        /// <see cref="TaxBasisPoints"/>. Whether this is set is the only thing that decides which sum is used.
        /// </summary>
        public decimal? TaxRate { get; set; }

        /// <summary>Taken off the goods before tax, in cents</summary>
        public long DiscountCents { get; set; }

        /// <summary>The charge for delivering it, in cents, and whether the shop taxes that</summary>
        public long DeliveryCents { get; set; }
        public bool DeliveryTaxed { get; set; }

        /// <summary>The platform's share of the goods it was sent with, in hundredths of a percent; 0 while there is none</summary>
        public int PlatformFeeBps { get; set; }

        /// <summary>The location it is from, with its name and time zone as they were, so it still reads right if that is renamed or removed</summary>
        public Guid? BusinessLocationId { get; set; }
        public string? LocationName { get; set; }
        public string? TimeZone { get; set; }

        /// <summary>When it is for a day: "pickup" or "delivery", from when to when, and where to</summary>
        public string? Method { get; set; }
        public DateTimeOffset? ReadyFrom { get; set; }
        public DateTimeOffset? ReadyTo { get; set; }
        public string? AddressLine1 { get; set; }
        public string? AddressLine2 { get; set; }
        public string? City { get; set; }
        public string? Region { get; set; }
        public string? PostalCode { get; set; }

        /// <summary>One of <see cref="Constants.InvoiceStatuses"/></summary>
        public string Status { get; set; }

        /// <summary>Who it was sent to, as they were named then</summary>
        public string? ClientName { get; set; }
        public string? ClientEmail { get; set; }

        public DateTimeOffset? SentAt { get; set; }
        public DateTimeOffset? ViewedAt { get; set; }

        /// <summary>When the last of it was paid</summary>
        public DateTimeOffset? PaidAt { get; set; }
        public DateTimeOffset? VoidedAt { get; set; }

        public class Configuration : AuditableEntityConfiguration<Invoice>
        {
            public override void Configure(EntityTypeBuilder<Invoice> builder)
            {
                base.Configure(builder);
                builder.HasKey(k => k.InvoiceId);
                builder.Property(e => e.InvoiceId).ValueGeneratedNever();
                builder.Property(e => e.Title).IsRequired().HasMaxLength(MaxTitleLength);
                builder.Property(e => e.Notes).HasMaxLength(MaxNotesLength);
                builder.Property(e => e.LinesJson).IsRequired();
                builder.Property(e => e.Status).IsRequired().HasMaxLength(16);
                builder.Property(e => e.ClientName).HasMaxLength(100);
                builder.Property(e => e.ClientEmail).HasMaxLength(254);
                builder.Property(e => e.TaxRate).HasPrecision(6, 3);
                builder.Property(e => e.LocationName).HasMaxLength(BusinessLocation.MaxNameLength);
                builder.Property(e => e.TimeZone).HasMaxLength(64);
                builder.Property(e => e.Method).HasMaxLength(16);
                builder.Property(e => e.AddressLine1).HasMaxLength(120);
                builder.Property(e => e.AddressLine2).HasMaxLength(120);
                builder.Property(e => e.City).HasMaxLength(80);
                builder.Property(e => e.Region).HasMaxLength(80);
                builder.Property(e => e.PostalCode).HasMaxLength(16);

                // Two invoices of one site can never share a number; test invoices are counted on their own
                builder.HasIndex(["TenantId", nameof(IsTest), nameof(Number)]).IsUnique().HasDatabaseName("AK_Invoice_Number");
                builder.HasIndex(["TenantId", nameof(ContactId)]).HasDatabaseName("IX_Invoice_Contact");
                builder.HasIndex(["TenantId", nameof(Status)]).HasDatabaseName("IX_Invoice_Status");

                builder.IsMultiTenant();
                builder.ToTable("Invoice");
            }
        }
    }

    /// <summary>
    /// One payment of an invoice: how much and by when, and, once the photographer has recorded it, when and
    /// how it was paid. An invoice paid in one go has one; a payment plan has several.
    /// </summary>
    public class InvoicePayment : AuditableEntity
    {
        public const int MaxNoteLength = 200;

        public Guid PaymentId { get; set; }

        /// <summary>
        /// Set by the tenant filter on save
        /// </summary>
        public string TenantId { get; set; }

        public Guid InvoiceId { get; set; }

        /// <summary>Where it comes in the plan, from 0</summary>
        public int Position { get; set; }

        public DateOnly DueOn { get; set; }

        /// <summary>In cents</summary>
        public long Amount { get; set; }

        public DateTimeOffset? PaidAt { get; set; }

        /// <summary>One of <see cref="Constants.InvoicePaymentMethods"/>, once paid</summary>
        public string? Method { get; set; }

        /// <summary>The photographer's own note about it: a cheque number, who handed it over</summary>
        public string? Note { get; set; }

        public class Configuration : AuditableEntityConfiguration<InvoicePayment>
        {
            public override void Configure(EntityTypeBuilder<InvoicePayment> builder)
            {
                base.Configure(builder);
                builder.HasKey(k => k.PaymentId);
                builder.Property(e => e.PaymentId).ValueGeneratedNever();
                builder.Property(e => e.Method).HasMaxLength(16);
                builder.Property(e => e.Note).HasMaxLength(MaxNoteLength);

                builder.HasIndex(["TenantId", nameof(InvoiceId), nameof(Position)]).HasDatabaseName("IX_InvoicePayment_Invoice");
                builder.HasIndex(["TenantId", nameof(DueOn)]).HasDatabaseName("IX_InvoicePayment_Due");

                builder.IsMultiTenant();
                builder.ToTable("InvoicePayment");
            }
        }
    }
}

namespace Elysian.Domain.Constants
{
    public static class InvoiceStatuses
    {
        public const string Draft = "draft";

        /// <summary>With the client, and not all of it paid</summary>
        public const string Sent = "sent";
        public const string Paid = "paid";
        public const string Void = "void";
    }

    /// <summary>How a payment reached the photographer, as they record it</summary>
    public static class InvoicePaymentMethods
    {
        public const string Cash = "cash";
        public const string Bank = "bank";
        public const string Card = "card";
        public const string Check = "check";
        public const string Other = "other";

        /// <summary>
        /// Paid by card on the site, into the photographer's own Stripe account. Never recorded by hand, so
        /// it is not among <see cref="All"/>: only a checkout that Stripe says was paid writes it.
        /// </summary>
        public const string Online = "online";

        /// <summary>
        /// The deposit the client paid when they booked the session the invoice is for. Never recorded by
        /// hand: it is put in a draft's plan from the booking, already paid, so it is never asked for twice.
        /// </summary>
        public const string Deposit = "deposit";

        /// <summary>What a photographer can record a payment as</summary>
        public static readonly string[] All = [Cash, Bank, Card, Check, Other];
    }

    /// <summary>Where a page to pay on stands</summary>
    public static class InvoiceCheckoutStatuses
    {
        /// <summary>Made, and not yet paid or closed</summary>
        public const string Open = "open";
        public const string Paid = "paid";
        /// <summary>Never paid, and can't be any more</summary>
        public const string Expired = "expired";
    }
}
