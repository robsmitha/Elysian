using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Elysian.Domain.Data
{
    // Market data: public facts about a stock symbol, the same for everyone. These tables have no tenant and no
    // row-level security on purpose (a price belongs to no one), and they must never hold anything about a
    // person: no user, tenant, share count, cost or account. MarketDataCatalogTests holds them to that.
    // Read and written through PlatformContext; created by ElysianContext's migrations.

    /// <summary>
    /// A saved answer from the market data provider (Finnhub), trimmed to the fields the pages use. Kept after it
    /// goes stale: an old price is still the best fallback when the provider is down.
    /// </summary>
    public class MarketDataEntry
    {
        /// <summary>Which kind of answer: "quote", "market-status", ...</summary>
        public string Endpoint { get; set; }

        /// <summary>What it is about: a symbol, or "US" for the market as a whole</summary>
        public string Key { get; set; }

        public string Json { get; set; }
        public DateTimeOffset FetchedAt { get; set; }

        /// <summary>Until when the answer can be used without asking again (the rule differs while the market is open)</summary>
        public DateTimeOffset FreshUntil { get; set; }

        public class Configuration : IEntityTypeConfiguration<MarketDataEntry>
        {
            public void Configure(EntityTypeBuilder<MarketDataEntry> builder)
            {
                builder.HasKey(e => new { e.Endpoint, e.Key });
                builder.Property(e => e.Endpoint).HasMaxLength(40);
                builder.Property(e => e.Key).HasMaxLength(64);
                builder.Property(e => e.Json).IsRequired();
                builder.HasIndex(e => e.FetchedAt);
                builder.ToTable("MarketDataCache");
            }
        }
    }

    /// <summary>
    /// One closing price a day for a symbol. The free market data plan has no price history, so the pages' charts
    /// are drawn from these, saved one trading day at a time.
    /// </summary>
    public class MarketClose
    {
        public string Symbol { get; set; }

        /// <summary>The New York trading day the close belongs to</summary>
        public DateOnly TradingDate { get; set; }

        public decimal Close { get; set; }

        /// <summary>
        /// "quote": the day's own quote after the close. "previous-close": filled in the next day from that quote's
        /// previous close, for a day the job missed.
        /// </summary>
        public string Source { get; set; }

        public DateTimeOffset SavedAt { get; set; }

        public const string FromQuote = "quote";
        public const string FromPreviousClose = "previous-close";

        public class Configuration : IEntityTypeConfiguration<MarketClose>
        {
            public void Configure(EntityTypeBuilder<MarketClose> builder)
            {
                builder.HasKey(c => new { c.Symbol, c.TradingDate });
                builder.Property(c => c.Symbol).HasMaxLength(16);
                builder.Property(c => c.Close).HasColumnType("decimal(18,4)");
                builder.Property(c => c.Source).IsRequired().HasMaxLength(20);
                builder.ToTable("MarketClose");
            }
        }
    }

    /// <summary>
    /// A split the close job worked out for itself (split data is a paid feature): closes before
    /// <see cref="EffectiveDate"/> are divided by <see cref="Factor"/> when a chart is drawn, so a 4-for-1 split
    /// doesn't look like a 75% fall.
    /// </summary>
    public class MarketSplit
    {
        public string Symbol { get; set; }
        public DateOnly EffectiveDate { get; set; }

        /// <summary>Old price ÷ new price: 4 for a 4-for-1 split, 0.1 for a 1-for-10 reverse split</summary>
        public decimal Factor { get; set; }

        public DateTimeOffset DetectedAt { get; set; }

        public class Configuration : IEntityTypeConfiguration<MarketSplit>
        {
            public void Configure(EntityTypeBuilder<MarketSplit> builder)
            {
                builder.HasKey(s => new { s.Symbol, s.EffectiveDate });
                builder.Property(s => s.Symbol).HasMaxLength(16);
                builder.Property(s => s.Factor).HasColumnType("decimal(18,8)");
                builder.ToTable("MarketSplit");
            }
        }
    }

    /// <summary>
    /// Calls made to the market data provider, for the rate limit every instance of the host shares (the free
    /// plan allows 60 a minute for the whole platform). Rows older than two minutes are deleted as new ones come.
    /// </summary>
    public class MarketApiCall
    {
        public long MarketApiCallId { get; set; }
        public DateTimeOffset At { get; set; }
        public int Calls { get; set; }

        public class Configuration : IEntityTypeConfiguration<MarketApiCall>
        {
            public void Configure(EntityTypeBuilder<MarketApiCall> builder)
            {
                builder.HasKey(c => c.MarketApiCallId);
                builder.HasIndex(c => c.At);
                builder.ToTable("MarketApiCall");
            }
        }
    }
}
