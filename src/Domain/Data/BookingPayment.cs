using Elysian.Domain.Seedwork;
using Finbuckle.MultiTenant;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Elysian.Domain.Data
{
    /// <summary>
    /// One attempt to take a booking's deposit: a Stripe Checkout Session on the tenant's own account. The
    /// money goes straight to that account; nothing here is a card or anything that can move money.
    ///
    /// What happened to it is Stripe's to say. <see cref="Status"/> is the last answer Stripe gave.
    /// </summary>
    public class BookingPayment : AuditableEntity
    {
        public Guid BookingPaymentId { get; set; }

        /// <summary>
        /// Set by the tenant filter on save
        /// </summary>
        public string TenantId { get; set; }

        public Guid SessionBookingId { get; set; }

        /// <summary>
        /// In the smallest unit of <see cref="Currency"/>: cents
        /// </summary>
        public int AmountCents { get; set; }

        /// <summary>
        /// Lowercase ISO code, as Stripe writes it: "usd"
        /// </summary>
        public string Currency { get; set; }

        /// <summary>
        /// False for a payment made with a sandbox or test key: no money moved
        /// </summary>
        public bool IsLive { get; set; }

        /// <summary>
        /// A test payment, on a test booking: made with the platform's sandbox key on its practice account,
        /// never on the site's own. Kept apart from <see cref="IsLive"/>, which only says what kind of key
        /// made it: on a developer's machine both keys are sandbox keys.
        /// </summary>
        public bool IsTest { get; set; }

        /// <summary>
        /// The Stripe account it was made on. Null on a payment from before this was kept, which is on the
        /// site's own. A site's sandbox can move from the practice account to one of its owner's, and what was
        /// paid before that is still settled and given back where it was paid.
        /// </summary>
        public string? StripeAccountId { get; set; }

        /// <summary>
        /// "cs_..."
        /// </summary>
        public string CheckoutSessionId { get; set; }

        /// <summary>
        /// "pi_...", once paid: what the photographer finds the payment by in their Stripe dashboard
        /// </summary>
        public string? PaymentId { get; set; }

        /// <summary>
        /// One of <see cref="Constants.BookingPaymentStatuses"/>
        /// </summary>
        public string Status { get; set; }

        /// <summary>
        /// When Stripe stops accepting payment for it
        /// </summary>
        public DateTimeOffset ExpiresAt { get; set; }

        public DateTimeOffset? PaidAt { get; set; }

        /// <summary>
        /// How much of it the photographer has since given back, as Stripe last said. Null when nothing has been.
        /// </summary>
        public int? RefundedCents { get; set; }

        /// <summary>
        /// When a refund was first seen
        /// </summary>
        public DateTimeOffset? RefundedAt { get; set; }

        public class Configuration : AuditableEntityConfiguration<BookingPayment>
        {
            public override void Configure(EntityTypeBuilder<BookingPayment> builder)
            {
                base.Configure(builder);

                builder.IsMultiTenant();

                builder.HasKey(k => k.BookingPaymentId);
                builder.Property(e => e.BookingPaymentId).ValueGeneratedNever();

                builder.Property(e => e.Currency).IsRequired().HasMaxLength(3);
                builder.Property(e => e.CheckoutSessionId).IsRequired().HasMaxLength(128);
                builder.Property(e => e.PaymentId).HasMaxLength(128);
                builder.Property(e => e.StripeAccountId).HasMaxLength(64);
                builder.Property(e => e.Status).IsRequired().HasMaxLength(32);

                builder.HasIndex(e => e.CheckoutSessionId)
                    .IsUnique()
                    .HasDatabaseName("AK_BookingPayment_CheckoutSession");

                builder.HasIndex(["TenantId", nameof(SessionBookingId)]).HasDatabaseName("IX_BookingPayment_Booking");

                builder.ToTable("BookingPayment");
            }
        }
    }
}
