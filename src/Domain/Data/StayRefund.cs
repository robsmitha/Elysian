using Elysian.Domain.Seedwork;
using Finbuckle.MultiTenant;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Elysian.Domain.Data
{
    /// <summary>
    /// Money given back to a guest's card through the site: how much, of which payment, why, and who asked. A
    /// refund an owner makes in their own Stripe dashboard has no row here; what it gave back still shows on
    /// the payment and the stay, which are brought level with Stripe.
    /// </summary>
    public class StayRefund : AuditableEntity
    {
        public Guid StayRefundId { get; set; }

        /// <summary>
        /// Set by the tenant filter on save
        /// </summary>
        public string TenantId { get; set; }

        public Guid StayBookingId { get; set; }

        /// <summary>The payment it is taken from</summary>
        public Guid StayPaymentId { get; set; }

        public long AmountCents { get; set; }

        /// <summary>One of <see cref="StayRefundReasons"/></summary>
        public string Reason { get; set; }

        /// <summary>One of <see cref="StayRefundStatuses"/></summary>
        public string Status { get; set; }

        /// <summary>When it was asked for, this time</summary>
        public DateTimeOffset RequestedAt { get; set; }

        /// <summary>
        /// How many times it has been started over after being given up on. Part of the name Stripe knows the
        /// request by, so trying again is the same request and starting over is a new one.
        /// </summary>
        public int Attempt { get; set; }

        /// <summary>When Stripe took it</summary>
        public DateTimeOffset? CompletedAt { get; set; }

        public class Configuration : AuditableEntityConfiguration<StayRefund>
        {
            /// <summary>The index that lets a stay's security deposit be given back once and only once, whatever runs twice</summary>
            public const string DepositIndex = "AK_StayRefund_Deposit";

            public override void Configure(EntityTypeBuilder<StayRefund> builder)
            {
                base.Configure(builder);
                builder.HasKey(k => k.StayRefundId);
                builder.Property(e => e.StayRefundId).ValueGeneratedNever();
                builder.Property(e => e.Reason).IsRequired().HasMaxLength(16);
                // Checked as it is saved: of two runs finishing the same refund at once, one writes it down and tells the guest
                builder.Property(e => e.Status).IsRequired().HasMaxLength(16).IsConcurrencyToken();

                builder.HasIndex(["TenantId", nameof(StayBookingId), nameof(Reason)]).HasDatabaseName("IX_StayRefund_Booking");
                // One return of the security deposit per stay: the row is saved before Stripe is asked, so of two
                // runs at once only one has a row to ask with
                builder.HasIndex(["TenantId", nameof(StayBookingId)]).IsUnique().HasFilter("[Reason] = N'deposit'").HasDatabaseName(DepositIndex);

                builder.IsMultiTenant();
                builder.ToTable("StayRefund");
            }
        }
    }

    public static class StayRefundReasons
    {
        /// <summary>The stay was called off, by the guest or the owner</summary>
        public const string Cancellation = "cancellation";

        /// <summary>The security deposit going back after the guest left</summary>
        public const string Deposit = "deposit";

        /// <summary>The stay was made shorter or cheaper</summary>
        public const string Change = "change";

        /// <summary>The owner gave some of it back, and the stay stands</summary>
        public const string Goodwill = "goodwill";

        /// <summary>A change was paid for after its nights had been let go</summary>
        public const string TooLate = "too-late";
    }

    public static class StayRefundStatuses
    {
        /// <summary>Written down and not yet taken by Stripe</summary>
        public const string Pending = "pending";
        public const string Done = "done";

        /// <summary>Stripe wouldn't, and it is no longer being tried. The owner was told.</summary>
        public const string Failed = "failed";
    }

    public static class StayCancelledBy
    {
        public const string Guest = "guest";
        public const string Owner = "owner";
    }
}
