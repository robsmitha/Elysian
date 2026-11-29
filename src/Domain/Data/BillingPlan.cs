using Elysian.Domain.Seedwork;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Elysian.Domain.Data
{
    /// <summary>
    /// What a plan costs: the amounts the platform's owner has set for one of the plans a site can be bought
    /// on. Platform-wide, with no tenant. What a plan is (its name, what it switches on) is in code
    /// (SitePlanCatalog); a plan with no row here costs what the catalogue says.
    /// </summary>
    public class BillingPlan : AuditableEntity
    {
        public int BillingPlanId { get; set; }

        /// <summary>The plan's key in the catalogue, e.g. "pro"</summary>
        public string PlanKey { get; set; }

        /// <summary>Charged once, with the first payment. Zero for no setup fee.</summary>
        public int SetupCents { get; set; }

        public int MonthlyCents { get; set; }

        public int YearlyCents { get; set; }

        /// <summary>The storage a site on this plan gets, in gigabytes; null for the platform's usual limit</summary>
        public int? StorageQuotaGb { get; set; }

        /// <summary>Whether a new site can be bought on this plan. Sites already on it are not affected.</summary>
        public bool IsOffered { get; set; } = true;

        public class Configuration : AuditableEntityConfiguration<BillingPlan>
        {
            public override void Configure(EntityTypeBuilder<BillingPlan> builder)
            {
                base.Configure(builder);
                ConfigureColumns(builder);
            }

            public static void ConfigureColumns(EntityTypeBuilder<BillingPlan> builder)
            {
                builder.HasKey(k => k.BillingPlanId);
                builder.Property(e => e.PlanKey).IsRequired().HasMaxLength(64);

                builder.HasIndex(e => e.PlanKey)
                    .IsUnique()
                    .HasDatabaseName("AK_BillingPlan_PlanKey")
                    .HasFilter($"[{nameof(IsDeleted)}] = 0");

                builder.ToTable("BillingPlan");
            }
        }
    }

    public static class BillingPriceKinds
    {
        /// <summary>Charged once, on the first invoice</summary>
        public const string Setup = "setup";
        public const string Monthly = "monthly";
        public const string Yearly = "yearly";

        public static readonly IReadOnlyList<string> All = [Setup, Monthly, Yearly];
    }

    /// <summary>
    /// A price made at the payment provider for one of a plan's amounts. A provider's price can't be edited,
    /// so a changed amount is a new row and the old one is retired: it stays here because the people already
    /// paying it go on paying it. Prices made with a sandbox key and with a live key are kept apart.
    /// </summary>
    public class BillingPrice : AuditableEntity
    {
        public int BillingPriceId { get; set; }

        public string PlanKey { get; set; }

        /// <summary>One of <see cref="BillingPriceKinds"/></summary>
        public string Kind { get; set; }

        public int AmountCents { get; set; }

        /// <summary>Made with a live key. A sandbox price is never used once the platform runs on a live one.</summary>
        public bool IsLive { get; set; }

        /// <summary>The provider's reference for the price, e.g. "price_..."</summary>
        public string ProviderPriceId { get; set; }

        /// <summary>When it stopped being the price new sign-ups pay; null while it is</summary>
        public DateTimeOffset? RetiredAt { get; set; }

        public class Configuration : AuditableEntityConfiguration<BillingPrice>
        {
            public override void Configure(EntityTypeBuilder<BillingPrice> builder)
            {
                base.Configure(builder);
                ConfigureColumns(builder);
            }

            public static void ConfigureColumns(EntityTypeBuilder<BillingPrice> builder)
            {
                builder.HasKey(k => k.BillingPriceId);
                builder.Property(e => e.PlanKey).IsRequired().HasMaxLength(64);
                builder.Property(e => e.Kind).IsRequired().HasMaxLength(16);
                builder.Property(e => e.ProviderPriceId).IsRequired().HasMaxLength(255);

                builder.HasIndex(e => e.ProviderPriceId)
                    .IsUnique()
                    .HasDatabaseName("AK_BillingPrice_ProviderPriceId")
                    .HasFilter($"[{nameof(IsDeleted)}] = 0");
                builder.HasIndex(e => new { e.PlanKey, e.Kind, e.IsLive })
                    .HasDatabaseName("IX_BillingPrice_Plan");

                builder.ToTable("BillingPrice");
            }
        }
    }
}
