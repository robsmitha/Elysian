using Finbuckle.MultiTenant;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Elysian.Domain.Data
{
    /// <summary>
    /// One position in an investment account (shares of a stock or fund, or cash) as of the last sync. Holdings are what
    /// the account holds now, not a history: each sync replaces an account's rows with what Plaid reports.
    /// </summary>
    public class InvestmentHolding
    {
        public int InvestmentHoldingId { get; set; }
        public int FinancialAccountId { get; set; }
        /// <summary>Plaid's id for the security, the same for every account that holds it</summary>
        public string PlaidSecurityId { get; set; }
        /// <summary>The ticker (VTI, AAPL); null for cash and some funds and bonds</summary>
        public string? TickerSymbol { get; set; }
        public string? Name { get; set; }
        /// <summary>Plaid's security type: equity, etf, mutual fund, cash, fixed income, derivative, cryptocurrency, other</summary>
        public string? SecurityType { get; set; }
        public bool IsCashEquivalent { get; set; }
        public decimal Quantity { get; set; }
        /// <summary>The brokerage's price per unit, usually the last close; not a live quote</summary>
        public decimal? InstitutionPrice { get; set; }
        public DateOnly? InstitutionPriceAsOf { get; set; }
        /// <summary>What the position is worth at <see cref="InstitutionPrice"/></summary>
        public decimal InstitutionValue { get; set; }
        /// <summary>What was paid for the whole position, when the brokerage reports it</summary>
        public decimal? CostBasis { get; set; }
        public string? IsoCurrencyCode { get; set; }
        public DateTimeOffset SyncedAt { get; set; }

        public FinancialAccount FinancialAccount { get; set; }

        public class Configuration : IEntityTypeConfiguration<InvestmentHolding>
        {
            public void Configure(EntityTypeBuilder<InvestmentHolding> builder)
            {
                builder.HasKey(h => h.InvestmentHoldingId);
                builder.Property(h => h.PlaidSecurityId).IsRequired().HasMaxLength(200);
                builder.Property(h => h.TickerSymbol).HasMaxLength(32);
                builder.Property(h => h.Name).HasMaxLength(300);
                builder.Property(h => h.SecurityType).HasMaxLength(40);
                // Fractional shares and crypto need more places than money does
                builder.Property(h => h.Quantity).HasColumnType("decimal(24,8)");
                builder.Property(h => h.InstitutionPrice).HasColumnType("decimal(24,8)");
                builder.Property(h => h.InstitutionValue).HasColumnType("decimal(18,2)");
                builder.Property(h => h.CostBasis).HasColumnType("decimal(18,2)");
                builder.Property(h => h.IsoCurrencyCode).HasMaxLength(10);

                builder.HasOne(h => h.FinancialAccount)
                    .WithMany(a => a.Holdings)
                    .HasForeignKey(h => h.FinancialAccountId)
                    .OnDelete(DeleteBehavior.Cascade);

                builder.HasIndex(h => h.FinancialAccountId);

                builder.ToTable("InvestmentHolding").IsMultiTenant();
            }
        }
    }
}
