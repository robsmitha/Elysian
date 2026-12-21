using Elysian.Domain.Seedwork;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Elysian.Domain.Data
{
    public static class SiteOrderStatuses
    {
        /// <summary>Sent to the payment page. The site's name is held until <see cref="SiteOrder.HoldEndsAt"/>.</summary>
        public const string Pending = "pending";

        /// <summary>Paid, and the site is being made. Whoever set this is the one making it.</summary>
        public const string Provisioning = "provisioning";

        /// <summary>Paid, and the site exists</summary>
        public const string Provisioned = "provisioned";

        /// <summary>Paid, and the site could not be made. It is tried again, and the platform's owner is told.</summary>
        public const string NeedsAttention = "attention";

        /// <summary>Never paid: the buyer went back, or the payment page ran out. The name is free again.</summary>
        public const string Closed = "closed";

        /// <summary>
        /// A bill sent for a site that already exists, waiting for its owner to open the link and pay. It has
        /// no payment page yet: one is made each time the link is used, because a payment page lasts a day
        /// at most and a bill has to last longer.
        /// </summary>
        public const string Offered = "offered";

        /// <summary>The states in which the order still holds its name</summary>
        public static readonly IReadOnlyList<string> Holding = [Pending, Provisioning, NeedsAttention];
    }

    public static class SiteOrderKinds
    {
        /// <summary>Someone buying a new site on the sign-up page</summary>
        public const string Signup = "signup";

        /// <summary>A bill the platform's owner sent for a site that already exists</summary>
        public const string Bill = "bill";
    }

    public static class BillingIntervals
    {
        public const string Monthly = "monthly";
        public const string Yearly = "yearly";

        /// <summary>Paid once and never again. Only a bill can be: a plan is always paid each month or year, so <see cref="Find"/> never answers it.</summary>
        public const string Once = "once";

        public static string? Find(string? interval) =>
            new[] { Monthly, Yearly }.FirstOrDefault(i => string.Equals(i, interval?.Trim(), StringComparison.OrdinalIgnoreCase));

        public static bool IsOnce(string? interval) => string.Equals(interval?.Trim(), Once, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Someone buying a site: what they asked for, the payment page they were sent to, and what became of it.
    /// Platform-wide, with no tenant: the site it is for does not exist until it is paid.
    ///
    /// It holds the buyer's name and email address, and no secret: of its link's token and of the invite
    /// code that link leads to, only hashes are kept.
    /// </summary>
    public class SiteOrder : AuditableEntity
    {
        public Guid SiteOrderId { get; set; }

        /// <summary>One of <see cref="SiteOrderKinds"/></summary>
        public string Kind { get; set; } = SiteOrderKinds.Signup;

        /// <summary>The plan bought. For a bill it may be "custom": an amount agreed by hand, for a site that keeps what it has.</summary>
        public string PlanKey { get; set; }

        /// <summary>One of <see cref="BillingIntervals"/></summary>
        public string Interval { get; set; }

        /// <summary>For a bill paid once: what it is for, as its payer reads it ("Domain setup"). Null for anything else.</summary>
        public string? Description { get; set; }

        public string SiteName { get; set; }

        /// <summary>The name the site will have, held for this order while it is being paid</summary>
        public string Identifier { get; set; }

        public string OwnerName { get; set; }

        public string OwnerEmail { get; set; }

        /// <summary>A domain the buyer owns or wants, in their own words, for the platform's owner to follow up</summary>
        public string? DomainNote { get; set; }

        /// <summary>The kind of work to fill the new site with samples of, or null when they asked for an empty one</summary>
        public string? SampleSpecialty { get; set; }

        /// <summary>Where they work, for the sample wording. Optional.</summary>
        public string? City { get; set; }

        /// <summary>The shared template the buyer chose to start with, or null for the platform's default</summary>
        public string? TemplateKey { get; set; }

        /// <summary>One of <see cref="SiteOrderStatuses"/>. Checked on every save, so two requests can't both make the site.</summary>
        public string Status { get; set; }

        /// <summary>The hash of the token in the buyer's own link to this order</summary>
        public string TokenHash { get; set; }

        /// <summary>The hash of the invite code the buyer's link leads to. The site's first invite is made with it.</summary>
        public string InviteCodeHash { get; set; }

        /// <summary>Made with a live key. A sandbox order never makes a site once the platform runs on a live one.</summary>
        public bool IsLive { get; set; }

        /// <summary>What was charged once, as shown on the payment page. All there is to pay, for a bill paid once.</summary>
        public int SetupCents { get; set; }

        /// <summary>What is charged each month or year</summary>
        public int RecurringCents { get; set; }

        /// <summary>The provider's reference for the payment page</summary>
        public string? CheckoutId { get; set; }

        /// <summary>Until when the name is held without a payment</summary>
        public DateTimeOffset HoldEndsAt { get; set; }

        /// <summary>For a bill: until when its link can be used to pay</summary>
        public DateTimeOffset? OfferEndsAt { get; set; }

        /// <summary>How many payment pages have been made for it. Each needs a reference of its own at the provider.</summary>
        public int CheckoutCount { get; set; }

        public DateTimeOffset? TermsAcceptedAt { get; set; }

        public string? ProviderCustomerId { get; set; }

        public string? ProviderSubscriptionId { get; set; }

        /// <summary>The provider's reference for the payment, for a bill paid once. One that starts a subscription has that instead.</summary>
        public string? ProviderPaymentId { get; set; }

        public DateTimeOffset? PaidAt { get; set; }

        /// <summary>The site that was made; null until it is</summary>
        public string? TenantIdentifier { get; set; }

        /// <summary>The address the site answers on, when it was given one</summary>
        public string? Address { get; set; }

        public DateTimeOffset? ProvisionedAt { get; set; }

        /// <summary>When the owner was emailed their way in; null until that email is sent</summary>
        public DateTimeOffset? InviteEmailedAt { get; set; }

        /// <summary>When the owner was reminded that the site is waiting to be claimed, or found to have claimed it; null until then</summary>
        public DateTimeOffset? InviteRemindedAt { get; set; }

        /// <summary>When the platform's owner was told about it; null until then</summary>
        public DateTimeOffset? AlertedAt { get; set; }

        /// <summary>How many times making the site has been tried</summary>
        public int Attempts { get; set; }

        /// <summary>What went wrong last, in words for the platform's owner</summary>
        public string? Problem { get; set; }

        public DateTimeOffset? ClosedAt { get; set; }

        public class Configuration : AuditableEntityConfiguration<SiteOrder>
        {
            public override void Configure(EntityTypeBuilder<SiteOrder> builder)
            {
                base.Configure(builder);
                ConfigureColumns(builder);
            }

            public static void ConfigureColumns(EntityTypeBuilder<SiteOrder> builder)
            {
                builder.HasKey(k => k.SiteOrderId);
                builder.Property(e => e.Kind).IsRequired().HasMaxLength(16).HasDefaultValue(SiteOrderKinds.Signup);
                builder.Property(e => e.PlanKey).IsRequired().HasMaxLength(64);
                builder.Property(e => e.Interval).IsRequired().HasMaxLength(16);
                builder.Property(e => e.SiteName).IsRequired().HasMaxLength(256);
                builder.Property(e => e.Identifier).IsRequired().HasMaxLength(63);
                builder.Property(e => e.OwnerName).IsRequired().HasMaxLength(200);
                builder.Property(e => e.OwnerEmail).IsRequired().HasMaxLength(320);
                builder.Property(e => e.DomainNote).HasMaxLength(500);
                builder.Property(e => e.SampleSpecialty).HasMaxLength(32);
                builder.Property(e => e.City).HasMaxLength(40);
                builder.Property(e => e.TemplateKey).HasMaxLength(64);
                builder.Property(e => e.Status).IsRequired().HasMaxLength(32).IsConcurrencyToken();
                builder.Property(e => e.TokenHash).IsRequired().HasMaxLength(64);
                builder.Property(e => e.InviteCodeHash).IsRequired().HasMaxLength(64);
                builder.Property(e => e.CheckoutId).HasMaxLength(255);
                builder.Property(e => e.ProviderCustomerId).HasMaxLength(255);
                builder.Property(e => e.ProviderSubscriptionId).HasMaxLength(255);
                builder.Property(e => e.ProviderPaymentId).HasMaxLength(255);
                builder.Property(e => e.Description).HasMaxLength(200);
                builder.Property(e => e.TenantIdentifier).HasMaxLength(63);
                builder.Property(e => e.Address).HasMaxLength(253);
                builder.Property(e => e.Problem).HasMaxLength(1000);

                builder.HasIndex(e => e.TokenHash)
                    .IsUnique()
                    .HasDatabaseName("AK_SiteOrder_TokenHash");
                builder.HasIndex(e => new { e.Identifier, e.Status })
                    .HasDatabaseName("IX_SiteOrder_Identifier");
                builder.HasIndex(e => new { e.Status, e.HoldEndsAt })
                    .HasDatabaseName("IX_SiteOrder_Status");

                builder.ToTable("SiteOrder");
            }
        }
    }

    /// <summary>
    /// The key in the platform owner's private link to the sign-up page, while that page is not yet open to
    /// everyone. Only its hash is kept; the newest one is the only one that works.
    /// </summary>
    public class SignupPreviewKey : AuditableEntity
    {
        public int SignupPreviewKeyId { get; set; }

        public string KeyHash { get; set; }

        public class Configuration : AuditableEntityConfiguration<SignupPreviewKey>
        {
            public override void Configure(EntityTypeBuilder<SignupPreviewKey> builder)
            {
                base.Configure(builder);
                ConfigureColumns(builder);
            }

            public static void ConfigureColumns(EntityTypeBuilder<SignupPreviewKey> builder)
            {
                builder.HasKey(k => k.SignupPreviewKeyId);
                builder.Property(e => e.KeyHash).IsRequired().HasMaxLength(64);
                builder.ToTable("SignupPreviewKey");
            }
        }
    }
}
