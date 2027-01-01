using Finbuckle.MultiTenant;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Elysian.Domain.Data
{
    /// <summary>
    /// Why a person owns or watches a stock, and what would change their mind (robsmitha.com docs/market-daily-plan.md,
    /// Release 2). What it says is in its versions: this row says which one is current. It stays after they sell, until
    /// they delete it.
    /// </summary>
    public class StockNote
    {
        public int StockNoteId { get; set; }

        /// <summary>The person's external (sign-in) id</summary>
        public string UserId { get; set; } = "";
        public string Symbol { get; set; } = "";

        /// <summary>The newest version's number, from 1</summary>
        public int CurrentVersion { get; set; }
        public DateTimeOffset CreatedAt { get; set; }
        public DateTimeOffset UpdatedAt { get; set; }

        public List<StockNoteVersion> Versions { get; set; } = [];

        public class Configuration : IEntityTypeConfiguration<StockNote>
        {
            public void Configure(EntityTypeBuilder<StockNote> builder)
            {
                builder.HasKey(n => n.StockNoteId);
                builder.Property(n => n.UserId).HasMaxLength(200).IsRequired();
                builder.Property(n => n.Symbol).HasMaxLength(16).IsRequired();
                builder.ToTable("StockNote").IsMultiTenant();
                builder.HasIndex(["TenantId", nameof(UserId), nameof(Symbol)]).IsUnique().HasDatabaseName("AK_StockNote_Tenant_User_Symbol");
            }
        }
    }

    /// <summary>
    /// What a note said from one save to the next. Written once and never changed: an edit adds the next version, so the
    /// person can see what they thought before the price moved. Their words are never logged or emailed.
    /// </summary>
    public class StockNoteVersion
    {
        /// <summary>The most characters in <see cref="Why"/>, and in <see cref="ChangeMind"/></summary>
        public const int MostWords = 1000;

        public int StockNoteVersionId { get; set; }
        public int StockNoteId { get; set; }
        public StockNote StockNote { get; set; } = null!;
        public string UserId { get; set; } = "";
        public int Version { get; set; }

        public string Why { get; set; } = "";

        /// <summary>What would change their mind</summary>
        public string ChangeMind { get; set; } = "";

        /// <summary>The checks code runs, as JSON; "[]" for none</summary>
        public string ChecksJson { get; set; } = "[]";

        /// <summary>The day to look at it again</summary>
        public DateOnly? ReviewOn { get; set; }
        public DateTimeOffset CreatedAt { get; set; }

        public class Configuration : IEntityTypeConfiguration<StockNoteVersion>
        {
            public void Configure(EntityTypeBuilder<StockNoteVersion> builder)
            {
                builder.HasKey(v => v.StockNoteVersionId);
                builder.Property(v => v.UserId).HasMaxLength(200).IsRequired();
                builder.Property(v => v.Why).HasMaxLength(MostWords).IsRequired();
                builder.Property(v => v.ChangeMind).HasMaxLength(MostWords).IsRequired();
                builder.Property(v => v.ChecksJson).HasMaxLength(2000).IsRequired();
                builder.HasOne(v => v.StockNote).WithMany(n => n.Versions).HasForeignKey(v => v.StockNoteId).OnDelete(DeleteBehavior.Cascade);
                builder.ToTable("StockNoteVersion").IsMultiTenant();
                builder.HasIndex(["TenantId", nameof(StockNoteId), nameof(Version)]).IsUnique().HasDatabaseName("AK_StockNoteVersion_Tenant_Note_Version");
            }
        }
    }

    /// <summary>
    /// A headline or filing passage the assistant labelled as supporting or going against what a person wrote about a
    /// stock (Release 5). The words are the item's own, found in its text by code; the person's aren't repeated here.
    /// </summary>
    public class StockNoteReading
    {
        public const int MostQuote = 400;

        public int StockNoteReadingId { get; set; }
        public int StockNoteId { get; set; }
        public StockNote StockNote { get; set; } = null!;
        public string UserId { get; set; } = "";

        /// <summary>The version of the note it was read against</summary>
        public int Version { get; set; }

        /// <summary>"headline", or a filing's form and item ("8-K 2.02")</summary>
        public string Kind { get; set; } = "";

        /// <summary>supports or contradicts: nothing is kept for an item that does neither</summary>
        public string Stance { get; set; } = "";
        public string Quote { get; set; } = "";
        public string Source { get; set; } = "";
        public DateOnly SourceDate { get; set; }
        public string? Url { get; set; }

        /// <summary>The market day whose evening it was read</summary>
        public DateOnly ReadOn { get; set; }
        public DateTimeOffset CreatedAt { get; set; }

        public class Configuration : IEntityTypeConfiguration<StockNoteReading>
        {
            public void Configure(EntityTypeBuilder<StockNoteReading> builder)
            {
                builder.HasKey(r => r.StockNoteReadingId);
                builder.Property(r => r.UserId).HasMaxLength(200).IsRequired();
                builder.Property(r => r.Kind).HasMaxLength(40).IsRequired();
                builder.Property(r => r.Stance).HasMaxLength(16).IsRequired();
                builder.Property(r => r.Quote).HasMaxLength(MostQuote).IsRequired();
                builder.Property(r => r.Source).HasMaxLength(60).IsRequired();
                builder.Property(r => r.Url).HasMaxLength(500);
                builder.HasOne(r => r.StockNote).WithMany().HasForeignKey(r => r.StockNoteId).OnDelete(DeleteBehavior.Cascade);
                builder.ToTable("StockNoteReading").IsMultiTenant();
                builder.HasIndex(["TenantId", nameof(StockNoteId), nameof(ReadOn)]).HasDatabaseName("IX_StockNoteReading_Tenant_Note_ReadOn");
            }
        }
    }
}
