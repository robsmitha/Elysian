using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Elysian.Domain.Data
{
    public static class ShopImportStatuses
    {
        /// <summary>Read, and waiting for its owner to look it over</summary>
        public const string Checking = "checking";

        /// <summary>Adding items, a few at a time</summary>
        public const string Running = "running";

        /// <summary>Every item is in, and their photos are being fetched</summary>
        public const string Photos = "photos";

        public const string Done = "done";

        /// <summary>Left before it was started: nothing was added</summary>
        public const string Dropped = "dropped";

        /// <summary>What it added was taken out again</summary>
        public const string Undone = "undone";

        /// <summary>The ones that stop a site starting another</summary>
        public static readonly IReadOnlyList<string> Busy = [Running, Photos];
    }

    /// <summary>
    /// A shop's items being brought in from a file or another shop system: how its columns were matched, what
    /// its owner chose, and how it went (elysian-platform docs/plans/shop-items-import-and-inventory.md).
    /// The file itself is not kept.
    /// </summary>
    public class ShopImport
    {
        public const int MaxFileNameLength = 200;
        public const int HeadingsKeyLength = 64;
        public const int UndoDays = 7;
        public const int KeepRowsDays = 30;
        public const string BusyIndex = "AK_ShopImport_Busy";

        public Guid ShopImportId { get; set; }

        /// <summary>
        /// Set by the tenant filter on save
        /// </summary>
        public string TenantId { get; set; }

        /// <summary>Where it came from: "file", "shopify", "square-account"...</summary>
        public string Source { get; set; }

        public string? FileName { get; set; }

        /// <summary>One of <see cref="ShopImportStatuses"/></summary>
        public string Status { get; set; } = ShopImportStatuses.Checking;

        /// <summary>The file's headings, in order: ["Title", "Price"]</summary>
        public string HeadingsJson { get; set; }

        /// <summary>A mark of the headings, so the next file like it is matched the way this one was</summary>
        public string HeadingsKey { get; set; }

        /// <summary>Which column is which field, and how sure that is</summary>
        public string MappingJson { get; set; }

        /// <summary>Its owner looked the matching over and started the import with it</summary>
        public bool MappingUsed { get; set; }

        /// <summary>What the owner chose: duplicates, stock, location, hidden or on the site</summary>
        public string OptionsJson { get; set; }

        /// <summary>The assistant's suggestions, none of them applied until accepted</summary>
        public string? SuggestionsJson { get; set; }

        public int Items { get; set; }
        public int Added { get; set; }
        public int Updated { get; set; }
        public int Skipped { get; set; }
        public int Failed { get; set; }

        /// <summary>Who started it: a member's name</summary>
        public string? By { get; set; }

        public DateTimeOffset CreatedAt { get; set; }
        public DateTimeOffset? StartedAt { get; set; }

        /// <summary>When it last got something done, so one that stopped can be set going again</summary>
        public DateTimeOffset? StepAt { get; set; }
        public DateTimeOffset? FinishedAt { get; set; }
        public DateTimeOffset? UndoneAt { get; set; }

        public class Configuration : IEntityTypeConfiguration<ShopImport>
        {
            public void Configure(EntityTypeBuilder<ShopImport> builder)
            {
                builder.HasKey(k => k.ShopImportId);
                builder.Property(e => e.ShopImportId).ValueGeneratedNever();
                builder.Property(e => e.Source).IsRequired().HasMaxLength(32);
                builder.Property(e => e.FileName).HasMaxLength(MaxFileNameLength);
                // Checked as it saves, so an import started, dropped or undone twice at once is done once
                builder.Property(e => e.Status).IsRequired().HasMaxLength(16).IsConcurrencyToken();
                builder.Property(e => e.HeadingsJson).IsRequired();
                builder.Property(e => e.HeadingsKey).IsRequired().HasMaxLength(HeadingsKeyLength);
                builder.Property(e => e.MappingJson).IsRequired();
                builder.Property(e => e.OptionsJson).IsRequired();
                builder.Property(e => e.By).HasMaxLength(256);

                builder.HasIndex(["TenantId", nameof(CreatedAt)]).HasDatabaseName("IX_ShopImport_Created");
                builder.HasIndex(["TenantId", nameof(HeadingsKey)]).HasDatabaseName("IX_ShopImport_Headings");
                // One at a time for a site
                builder.HasIndex(["TenantId"]).IsUnique().HasFilter("[Status] = N'running'").HasDatabaseName(BusyIndex);

                builder.ToTable("ShopImport");
                builder.IsMultiTenant();
            }
        }
    }

    public static class ShopImportRowStates
    {
        public const string Waiting = "waiting";
        public const string Added = "added";
        public const string Updated = "updated";
        public const string Skipped = "skipped";
        public const string Failed = "failed";
    }

    /// <summary>One row of the file. Several make one item when it comes in choices.</summary>
    public class ShopImportRow
    {
        public const int MaxReasonLength = 400;

        public Guid ShopImportRowId { get; set; }

        /// <summary>
        /// Set by the tenant filter on save
        /// </summary>
        public string TenantId { get; set; }

        public Guid ShopImportId { get; set; }

        /// <summary>Its row in the file, as a spreadsheet numbers them</summary>
        public int Number { get; set; }

        /// <summary>Which item of the import it is part of, counted from 0. Set when the import is started.</summary>
        public int Item { get; set; }

        /// <summary>What was in it, in the order of the headings</summary>
        public string CellsJson { get; set; }

        /// <summary>What was put right on the Check page, by column: { "3": "12.50" }. Read in place of the cell.</summary>
        public string? FixesJson { get; set; }

        /// <summary>One of <see cref="ShopImportRowStates"/></summary>
        public string State { get; set; } = ShopImportRowStates.Waiting;

        public string? Reason { get; set; }

        public Guid? ShopItemId { get; set; }

        /// <summary>A mark of what the item said when it was added, so undoing leaves one that was edited since</summary>
        public string? Fingerprint { get; set; }

        public class Configuration : IEntityTypeConfiguration<ShopImportRow>
        {
            public void Configure(EntityTypeBuilder<ShopImportRow> builder)
            {
                builder.HasKey(k => k.ShopImportRowId);
                builder.Property(e => e.ShopImportRowId).ValueGeneratedNever();
                builder.Property(e => e.CellsJson).IsRequired();
                // Checked as it saves, so two workers handed the same piece of work can't both add an item
                builder.Property(e => e.State).IsRequired().HasMaxLength(16).IsConcurrencyToken();
                builder.Property(e => e.Reason).HasMaxLength(MaxReasonLength);
                builder.Property(e => e.Fingerprint).HasMaxLength(64);

                builder.HasIndex(["TenantId", nameof(ShopImportId), nameof(Number)]).IsUnique().HasDatabaseName("AK_ShopImportRow_Number");
                builder.HasIndex(["TenantId", nameof(ShopImportId), nameof(State), nameof(Item)]).HasDatabaseName("IX_ShopImportRow_State");

                builder.ToTable("ShopImportRow");
                builder.IsMultiTenant();
            }
        }
    }

    public static class ShopImportPhotoStates
    {
        public const string Waiting = "waiting";
        public const string Added = "added";
        public const string Failed = "failed";
    }

    /// <summary>A photo an import was given the address of, fetched after its item is in</summary>
    public class ShopImportPhoto
    {
        public const int MaxUrlLength = 2000;

        public Guid ShopImportPhotoId { get; set; }

        /// <summary>
        /// Set by the tenant filter on save
        /// </summary>
        public string TenantId { get; set; }

        public Guid ShopImportId { get; set; }
        public Guid ShopItemId { get; set; }

        public string Url { get; set; }
        public string? Alt { get; set; }
        public int SortOrder { get; set; }

        /// <summary>One of <see cref="ShopImportPhotoStates"/></summary>
        public string State { get; set; } = ShopImportPhotoStates.Waiting;
        public string? Reason { get; set; }
        public int Tries { get; set; }

        /// <summary>The photo it became</summary>
        public Guid? PhotoId { get; set; }

        public class Configuration : IEntityTypeConfiguration<ShopImportPhoto>
        {
            public void Configure(EntityTypeBuilder<ShopImportPhoto> builder)
            {
                builder.HasKey(k => k.ShopImportPhotoId);
                builder.Property(e => e.ShopImportPhotoId).ValueGeneratedNever();
                builder.Property(e => e.Url).IsRequired().HasMaxLength(MaxUrlLength);
                builder.Property(e => e.Alt).HasMaxLength(300);
                builder.Property(e => e.State).IsRequired().HasMaxLength(16);
                builder.Property(e => e.Reason).HasMaxLength(ShopImportRow.MaxReasonLength);

                builder.HasIndex(["TenantId", nameof(ShopImportId), nameof(State)]).HasDatabaseName("IX_ShopImportPhoto_State");

                builder.ToTable("ShopImportPhoto");
                builder.IsMultiTenant();
            }
        }
    }
}
