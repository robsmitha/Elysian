using Finbuckle.MultiTenant;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Elysian.Domain.Data
{
    /// <summary>
    /// A stock or fund someone follows on the Investments page without owning it (robsmitha.com
    /// docs/investments-plan.md). Each person has their own list, at most <see cref="MaxPerPerson"/>.
    /// </summary>
    public class WatchListItem
    {
        public const int MaxPerPerson = 20;

        public int WatchListItemId { get; set; }

        /// <summary>The person's external (sign-in) id</summary>
        public string UserId { get; set; } = "";

        /// <summary>Upper case, as the market data provider knows it</summary>
        public string Symbol { get; set; } = "";

        /// <summary>The provider's name for it when it was added</summary>
        public string Name { get; set; } = "";

        /// <summary>"stock" or "fund": a fund has no earnings dates</summary>
        public string Kind { get; set; } = "stock";

        public DateTimeOffset AddedAt { get; set; }

        public class Configuration : IEntityTypeConfiguration<WatchListItem>
        {
            public void Configure(EntityTypeBuilder<WatchListItem> builder)
            {
                builder.HasKey(w => w.WatchListItemId);
                builder.Property(w => w.UserId).HasMaxLength(200).IsRequired();
                builder.Property(w => w.Symbol).HasMaxLength(16).IsRequired();
                builder.Property(w => w.Name).HasMaxLength(200).IsRequired();
                builder.Property(w => w.Kind).HasMaxLength(16).IsRequired();
                builder.ToTable("WatchListItem").IsMultiTenant();
                // TenantId first: one sign-in can belong to more than one site, each with its own list
                builder.HasIndex(["TenantId", nameof(UserId), nameof(Symbol)]).IsUnique().HasDatabaseName("AK_WatchListItem_Tenant_User_Symbol");
            }
        }
    }

    /// <summary>
    /// One person's Investments page settings. Made now so the news filter (phase 3) needs no new table.
    /// </summary>
    public class InvestmentSettings
    {
        public int InvestmentSettingsId { get; set; }
        public string UserId { get; set; } = "";

        /// <summary>Headline phrases to hide, as a JSON array of strings; null means the defaults</summary>
        public string? HiddenHeadlinePhrases { get; set; }

        /// <summary>Show hidden headlines anyway, marked as hidden</summary>
        public bool ShowHiddenHeadlines { get; set; }

        public DateTimeOffset UpdatedAt { get; set; }

        public class Configuration : IEntityTypeConfiguration<InvestmentSettings>
        {
            public void Configure(EntityTypeBuilder<InvestmentSettings> builder)
            {
                builder.HasKey(s => s.InvestmentSettingsId);
                builder.Property(s => s.UserId).HasMaxLength(200).IsRequired();
                builder.ToTable("InvestmentSettings").IsMultiTenant();
                builder.HasIndex(["TenantId", nameof(UserId)]).IsUnique().HasDatabaseName("AK_InvestmentSettings_Tenant_User");
            }
        }
    }
}
