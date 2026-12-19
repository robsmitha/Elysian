using Elysian.Domain.Seedwork;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Elysian.Domain.Data
{
    public static class SiteBillingKinds
    {
        /// <summary>Paid for through a subscription at the payment provider</summary>
        public const string Subscription = "subscription";

        /// <summary>Never billed, and never suspended for not paying: the platform's own sites, and gifts</summary>
        public const string Complimentary = "complimentary";
    }

    /// <summary>The provider's own words for a subscription's state, kept as they are</summary>
    public static class SubscriptionStatuses
    {
        public const string Active = "active";
        public const string Trialing = "trialing";

        /// <summary>A payment failed and the provider is still retrying it</summary>
        public const string PastDue = "past_due";

        /// <summary>The provider gave up collecting. The subscription is still there, and paying the open bill revives it.</summary>
        public const string Unpaid = "unpaid";

        /// <summary>Ended for good</summary>
        public const string Canceled = "canceled";

        public const string Incomplete = "incomplete";
        public const string IncompleteExpired = "incomplete_expired";
        public const string Paused = "paused";

        /// <summary>What a row says before the provider has been asked</summary>
        public const string Unknown = "unknown";

        /// <summary>Ended, with nothing more to come</summary>
        public static bool IsOver(string? status) => status is Canceled or IncompleteExpired;

        /// <summary>Money is coming in as agreed</summary>
        public static bool IsPaying(string? status) => status is Active or Trialing;
    }

    /// <summary>
    /// How a site is paid for: its subscription at the payment provider, brought level with what the provider
    /// says, or a mark that it is never billed. Platform-wide, read by the people who run the platform; no
    /// site's own requests read it. It holds the provider's references and no card or bank detail.
    /// </summary>
    public class SiteSubscription : AuditableEntity
    {
        public int SiteSubscriptionId { get; set; }

        /// <summary>The site, by identifier. Kept after the site is deleted, as the record of what was paid.</summary>
        public string TenantIdentifier { get; set; }

        /// <summary>One of <see cref="SiteBillingKinds"/></summary>
        public string Kind { get; set; }

        public string? PlanKey { get; set; }

        /// <summary>One of BillingIntervals</summary>
        public string? Interval { get; set; }

        /// <summary>What is charged each month or year</summary>
        public int AmountCents { get; set; }

        public string? ProviderCustomerId { get; set; }

        public string? ProviderSubscriptionId { get; set; }

        /// <summary>One of <see cref="SubscriptionStatuses"/>, as the provider last said it</summary>
        public string Status { get; set; }

        /// <summary>The end of what has been paid for</summary>
        public DateTimeOffset? CurrentPeriodEnd { get; set; }

        /// <summary>Its owner has cancelled: it runs to <see cref="CurrentPeriodEnd"/> and is not renewed</summary>
        public bool CancelAtPeriodEnd { get; set; }

        public DateTimeOffset? CanceledAt { get; set; }

        public DateTimeOffset? StartedAt { get; set; }

        /// <summary>Made with a live key. A sandbox subscription is never counted as money once the platform runs on a live one.</summary>
        public bool IsLive { get; set; }

        /// <summary>The order that made the site, when one did</summary>
        public Guid? SiteOrderId { get; set; }

        /// <summary>
        /// When this subscription was found to have stopped paying for the site (unpaid, or ended); null
        /// while it pays. Set once, so what is done about it is done once.
        /// </summary>
        public DateTimeOffset? SuspendedAt { get; set; }

        /// <summary>
        /// The site was taken off the web then, by this. Only such a site is put back when the subscription
        /// is paid: one suspended by a person stays suspended whatever is paid.
        /// </summary>
        public bool SuspendedByBilling { get; set; }

        /// <summary>Set when something may have changed at the provider; cleared once the provider has been asked</summary>
        public DateTimeOffset? SyncRequestedAt { get; set; }

        public DateTimeOffset? LastSyncedAt { get; set; }

        /// <summary>When the provider last sent word about it</summary>
        public DateTimeOffset? LastEventAt { get; set; }

        public class Configuration : AuditableEntityConfiguration<SiteSubscription>
        {
            public override void Configure(EntityTypeBuilder<SiteSubscription> builder)
            {
                base.Configure(builder);
                ConfigureColumns(builder);
            }

            public static void ConfigureColumns(EntityTypeBuilder<SiteSubscription> builder)
            {
                builder.HasKey(k => k.SiteSubscriptionId);
                builder.Property(e => e.TenantIdentifier).IsRequired().HasMaxLength(63);
                builder.Property(e => e.Kind).IsRequired().HasMaxLength(16);
                builder.Property(e => e.PlanKey).HasMaxLength(64);
                builder.Property(e => e.Interval).HasMaxLength(16);
                builder.Property(e => e.ProviderCustomerId).HasMaxLength(255);
                builder.Property(e => e.ProviderSubscriptionId).HasMaxLength(255);
                builder.Property(e => e.Status).IsRequired().HasMaxLength(32);

                builder.HasIndex(e => e.ProviderSubscriptionId)
                    .IsUnique()
                    .HasDatabaseName("AK_SiteSubscription_ProviderSubscriptionId")
                    .HasFilter($"[{nameof(ProviderSubscriptionId)}] IS NOT NULL AND [{nameof(IsDeleted)}] = 0");
                builder.HasIndex(e => e.TenantIdentifier)
                    .HasDatabaseName("IX_SiteSubscription_TenantIdentifier");
                builder.HasIndex(e => e.ProviderCustomerId)
                    .HasDatabaseName("IX_SiteSubscription_ProviderCustomerId");

                builder.ToTable("SiteSubscription");
            }
        }
    }

    /// <summary>
    /// One bill for a site, as the provider has it: what was asked, what was paid, and what of it was later
    /// given back or disputed. A row per invoice, written only from what the provider says.
    /// </summary>
    public class SitePayment : AuditableEntity
    {
        public int SitePaymentId { get; set; }

        public string TenantIdentifier { get; set; }

        /// <summary>The subscription it was a bill of; null for a payment made once, which belongs to none</summary>
        public string? ProviderSubscriptionId { get; set; }

        /// <summary>The provider's reference for the invoice, or for the payment itself when it was made once and has no invoice</summary>
        public string ProviderInvoiceId { get; set; }

        /// <summary>The invoice's number as its payer sees it</summary>
        public string? Number { get; set; }

        /// <summary>The provider's word for the invoice: "paid", "open", "void", "uncollectible" or "draft"</summary>
        public string Status { get; set; }

        public int AmountDueCents { get; set; }

        public int AmountPaidCents { get; set; }

        public int RefundedCents { get; set; }

        public bool IsDisputed { get; set; }

        /// <summary>Why it was raised: the first bill ("subscription_create"), a renewal ("subscription_cycle"), a change</summary>
        public string? Reason { get; set; }

        public DateTimeOffset InvoicedAt { get; set; }

        public DateTimeOffset? PaidAt { get; set; }

        /// <summary>What a payment made once was for ("Domain setup"); null for a subscription's bill</summary>
        public string? Description { get; set; }

        /// <summary>
        /// For a payment made once: something about it may have changed (a refund, a dispute), and the provider
        /// is to be asked. A subscription's bills are read along with it.
        /// </summary>
        public DateTimeOffset? SyncRequestedAt { get; set; }

        /// <summary>The provider's own page for the invoice, where it can be read and downloaded</summary>
        public string? InvoiceUrl { get; set; }

        public bool IsLive { get; set; }

        public class Configuration : AuditableEntityConfiguration<SitePayment>
        {
            public override void Configure(EntityTypeBuilder<SitePayment> builder)
            {
                base.Configure(builder);
                ConfigureColumns(builder);
            }

            public static void ConfigureColumns(EntityTypeBuilder<SitePayment> builder)
            {
                builder.HasKey(k => k.SitePaymentId);
                builder.Property(e => e.TenantIdentifier).IsRequired().HasMaxLength(63);
                builder.Property(e => e.ProviderSubscriptionId).HasMaxLength(255);
                builder.Property(e => e.Description).HasMaxLength(200);
                builder.Property(e => e.ProviderInvoiceId).IsRequired().HasMaxLength(255);
                builder.Property(e => e.Number).HasMaxLength(64);
                builder.Property(e => e.Status).IsRequired().HasMaxLength(32);
                builder.Property(e => e.Reason).HasMaxLength(64);
                builder.Property(e => e.InvoiceUrl).HasMaxLength(2000);

                builder.HasIndex(e => e.ProviderInvoiceId)
                    .IsUnique()
                    .HasDatabaseName("AK_SitePayment_ProviderInvoiceId")
                    .HasFilter($"[{nameof(IsDeleted)}] = 0");
                builder.HasIndex(e => new { e.TenantIdentifier, e.InvoicedAt })
                    .HasDatabaseName("IX_SitePayment_Tenant");
                builder.HasIndex(e => e.PaidAt)
                    .HasDatabaseName("IX_SitePayment_PaidAt");

                builder.ToTable("SitePayment");
            }
        }
    }

    public static class BillingActionKinds
    {
        public const string Refund = "refund";
        public const string Cancel = "cancel";
        public const string Resume = "resume";
        public const string ChangePlan = "plan";
        public const string FreeTime = "free-time";
        public const string Complimentary = "complimentary";
        public const string Bill = "bill";
    }

    /// <summary>
    /// Something a person did to how a site is paid for: who, what, and why. Written once and never changed.
    /// What Stripe did on its own (a renewal, a failed payment) is not here; that is in the payments.
    /// </summary>
    public class BillingAction : AuditableEntity
    {
        public int BillingActionId { get; set; }

        public string TenantIdentifier { get; set; }

        /// <summary>One of <see cref="BillingActionKinds"/></summary>
        public string Action { get; set; }

        /// <summary>What was done, in words: "Refunded $20 of invoice ABC-0002"</summary>
        public string Detail { get; set; }

        /// <summary>Why, as the person who did it wrote</summary>
        public string? Reason { get; set; }

        public int? AmountCents { get; set; }

        /// <summary>Who did it, as they are known: a name or an email address. Their id is in CreatedByUserId.</summary>
        public string? ActorName { get; set; }

        public class Configuration : AuditableEntityConfiguration<BillingAction>
        {
            public override void Configure(EntityTypeBuilder<BillingAction> builder)
            {
                base.Configure(builder);
                ConfigureColumns(builder);
            }

            public static void ConfigureColumns(EntityTypeBuilder<BillingAction> builder)
            {
                builder.HasKey(k => k.BillingActionId);
                builder.Property(e => e.TenantIdentifier).IsRequired().HasMaxLength(63);
                builder.Property(e => e.Action).IsRequired().HasMaxLength(32);
                builder.Property(e => e.Detail).IsRequired().HasMaxLength(500);
                builder.Property(e => e.Reason).HasMaxLength(500);
                builder.Property(e => e.ActorName).HasMaxLength(320);

                builder.HasIndex(e => new { e.TenantIdentifier, e.CreatedAt })
                    .HasDatabaseName("IX_BillingAction_Tenant");

                builder.ToTable("BillingAction");
            }
        }
    }
}
