using Finbuckle.MultiTenant;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Elysian.Domain.Data
{
    // Market scanners (robsmitha.com docs/market-scanners-plan.md). Everything here is one person's, within a
    // tenant: their scanners, the signals those found and how each turned out. Strict row-level security on every
    // table; a person sees and changes only their own, and someone else's is "not found".

    /// <summary>
    /// A scanner a person has: a ready-made one they turned on, or (later) one of their own. Its rule lives in its
    /// versions, so turning it off, renaming or archiving it never touches what it found.
    /// </summary>
    public class Scanner
    {
        public const int MaxPerPerson = 40;

        public int ScannerId { get; set; }

        /// <summary>The person's external (sign-in) id</summary>
        public string UserId { get; set; } = "";

        /// <summary>A ready-made scanner's key; null for one of the person's own</summary>
        public string? Key { get; set; }

        public string Name { get; set; } = "";

        /// <summary>Checked each night while on</summary>
        public bool IsOn { get; set; }

        /// <summary>
        /// Which stocks it runs over, with commas between: "holdings", "watch", "sectors" (the 11 sector funds), and
        /// "list-12" for one of the person's own lists
        /// </summary>
        public string Lists { get; set; } = AllLists;

        /// <summary>Its page and signals stay; it is no longer offered or run</summary>
        public DateTimeOffset? ArchivedAt { get; set; }

        /// <summary>When it was last turned on: nights before that are never scanned as if they had been live</summary>
        public DateTimeOffset? TurnedOnAt { get; set; }

        public DateTimeOffset CreatedAt { get; set; }
        public DateTimeOffset UpdatedAt { get; set; }

        public const string Holdings = "holdings";
        public const string Watch = "watch";
        public const string Sectors = "sectors";
        public const string ListPrefix = "list-";
        public const string AllLists = "holdings,watch";

        public static string ListKey(int scanListId) => ListPrefix + scanListId.ToString(System.Globalization.CultureInfo.InvariantCulture);

        public class Configuration : IEntityTypeConfiguration<Scanner>
        {
            public void Configure(EntityTypeBuilder<Scanner> builder)
            {
                builder.HasKey(s => s.ScannerId);
                builder.Property(s => s.UserId).HasMaxLength(200).IsRequired();
                builder.Property(s => s.Key).HasMaxLength(40);
                builder.Property(s => s.Name).HasMaxLength(80).IsRequired();
                builder.Property(s => s.Lists).HasMaxLength(200).IsRequired();
                builder.ToTable("Scanner").IsMultiTenant();
                builder.HasIndex(["TenantId", nameof(UserId), nameof(Key)]).IsUnique().HasFilter("[Key] IS NOT NULL").HasDatabaseName("AK_Scanner_Tenant_User_Key");
            }
        }
    }

    /// <summary>
    /// A scanner's rule as it was at one time. Written once and never changed: an edit to a rule writes the next
    /// version, and every signal keeps the version that found it.
    /// </summary>
    public class ScannerVersion
    {
        public int ScannerVersionId { get; set; }
        public string UserId { get; set; } = "";
        public int ScannerId { get; set; }

        /// <summary>1, 2, 3... within the scanner</summary>
        public int Version { get; set; }

        /// <summary>The rule (Features/Scanners/Engine/ScanRule.cs), keys in order and no spacing</summary>
        public string RuleJson { get; set; } = "";

        /// <summary>SHA-256 of <see cref="RuleJson"/>: two versions with the same hash are the same rule</summary>
        public string RuleHash { get; set; } = "";

        /// <summary>The number of the indicator maths it was made under</summary>
        public int Engine { get; set; }

        public string Timeframe { get; set; } = "day";
        public string Direction { get; set; } = "up";
        public DateTimeOffset CreatedAt { get; set; }

        public class Configuration : IEntityTypeConfiguration<ScannerVersion>
        {
            public void Configure(EntityTypeBuilder<ScannerVersion> builder)
            {
                builder.HasKey(v => v.ScannerVersionId);
                builder.Property(v => v.UserId).HasMaxLength(200).IsRequired();
                builder.Property(v => v.RuleJson).IsRequired();
                builder.Property(v => v.RuleHash).HasMaxLength(64).IsRequired();
                builder.Property(v => v.Timeframe).HasMaxLength(8).IsRequired();
                builder.Property(v => v.Direction).HasMaxLength(8).IsRequired();
                builder.HasOne<Scanner>().WithMany().HasForeignKey(v => v.ScannerId).OnDelete(DeleteBehavior.Restrict);
                builder.ToTable("ScannerVersion").IsMultiTenant();
                builder.HasIndex(["TenantId", nameof(ScannerId), nameof(Version)]).IsUnique().HasDatabaseName("AK_ScannerVersion_Tenant_Scanner_Version");
            }
        }
    }

    /// <summary>
    /// One night's scan for one person: the guard against scanning a day twice, and the counts the overview shows.
    /// Counts only; what was found is in the signals.
    /// </summary>
    public class ScanRun
    {
        public int ScanRunId { get; set; }
        public string UserId { get; set; } = "";

        /// <summary>The trading day whose closed bars were scanned</summary>
        public DateOnly TradingDate { get; set; }

        public string Timeframe { get; set; } = "day";
        public DateTimeOffset StartedAt { get; set; }

        /// <summary>Empty while it runs. A run that never finished is taken again after 15 minutes.</summary>
        public DateTimeOffset? FinishedAt { get; set; }

        /// <summary>Scanned after the night it belongs to: nobody could have acted on what it found</summary>
        public bool Late { get; set; }

        public int Scanners { get; set; }
        public int Stocks { get; set; }

        /// <summary>Stock and scanner pairs judged</summary>
        public int Checked { get; set; }

        /// <summary>Pairs that couldn't be judged (too little history, too thin, no bar that day, something unread)</summary>
        public int Skipped { get; set; }

        public int NewSignals { get; set; }
        public int Closed { get; set; }
        public int StillOpen { get; set; }
        public int Milliseconds { get; set; }

        /// <summary>Why pairs were skipped, as counts by reason: no symbol in it</summary>
        public string? SkippedJson { get; set; }

        /// <summary>The market's state that night, worked out by code: SPY against its 200-day, and so on</summary>
        public string? RegimeJson { get; set; }

        public class Configuration : IEntityTypeConfiguration<ScanRun>
        {
            public void Configure(EntityTypeBuilder<ScanRun> builder)
            {
                builder.HasKey(r => r.ScanRunId);
                builder.Property(r => r.UserId).HasMaxLength(200).IsRequired();
                builder.Property(r => r.Timeframe).HasMaxLength(8).IsRequired();
                builder.ToTable("ScanRun").IsMultiTenant();
                builder.HasIndex(["TenantId", nameof(UserId), nameof(TradingDate), nameof(Timeframe)]).IsUnique().HasDatabaseName("AK_ScanRun_Tenant_User_Day_Timeframe");
            }
        }
    }

    /// <summary>
    /// A signal: a scanner's rule held on a stock at the close of a bar. Written once, when it fires, with its levels,
    /// before any outcome exists. Nothing changes a signal afterwards, and nothing deletes one: how it turned out is
    /// kept beside it in <see cref="SignalOutcome"/>.
    /// </summary>
    public class Signal
    {
        public int SignalId { get; set; }
        public string UserId { get; set; } = "";
        public int ScannerId { get; set; }
        public int ScannerVersionId { get; set; }

        /// <summary>"live": found the night its bar closed (or late, see <see cref="FoundLate"/>). "backtest": found by running over old bars; never mixed into a live rate.</summary>
        public string Source { get; set; } = Live;

        /// <summary>Found by a scan that ran after its night: counted in its own column</summary>
        public bool FoundLate { get; set; }

        public string Symbol { get; set; } = "";
        public string Timeframe { get; set; } = "day";

        /// <summary>The trading day of the bar it fired on</summary>
        public DateOnly FiredOn { get; set; }

        /// <summary>"up" or "down": from the scanner's rule</summary>
        public string Direction { get; set; } = "up";

        // Prices are those of the firing day (not adjusted for any later split)
        public decimal CloseAtFire { get; set; }
        public decimal Atr { get; set; }

        /// <summary>next_open, above_high or below_low</summary>
        public string TriggerKind { get; set; } = "";

        /// <summary>The price that must trade for the signal to count; empty for next_open</summary>
        public decimal? TriggerLevel { get; set; }

        /// <summary>For how many market days the trigger stands</summary>
        public int ValidBars { get; set; }

        public decimal InvalidationLevel { get; set; }
        public decimal TargetLevel { get; set; }
        public int HorizonBars { get; set; }

        /// <summary>The number of the indicator maths that found it</summary>
        public int Engine { get; set; }

        /// <summary>The conditions that held with their figures, how each level was worked out, the expected move, the market's state and the setup's record that day</summary>
        public string DetailJson { get; set; } = "";

        /// <summary>A fingerprint of every field above, so a later change would show</summary>
        public string RecordHash { get; set; } = "";

        public DateTimeOffset CreatedAt { get; set; }

        public const string Live = "live";
        public const string Backtest = "backtest";

        public class Configuration : IEntityTypeConfiguration<Signal>
        {
            public void Configure(EntityTypeBuilder<Signal> builder)
            {
                builder.HasKey(s => s.SignalId);
                builder.Property(s => s.UserId).HasMaxLength(200).IsRequired();
                builder.Property(s => s.Source).HasMaxLength(10).IsRequired();
                builder.Property(s => s.Symbol).HasMaxLength(16).IsRequired();
                builder.Property(s => s.Timeframe).HasMaxLength(8).IsRequired();
                builder.Property(s => s.Direction).HasMaxLength(8).IsRequired();
                builder.Property(s => s.TriggerKind).HasMaxLength(20).IsRequired();
                foreach (var price in new[] { nameof(CloseAtFire), nameof(Atr), nameof(TriggerLevel), nameof(InvalidationLevel), nameof(TargetLevel) })
                {
                    builder.Property(price).HasColumnType("decimal(18,4)");
                }
                builder.Property(s => s.DetailJson).IsRequired();
                builder.Property(s => s.RecordHash).HasMaxLength(64).IsRequired();
                builder.HasOne<Scanner>().WithMany().HasForeignKey(s => s.ScannerId).OnDelete(DeleteBehavior.Restrict);
                builder.HasOne<ScannerVersion>().WithMany().HasForeignKey(s => s.ScannerVersionId).OnDelete(DeleteBehavior.Restrict);
                builder.ToTable("Signal").IsMultiTenant();
                // The same rule can't fire twice on one stock's bar: running a night again adds nothing
                builder.HasIndex(["TenantId", nameof(ScannerVersionId), nameof(Symbol), nameof(FiredOn), nameof(Timeframe), nameof(Source)]).IsUnique()
                    .HasDatabaseName("AK_Signal_Tenant_Version_Symbol_Day");
                builder.HasIndex(["TenantId", nameof(UserId), nameof(FiredOn)]).HasDatabaseName("IX_Signal_Tenant_User_FiredOn");
            }
        }
    }

    /// <summary>
    /// How a signal turned out (Features/Scanners/Engine/SignalTracker.cs). It changes while the signal is open. Once
    /// there is an exit, nothing about the exit changes; the close at the end of the horizon is added once, and then
    /// the row is complete.
    /// </summary>
    public class SignalOutcome
    {
        public int SignalOutcomeId { get; set; }

        /// <summary>The signal this is the outcome of: one each</summary>
        public int SignalId { get; set; }
        public Signal Signal { get; set; } = null!;
        public string UserId { get; set; } = "";

        /// <summary>waiting, open, unsettled or closed</summary>
        public string State { get; set; } = "waiting";

        /// <summary>never_triggered, hit_target, invalidated, expired or no_data; empty until closed</summary>
        public string? Outcome { get; set; }

        public DateOnly? EntryDate { get; set; }
        public decimal? EntryPrice { get; set; }
        public bool EnteredAtOpen { get; set; }
        public DateOnly? ExitDate { get; set; }
        public decimal? ExitPrice { get; set; }
        public int BarsHeld { get; set; }
        public decimal? ResultPercent { get; set; }
        public decimal? ResultR { get; set; }
        public decimal? HighSince { get; set; }
        public decimal? LowSince { get; set; }
        public decimal? LastClose { get; set; }
        public DateOnly LastDay { get; set; }
        public int MissingDays { get; set; }
        public DateOnly? UnsettledOn { get; set; }
        public string? Note { get; set; }
        public decimal? HorizonClose { get; set; }
        public bool Complete { get; set; }

        /// <summary>SPY's change from the close before the entry day to the close of the exit day</summary>
        public decimal? SpyChangePercent { get; set; }

        /// <summary>Cash dividends that went ex from the day after the entry to the exit, a share</summary>
        public decimal? DividendPerShare { get; set; }
        public decimal? ResultWithDividendPercent { get; set; }

        public DateTimeOffset UpdatedAt { get; set; }
        public DateTimeOffset? ClosedAt { get; set; }

        public class Configuration : IEntityTypeConfiguration<SignalOutcome>
        {
            public void Configure(EntityTypeBuilder<SignalOutcome> builder)
            {
                builder.HasKey(o => o.SignalOutcomeId);
                builder.Property(o => o.UserId).HasMaxLength(200).IsRequired();
                builder.Property(o => o.State).HasMaxLength(12).IsRequired();
                builder.Property(o => o.Outcome).HasMaxLength(20);
                builder.Property(o => o.Note).HasMaxLength(200);
                foreach (var price in new[] { nameof(EntryPrice), nameof(ExitPrice), nameof(HighSince), nameof(LowSince), nameof(LastClose), nameof(HorizonClose) })
                {
                    builder.Property(price).HasColumnType("decimal(18,4)");
                }
                foreach (var percent in new[] { nameof(ResultPercent), nameof(ResultR), nameof(SpyChangePercent), nameof(ResultWithDividendPercent) })
                {
                    builder.Property(percent).HasColumnType("decimal(9,2)");
                }
                builder.Property(o => o.DividendPerShare).HasColumnType("decimal(18,6)");
                builder.HasOne(o => o.Signal).WithOne().HasForeignKey<SignalOutcome>(o => o.SignalId).OnDelete(DeleteBehavior.Restrict);
                builder.ToTable("SignalOutcome").IsMultiTenant();
                builder.HasIndex(["TenantId", nameof(UserId), nameof(Complete)]).HasDatabaseName("IX_SignalOutcome_Tenant_User_Complete");
            }
        }
    }

    /// <summary>
    /// One replay of a scanner's rule over the saved bars of a person's stocks (Features/Scanners/Backtests.cs): what
    /// was tested, on how many stocks and days, and what the same levels did when started on any day. The signals it
    /// found are <see cref="Signal"/> rows with the source "backtest", never counted with the live ones.
    /// </summary>
    public class BacktestRun
    {
        public const string Queued = "queued";
        public const string Running = "running";
        public const string Done = "done";
        public const string Failed = "failed";

        public int BacktestRunId { get; set; }
        public string UserId { get; set; } = "";
        public int ScannerId { get; set; }
        public int ScannerVersionId { get; set; }

        /// <summary>queued, running, done or failed</summary>
        public string State { get; set; } = Queued;

        public DateTimeOffset QueuedAt { get; set; }
        public DateTimeOffset? StartedAt { get; set; }
        public DateTimeOffset? FinishedAt { get; set; }

        /// <summary>The first and last trading days the rule was judged on</summary>
        public DateOnly? FromDay { get; set; }
        public DateOnly? ThroughDay { get; set; }

        public int Stocks { get; set; }

        /// <summary>Stock-days the rule was judged on</summary>
        public int StockDays { get; set; }

        /// <summary>Signals the rule fired in that history, and how many of them were written by this run</summary>
        public int Signals { get; set; }
        public int Added { get; set; }

        /// <summary>
        /// The same trigger, invalidation, target and time started on every one of those stock-days, whether or not
        /// the rule matched: what the levels alone do
        /// </summary>
        public int BaseDays { get; set; }
        public int BaseHits { get; set; }
        public int BaseInvalidated { get; set; }
        public int BaseExpired { get; set; }
        public int BaseNeverTriggered { get; set; }

        public int Engine { get; set; }
        public int Milliseconds { get; set; }

        /// <summary>Why stocks or days couldn't be judged, as counts by reason: no symbol in it</summary>
        public string? SkippedJson { get; set; }

        /// <summary>
        /// Its matches split by short interest and company quality as they stood on each match's day, as counts: no symbol in it.
        /// Null for a run from before this was worked out, and for a rule about falling prices, which those facts say nothing of.
        /// </summary>
        public string? FactsJson { get; set; }

        /// <summary>For a failed run: the kind of error, never its message</summary>
        public string? Error { get; set; }

        public class Configuration : IEntityTypeConfiguration<BacktestRun>
        {
            public void Configure(EntityTypeBuilder<BacktestRun> builder)
            {
                builder.HasKey(r => r.BacktestRunId);
                builder.Property(r => r.UserId).HasMaxLength(200).IsRequired();
                builder.Property(r => r.State).HasMaxLength(12).IsRequired();
                builder.Property(r => r.Error).HasMaxLength(100);
                builder.ToTable("BacktestRun").IsMultiTenant();
                builder.HasIndex(["TenantId", nameof(UserId), nameof(ScannerVersionId), nameof(QueuedAt)]).HasDatabaseName("IX_BacktestRun_Tenant_User_Version");
                builder.HasIndex(["TenantId", nameof(State)]).HasDatabaseName("IX_BacktestRun_Tenant_State");
            }
        }
    }

    /// <summary>
    /// One of a person's own lists of stocks for scanners to run over, beside what they hold and watch. A list is
    /// only names: nothing about a stock is kept here but which list it is on.
    /// </summary>
    public class ScanList
    {
        public const int MaxPerPerson = 10;
        public const int MaxSymbols = 100;
        public const int NameLength = 60;

        public int ScanListId { get; set; }
        public string UserId { get; set; } = "";
        public string Name { get; set; } = "";
        public DateTimeOffset CreatedAt { get; set; }
        public DateTimeOffset UpdatedAt { get; set; }

        public List<ScanListSymbol> Symbols { get; set; } = [];

        public class Configuration : IEntityTypeConfiguration<ScanList>
        {
            public void Configure(EntityTypeBuilder<ScanList> builder)
            {
                builder.HasKey(l => l.ScanListId);
                builder.Property(l => l.UserId).HasMaxLength(200).IsRequired();
                builder.Property(l => l.Name).HasMaxLength(NameLength).IsRequired();
                builder.HasMany(l => l.Symbols).WithOne().HasForeignKey(s => s.ScanListId).OnDelete(DeleteBehavior.Cascade);
                builder.ToTable("ScanList").IsMultiTenant();
                builder.HasIndex(["TenantId", nameof(UserId), nameof(Name)]).IsUnique().HasDatabaseName("AK_ScanList_Tenant_User_Name");
            }
        }
    }

    /// <summary>A stock or fund on one of a person's lists</summary>
    public class ScanListSymbol
    {
        public int ScanListSymbolId { get; set; }
        public string UserId { get; set; } = "";
        public int ScanListId { get; set; }

        /// <summary>Upper case, as the market data provider knows it</summary>
        public string Symbol { get; set; } = "";

        /// <summary>The provider's name for it when it was added</summary>
        public string Name { get; set; } = "";

        /// <summary>"stock" or "fund": a fund has no earnings dates and no sector</summary>
        public string Kind { get; set; } = "stock";

        public DateTimeOffset AddedAt { get; set; }

        public class Configuration : IEntityTypeConfiguration<ScanListSymbol>
        {
            public void Configure(EntityTypeBuilder<ScanListSymbol> builder)
            {
                builder.HasKey(s => s.ScanListSymbolId);
                builder.Property(s => s.UserId).HasMaxLength(200).IsRequired();
                builder.Property(s => s.Symbol).HasMaxLength(16).IsRequired();
                builder.Property(s => s.Name).HasMaxLength(200).IsRequired();
                builder.Property(s => s.Kind).HasMaxLength(16).IsRequired();
                builder.ToTable("ScanListSymbol").IsMultiTenant();
                builder.HasIndex(["TenantId", nameof(ScanListId), nameof(Symbol)]).IsUnique().HasDatabaseName("AK_ScanListSymbol_Tenant_List_Symbol");
                builder.HasIndex(["TenantId", nameof(UserId)]).HasDatabaseName("IX_ScanListSymbol_Tenant_User");
            }
        }
    }

    /// <summary>
    /// One fact that was on record about a signal's stock the night it fired, with which way a rule says it points
    /// (robsmitha.com docs/market-scanners-plan.md, Part 4). Written once with the signal and never changed. It is
    /// kept beside the signal, outside its fingerprint: context is no part of how a signal was found.
    /// </summary>
    public class SignalContext
    {
        public int SignalContextId { get; set; }
        public string UserId { get; set; } = "";
        public int SignalId { get; set; }
        public Signal Signal { get; set; } = null!;

        /// <summary>earnings_result, earnings_date, filing, insiders, analysts, congress, economy or dividend</summary>
        public string Kind { get; set; } = "";

        /// <summary>supports, contradicts or neutral</summary>
        public string Stance { get; set; } = "";

        public const string ByRule = "rule";
        public const string ByModel = "model";

        /// <summary>"rule": code decided the stance. "model": the AI read text and decided it, and <see cref="Quote"/> holds the words it went on.</summary>
        public string By { get; set; } = ByRule;

        /// <summary>The words from the source the model's stance rests on; empty for a row a rule made</summary>
        public string? Quote { get; set; }

        /// <summary>The day the row was found (New York). After the firing day for anything found later, so the record can say what was known at the time.</summary>
        public DateOnly FoundOn { get; set; }

        /// <summary>One sentence built by code from the fact</summary>
        public string Line { get; set; } = "";

        public string Source { get; set; } = "";

        /// <summary>The fact's own date: filed, reported, disclosed or due</summary>
        public DateOnly? SourceDate { get; set; }

        /// <summary>Something still to come between the firing day and the end of the signal's time</summary>
        public bool InWindow { get; set; }

        /// <summary>The filing on sec.gov, for an 8-K</summary>
        public string? Url { get; set; }

        public DateTimeOffset CreatedAt { get; set; }

        public class Configuration : IEntityTypeConfiguration<SignalContext>
        {
            public void Configure(EntityTypeBuilder<SignalContext> builder)
            {
                builder.HasKey(c => c.SignalContextId);
                builder.Property(c => c.UserId).HasMaxLength(200).IsRequired();
                builder.Property(c => c.Kind).HasMaxLength(32).IsRequired();
                builder.Property(c => c.Stance).HasMaxLength(16).IsRequired();
                builder.Property(c => c.By).HasMaxLength(16).IsRequired();
                builder.Property(c => c.Quote).HasMaxLength(400);
                builder.Property(c => c.Line).HasMaxLength(600).IsRequired();
                builder.Property(c => c.Source).HasMaxLength(60).IsRequired();
                builder.Property(c => c.Url).HasMaxLength(500);
                builder.HasOne(c => c.Signal).WithMany().HasForeignKey(c => c.SignalId).OnDelete(DeleteBehavior.Cascade);
                builder.ToTable("SignalContext").IsMultiTenant();
                builder.HasIndex(["TenantId", nameof(UserId), nameof(SignalId)]).HasDatabaseName("IX_SignalContext_Tenant_User_Signal");
            }
        }
    }

    /// <summary>
    /// "I traded this": a person's own mark on one of their live signals, with an optional day and note. A record
    /// only: no brokerage, no order, no size. The note is theirs: never logged. The signal and its outcome are
    /// untouched by it.
    /// </summary>
    public class SignalMark
    {
        public const int NoteLength = 500;

        public int SignalMarkId { get; set; }
        public string UserId { get; set; } = "";
        public int SignalId { get; set; }

        /// <summary>The day they say they traded it, when they gave one</summary>
        public DateOnly? TradedOn { get; set; }

        public string? Note { get; set; }
        public DateTimeOffset MarkedAt { get; set; }
        public DateTimeOffset UpdatedAt { get; set; }

        public class Configuration : IEntityTypeConfiguration<SignalMark>
        {
            public void Configure(EntityTypeBuilder<SignalMark> builder)
            {
                builder.HasKey(m => m.SignalMarkId);
                builder.Property(m => m.UserId).HasMaxLength(200).IsRequired();
                builder.Property(m => m.Note).HasMaxLength(NoteLength);
                builder.HasOne<Signal>().WithMany().HasForeignKey(m => m.SignalId).OnDelete(DeleteBehavior.Restrict);
                builder.ToTable("SignalMark").IsMultiTenant();
                builder.HasIndex(["TenantId", nameof(SignalId)]).IsUnique().HasDatabaseName("IX_SignalMark_Tenant_Signal");
                builder.HasIndex(["TenantId", nameof(UserId)]).HasDatabaseName("IX_SignalMark_Tenant_User");
            }
        }
    }

    /// <summary>
    /// A person's own switch for the scanners' AI (robsmitha.com docs/market-scanners-plan.md, Part 2). Off until they
    /// turn it on: reading costs money, and rows read by the model are counted from the night it starts.
    /// </summary>
    public class ScanSettings
    {
        public int ScanSettingsId { get; set; }
        public string UserId { get; set; } = "";

        /// <summary>News and filings about their signals' stocks are read overnight, and the night's summary and the week's review are written by the assistant</summary>
        public bool Reading { get; set; }

        /// <summary>"Let the assistant read my reasons": news about the stocks they wrote about is read against what they wrote. Off until they turn it on.</summary>
        public bool Reasons { get; set; }

        public DateTimeOffset UpdatedAt { get; set; }

        public class Configuration : IEntityTypeConfiguration<ScanSettings>
        {
            public void Configure(EntityTypeBuilder<ScanSettings> builder)
            {
                builder.HasKey(s => s.ScanSettingsId);
                builder.Property(s => s.UserId).HasMaxLength(200).IsRequired();
                builder.ToTable("ScanSettings").IsMultiTenant();
                builder.HasIndex(["TenantId", nameof(UserId)]).IsUnique().HasDatabaseName("IX_ScanSettings_Tenant_User");
            }
        }
    }

    /// <summary>
    /// One overnight batch of requests to the model for a person: a night's reading and summary, or a week's review.
    /// Kept so the batch is asked about until it is done, a night is never sent twice, and what it may cost is held
    /// back from the month's limit while it is out. What was sent is dropped once the answers are in; the counts stay.
    /// </summary>
    public class ScanReading
    {
        public const string Night = "night";
        public const string Week = "week";

        /// <summary>News read against the person's own reasons for a stock</summary>
        public const string Reasons = "reasons";

        /// <summary>Sent and not yet answered</summary>
        public const string Sent = "sent";
        public const string Done = "done";
        /// <summary>A day passed with no answer: nothing was billed, and the code-made context and summary stand</summary>
        public const string Expired = "expired";
        /// <summary>Nothing was sent, for the reason in <see cref="Note"/></summary>
        public const string Skipped = "skipped";

        public int ScanReadingId { get; set; }
        public string UserId { get; set; } = "";

        /// <summary><see cref="Night"/>, <see cref="Week"/> or <see cref="Reasons"/></summary>
        public string Kind { get; set; } = Night;

        /// <summary>The trading day the night's scan was for; for a week, its last market day</summary>
        public DateOnly Day { get; set; }

        public string State { get; set; } = Sent;

        /// <summary>Why nothing was sent, in a word: nothing, late, limit, site_limit</summary>
        public string? Note { get; set; }

        /// <summary>The batch's id at the provider</summary>
        public string? BatchId { get; set; }

        public int Requests { get; set; }

        /// <summary>Dollars held back from the month's limits while the batch is out</summary>
        public decimal Reserve { get; set; }

        /// <summary>What was sent, to check the answers against: each request's items as they went. Public news and filing text only. Dropped when the answers are in.</summary>
        public string? SentJson { get; set; }

        /// <summary>What came of it, as counts by plain reason: never an item's text</summary>
        public string? CountsJson { get; set; }

        public DateTimeOffset? SentAt { get; set; }

        /// <summary>Set by the run that is saving its answers, so a second copy of the job leaves it alone</summary>
        public DateTimeOffset? ClaimedAt { get; set; }

        public DateTimeOffset? EndedAt { get; set; }
        public DateTimeOffset CreatedAt { get; set; }

        public class Configuration : IEntityTypeConfiguration<ScanReading>
        {
            public void Configure(EntityTypeBuilder<ScanReading> builder)
            {
                builder.HasKey(r => r.ScanReadingId);
                builder.Property(r => r.UserId).HasMaxLength(200).IsRequired();
                builder.Property(r => r.Kind).HasMaxLength(16).IsRequired();
                builder.Property(r => r.State).HasMaxLength(16).IsRequired();
                builder.Property(r => r.Note).HasMaxLength(40);
                builder.Property(r => r.BatchId).HasMaxLength(100);
                builder.Property(r => r.Reserve).HasPrecision(9, 4);
                builder.ToTable("ScanReading").IsMultiTenant();
                builder.HasIndex(["TenantId", nameof(UserId), nameof(Kind), nameof(Day)]).IsUnique().HasDatabaseName("IX_ScanReading_Tenant_User_Kind_Day");
                builder.HasIndex(["TenantId", nameof(State)]).HasDatabaseName("IX_ScanReading_Tenant_State");
            }
        }
    }

    /// <summary>
    /// A night's summary or a week's review in a few sentences, and who wrote it. The assistant's version is kept only
    /// when it passed every check; otherwise the row says why code's version is the one shown.
    /// </summary>
    public class ScanOverview
    {
        public const string ByCode = "code";
        public const string ByAssistant = "assistant";

        public int ScanOverviewId { get; set; }
        public string UserId { get; set; } = "";

        /// <summary><see cref="ScanReading.Night"/> or <see cref="ScanReading.Week"/></summary>
        public string Kind { get; set; } = ScanReading.Night;

        public DateOnly Day { get; set; }

        /// <summary>Code's sentences, as a JSON list, as they stood when it was made: what the assistant's version was written from and checked against</summary>
        public string LinesJson { get; set; } = "[]";

        /// <summary>The assistant's sentences, as a JSON list, when they passed every check; otherwise null and code's are shown</summary>
        public string? WrittenJson { get; set; }

        public string WrittenBy { get; set; } = ByCode;

        /// <summary>Why the assistant's version isn't shown, in a word: checks, refused, expired, error</summary>
        public string? Note { get; set; }

        public string? Model { get; set; }
        public string? PromptVersion { get; set; }
        public DateTimeOffset CreatedAt { get; set; }
        public DateTimeOffset UpdatedAt { get; set; }

        public class Configuration : IEntityTypeConfiguration<ScanOverview>
        {
            public void Configure(EntityTypeBuilder<ScanOverview> builder)
            {
                builder.HasKey(o => o.ScanOverviewId);
                builder.Property(o => o.UserId).HasMaxLength(200).IsRequired();
                builder.Property(o => o.Kind).HasMaxLength(16).IsRequired();
                builder.Property(o => o.WrittenBy).HasMaxLength(16).IsRequired();
                builder.Property(o => o.Note).HasMaxLength(40);
                builder.Property(o => o.Model).HasMaxLength(64);
                builder.Property(o => o.PromptVersion).HasMaxLength(40);
                builder.ToTable("ScanOverview").IsMultiTenant();
                builder.HasIndex(["TenantId", nameof(UserId), nameof(Kind), nameof(Day)]).IsUnique().HasDatabaseName("IX_ScanOverview_Tenant_User_Kind_Day");
            }
        }
    }
}
