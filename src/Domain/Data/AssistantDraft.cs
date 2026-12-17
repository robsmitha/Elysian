using Finbuckle.MultiTenant;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Elysian.Domain.Data
{
    public enum AssistantDraftStatus
    {
        /// <summary>Shown on a plan page, waiting for the person's Apply</summary>
        Proposed,
        Confirmed,
        Cancelled,
        /// <summary>Not applied within 24 hours</summary>
        Expired,
        Undone,
        /// <summary>Applying it failed; everything was rolled back</summary>
        Failed
    }

    /// <summary>
    /// A set of changes the planner proposed together (docs/agent-first-plan.md §3): its <see cref="AssistantAction"/> rows
    /// are applied in one transaction when the person taps Apply, and undone as one. Like an action, Claude can only
    /// create it.
    /// </summary>
    public class AssistantDraft
    {
        public Guid AssistantDraftId { get; set; }
        /// <summary>The person's external (sign-in) id</summary>
        public string UserId { get; set; } = "";
        public AssistantDraftStatus Status { get; set; }
        /// <summary>The page's title for it, e.g. "Balance transfer payoff plan"</summary>
        public string Summary { get; set; } = "";
        /// <summary>What the planner took the request to mean: label and value pairs ("Thursday" = "Thu Dec 3")</summary>
        public string UnderstoodJson { get; set; } = "[]";
        /// <summary>What happened, e.g. "6 changes applied"</summary>
        public string? ResultText { get; set; }
        public DateTimeOffset CreatedAt { get; set; }
        public DateTimeOffset ExpiresAt { get; set; }
        public DateTimeOffset? ConfirmedAt { get; set; }
        public DateTimeOffset? UndoUntil { get; set; }
        public DateTimeOffset? UndoneAt { get; set; }

        public class Configuration : IEntityTypeConfiguration<AssistantDraft>
        {
            public void Configure(EntityTypeBuilder<AssistantDraft> builder)
            {
                builder.HasKey(d => d.AssistantDraftId);
                builder.Property(d => d.AssistantDraftId).ValueGeneratedNever();
                builder.Property(d => d.UserId).HasMaxLength(200).IsRequired();
                builder.Property(d => d.Status).HasConversion<string>().HasMaxLength(20);
                builder.Property(d => d.Summary).HasMaxLength(200);
                builder.Property(d => d.ResultText).HasMaxLength(300);
                builder.HasIndex(d => new { d.UserId, d.CreatedAt });
                builder.ToTable("AssistantDraft").IsMultiTenant();
            }
        }
    }

    /// <summary>
    /// One person's assistant settings (docs/agent-first-plan.md §11, §12): limits that differ from the defaults (null
    /// means the default) and whether their questions and answers are kept.
    /// </summary>
    public class AssistantUserSetting
    {
        public int AssistantUserSettingId { get; set; }
        public string UserId { get; set; } = "";
        public int? PerMinute { get; set; }
        public int? PerDay { get; set; }
        public long? MonthlyTokens { get; set; }
        public int? ConfirmsPerDay { get; set; }
        /// <summary>Keep conversations on the server so they can be read back later</summary>
        public bool KeepHistory { get; set; }

        public class Configuration : IEntityTypeConfiguration<AssistantUserSetting>
        {
            public void Configure(EntityTypeBuilder<AssistantUserSetting> builder)
            {
                builder.HasKey(s => s.AssistantUserSettingId);
                builder.Property(s => s.UserId).HasMaxLength(200).IsRequired();
                builder.HasIndex(s => s.UserId).IsUnique();
                builder.ToTable("AssistantUserSetting").IsMultiTenant();
            }
        }
    }

    /// <summary>
    /// A kept conversation (docs/agent-first-plan.md §12). Only for people who switched history on, only readable by
    /// them, and removed after a year. This and <see cref="AssistantMessage"/> are the only places question or answer
    /// text is stored; logs and usage rows never hold it.
    /// </summary>
    public class AssistantConversation
    {
        public Guid AssistantConversationId { get; set; }
        public string UserId { get; set; } = "";
        /// <summary>"drawer" or "planner"</summary>
        public string Surface { get; set; } = "drawer";
        /// <summary>The first question, shortened</summary>
        public string Title { get; set; } = "";
        public DateTimeOffset StartedAt { get; set; }
        public DateTimeOffset LastAt { get; set; }

        /// <summary>The briefing it was started from, when it was asked from a briefing's page; its page lists it</summary>
        public int? BriefingId { get; set; }

        public ICollection<AssistantMessage> Messages { get; set; } = [];

        public class Configuration : IEntityTypeConfiguration<AssistantConversation>
        {
            public void Configure(EntityTypeBuilder<AssistantConversation> builder)
            {
                builder.HasKey(c => c.AssistantConversationId);
                builder.Property(c => c.AssistantConversationId).ValueGeneratedNever();
                builder.Property(c => c.UserId).HasMaxLength(200).IsRequired();
                builder.Property(c => c.Surface).HasMaxLength(16).IsRequired();
                builder.Property(c => c.Title).HasMaxLength(120);
                builder.HasIndex(c => new { c.UserId, c.LastAt });
                builder.HasIndex(c => new { c.UserId, c.BriefingId });
                builder.ToTable("AssistantConversation").IsMultiTenant();
            }
        }
    }

    /// <summary>
    /// Something the person asked to be told about (docs/agent-first-plan.md §7), such as a balance transfer posting.
    /// It's checked against the current balances whenever the Plan page asks for notices; nothing changes because of it.
    /// A row with Kind "dismissed" records a notice the person closed (Label holds the notice's key).
    /// </summary>
    public class AssistantWatch
    {
        public int AssistantWatchId { get; set; }
        public string UserId { get; set; } = "";
        /// <summary>"balance_change", "new_card" or "dismissed"</summary>
        public string Kind { get; set; } = "";
        public int? FinancialAccountId { get; set; }
        public string Label { get; set; } = "";
        /// <summary>balance_change: the balance when the watch was made. new_card: the newest card's account id then.</summary>
        public decimal? StartBalance { get; set; }
        /// <summary>About how much the balance should move; negative means it should drop</summary>
        public decimal? ExpectedChange { get; set; }
        public DateTimeOffset CreatedAt { get; set; }
        /// <summary>The person closed its notice, or it's no longer needed</summary>
        public DateTimeOffset? ResolvedAt { get; set; }

        public class Configuration : IEntityTypeConfiguration<AssistantWatch>
        {
            public void Configure(EntityTypeBuilder<AssistantWatch> builder)
            {
                builder.HasKey(w => w.AssistantWatchId);
                builder.Property(w => w.UserId).HasMaxLength(200).IsRequired();
                builder.Property(w => w.Kind).HasMaxLength(32).IsRequired();
                builder.Property(w => w.Label).HasMaxLength(200).IsRequired();
                builder.Property(w => w.StartBalance).HasColumnType("decimal(18,2)");
                builder.Property(w => w.ExpectedChange).HasColumnType("decimal(18,2)");
                builder.HasIndex(w => new { w.UserId, w.ResolvedAt });
                builder.ToTable("AssistantWatch").IsMultiTenant();
            }
        }
    }

    /// <summary>
    /// A view the person asked for and kept (docs/agent-first-plan.md §8): an ordered list of blocks from a fixed set,
    /// each with its filters. Only the layout is stored; every number is worked out when the view is opened.
    /// </summary>
    public class SavedView
    {
        public Guid SavedViewId { get; set; }
        public string UserId { get; set; } = "";
        public string Title { get; set; } = "";
        public string SpecJson { get; set; } = "{}";
        public bool Pinned { get; set; }
        public DateTimeOffset CreatedAt { get; set; }
        public DateTimeOffset UpdatedAt { get; set; }

        public class Configuration : IEntityTypeConfiguration<SavedView>
        {
            public void Configure(EntityTypeBuilder<SavedView> builder)
            {
                builder.HasKey(v => v.SavedViewId);
                builder.Property(v => v.SavedViewId).ValueGeneratedNever();
                builder.Property(v => v.UserId).HasMaxLength(200).IsRequired();
                builder.Property(v => v.Title).HasMaxLength(120).IsRequired();
                builder.HasIndex(v => new { v.UserId, v.UpdatedAt });
                builder.ToTable("SavedView").IsMultiTenant();
            }
        }
    }

    public class AssistantMessage
    {
        public long AssistantMessageId { get; set; }
        public Guid AssistantConversationId { get; set; }
        /// <summary>"user" or "assistant"</summary>
        public string Role { get; set; } = "user";
        /// <summary>The question, or the answer's text</summary>
        public string Text { get; set; } = "";
        /// <summary>An answer as the page showed it: highlights, chart, links, steps and the action or draft id</summary>
        public string? ReplyJson { get; set; }
        public DateTimeOffset CreatedAt { get; set; }

        public AssistantConversation Conversation { get; set; } = null!;

        public class Configuration : IEntityTypeConfiguration<AssistantMessage>
        {
            public void Configure(EntityTypeBuilder<AssistantMessage> builder)
            {
                builder.HasKey(m => m.AssistantMessageId);
                builder.Property(m => m.Role).HasMaxLength(16).IsRequired();
                builder.HasOne(m => m.Conversation).WithMany(c => c.Messages).HasForeignKey(m => m.AssistantConversationId).OnDelete(DeleteBehavior.Cascade);
                builder.HasIndex(m => new { m.AssistantConversationId, m.AssistantMessageId });
                builder.ToTable("AssistantMessage").IsMultiTenant();
            }
        }
    }
}
