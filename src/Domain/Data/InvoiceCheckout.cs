using Elysian.Domain.Seedwork;
using Finbuckle.MultiTenant;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Elysian.Domain.Data
{
    /// <summary>
    /// A page at Stripe where a client pays one <see cref="InvoicePayment"/> by card, into the photographer's
    /// own account. One is made each time the client presses Pay and no earlier page is still open, so a
    /// payment can have several over time and at most one of them is ever paid.
    ///
    /// The row is the only thing that ties a payment at Stripe back to an invoice, so it is written before
    /// the client is sent to the page, and it is never deleted.
    /// </summary>
    public class InvoiceCheckout : AuditableEntity
    {
        public Guid InvoiceCheckoutId { get; set; }

        /// <summary>
        /// Set by the tenant filter on save
        /// </summary>
        public string TenantId { get; set; }

        public Guid InvoiceId { get; set; }

        /// <summary>The <see cref="InvoicePayment"/> it pays</summary>
        public Guid PaymentId { get; set; }

        /// <summary>In cents. What the page asks for: the payment's amount when it was made.</summary>
        public long AmountCents { get; set; }

        /// <summary>The platform's share of it, taken by Stripe as it is paid and given back in proportion with a refund; 0 while there is none</summary>
        public long ApplicationFeeCents { get; set; }

        /// <summary>False for a page made with a sandbox key: no money moves on it</summary>
        public bool IsLive { get; set; }

        /// <summary>A test payment, on a test invoice: made with the platform's sandbox key on its practice account</summary>
        public bool IsTest { get; set; }

        /// <summary>"acct_...": the account the page was made on, which is the one to ask about it</summary>
        public string StripeAccountId { get; set; }

        /// <summary>"cs_..."</summary>
        public string CheckoutSessionId { get; set; }

        /// <summary>"pi_...", once paid: what the photographer finds the payment by in their Stripe dashboard</summary>
        public string? StripePaymentId { get; set; }

        /// <summary>One of <see cref="Constants.InvoiceCheckoutStatuses"/>. Checked as it is saved, so two things settling a page at once record one payment.</summary>
        public string Status { get; set; }

        /// <summary>Which page this is for its payment, from 0. A new number makes a new page at Stripe.</summary>
        public int Attempt { get; set; }

        /// <summary>When Stripe stops accepting payment on it</summary>
        public DateTimeOffset ExpiresAt { get; set; }

        public DateTimeOffset? PaidAt { get; set; }

        /// <summary>In cents: how much of it the photographer has since given back in Stripe; null when none</summary>
        public long? RefundedCents { get; set; }

        /// <summary>When a refund was first seen here</summary>
        public DateTimeOffset? RefundedAt { get; set; }

        /// <summary>"dp_...", when the payer's bank questioned it, and Stripe's word for where that stands. Its owner was told once.</summary>
        public string? StripeDisputeId { get; set; }
        public string? DisputeStatus { get; set; }

        public class Configuration : AuditableEntityConfiguration<InvoiceCheckout>
        {
            public override void Configure(EntityTypeBuilder<InvoiceCheckout> builder)
            {
                base.Configure(builder);
                builder.HasKey(k => k.InvoiceCheckoutId);
                builder.Property(e => e.InvoiceCheckoutId).ValueGeneratedNever();
                builder.Property(e => e.StripeAccountId).IsRequired().HasMaxLength(64);
                builder.Property(e => e.CheckoutSessionId).IsRequired().HasMaxLength(255);
                builder.Property(e => e.StripePaymentId).HasMaxLength(255);
                builder.Property(e => e.Status).IsRequired().HasMaxLength(16).IsConcurrencyToken();
                builder.Property(e => e.StripeDisputeId).HasMaxLength(255);
                builder.Property(e => e.DisputeStatus).HasMaxLength(32);

                // One row per page at Stripe, however many times it is asked for
                builder.HasIndex(e => e.CheckoutSessionId).IsUnique().HasDatabaseName("AK_InvoiceCheckout_Session");
                // One page per payment and attempt: two presses at once can't both keep a row
                builder.HasIndex(["TenantId", nameof(PaymentId), nameof(Attempt)]).IsUnique().HasDatabaseName("AK_InvoiceCheckout_Attempt");
                builder.HasIndex(["TenantId", nameof(Status)]).HasDatabaseName("IX_InvoiceCheckout_Status");

                builder.IsMultiTenant();
                builder.ToTable("InvoiceCheckout");
            }
        }
    }
}
