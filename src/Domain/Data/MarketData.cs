using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Elysian.Domain.Data
{
    // Market data: public facts about a stock symbol, the same for everyone. These tables have no tenant and no
    // row-level security on purpose (a price belongs to no one), and they must never hold anything about a
    // person: no user, tenant, share count, cost or account. MarketDataCatalogTests holds them to that.
    // Read and written through PlatformContext; created by ElysianContext's migrations.

    /// <summary>
    /// A saved answer from a market data provider (Finnhub, FRED), trimmed to the fields the pages use. Kept after
    /// it goes stale: an old answer is still the best fallback when the provider is down.
    /// </summary>
    public class MarketDataEntry
    {
        /// <summary>Which kind of answer: "quote", "market-status", "fred-series", ...</summary>
        public string Endpoint { get; set; }

        /// <summary>What it is about: a symbol, a series, or "US" for the market as a whole</summary>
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
    /// One closing price a day for a symbol, as the market reported it that day (not adjusted for later splits).
    /// Two years are filled in from Massive's daily bars, and the evening close job adds each new day from
    /// Finnhub's quote, which Massive's bar replaces that night.
    /// </summary>
    public class MarketClose
    {
        public string Symbol { get; set; }

        /// <summary>The New York trading day the close belongs to</summary>
        public DateOnly TradingDate { get; set; }

        public decimal Close { get; set; }

        /// <summary>
        /// "quote": Finnhub's quote just after the close. "previous-close": filled in the next day from that quote's
        /// previous close, for a day the close job missed. "massive": Massive's daily bar, the official close, which
        /// wins over both.
        /// </summary>
        public string Source { get; set; }

        public DateTimeOffset SavedAt { get; set; }

        public const string FromQuote = "quote";
        public const string FromPreviousClose = "previous-close";
        public const string FromMassive = "massive";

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
    /// A whole day of trading in a symbol from Massive's end-of-day file: open, high, low, close and volume, as the
    /// market reported them that day (not adjusted for later splits, like <see cref="MarketClose"/>). Written beside
    /// the day's MarketClose by the history job, and only from a bar whose four prices and volume are all there and
    /// agree, so what reads this table never meets half a bar. Finnhub's evening close has no open, high, low or
    /// volume and never makes a row here.
    /// </summary>
    public class MarketBar
    {
        public string Symbol { get; set; }

        /// <summary>The New York trading day</summary>
        public DateOnly TradingDate { get; set; }

        public decimal Open { get; set; }
        public decimal High { get; set; }
        public decimal Low { get; set; }
        public decimal Close { get; set; }

        /// <summary>Shares traded, rounded to whole shares</summary>
        public long Volume { get; set; }

        /// <summary>The volume-weighted average price, when Massive sent one</summary>
        public decimal? Vwap { get; set; }

        /// <summary>How many trades, when Massive sent it</summary>
        public int? Trades { get; set; }

        public DateTimeOffset SavedAt { get; set; }

        public class Configuration : IEntityTypeConfiguration<MarketBar>
        {
            public void Configure(EntityTypeBuilder<MarketBar> builder)
            {
                builder.HasKey(b => new { b.Symbol, b.TradingDate });
                builder.Property(b => b.Symbol).HasMaxLength(16);
                builder.Property(b => b.Open).HasColumnType("decimal(18,4)");
                builder.Property(b => b.High).HasColumnType("decimal(18,4)");
                builder.Property(b => b.Low).HasColumnType("decimal(18,4)");
                builder.Property(b => b.Close).HasColumnType("decimal(18,4)");
                builder.Property(b => b.Vwap).HasColumnType("decimal(18,4)");
                builder.ToTable("MarketBar");
            }
        }
    }

    /// <summary>
    /// How many symbols closed up, down and unchanged on a day against the trading day before, and the shares traded
    /// in each group: worked out from two nights' whole-market files. It counts every symbol in Massive's file that
    /// traded on both days (funds and other listed things as well as companies), and a symbol that split that day
    /// counts as a fall or a rise it didn't have, so it is a rough measure, labelled as one.
    /// </summary>
    public class MarketBreadthDay
    {
        public DateOnly TradingDate { get; set; }

        /// <summary>The trading day it was compared with</summary>
        public DateOnly ComparedWith { get; set; }

        public int Advancers { get; set; }
        public int Decliners { get; set; }
        public int Unchanged { get; set; }
        public long AdvancingVolume { get; set; }
        public long DecliningVolume { get; set; }
        public long UnchangedVolume { get; set; }

        public DateTimeOffset SavedAt { get; set; }

        public class Configuration : IEntityTypeConfiguration<MarketBreadthDay>
        {
            public void Configure(EntityTypeBuilder<MarketBreadthDay> builder)
            {
                builder.HasKey(d => d.TradingDate);
                builder.Property(d => d.TradingDate).ValueGeneratedNever();
                builder.ToTable("MarketBreadthDay");
            }
        }
    }

    /// <summary>
    /// A split: closes before <see cref="EffectiveDate"/> are divided by <see cref="Factor"/> when a chart is drawn,
    /// so a 4-for-1 split doesn't look like a 75% fall. Massive's records are the facts; the close job's guess
    /// covers the evening of a split until Massive's record replaces it.
    /// </summary>
    public class MarketSplit
    {
        public string Symbol { get; set; }
        public DateOnly EffectiveDate { get; set; }

        /// <summary>Old price ÷ new price: 4 for a 4-for-1 split, 0.1 for a 1-for-10 reverse split</summary>
        public decimal Factor { get; set; }

        public DateTimeOffset DetectedAt { get; set; }

        /// <summary>"inferred": worked out by the close job from Finnhub's previous close. "massive": Massive's record.</summary>
        public string Source { get; set; } = Inferred;

        public const string Inferred = "inferred";
        public const string FromMassive = "massive";

        public class Configuration : IEntityTypeConfiguration<MarketSplit>
        {
            public void Configure(EntityTypeBuilder<MarketSplit> builder)
            {
                builder.HasKey(s => new { s.Symbol, s.EffectiveDate });
                builder.Property(s => s.Symbol).HasMaxLength(16);
                builder.Property(s => s.Factor).HasColumnType("decimal(18,8)");
                builder.Property(s => s.Source).IsRequired().HasMaxLength(20).HasDefaultValue(Inferred);
                builder.ToTable("MarketSplit");
            }
        }
    }

    /// <summary>
    /// A cash dividend (or a special one) from Massive's records: when it went ex-dividend, when it was paid and
    /// how much a share. Declared future ones are kept too, for "Next: ex-dividend Feb 9".
    /// </summary>
    public class MarketDividend
    {
        /// <summary>Massive's own id for the record, so asking again updates it rather than adding a second</summary>
        public string Id { get; set; }

        public string Symbol { get; set; }
        public DateOnly ExDividendDate { get; set; }
        public DateOnly? PayDate { get; set; }
        public DateOnly? RecordDate { get; set; }
        public DateOnly? DeclarationDate { get; set; }

        /// <summary>A share, in <see cref="Currency"/></summary>
        public decimal CashAmount { get; set; }

        public string Currency { get; set; } = "USD";

        /// <summary>Times a year: 1, 2, 4 or 12; 0 when it isn't regular</summary>
        public int Frequency { get; set; }

        /// <summary>Massive's distribution_type: "recurring", "special", "supplemental", ...</summary>
        public string DistributionType { get; set; }

        public DateTimeOffset SavedAt { get; set; }

        public const string Special = "special";

        public class Configuration : IEntityTypeConfiguration<MarketDividend>
        {
            public void Configure(EntityTypeBuilder<MarketDividend> builder)
            {
                builder.HasKey(d => d.Id);
                builder.Property(d => d.Id).HasMaxLength(64);
                builder.Property(d => d.Symbol).IsRequired().HasMaxLength(16);
                builder.Property(d => d.CashAmount).HasColumnType("decimal(18,6)");
                builder.Property(d => d.Currency).IsRequired().HasMaxLength(3);
                builder.Property(d => d.DistributionType).IsRequired().HasMaxLength(20);
                builder.HasIndex(d => new { d.Symbol, d.ExDividendDate });
                builder.ToTable("MarketDividend");
            }
        }
    }

    /// <summary>
    /// A symbol the history job keeps two years of closes for: every holding that can be priced live, every
    /// watch list's and SPY, across tenants. Forgotten 90 days after no one holds or watches it; its closes stay.
    /// </summary>
    public class MarketHistorySymbol
    {
        public string Symbol { get; set; }

        /// <summary>waiting (for its two years), done, not-found (Massive has no bars: a mutual fund), failed</summary>
        public string State { get; set; } = Waiting;

        /// <summary>When a tenant last held or watched it, refreshed once a day; the backfill goes in this order after SPY</summary>
        public DateTimeOffset NeededAt { get; set; }

        /// <summary>The first day asked for when its two years were filled in</summary>
        public DateOnly? BackfilledFrom { get; set; }
        public DateTimeOffset? BackfilledAt { get; set; }

        /// <summary>
        /// The first day asked for when its full bars (open, high, low, volume) were filled in. Empty for a symbol
        /// whose two years were saved as closes only, before bars were kept: the job fills those in, a few a run.
        /// </summary>
        public DateOnly? BarsFilledFrom { get; set; }
        public DateTimeOffset? BarsFilledAt { get; set; }

        /// <summary>Failed tries in a row, for the wait before the next</summary>
        public int Attempts { get; set; }

        /// <summary>Not asked for again before this (after a failure, or 30 days after Massive had nothing)</summary>
        public DateTimeOffset? NextTryAt { get; set; }

        public const string Waiting = "waiting";
        public const string Done = "done";
        public const string NotFound = "not-found";
        public const string Failed = "failed";

        public class Configuration : IEntityTypeConfiguration<MarketHistorySymbol>
        {
            public void Configure(EntityTypeBuilder<MarketHistorySymbol> builder)
            {
                builder.HasKey(s => s.Symbol);
                builder.Property(s => s.Symbol).HasMaxLength(16);
                builder.Property(s => s.State).IsRequired().HasMaxLength(20);
                builder.ToTable("MarketHistorySymbol");
            }
        }
    }

    /// <summary>
    /// A trading day whose grouped bars (every US stock's close that day) were fetched from Massive, so it isn't
    /// asked for again. A holiday is recorded with no bars.
    /// </summary>
    public class MarketHistoryDay
    {
        public DateOnly TradingDate { get; set; }

        /// <summary>Closes saved from it, for tracked symbols</summary>
        public int Bars { get; set; }

        /// <summary>The whole-market file for the day was kept (see IMarketDayStore)</summary>
        public bool Kept { get; set; }

        public DateTimeOffset FetchedAt { get; set; }

        public class Configuration : IEntityTypeConfiguration<MarketHistoryDay>
        {
            public void Configure(EntityTypeBuilder<MarketHistoryDay> builder)
            {
                builder.HasKey(d => d.TradingDate);
                builder.Property(d => d.TradingDate).ValueGeneratedNever();
                builder.ToTable("MarketHistoryDay");
            }
        }
    }

    /// <summary>
    /// Calls made to a market data provider, for the rate limits every instance of the host shares: each provider
    /// has its own count (Finnhub allows 60 a minute, Massive 5, FRED 120). Rows older than two minutes are deleted
    /// as new ones come.
    /// </summary>
    public class MarketApiCall
    {
        public long MarketApiCallId { get; set; }

        /// <summary>finnhub, massive or fred. Rows from before providers were counted apart are Finnhub's.</summary>
        public string Provider { get; set; } = "finnhub";

        public DateTimeOffset At { get; set; }
        public int Calls { get; set; }

        public class Configuration : IEntityTypeConfiguration<MarketApiCall>
        {
            public void Configure(EntityTypeBuilder<MarketApiCall> builder)
            {
                builder.HasKey(c => c.MarketApiCallId);
                builder.Property(c => c.Provider).IsRequired().HasMaxLength(20).HasDefaultValue("finnhub");
                builder.HasIndex(c => c.At);
                builder.HasIndex(c => new { c.Provider, c.At });
                builder.ToTable("MarketApiCall");
            }
        }
    }
}
