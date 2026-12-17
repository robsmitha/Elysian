using Finbuckle.MultiTenant;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Elysian.Domain.Data
{
    /// <summary>Where a topic is (robsmitha.com docs/market-briefings-review.md, Part 3)</summary>
    public static class TopicStates
    {
        /// <summary>Read, and shown on the page to change, preview and start. Nothing runs on its own until it's started.</summary>
        public const string Draft = "draft";

        /// <summary>Started: it runs on its schedule</summary>
        public const string On = "on";

        /// <summary>Paused by the person, or after 8 runs in a row found nothing new</summary>
        public const string Paused = "paused";
    }

    /// <summary>Why a topic was paused</summary>
    public static class TopicPauses
    {
        public const string You = "you";

        /// <summary>8 runs in a row found nothing new</summary>
        public const string Empty = "empty";
    }

    /// <summary>How often a topic runs: weekly on its day, or monthly on the first of that weekday in the month</summary>
    public static class TopicEvery
    {
        public const string Week = "week";
        public const string Month = "month";

        public static readonly IReadOnlyList<string> All = [Week, Month];
    }

    /// <summary>What a topic reads, in the order a run reads them: free and exact first, the web last</summary>
    public static class TopicSources
    {
        /// <summary>Saved data: the economy's figures and the stocks' events code already finds</summary>
        public const string Saved = "saved";

        /// <summary>The companies' own words, from their SEC filings</summary>
        public const string Filings = "filings";

        /// <summary>Finnhub's headlines about the stocks it follows</summary>
        public const string Headlines = "headlines";

        /// <summary>Claude's web search, in the sealed call, with words that pass the job rule</summary>
        public const string Web = "web";

        public static readonly IReadOnlyList<string> All = [Saved, Filings, Headlines, Web];
    }

    /// <summary>
    /// A topic a person follows (robsmitha.com docs/market-briefings-review.md, Part 3): their own words, the reading code
    /// checked, its schedule and state, and what it has found so far: what it has seen, the story, and open threads.
    /// Every run is a <see cref="Briefing"/> of kind topic, with its own page.
    /// </summary>
    public class BriefingTopic
    {
        /// <summary>Started or paused topics a person may have</summary>
        public const int MostPerPerson = 10;

        /// <summary>Drafts kept: an older one is replaced</summary>
        public const int MostDrafts = 3;

        public const int MostWords = 300;

        public int BriefingTopicId { get; set; }
        public string UserId { get; set; } = "";

        /// <summary>What the person typed, as typed; "" for a ready-made topic or one the drawer proposed</summary>
        public string Words { get; set; } = "";

        /// <summary>The ready-made topic it came from, if any</summary>
        public string? ReadyMade { get; set; }

        // ---- The reading, checked by code

        public string Title { get; set; } = "";
        public string Question { get; set; } = "";

        /// <summary>Symbols, comma-separated: each one the person holds or watches</summary>
        public string Follows { get; set; } = "";

        /// <summary>"the two stocks you hold in Banking"</summary>
        public string Why { get; set; } = "";

        /// <summary><see cref="TopicSources"/>, comma-separated</summary>
        public string Sources { get; set; } = "";

        /// <summary>The saved figures and events it reads ("fed", "treasury10", "insiders"), comma-separated</summary>
        public string Facts { get; set; } = "";

        /// <summary>JSON lists of short phrases</summary>
        public string FilingTerms { get; set; } = "[]";
        public string SearchTerms { get; set; } = "[]";
        public string ImportantIf { get; set; } = "[]";
        public string Ignore { get; set; } = "[]";

        /// <summary><see cref="TopicEvery"/></summary>
        public string Every { get; set; } = TopicEvery.Week;

        /// <summary>The weekday it runs, a <see cref="DayOfWeek"/> from Monday to Friday</summary>
        public int Day { get; set; } = (int)DayOfWeek.Friday;

        /// <summary>Its updates come in their own email; otherwise in the next digest</summary>
        public bool OwnEmail { get; set; }

        // ---- Its state

        /// <summary><see cref="TopicStates"/></summary>
        public string State { get; set; } = TopicStates.Draft;

        /// <summary><see cref="TopicPauses"/></summary>
        public string? PausedReason { get; set; }

        /// <summary>Runs in a row that found nothing new</summary>
        public int EmptyRuns { get; set; }

        // ---- What it has found so far, from runs that were kept (never a preview's)

        /// <summary>Up to 120 words, written and checked like any item, with a date on each point</summary>
        public string? Story { get; set; }
        public DateOnly? StorySince { get; set; }

        /// <summary>JSON: dated things to watch for, [{ "date": "2027-02-12", "text": "Comments due" }]</summary>
        public string Threads { get; set; } = "[]";

        /// <summary>JSON: what it has seen, each key with a hash of its facts, so only what's new or changed comes again</summary>
        public string Seen { get; set; } = "{}";

        public DateTimeOffset? LastRunAt { get; set; }
        public DateTimeOffset? NextRunAt { get; set; }
        public DateTimeOffset CreatedAt { get; set; }
        public DateTimeOffset UpdatedAt { get; set; }

        public class Configuration : IEntityTypeConfiguration<BriefingTopic>
        {
            public void Configure(EntityTypeBuilder<BriefingTopic> builder)
            {
                builder.HasKey(t => t.BriefingTopicId);
                builder.Property(t => t.UserId).HasMaxLength(200).IsRequired();
                builder.Property(t => t.Words).HasMaxLength(MostWords).IsRequired();
                builder.Property(t => t.ReadyMade).HasMaxLength(32);
                builder.Property(t => t.Title).HasMaxLength(80).IsRequired();
                builder.Property(t => t.Question).HasMaxLength(300).IsRequired();
                builder.Property(t => t.Follows).HasMaxLength(200).IsRequired();
                builder.Property(t => t.Why).HasMaxLength(200).IsRequired();
                builder.Property(t => t.Sources).HasMaxLength(60).IsRequired();
                builder.Property(t => t.Facts).HasMaxLength(200).IsRequired();
                builder.Property(t => t.FilingTerms).HasMaxLength(400).IsRequired();
                builder.Property(t => t.SearchTerms).HasMaxLength(500).IsRequired();
                builder.Property(t => t.ImportantIf).HasMaxLength(800).IsRequired();
                builder.Property(t => t.Ignore).HasMaxLength(400).IsRequired();
                builder.Property(t => t.Every).HasMaxLength(8).IsRequired();
                builder.Property(t => t.State).HasMaxLength(8).IsRequired();
                builder.Property(t => t.PausedReason).HasMaxLength(16);
                builder.Property(t => t.Story).HasMaxLength(1200);
                builder.Property(t => t.Threads).HasMaxLength(2000).IsRequired();
                builder.Property(t => t.Seen).IsRequired();
                builder.ToTable("BriefingTopic").IsMultiTenant();
                builder.HasIndex(["TenantId", nameof(UserId)]).HasDatabaseName("IX_BriefingTopic_Tenant_User");
            }
        }
    }
}
