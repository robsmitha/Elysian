using Elysian.Domain.Seedwork;
using Finbuckle.MultiTenant;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Elysian.Domain.Data
{
    /// <summary>
    /// A page at Stripe where a guest pays for a <see cref="StayBooking"/> by card, into the owner's own
    /// account. Modelled on <see cref="InvoiceCheckout"/>: the row is the only thing that ties a payment at
    /// Stripe back to a stay, so it is written as soon as the page exists, and it is never deleted.
    /// </summary>
    public class StayPayment : AuditableEntity
    {
        public Guid StayPaymentId { get; set; }

        /// <summary>
        /// Set by the tenant filter on save
        /// </summary>
        public string TenantId { get; set; }

        public Guid StayBookingId { get; set; }

        /// <summary>The change of the stay it pays for; null on every other payment</summary>
        public Guid? StayChangeId { get; set; }

        /// <summary>One of <see cref="StayPaymentKinds"/></summary>
        public string Kind { get; set; }

        /// <summary>In cents. What the page asks for.</summary>
        public long AmountCents { get; set; }

        /// <summary>How much of <see cref="AmountCents"/> is the stay's security deposit. 0 on every payment but a stay's last.</summary>
        public long SecurityDepositCents { get; set; }

        /// <summary>False for a page made with a sandbox key: no money moves on it</summary>
        public bool IsLive { get; set; }

        /// <summary>A test payment, on a test stay: made with the platform's sandbox key on its practice account</summary>
        public bool IsTest { get; set; }

        /// <summary>"acct_...": the account the page was made on, which is the one to ask about it</summary>
        public string StripeAccountId { get; set; }

        /// <summary>"cs_..."</summary>
        public string CheckoutSessionId { get; set; }

        /// <summary>"pi_...", once paid: what the owner finds the payment by in their Stripe dashboard</summary>
        public string? StripePaymentId { get; set; }

        /// <summary>One of <see cref="StayPaymentStatuses"/></summary>
        public string Status { get; set; }

        /// <summary>Which page this is for its stay, from 0. A new number makes a new page at Stripe.</summary>
        public int Attempt { get; set; }

        /// <summary>When Stripe stops accepting payment on it</summary>
        public DateTimeOffset ExpiresAt { get; set; }

        public DateTimeOffset? PaidAt { get; set; }

        /// <summary>In cents: how much of it has been given back; null when none</summary>
        public long? RefundedCents { get; set; }

        /// <summary>When a refund was first seen here</summary>
        public DateTimeOffset? RefundedAt { get; set; }

        public class Configuration : AuditableEntityConfiguration<StayPayment>
        {
            public override void Configure(EntityTypeBuilder<StayPayment> builder)
            {
                base.Configure(builder);
                builder.HasKey(k => k.StayPaymentId);
                builder.Property(e => e.StayPaymentId).ValueGeneratedNever();
                builder.Property(e => e.Kind).IsRequired().HasMaxLength(16);
                builder.Property(e => e.StripeAccountId).IsRequired().HasMaxLength(64);
                builder.Property(e => e.CheckoutSessionId).IsRequired().HasMaxLength(255);
                builder.Property(e => e.StripePaymentId).HasMaxLength(255);
                // Checked as it is saved: when two things learn at once that a page was paid, one of them writes
                // it down and tells people, and the other finds it already done. A stay's own status can't do
                // this for the rest of a stay paid in two parts, since paying it doesn't change that status.
                builder.Property(e => e.Status).IsRequired().HasMaxLength(16).IsConcurrencyToken();

                // One row per page at Stripe, however many times it is asked for
                builder.HasIndex(e => e.CheckoutSessionId).IsUnique().HasDatabaseName("AK_StayPayment_Session");
                // One page per stay and attempt: two requests at once can't both keep a row
                builder.HasIndex(["TenantId", nameof(StayBookingId), nameof(Attempt)]).IsUnique().HasDatabaseName("AK_StayPayment_Attempt");
                builder.HasIndex(["TenantId", nameof(Status)]).HasDatabaseName("IX_StayPayment_Status");

                builder.IsMultiTenant();
                builder.ToTable("StayPayment");
            }
        }
    }

    public static class StayPaymentKinds
    {
        /// <summary>Everything the stay costs, at once</summary>
        public const string Full = "full";

        /// <summary>The first part of a stay paid in two</summary>
        public const string Deposit = "deposit";

        /// <summary>What was left to pay</summary>
        public const string Balance = "balance";

        /// <summary>What a change of the stay adds, paid before it happens</summary>
        public const string Change = "change";
    }

    public static class StayPaymentStatuses
    {
        /// <summary>Not paid yet, and still can be</summary>
        public const string Open = "open";
        public const string Paid = "paid";

        /// <summary>Never paid, and can't be any more</summary>
        public const string Expired = "expired";
    }
}
