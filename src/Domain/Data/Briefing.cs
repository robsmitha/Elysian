using Finbuckle.MultiTenant;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Elysian.Domain.Data
{
    /// <summary>What a briefing is (robsmitha.com docs/market-briefings-review.md)</summary>
    public static class BriefingKinds
    {
        /// <summary>The weekday digest, built from saved data before its time and emailed or shown on the page at it</summary>
        public const string Digest = "digest";

        /// <summary>"See today's on the page": built when asked, never emailed, and nothing in it counts as told</summary>
        public const string Preview = "preview";

        /// <summary>
        /// An email at once about a stock the person holds (Phase 4): written by code only. Its period is the New York
        /// quarter hour of the check that found it, so a sweep that runs twice makes one.
        /// </summary>
        public const string Alert = "alert";

        /// <summary>
        /// A topic's run (Phase 5): on its schedule, its period is the topic's id and the New York date; run from the page
        /// ("Run now"), the topic's id and the New York minute. Kept on the page, and emailed when the topic has its own email.
        /// </summary>
        public const string Topic = "topic";

        /// <summary>A topic's preview: run once on the page, never emailed, and nothing it finds is kept</summary>
        public const string TopicPreview = "topic-preview";

        /// <summary>
        /// The night's scanner results (robsmitha.com docs/scanner-email-plan.md): built only once the night's scan has
        /// finished, written by code, and only ever an email. Its period is the trading day scanned.
        /// </summary>
        public const string Scan = "scan";
    }

    /// <summary>
    /// Where a briefing is. Building, then Ready, then at its time Sending and Sent (emailed) or OnPage (page only).
    /// Late: ready after its send-by time, kept on the page. Unknown: the send can't be confirmed. Failed: it couldn't
    /// be built in three tries. Skipped: nothing new, no access, or turned off.
    /// </summary>
    public static class BriefingStates
    {
        public const string Building = "building";
        public const string Ready = "ready";
        public const string Sending = "sending";
        public const string Sent = "sent";
        public const string OnPage = "on-page";
        public const string Late = "late";
        public const string Unknown = "unknown";
        public const string Failed = "failed";
        public const string Skipped = "skipped";

        /// <summary>The person has it: emailed, or shown on the page at its time. Only these count events as told.</summary>
        public static bool Delivered(string state) => state is Sent or OnPage;
    }

    /// <summary>
    /// One person's market briefing settings within a site: whether briefings are on, when the weekday digest comes,
    /// what goes in it, and the address it goes to, confirmed by a code sent there. Made the first time the person
    /// saves anything on the Briefings page.
    /// </summary>
    public class BriefingSettings
    {
        /// <summary>Monday to Friday, one bit per <see cref="DayOfWeek"/></summary>
        public const int Weekdays = (1 << (int)DayOfWeek.Monday) | (1 << (int)DayOfWeek.Tuesday) | (1 << (int)DayOfWeek.Wednesday)
            | (1 << (int)DayOfWeek.Thursday) | (1 << (int)DayOfWeek.Friday);

        public int BriefingSettingsId { get; set; }

        /// <summary>The person's external (sign-in) id</summary>
        public string UserId { get; set; } = "";

        /// <summary>Briefings are made at all. Off stops everything for the person.</summary>
        public bool On { get; set; }

        /// <summary>The digest is emailed. Off keeps it on the page only.</summary>
        public bool EmailOn { get; set; }

        /// <summary>The days a digest comes, one bit per <see cref="DayOfWeek"/>; never on a market holiday</summary>
        public int Days { get; set; } = Weekdays;

        /// <summary>The digest's time, in <see cref="TimeZone"/></summary>
        public TimeOnly SendAt { get; set; } = new(7, 30);

        public string TimeZone { get; set; } = "America/New_York";

        /// <summary>The sections that are on, comma-separated</summary>
        public string Sections { get; set; } = "";

        /// <summary>The most items an email holds; the rest are on the page</summary>
        public int Length { get; set; } = 8;

        /// <summary>Send one line when there's nothing new</summary>
        public bool NothingNewLine { get; set; }

        /// <summary>Show the person's dollar amounts and share counts in emails, not only percentages</summary>
        public bool ShowAmounts { get; set; }

        public decimal HoldingMovePercent { get; set; } = 3;
        public decimal WatchMovePercent { get; set; } = 5;
        public decimal InsiderMinDollars { get; set; } = 100_000;
        public decimal InsiderMinPercent { get; set; } = 10;
        public decimal StockLimitPercent { get; set; } = 25;

        /// <summary>The assistant writes the digest's short text, within <see cref="MonthlyLimit"/>. Off: code writes it all.</summary>
        public bool AiWriting { get; set; } = true;

        /// <summary>What the assistant's writing may cost the person in a month, New York time, in dollars</summary>
        public decimal MonthlyLimit { get; set; } = 10;

        /// <summary>"2027-01": the month an email has already said the limit was reached, so it's said once</summary>
        public string? LimitToldMonth { get; set; }

        /// <summary>Alerts are emailed (Phase 4): only to the confirmed address, and stopped by their own link</summary>
        public bool AlertsOn { get; set; }

        /// <summary>The kinds of alert that are on, comma-separated: "filings,moves" at first</summary>
        public string AlertKinds { get; set; } = "filings,moves";

        /// <summary>The most alerts emailed in a New York day, 1 to 5; past it they're on the page and noted in the next digest</summary>
        public int AlertsPerDay { get; set; } = 3;

        /// <summary>No alert is emailed from this New York time until <see cref="QuietTo"/> the next morning</summary>
        public TimeOnly QuietFrom { get; set; } = new(21, 0);
        public TimeOnly QuietTo { get; set; } = new(7, 0);

        /// <summary>
        /// The night's scanner results are emailed at 9 PM, or as soon as the scan finishes: only to the confirmed address,
        /// and stopped by their own link. While on, signals aren't in the digest unless this email couldn't bring them.
        /// </summary>
        public bool ScansOn { get; set; }

        /// <summary>When the sweep last checked for alerts: once each quarter hour</summary>
        public DateTimeOffset? AlertsCheckedAt { get; set; }

        /// <summary>The next digest's time, worked out at each sweep, for the page</summary>
        public DateTimeOffset? NextDueAt { get; set; }

        /// <summary>When the sweep last looked at this person</summary>
        public DateTimeOffset? CheckedAt { get; set; }

        /// <summary>Why the sweep stopped making briefings ("no-access"), until the person turns them on again</summary>
        public string? PausedReason { get; set; }

        /// <summary>The address a code was confirmed for, in lower case. Email stops when the sign-in address isn't it any more.</summary>
        public string? ConfirmedEmail { get; set; }

        public DateTimeOffset? ConfirmedAt { get; set; }

        /// <summary>The waiting code's salt and hash, in hex; never the code</summary>
        public string? CodeHash { get; set; }

        /// <summary>The address the waiting code was sent to</summary>
        public string? CodeEmail { get; set; }

        public DateTimeOffset? CodeExpiresAt { get; set; }

        /// <summary>Wrong codes typed for the waiting one</summary>
        public int CodeAttempts { get; set; }

        public DateTimeOffset? CodeSentAt { get; set; }

        /// <summary>Codes sent on <see cref="CodesSentOn"/>, for the daily limit</summary>
        public int CodesSent { get; set; }

        public DateOnly? CodesSentOn { get; set; }

        public DateTimeOffset CreatedAt { get; set; }
        public DateTimeOffset UpdatedAt { get; set; }

        public class Configuration : IEntityTypeConfiguration<BriefingSettings>
        {
            public void Configure(EntityTypeBuilder<BriefingSettings> builder)
            {
                builder.HasKey(s => s.BriefingSettingsId);
                builder.Property(s => s.UserId).HasMaxLength(200).IsRequired();
                builder.Property(s => s.TimeZone).HasMaxLength(64).IsRequired();
                builder.Property(s => s.Sections).HasMaxLength(400).IsRequired();
                builder.Property(s => s.HoldingMovePercent).HasPrecision(9, 2);
                builder.Property(s => s.WatchMovePercent).HasPrecision(9, 2);
                builder.Property(s => s.InsiderMinDollars).HasPrecision(18, 2);
                builder.Property(s => s.InsiderMinPercent).HasPrecision(9, 2);
                builder.Property(s => s.StockLimitPercent).HasPrecision(9, 2);
                builder.Property(s => s.MonthlyLimit).HasPrecision(9, 2);
                builder.Property(s => s.LimitToldMonth).HasMaxLength(7);
                builder.Property(s => s.AlertKinds).HasMaxLength(100).IsRequired();
                builder.Property(s => s.PausedReason).HasMaxLength(32);
                builder.Property(s => s.ConfirmedEmail).HasMaxLength(320);
                builder.Property(s => s.CodeHash).HasMaxLength(128);
                builder.Property(s => s.CodeEmail).HasMaxLength(320);
                builder.ToTable("BriefingSettings").IsMultiTenant();
                builder.HasIndex(["TenantId", nameof(UserId)]).IsUnique().HasDatabaseName("AK_BriefingSettings_Tenant_User");
            }
        }
    }

    /// <summary>
    /// One briefing: one row per person, kind and period (a digest's period is its New York date), so a sweep that runs
    /// twice can't make two. The email is rendered once, before its first try, and saved here, so a retry sends the same
    /// bytes with the same idempotency key. What was sent is never rewritten.
    /// </summary>
    public class Briefing
    {
        public int BriefingId { get; set; }

        /// <summary>128 random bits, 22 characters: the briefing's address. Gives no access by itself.</summary>
        public string PublicId { get; set; } = "";

        public string UserId { get; set; } = "";
        public string Kind { get; set; } = BriefingKinds.Digest;

        /// <summary>A digest's New York date, yyyy-MM-dd; a preview's own time; an alert's check, yyyy-MM-ddTHH:mm New York time; a scan's trading day</summary>
        public string Period { get; set; } = "";

        /// <summary>One of <see cref="BriefingStates"/>. A concurrency token: of two sweeps, one claims a send.</summary>
        public string State { get; set; } = BriefingStates.Building;

        /// <summary>Why it was skipped, late or not emailed, in a word: "nothing-new", "no-access", "address-changed"</summary>
        public string? Reason { get; set; }

        /// <summary>Decided when it was built: it goes by email, not only to the page</summary>
        public bool ToEmail { get; set; }

        /// <summary>Tries at building it</summary>
        public int Attempts { get; set; }

        public int SendAttempts { get; set; }

        /// <summary>When the last try at building or sending it started: another sweep leaves it alone for a few minutes</summary>
        public DateTimeOffset? AttemptedAt { get; set; }

        public DateTimeOffset CreatedAt { get; set; }

        /// <summary>When it is to be sent or shown</summary>
        public DateTimeOffset DueAt { get; set; }

        /// <summary>Not emailed after this: a morning digest never arrives in the afternoon</summary>
        public DateTimeOffset SendBy { get; set; }

        public DateTimeOffset? BuiltAt { get; set; }

        /// <summary>When the send was first claimed: past 24 hours, Resend no longer knows its key</summary>
        public DateTimeOffset? SendingSince { get; set; }

        /// <summary>When it was emailed, or shown on the page at its time</summary>
        public DateTimeOffset? DeliveredAt { get; set; }

        /// <summary>What it covers: from the last one delivered to its own time</summary>
        public DateTimeOffset CoversFrom { get; set; }
        public DateTimeOffset CoversTo { get; set; }

        /// <summary>Resend's id for the email</summary>
        public string? ProviderId { get; set; }

        public string? Subject { get; set; }
        public string? Preview { get; set; }
        public string? HtmlBody { get; set; }
        public string? TextBody { get; set; }

        /// <summary>The email's List-Unsubscribe headers, as JSON. The bodies and these are cleared two days after it's done.</summary>
        public string? EmailHeaders { get; set; }

        /// <summary>The frozen briefing, as JSON: every item with its facts, sources and links, and the lines around them</summary>
        public string? Content { get; set; }

        public int ItemCount { get; set; }

        /// <summary>Items in the email; the rest are on the page</summary>
        public int EmailItemCount { get; set; }

        /// <summary>"code" when code wrote every word</summary>
        public string Version { get; set; } = "code";

        public class Configuration : IEntityTypeConfiguration<Briefing>
        {
            public void Configure(EntityTypeBuilder<Briefing> builder)
            {
                builder.HasKey(b => b.BriefingId);
                builder.Property(b => b.PublicId).HasMaxLength(32).IsRequired();
                builder.Property(b => b.UserId).HasMaxLength(200).IsRequired();
                builder.Property(b => b.Kind).HasMaxLength(16).IsRequired();
                builder.Property(b => b.Period).HasMaxLength(32).IsRequired();
                builder.Property(b => b.State).HasMaxLength(16).IsRequired().IsConcurrencyToken();
                builder.Property(b => b.Reason).HasMaxLength(32);
                builder.Property(b => b.ProviderId).HasMaxLength(64);
                builder.Property(b => b.Subject).HasMaxLength(300);
                builder.Property(b => b.Preview).HasMaxLength(300);
                builder.Property(b => b.EmailHeaders).HasMaxLength(1000);
                builder.Property(b => b.Version).HasMaxLength(16).IsRequired();
                builder.ToTable("Briefing").IsMultiTenant();
                builder.HasIndex(["TenantId", nameof(PublicId)]).IsUnique().HasDatabaseName("AK_Briefing_Tenant_PublicId");
                builder.HasIndex(["TenantId", nameof(UserId), nameof(Kind), nameof(Period)]).IsUnique().HasDatabaseName("AK_Briefing_Tenant_User_Kind_Period");
                builder.HasIndex(["TenantId", nameof(UserId), nameof(DueAt)]).HasDatabaseName("IX_Briefing_Tenant_User_DueAt");
            }
        }
    }

    /// <summary>
    /// An event a person has been told about, and a hash of its facts when told: it comes back only when they change.
    /// Written when the briefing carrying it is delivered, never when one is only built.
    /// </summary>
    public class BriefingSent
    {
        public int BriefingSentId { get; set; }
        public string UserId { get; set; } = "";

        /// <summary>The event: "8k:0001234567-27-000012", "insider:ACME:Jordan Example:2027-01-08:P"</summary>
        public string EventKey { get; set; } = "";

        /// <summary>A hash of the facts as told</summary>
        public string FactsHash { get; set; } = "";

        /// <summary>The briefing it was last told in, and its item there</summary>
        public int BriefingId { get; set; }
        public int ItemNumber { get; set; }

        public DateTimeOffset ToldAt { get; set; }

        /// <summary>The New York date it was told on, for "not again within 10 market days"</summary>
        public DateOnly ToldOn { get; set; }

        public class Configuration : IEntityTypeConfiguration<BriefingSent>
        {
            public void Configure(EntityTypeBuilder<BriefingSent> builder)
            {
                builder.HasKey(s => s.BriefingSentId);
                builder.Property(s => s.UserId).HasMaxLength(200).IsRequired();
                builder.Property(s => s.EventKey).HasMaxLength(200).IsRequired();
                builder.Property(s => s.FactsHash).HasMaxLength(64).IsRequired();
                builder.ToTable("BriefingSent").IsMultiTenant();
                builder.HasIndex(["TenantId", nameof(UserId), nameof(EventKey)]).IsUnique().HasDatabaseName("AK_BriefingSent_Tenant_User_Event");
            }
        }
    }

    /// <summary>
    /// A source changed something a delivered briefing said (an insider filing's shares, a dividend's amount). The
    /// briefing keeps what it said; its page shows this beside it, and the next briefing has a "Corrected:" item.
    /// </summary>
    public class BriefingCorrection
    {
        public int BriefingCorrectionId { get; set; }
        public string UserId { get; set; } = "";

        /// <summary>The briefing whose item was corrected, and the item</summary>
        public int BriefingId { get; set; }
        public int ItemNumber { get; set; }

        /// <summary>The briefing that carried the correction</summary>
        public int CorrectedInBriefingId { get; set; }

        public DateTimeOffset CorrectedAt { get; set; }

        /// <summary>What the item said, and what the source says now, as code wrote them</summary>
        public string Was { get; set; } = "";
        public string Now { get; set; } = "";

        public class Configuration : IEntityTypeConfiguration<BriefingCorrection>
        {
            public void Configure(EntityTypeBuilder<BriefingCorrection> builder)
            {
                builder.HasKey(c => c.BriefingCorrectionId);
                builder.Property(c => c.UserId).HasMaxLength(200).IsRequired();
                builder.Property(c => c.Was).HasMaxLength(1000).IsRequired();
                builder.Property(c => c.Now).HasMaxLength(1000).IsRequired();
                builder.ToTable("BriefingCorrection").IsMultiTenant();
                builder.HasIndex(["TenantId", nameof(BriefingId)]).HasDatabaseName("IX_BriefingCorrection_Tenant_Briefing");
            }
        }
    }

    /// <summary>
    /// A stop link's token, kept only as a hash. Each email has its own, and a token stops only its own kind of email:
    /// a digest's can't stop anything else or open a briefing.
    /// </summary>
    public class BriefingStopToken
    {
        public int BriefingStopTokenId { get; set; }
        public string UserId { get; set; } = "";
        public string Kind { get; set; } = BriefingKinds.Digest;
        public string TokenHash { get; set; } = "";
        public DateTimeOffset CreatedAt { get; set; }
        public DateTimeOffset? UsedAt { get; set; }

        public class Configuration : IEntityTypeConfiguration<BriefingStopToken>
        {
            public void Configure(EntityTypeBuilder<BriefingStopToken> builder)
            {
                builder.HasKey(t => t.BriefingStopTokenId);
                builder.Property(t => t.UserId).HasMaxLength(200).IsRequired();
                builder.Property(t => t.Kind).HasMaxLength(16).IsRequired();
                builder.Property(t => t.TokenHash).HasMaxLength(64).IsRequired();
                builder.ToTable("BriefingStopToken").IsMultiTenant();
                builder.HasIndex(["TenantId", nameof(TokenHash)]).IsUnique().HasDatabaseName("AK_BriefingStopToken_Tenant_Hash");
            }
        }
    }

    /// <summary>
    /// The person's mark on one item of their briefing: Useful or Not useful. Counted for the 30-day check and the
    /// past list; never changes what a briefing holds.
    /// </summary>
    public class BriefingFeedback
    {
        public int BriefingFeedbackId { get; set; }
        public string UserId { get; set; } = "";
        public int BriefingId { get; set; }
        public int ItemNumber { get; set; }
        public bool Useful { get; set; }

        /// <summary>The item's section ("moves") and stock when it was marked, for counting marks by kind</summary>
        public string? Section { get; set; }
        public string? Symbol { get; set; }

        public DateTimeOffset CreatedAt { get; set; }
        public DateTimeOffset UpdatedAt { get; set; }

        public class Configuration : IEntityTypeConfiguration<BriefingFeedback>
        {
            public void Configure(EntityTypeBuilder<BriefingFeedback> builder)
            {
                builder.HasKey(f => f.BriefingFeedbackId);
                builder.Property(f => f.UserId).HasMaxLength(200).IsRequired();
                builder.Property(f => f.Section).HasMaxLength(20);
                builder.Property(f => f.Symbol).HasMaxLength(12);
                builder.ToTable("BriefingFeedback").IsMultiTenant();
                builder.HasIndex(["TenantId", nameof(UserId), nameof(BriefingId), nameof(ItemNumber)]).IsUnique()
                    .HasDatabaseName("AK_BriefingFeedback_Tenant_User_Briefing_Item");
            }
        }
    }

    /// <summary>
    /// "Stop telling me about this": one section of the digest (filings, moves, …) left out for one stock. Made only when
    /// the person confirms a proposal or taps on the page; removed on the Briefings page or by Undo.
    /// </summary>
    public class BriefingMute
    {
        public int BriefingMuteId { get; set; }
        public string UserId { get; set; } = "";

        /// <summary>A section that is about one stock: filings, earnings, moves, insiders, dividends, limits or headlines</summary>
        public string Section { get; set; } = "";
        public string Symbol { get; set; } = "";
        public DateTimeOffset CreatedAt { get; set; }

        public class Configuration : IEntityTypeConfiguration<BriefingMute>
        {
            public void Configure(EntityTypeBuilder<BriefingMute> builder)
            {
                builder.HasKey(m => m.BriefingMuteId);
                builder.Property(m => m.UserId).HasMaxLength(200).IsRequired();
                builder.Property(m => m.Section).HasMaxLength(20).IsRequired();
                builder.Property(m => m.Symbol).HasMaxLength(12).IsRequired();
                builder.ToTable("BriefingMute").IsMultiTenant();
                builder.HasIndex(["TenantId", nameof(UserId), nameof(Section), nameof(Symbol)]).IsUnique()
                    .HasDatabaseName("AK_BriefingMute_Tenant_User_Section_Symbol");
            }
        }
    }

    /// <summary>What came of one model call made for a briefing</summary>
    public static class BriefingUsageOutcomes
    {
        /// <summary>It passed every check, and its text went out</summary>
        public const string Written = "written";

        /// <summary>It failed a check, and the model was asked once more</summary>
        public const string Retried = "retried";

        /// <summary>It failed a check with no try left (or no time for one): the code version went out</summary>
        public const string Fallback = "fallback";

        /// <summary>The model declined to write it: the code version went out</summary>
        public const string Refused = "refused";

        /// <summary>The model couldn't be reached, or ran out of time: the code version went out. Its use isn't known, so it costs $0 here.</summary>
        public const string Error = "error";
        public const string Time = "time";

        /// <summary>A topic's web search (Phase 5): its searches and the tokens that read the pages</summary>
        public const string Searched = "searched";
    }

    /// <summary>
    /// The briefings' cost ledger (robsmitha.com docs/market-briefings-review.md, Part 6 §8): one row per model call, for
    /// the person's monthly limit and the site's. Separate from the chat's limits. It holds no text: never the facts
    /// sent, nor what came back.
    /// </summary>
    public class BriefingUsage
    {
        public int BriefingUsageId { get; set; }
        public string UserId { get; set; } = "";

        /// <summary>The briefing it was for, by its public id (a preview's row isn't saved yet when it's written)</summary>
        public string? BriefingPublicId { get; set; }

        /// <summary>The briefing's kind: digest, preview, topic or topic-preview; topic-reading for reading a new topic</summary>
        public string Kind { get; set; } = "";

        /// <summary>The model that answered, which a refusal fallback can make another than the one asked</summary>
        public string Model { get; set; } = "";
        public string PromptVersion { get; set; } = "";
        public int InputTokens { get; set; }
        public int OutputTokens { get; set; }
        public int CacheReadTokens { get; set; }
        public int CacheWriteTokens { get; set; }

        /// <summary>Web searches made: a topic's (Phase 5); a digest's writing makes none</summary>
        public int Searches { get; set; }

        /// <summary>The topic it was for, so each topic can show what it cost this month</summary>
        public int? TopicId { get; set; }

        /// <summary>Dollars, from the tokens at the model's list prices</summary>
        public decimal Cost { get; set; }

        /// <summary><see cref="BriefingUsageOutcomes"/></summary>
        public string Outcome { get; set; } = "";

        public DateTimeOffset CreatedAt { get; set; }

        public class Configuration : IEntityTypeConfiguration<BriefingUsage>
        {
            public void Configure(EntityTypeBuilder<BriefingUsage> builder)
            {
                builder.HasKey(u => u.BriefingUsageId);
                builder.Property(u => u.UserId).HasMaxLength(200).IsRequired();
                builder.Property(u => u.BriefingPublicId).HasMaxLength(32);
                builder.Property(u => u.Kind).HasMaxLength(20).IsRequired();
                builder.Property(u => u.Model).HasMaxLength(64).IsRequired();
                builder.Property(u => u.PromptVersion).HasMaxLength(40).IsRequired();
                builder.Property(u => u.Cost).HasPrecision(18, 6);
                builder.Property(u => u.Outcome).HasMaxLength(20).IsRequired();
                builder.ToTable("BriefingUsage").IsMultiTenant();
                builder.HasIndex(["TenantId", nameof(UserId), nameof(CreatedAt)]).HasDatabaseName("IX_BriefingUsage_Tenant_User_Created");
                builder.HasIndex(["TenantId", nameof(CreatedAt)]).HasDatabaseName("IX_BriefingUsage_Tenant_Created");
            }
        }
    }
}
