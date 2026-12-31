using Elysian.Domain.Seedwork;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Elysian.Domain.Data
{
    /// <summary>
    /// Someone a shop buys from (elysian-platform docs/plans/shop-buying-orders-and-offers.md). Their name is
    /// copied onto each order made to them, so an old one still reads right.
    /// </summary>
    public class ShopSupplier : AuditableEntity
    {
        public const int MaxPerSite = 200;
        public const int MaxNameLength = 120;
        public const int MaxNoteLength = 500;
        public const int MaxLeadDays = 365;
        public const int MaxCodeLength = 64;

        public Guid ShopSupplierId { get; set; }

        /// <summary>
        /// Set by the tenant filter on save
        /// </summary>
        public string TenantId { get; set; }

        public string Name { get; set; }
        public string? Email { get; set; }
        public string? Phone { get; set; }

        /// <summary>How many days they usually take; null when nobody has said</summary>
        public int? LeadDays { get; set; }

        /// <summary>The least they will deliver for; null for no least</summary>
        public long? MinimumCents { get; set; }

        public string? Note { get; set; }

        public class Configuration : AuditableEntityConfiguration<ShopSupplier>
        {
            public override void Configure(EntityTypeBuilder<ShopSupplier> builder)
            {
                base.Configure(builder);
                builder.HasKey(k => k.ShopSupplierId);
                builder.Property(e => e.ShopSupplierId).ValueGeneratedNever();
                builder.Property(e => e.Name).IsRequired().HasMaxLength(MaxNameLength);
                builder.Property(e => e.Email).HasMaxLength(254);
                builder.Property(e => e.Phone).HasMaxLength(40);
                builder.Property(e => e.Note).HasMaxLength(MaxNoteLength);

                builder.HasIndex(["TenantId", nameof(Name)]).IsUnique().HasFilter("[IsDeleted] = 0").HasDatabaseName("AK_ShopSupplier_Name");

                builder.ToTable("ShopSupplier");
                builder.IsMultiTenant();
            }
        }
    }

    public static class ShopPurchaseStatuses
    {
        public const string Draft = "draft";

        /// <summary>Sent to the supplier, and none of it here yet</summary>
        public const string Ordered = "ordered";

        /// <summary>Some of it is here</summary>
        public const string Partly = "partly";

        /// <summary>All of it is here, or the shop said the rest isn't coming</summary>
        public const string Done = "done";
        public const string Cancelled = "cancelled";

        /// <summary>What a supplier still owes the shop</summary>
        public static readonly IReadOnlyList<string> Coming = [Ordered, Partly];
        public static readonly IReadOnlyList<string> Open = [Draft, Ordered, Partly];
    }

    /// <summary>An order a shop makes to a supplier, for one of its locations</summary>
    public class ShopPurchase : AuditableEntity
    {
        public const int MaxLines = 200;
        public const int MaxInvoiceLength = 60;
        public const string NumberIndex = "AK_ShopPurchase_Number";
        public const string RequestIndex = "AK_ShopPurchase_Request";
        public const int FirstNumber = 101;

        /// <summary>The name its numbers are counted under, in <see cref="ShopSequence"/></summary>
        public const string Sequence = "purchases";

        public Guid ShopPurchaseId { get; set; }

        /// <summary>
        /// Set by the tenant filter on save
        /// </summary>
        public string TenantId { get; set; }

        public int Number { get; set; }
        public Guid ShopSupplierId { get; set; }
        public string SupplierName { get; set; }
        public Guid BusinessLocationId { get; set; }

        /// <summary>One of <see cref="ShopPurchaseStatuses"/>. Checked as it is saved.</summary>
        public string Status { get; set; } = ShopPurchaseStatuses.Draft;

        /// <summary>What the shop says to the supplier on it</summary>
        public string? Note { get; set; }

        public DateTimeOffset? SentAt { get; set; }
        public string? SentBy { get; set; }

        /// <summary>The address it was emailed to; null when the shop ordered another way</summary>
        public string? EmailedTo { get; set; }

        /// <summary>The email couldn't be sent</summary>
        public bool EmailFailed { get; set; }

        public DateOnly? ExpectedOn { get; set; }

        /// <summary>The number on the supplier's own invoice</summary>
        public string? TheirInvoice { get; set; }

        public DateTimeOffset? ClosedAt { get; set; }

        /// <summary>Made up by the admin app for one press of the button</summary>
        public string? ClientRequestId { get; set; }

        public ICollection<ShopPurchaseLine> Lines { get; set; } = [];

        public class Configuration : AuditableEntityConfiguration<ShopPurchase>
        {
            public override void Configure(EntityTypeBuilder<ShopPurchase> builder)
            {
                base.Configure(builder);
                builder.HasKey(k => k.ShopPurchaseId);
                builder.Property(e => e.ShopPurchaseId).ValueGeneratedNever();
                builder.Property(e => e.SupplierName).IsRequired().HasMaxLength(ShopSupplier.MaxNameLength);
                builder.Property(e => e.Status).IsRequired().HasMaxLength(16).IsConcurrencyToken();
                builder.Property(e => e.Note).HasMaxLength(ShopSupplier.MaxNoteLength);
                builder.Property(e => e.SentBy).HasMaxLength(120);
                builder.Property(e => e.EmailedTo).HasMaxLength(254);
                builder.Property(e => e.TheirInvoice).HasMaxLength(MaxInvoiceLength);
                builder.Property(e => e.ClientRequestId).HasMaxLength(64);

                builder.HasIndex(["TenantId", nameof(Number)]).IsUnique().HasDatabaseName(NumberIndex);
                builder.HasIndex(["TenantId", nameof(ClientRequestId)]).IsUnique().HasFilter("[ClientRequestId] IS NOT NULL").HasDatabaseName(RequestIndex);
                builder.HasIndex(["TenantId", nameof(Status), nameof(BusinessLocationId)]).HasDatabaseName("IX_ShopPurchase_Status");
                builder.HasMany(e => e.Lines).WithOne(l => l.Purchase).HasForeignKey(l => l.ShopPurchaseId).OnDelete(DeleteBehavior.Cascade);

                builder.ToTable("ShopPurchase");
                builder.IsMultiTenant();
            }
        }
    }

    public class ShopPurchaseLine
    {
        public Guid ShopPurchaseLineId { get; set; }

        /// <summary>
        /// Set by the tenant filter on save
        /// </summary>
        public string TenantId { get; set; }

        public Guid ShopPurchaseId { get; set; }
        public ShopPurchase Purchase { get; set; }

        public Guid ShopItemId { get; set; }
        public Guid ShopVariantId { get; set; }
        public string Name { get; set; }
        public string? Options { get; set; }

        /// <summary>The supplier's own code for it</summary>
        public string? Code { get; set; }

        public int Quantity { get; set; }
        public long? CostCents { get; set; }

        /// <summary>How many have come, the damaged ones among them. Can pass what was ordered.</summary>
        public int Arrived { get; set; }
        public int Damaged { get; set; }
        public int SortOrder { get; set; }

        public class Configuration : IEntityTypeConfiguration<ShopPurchaseLine>
        {
            public void Configure(EntityTypeBuilder<ShopPurchaseLine> builder)
            {
                builder.HasKey(k => k.ShopPurchaseLineId);
                builder.Property(e => e.ShopPurchaseLineId).ValueGeneratedNever();
                builder.Property(e => e.Name).IsRequired().HasMaxLength(ShopItem.MaxNameLength);
                builder.Property(e => e.Options).HasMaxLength(400);
                builder.Property(e => e.Code).HasMaxLength(ShopSupplier.MaxCodeLength);
                builder.HasIndex(["TenantId", nameof(ShopVariantId)]).HasDatabaseName("IX_ShopPurchaseLine_Variant");
                builder.ToTable("ShopPurchaseLine");
                builder.IsMultiTenant();
            }
        }
    }

    /// <summary>One delivery against a supplier order. An order can come in several.</summary>
    public class ShopReceipt
    {
        public const string RequestIndex = "AK_ShopReceipt_Request";

        public Guid ShopReceiptId { get; set; }

        /// <summary>
        /// Set by the tenant filter on save
        /// </summary>
        public string TenantId { get; set; }

        public Guid ShopPurchaseId { get; set; }
        public DateTimeOffset At { get; set; }
        public string? By { get; set; }

        /// <summary>Made by the page for one press of the button: the same delivery sent again is received once</summary>
        public string RequestKey { get; set; }

        public ICollection<ShopReceiptLine> Lines { get; set; } = [];

        public class Configuration : IEntityTypeConfiguration<ShopReceipt>
        {
            public void Configure(EntityTypeBuilder<ShopReceipt> builder)
            {
                builder.HasKey(k => k.ShopReceiptId);
                builder.Property(e => e.ShopReceiptId).ValueGeneratedNever();
                builder.Property(e => e.By).HasMaxLength(120);
                builder.Property(e => e.RequestKey).IsRequired().HasMaxLength(ShopStockMove.MaxKeyLength);
                builder.HasIndex(["TenantId", nameof(RequestKey)]).IsUnique().HasDatabaseName(RequestIndex);
                builder.HasIndex(["TenantId", nameof(ShopPurchaseId)]).HasDatabaseName("IX_ShopReceipt_Purchase");
                builder.HasMany(e => e.Lines).WithOne().HasForeignKey(l => l.ShopReceiptId).OnDelete(DeleteBehavior.Cascade);
                builder.ToTable("ShopReceipt");
                builder.IsMultiTenant();
            }
        }
    }

    public class ShopReceiptLine
    {
        public Guid ShopReceiptLineId { get; set; }

        /// <summary>
        /// Set by the tenant filter on save
        /// </summary>
        public string TenantId { get; set; }

        public Guid ShopReceiptId { get; set; }
        public Guid ShopPurchaseLineId { get; set; }

        /// <summary>How many came, the damaged ones among them</summary>
        public int Arrived { get; set; }
        public int Damaged { get; set; }
        public long? CostCents { get; set; }

        public class Configuration : IEntityTypeConfiguration<ShopReceiptLine>
        {
            public void Configure(EntityTypeBuilder<ShopReceiptLine> builder)
            {
                builder.HasKey(k => k.ShopReceiptLineId);
                builder.Property(e => e.ShopReceiptLineId).ValueGeneratedNever();
                builder.ToTable("ShopReceiptLine");
                builder.IsMultiTenant();
            }
        }
    }

    public static class ShopCountStatuses
    {
        public const string Open = "open";

        /// <summary>Its differences were put in stock</summary>
        public const string Done = "done";

        /// <summary>Left without changing anything</summary>
        public const string Dropped = "dropped";
    }

    public static class ShopCountScopes
    {
        public const string All = "all";
        public const string Category = "category";
        public const string Supplier = "supplier";
        public static readonly IReadOnlyList<string> Every = [All, Category, Supplier];
    }

    /// <summary>
    /// A count of what is on one location's shelves, made over an hour or a day by one person or several.
    /// Nothing in stock changes until it is approved, and then only by the differences found, so what was
    /// sold meanwhile is still sold.
    /// </summary>
    public class ShopCount
    {
        public const int KeepOpenDays = 30;
        public const string OpenIndex = "AK_ShopCount_Open";

        public Guid ShopCountId { get; set; }

        /// <summary>
        /// Set by the tenant filter on save
        /// </summary>
        public string TenantId { get; set; }

        public Guid BusinessLocationId { get; set; }

        /// <summary>One of <see cref="ShopCountScopes"/>, and which one</summary>
        public string Scope { get; set; } = ShopCountScopes.All;
        public Guid? ScopeId { get; set; }
        public string ScopeName { get; set; }

        /// <summary>One of <see cref="ShopCountStatuses"/>. Checked as it is saved.</summary>
        public string Status { get; set; } = ShopCountStatuses.Open;

        public DateTimeOffset StartedAt { get; set; }
        public string? StartedBy { get; set; }
        public DateTimeOffset? EndedAt { get; set; }
        public string? EndedBy { get; set; }

        public class Configuration : IEntityTypeConfiguration<ShopCount>
        {
            public void Configure(EntityTypeBuilder<ShopCount> builder)
            {
                builder.HasKey(k => k.ShopCountId);
                builder.Property(e => e.ShopCountId).ValueGeneratedNever();
                builder.Property(e => e.Scope).IsRequired().HasMaxLength(16);
                builder.Property(e => e.ScopeName).IsRequired().HasMaxLength(ShopSupplier.MaxNameLength);
                builder.Property(e => e.Status).IsRequired().HasMaxLength(16).IsConcurrencyToken();
                builder.Property(e => e.StartedBy).HasMaxLength(120);
                builder.Property(e => e.EndedBy).HasMaxLength(120);
                // One count at a time for a location
                builder.HasIndex(["TenantId", nameof(BusinessLocationId)]).IsUnique().HasFilter("[Status] = N'open'").HasDatabaseName(OpenIndex);
                builder.HasIndex(["TenantId", nameof(StartedAt)]).HasDatabaseName("IX_ShopCount_Started");
                builder.ToTable("ShopCount");
                builder.IsMultiTenant();
            }
        }
    }

    /// <summary>
    /// So many of one thing found in one place, by one person. The same thing found in two places is two
    /// entries, and they add up.
    /// </summary>
    public class ShopCountEntry
    {
        public const string RequestIndex = "AK_ShopCountEntry_Request";

        public Guid ShopCountEntryId { get; set; }

        /// <summary>
        /// Set by the tenant filter on save
        /// </summary>
        public string TenantId { get; set; }

        public Guid ShopCountId { get; set; }
        public Guid ShopVariantId { get; set; }
        public int Quantity { get; set; }

        /// <summary>How many the shelf should have held at that moment; null for a thing that wasn't being counted</summary>
        public int? Expected { get; set; }

        public DateTimeOffset At { get; set; }
        public string? By { get; set; }
        public string RequestKey { get; set; }

        public class Configuration : IEntityTypeConfiguration<ShopCountEntry>
        {
            public void Configure(EntityTypeBuilder<ShopCountEntry> builder)
            {
                builder.HasKey(k => k.ShopCountEntryId);
                builder.Property(e => e.ShopCountEntryId).ValueGeneratedNever();
                builder.Property(e => e.By).HasMaxLength(120);
                builder.Property(e => e.RequestKey).IsRequired().HasMaxLength(ShopStockMove.MaxKeyLength);
                builder.HasIndex(["TenantId", nameof(RequestKey), nameof(ShopVariantId)]).IsUnique().HasDatabaseName(RequestIndex);
                builder.HasIndex(["TenantId", nameof(ShopCountId), nameof(ShopVariantId)]).HasDatabaseName("IX_ShopCountEntry_Count");
                builder.ToTable("ShopCountEntry");
                builder.IsMultiTenant();
            }
        }
    }

    /// <summary>
    /// Someone who asked to be told when a thing is back. They are told once, and the row is deleted: it is
    /// not a mailing list.
    /// </summary>
    public class ShopStockWatch
    {
        public const int KeepDays = 180;
        public const int MaxADay = 20;
        public const string OnceIndex = "AK_ShopStockWatch_Once";

        public Guid ShopStockWatchId { get; set; }

        /// <summary>
        /// Set by the tenant filter on save
        /// </summary>
        public string TenantId { get; set; }

        public Guid ShopItemId { get; set; }
        public Guid ShopVariantId { get; set; }
        public string Email { get; set; }
        public DateTimeOffset CreatedAt { get; set; }

        /// <summary>When it was first seen to be back. They are told the next time round, if it still is.</summary>
        public DateTimeOffset? BackAt { get; set; }

        /// <summary>Set as the email is about to go, so that one that stops half way is never sent twice</summary>
        public DateTimeOffset? ToldAt { get; set; }

        public class Configuration : IEntityTypeConfiguration<ShopStockWatch>
        {
            public void Configure(EntityTypeBuilder<ShopStockWatch> builder)
            {
                builder.HasKey(k => k.ShopStockWatchId);
                builder.Property(e => e.ShopStockWatchId).ValueGeneratedNever();
                builder.Property(e => e.Email).IsRequired().HasMaxLength(254);
                builder.HasIndex(["TenantId", nameof(ShopVariantId), nameof(Email)]).IsUnique().HasDatabaseName(OnceIndex);
                builder.HasIndex(["TenantId", nameof(Email), nameof(CreatedAt)]).HasDatabaseName("IX_ShopStockWatch_Email");
                builder.ToTable("ShopStockWatch");
                builder.IsMultiTenant();
            }
        }
    }
}
