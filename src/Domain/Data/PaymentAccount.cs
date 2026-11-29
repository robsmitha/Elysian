using Elysian.Domain.Seedwork;
using Finbuckle.MultiTenant;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Elysian.Domain.Data
{
    /// <summary>
    /// A tenant's own account with the payment provider (a Stripe connected account). Money a client pays goes
    /// straight to it; the platform never holds it. There is no secret here: the account's id is only useful
    /// together with the platform's own key.
    ///
    /// What the account can do is Stripe's to say. The flags below are the last answer Stripe gave
    /// (<see cref="LastCheckedAt"/>), kept so a page can be drawn without asking again.
    /// </summary>
    public class PaymentAccount : AuditableEntity
    {
        public int PaymentAccountId { get; set; }

        /// <summary>
        /// Set by the tenant filter on save. Declared so platform-level code can find an account's tenant.
        /// </summary>
        public string TenantId { get; set; }

        /// <summary>
        /// "acct_..."
        /// </summary>
        public string StripeAccountId { get; set; }

        /// <summary>
        /// False for an account made with a sandbox or test key. A tenant can have one of each; only the one
        /// that matches the key the platform is running with is ever used.
        /// </summary>
        public bool IsLive { get; set; }

        /// <summary>
        /// Stripe will take card payments for this account right now
        /// </summary>
        public bool CanTakePayments { get; set; }

        /// <summary>
        /// Stripe is waiting on something from the account's owner, due now or already overdue
        /// </summary>
        public bool NeedsInformation { get; set; }

        /// <summary>
        /// When the account could first take payments. Null until onboarding has been finished once; after
        /// that, an account that can't take payments has been restricted, not left unfinished.
        /// </summary>
        public DateTimeOffset? ReadyAt { get; set; }

        public DateTimeOffset? LastCheckedAt { get; set; }

        /// <summary>
        /// When the site stopped using the account. The account itself is the owner's and still exists at
        /// Stripe; connecting again picks it back up.
        /// </summary>
        public DateTimeOffset? DisconnectedAt { get; set; }

        public class Configuration : AuditableEntityConfiguration<PaymentAccount>
        {
            public override void Configure(EntityTypeBuilder<PaymentAccount> builder)
            {
                base.Configure(builder);
                ConfigureColumns(builder);

                builder.IsMultiTenant();
            }

            /// <summary>
            /// Shared with PlatformContext, which maps the same table without the tenant filter
            /// </summary>
            public static void ConfigureColumns(EntityTypeBuilder<PaymentAccount> builder)
            {
                builder.HasKey(k => k.PaymentAccountId);
                builder.Property(e => e.TenantId).IsRequired().HasMaxLength(64);

                builder.Property(e => e.StripeAccountId).IsRequired().HasMaxLength(64);

                // An event from Stripe arrives with an account id and nothing else
                builder.HasIndex(e => e.StripeAccountId)
                    .IsUnique()
                    .HasDatabaseName("AK_PaymentAccount_StripeAccount");

                // One account per tenant in each mode
                builder.HasIndex(["TenantId", nameof(IsLive)])
                    .IsUnique()
                    .HasDatabaseName("AK_PaymentAccount_Tenant")
                    .HasFilter($"[{nameof(IsDeleted)}] = 0");

                builder.ToTable("PaymentAccount");
            }
        }
    }
}
