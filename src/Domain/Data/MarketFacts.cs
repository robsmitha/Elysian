using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Elysian.Domain.Data
{
    // Facts about a stock that a provider replaces and never gives again (robsmitha.com docs/market-daily-plan.md,
    // Release 1): what was expected before a report, when results came out, and how many shares were sold short. Shared
    // market data like the tables in MarketData.cs: no tenant, and nothing about a person. Every row says when it was
    // first seen, so a past day can be judged by what was known on it.

    /// <summary>
    /// What Finnhub's calendar said about a coming report on the day it was seen. A row is added only when the date, the
    /// time of day or an estimate changed, so the newest row is what is expected now and the older ones are how it moved.
    /// </summary>
    public class MarketEarningsEstimate
    {
        public string Symbol { get; set; }

        /// <summary>The day the report was expected on</summary>
        public DateOnly ReportDate { get; set; }

        /// <summary>The New York date this was seen</summary>
        public DateOnly SeenOn { get; set; }

        /// <summary>"before-open", "after-close", or null when not given</summary>
        public string? Hour { get; set; }

        public decimal? EpsEstimate { get; set; }

        /// <summary>Dollars</summary>
        public decimal? RevenueEstimate { get; set; }

        /// <summary>Tells two rows seen on one day apart: a date that moved twice in a day</summary>
        public DateTimeOffset SavedAt { get; set; }

        public class Configuration : IEntityTypeConfiguration<MarketEarningsEstimate>
        {
            public void Configure(EntityTypeBuilder<MarketEarningsEstimate> builder)
            {
                builder.HasKey(e => new { e.Symbol, e.ReportDate, e.SeenOn });
                builder.Property(e => e.Symbol).HasMaxLength(16);
                builder.Property(e => e.Hour).HasMaxLength(16);
                builder.Property(e => e.EpsEstimate).HasColumnType("decimal(18,4)");
                builder.Property(e => e.RevenueEstimate).HasColumnType("decimal(20,2)");
                builder.ToTable("MarketEarningsEstimate");
            }
        }
    }

    /// <summary>
    /// A company's results on the day they came out: the day and time from the 8-K the SEC accepted (item 2.02), and what
    /// was earned against what was expected from Finnhub. One of the two can be missing.
    /// </summary>
    public class MarketEarningsResult
    {
        public string Symbol { get; set; }

        /// <summary>The New York date the results came out</summary>
        public DateOnly ReportedOn { get; set; }

        /// <summary>"before-open", "during", "after-close", or null when it isn't known</summary>
        public string? When { get; set; }

        /// <summary>When EDGAR accepted the 8-K; null for one known only from Finnhub</summary>
        public DateTimeOffset? AcceptedAt { get; set; }

        /// <summary>The 8-K's accession number, digits only</summary>
        public string? Accession { get; set; }

        public decimal? EpsActual { get; set; }
        public decimal? EpsEstimate { get; set; }
        public decimal? RevenueActual { get; set; }
        public decimal? RevenueEstimate { get; set; }

        /// <summary>The New York date this row was first saved: long after <see cref="ReportedOn"/> for one filled in later</summary>
        public DateOnly FirstSeenOn { get; set; }

        public DateTimeOffset SavedAt { get; set; }

        public class Configuration : IEntityTypeConfiguration<MarketEarningsResult>
        {
            public void Configure(EntityTypeBuilder<MarketEarningsResult> builder)
            {
                builder.HasKey(r => new { r.Symbol, r.ReportedOn });
                builder.Property(r => r.Symbol).HasMaxLength(16);
                builder.Property(r => r.When).HasMaxLength(16);
                builder.Property(r => r.Accession).HasMaxLength(20);
                builder.Property(r => r.EpsActual).HasColumnType("decimal(18,4)");
                builder.Property(r => r.EpsEstimate).HasColumnType("decimal(18,4)");
                builder.Property(r => r.RevenueActual).HasColumnType("decimal(20,2)");
                builder.Property(r => r.RevenueEstimate).HasColumnType("decimal(20,2)");
                builder.ToTable("MarketEarningsResult");
            }
        }
    }

    /// <summary>
    /// Shares of a stock sold short and not yet bought back, as brokers reported them on one settlement date (twice a
    /// month). It is published about two weeks after that date: see ShortInterestRules.KnownOn.
    /// </summary>
    public class MarketShortInterest
    {
        public string Symbol { get; set; }
        public DateOnly SettlementDate { get; set; }

        /// <summary>Not adjusted for later splits</summary>
        public long SharesShort { get; set; }

        /// <summary>Shares traded on an average day of the period</summary>
        public long? AverageVolume { get; set; }

        /// <summary>Shares short divided by the average day's volume, as the source gives it</summary>
        public decimal? DaysToCover { get; set; }

        /// <summary>The New York date it was first saved</summary>
        public DateOnly FirstSeenOn { get; set; }

        /// <summary>Saved well after it was published, by the job's first two years</summary>
        public bool Backfilled { get; set; }

        public class Configuration : IEntityTypeConfiguration<MarketShortInterest>
        {
            public void Configure(EntityTypeBuilder<MarketShortInterest> builder)
            {
                builder.HasKey(s => new { s.Symbol, s.SettlementDate });
                builder.Property(s => s.Symbol).HasMaxLength(16);
                builder.Property(s => s.DaysToCover).HasColumnType("decimal(9,2)");
                builder.ToTable("MarketShortInterest");
            }
        }
    }
}
