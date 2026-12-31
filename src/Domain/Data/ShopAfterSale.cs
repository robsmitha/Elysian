using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Elysian.Domain.Data
{
    /// <summary>
    /// Part of an order that was sent, or all of it, with its own tracking
    /// (elysian-platform docs/plans/shop-buying-orders-and-offers.md). An order sent before there were parcels
    /// has none: its tracking is on the order itself.
    /// </summary>
    public class ShopParcel
    {
        public const int UndoMinutes = 60;
        public const string RequestIndex = "AK_ShopParcel_Request";

        public Guid ShopParcelId { get; set; }

        /// <summary>
        /// Set by the tenant filter on save
        /// </summary>
        public string TenantId { get; set; }

        public Guid ShopOrderId { get; set; }

        /// <summary>1 for an order's first, and so on</summary>
        public int Number { get; set; }

        /// <summary>One of <see cref="ShopSetting.Carriers"/></summary>
        public string? Carrier { get; set; }
        public string? TrackingNumber { get; set; }
        public DateTimeOffset SentAt { get; set; }
        public string? By { get; set; }
        public string RequestKey { get; set; }

        public ICollection<ShopParcelLine> Lines { get; set; } = [];

        public class Configuration : IEntityTypeConfiguration<ShopParcel>
        {
            public void Configure(EntityTypeBuilder<ShopParcel> builder)
            {
                builder.HasKey(k => k.ShopParcelId);
                builder.Property(e => e.ShopParcelId).ValueGeneratedNever();
                builder.Property(e => e.Carrier).HasMaxLength(16);
                builder.Property(e => e.TrackingNumber).HasMaxLength(64);
                builder.Property(e => e.By).HasMaxLength(120);
                builder.Property(e => e.RequestKey).IsRequired().HasMaxLength(64);
                builder.HasIndex(["TenantId", nameof(RequestKey)]).IsUnique().HasDatabaseName(RequestIndex);
                builder.HasIndex(["TenantId", nameof(ShopOrderId), nameof(Number)]).IsUnique().HasDatabaseName("AK_ShopParcel_Number");
                builder.HasMany(e => e.Lines).WithOne().HasForeignKey(l => l.ShopParcelId).OnDelete(DeleteBehavior.Cascade);
                builder.ToTable("ShopParcel");
                builder.IsMultiTenant();
            }
        }
    }

    public class ShopParcelLine
    {
        public Guid ShopParcelLineId { get; set; }

        /// <summary>
        /// Set by the tenant filter on save
        /// </summary>
        public string TenantId { get; set; }

        public Guid ShopParcelId { get; set; }
        public Guid ShopOrderLineId { get; set; }

        /// <summary>As the order had it when it was sent: a line can be changed or taken out afterwards</summary>
        public string Name { get; set; }
        public string? Options { get; set; }
        public int Quantity { get; set; }

        public class Configuration : IEntityTypeConfiguration<ShopParcelLine>
        {
            public void Configure(EntityTypeBuilder<ShopParcelLine> builder)
            {
                builder.HasKey(k => k.ShopParcelLineId);
                builder.Property(e => e.ShopParcelLineId).ValueGeneratedNever();
                builder.Property(e => e.Name).IsRequired().HasMaxLength(Invoice.MaxLineLength);
                builder.Property(e => e.Options).HasMaxLength(400);
                builder.ToTable("ShopParcelLine");
                builder.IsMultiTenant();
            }
        }
    }

    public static class ShopOrderChangeStatuses
    {
        /// <summary>It costs more, and the customer hasn't paid the difference yet. The order is as it was.</summary>
        public const string Waiting = "waiting";

        /// <summary>Made: the order is what it says</summary>
        public const string Done = "done";

        /// <summary>Called off by the shop, or never paid for. The order was never changed.</summary>
        public const string Dropped = "dropped";
    }

    /// <summary>
    /// A change to what is in an order. One that costs more is made only when the difference has been paid:
    /// until then what it adds is held and the order stays as it was.
    /// </summary>
    public class ShopOrderChange
    {
        /// <summary>How long the customer has to pay. Stripe keeps a page open for at most a day.</summary>
        public const int HoldMinutes = (24 * 60) - 10;
        public const string OpenIndex = "AK_ShopOrderChange_Open";
        public const string RequestIndex = "AK_ShopOrderChange_Request";

        public Guid ShopOrderChangeId { get; set; }

        /// <summary>
        /// Set by the tenant filter on save
        /// </summary>
        public string TenantId { get; set; }

        public Guid ShopOrderId { get; set; }

        /// <summary>One of <see cref="ShopOrderChangeStatuses"/>. Checked as it is saved.</summary>
        public string Status { get; set; } = ShopOrderChangeStatuses.Waiting;

        /// <summary>What is taken out: [{ lineId, quantity }]</summary>
        public string? OutJson { get; set; }

        /// <summary>What is put in, priced as it was when the change was asked for</summary>
        public string? InJson { get; set; }

        /// <summary>What the order comes to with it, less what it came to without: below zero is owed to the customer</summary>
        public long DifferenceCents { get; set; }

        /// <summary>The platform's share of the difference, when it is paid</summary>
        public long PlatformFeeCents { get; set; }

        /// <summary>The return it is an exchange for</summary>
        public Guid? ShopReturnCaseId { get; set; }

        public string? Reason { get; set; }
        public DateTimeOffset RequestedAt { get; set; }
        public string? By { get; set; }
        public DateTimeOffset? HoldEndsAt { get; set; }
        public DateTimeOffset? EndedAt { get; set; }
        public string RequestKey { get; set; }

        public class Configuration : IEntityTypeConfiguration<ShopOrderChange>
        {
            public void Configure(EntityTypeBuilder<ShopOrderChange> builder)
            {
                ConfigureColumns(builder);
                builder.IsMultiTenant();
            }

            /// <summary>
            /// Shared with PlatformContext, which maps the same table without the tenant filter
            /// </summary>
            public static void ConfigureColumns(EntityTypeBuilder<ShopOrderChange> builder)
            {
                builder.Property(e => e.TenantId).IsRequired().HasMaxLength(64);
                builder.HasKey(k => k.ShopOrderChangeId);
                builder.Property(e => e.ShopOrderChangeId).ValueGeneratedNever();
                builder.Property(e => e.Status).IsRequired().HasMaxLength(16).IsConcurrencyToken();
                builder.Property(e => e.Reason).HasMaxLength(ShopOrder.MaxNoteLength);
                builder.Property(e => e.By).HasMaxLength(120);
                builder.Property(e => e.RequestKey).IsRequired().HasMaxLength(64);
                builder.HasIndex(["TenantId", nameof(RequestKey)]).IsUnique().HasDatabaseName(RequestIndex);
                // One change at a time waits to be paid for
                builder.HasIndex(["TenantId", nameof(ShopOrderId)]).IsUnique().HasFilter("[Status] = N'waiting'").HasDatabaseName(OpenIndex);
                // The sweep, outside any tenant
                builder.HasIndex(e => new { e.Status, e.HoldEndsAt }).HasDatabaseName("IX_ShopOrderChange_Hold");
                builder.ToTable("ShopOrderChange");
            }
        }
    }

    public static class ShopReturnStatuses
    {
        /// <summary>The customer is sending it, or bringing it in</summary>
        public const string Waiting = "waiting";

        /// <summary>Finished: it was looked at, and money or another one was given for it</summary>
        public const string Done = "done";
        public const string Dropped = "dropped";
    }

    public static class ShopReturnWants
    {
        public const string Money = "money";

        /// <summary>The same thing again</summary>
        public const string Another = "another";

        /// <summary>Something else in its place</summary>
        public const string Other = "other";
        public static readonly IReadOnlyList<string> All = [Money, Another, Other];
    }

    public static class ShopReturnOutcomes
    {
        /// <summary>Back on the shelf to be sold</summary>
        public const string Shelf = "shelf";

        /// <summary>Kept, and not for sale</summary>
        public const string Damaged = "damaged";

        /// <summary>Thrown away, or never sent back</summary>
        public const string Gone = "gone";
        public static readonly IReadOnlyList<string> All = [Shelf, Damaged, Gone];
    }

    /// <summary>Things a customer is giving back, and what they want for them</summary>
    public class ShopReturnCase
    {
        public const string OpenIndex = "AK_ShopReturnCase_Open";
        public const string RequestIndex = "AK_ShopReturnCase_Request";

        public Guid ShopReturnCaseId { get; set; }

        /// <summary>
        /// Set by the tenant filter on save
        /// </summary>
        public string TenantId { get; set; }

        public Guid ShopOrderId { get; set; }

        /// <summary>One of <see cref="ShopReturnStatuses"/>. Checked as it is saved.</summary>
        public string Status { get; set; } = ShopReturnStatuses.Waiting;

        /// <summary>One of <see cref="ShopReturnWants"/></summary>
        public string Wants { get; set; } = ShopReturnWants.Money;
        public string? Reason { get; set; }
        public string? Carrier { get; set; }
        public string? TrackingNumber { get; set; }

        /// <summary>The money or the replacement was given before the things came back</summary>
        public bool SettledEarly { get; set; }

        /// <summary>Kept back from the refund, and why; the customer is told</summary>
        public long KeptCents { get; set; }
        public string? KeptWhy { get; set; }

        public long RefundedCents { get; set; }
        public DateTimeOffset StartedAt { get; set; }
        public string? By { get; set; }
        public DateTimeOffset? EndedAt { get; set; }
        public string RequestKey { get; set; }

        public ICollection<ShopReturnLine> Lines { get; set; } = [];

        public class Configuration : IEntityTypeConfiguration<ShopReturnCase>
        {
            public void Configure(EntityTypeBuilder<ShopReturnCase> builder)
            {
                builder.HasKey(k => k.ShopReturnCaseId);
                builder.Property(e => e.ShopReturnCaseId).ValueGeneratedNever();
                builder.Property(e => e.Status).IsRequired().HasMaxLength(16).IsConcurrencyToken();
                builder.Property(e => e.Wants).IsRequired().HasMaxLength(16);
                builder.Property(e => e.Reason).HasMaxLength(ShopOrder.MaxNoteLength);
                builder.Property(e => e.Carrier).HasMaxLength(16);
                builder.Property(e => e.TrackingNumber).HasMaxLength(64);
                builder.Property(e => e.KeptWhy).HasMaxLength(200);
                builder.Property(e => e.By).HasMaxLength(120);
                builder.Property(e => e.RequestKey).IsRequired().HasMaxLength(64);
                builder.HasIndex(["TenantId", nameof(RequestKey)]).IsUnique().HasDatabaseName(RequestIndex);
                builder.HasIndex(["TenantId", nameof(ShopOrderId)]).IsUnique().HasFilter("[Status] = N'waiting'").HasDatabaseName(OpenIndex);
                builder.HasMany(e => e.Lines).WithOne().HasForeignKey(l => l.ShopReturnCaseId).OnDelete(DeleteBehavior.Cascade);
                builder.ToTable("ShopReturnCase");
                builder.IsMultiTenant();
            }
        }
    }

    public class ShopReturnLine
    {
        public Guid ShopReturnLineId { get; set; }

        /// <summary>
        /// Set by the tenant filter on save
        /// </summary>
        public string TenantId { get; set; }

        public Guid ShopReturnCaseId { get; set; }
        public Guid ShopOrderLineId { get; set; }
        public Guid ShopVariantId { get; set; }
        public string Name { get; set; }
        public string? Options { get; set; }
        public int Quantity { get; set; }

        /// <summary>One of <see cref="ShopReturnOutcomes"/>, once it has been looked at</summary>
        public string? Outcome { get; set; }

        public class Configuration : IEntityTypeConfiguration<ShopReturnLine>
        {
            public void Configure(EntityTypeBuilder<ShopReturnLine> builder)
            {
                builder.HasKey(k => k.ShopReturnLineId);
                builder.Property(e => e.ShopReturnLineId).ValueGeneratedNever();
                builder.Property(e => e.Name).IsRequired().HasMaxLength(Invoice.MaxLineLength);
                builder.Property(e => e.Options).HasMaxLength(400);
                builder.Property(e => e.Outcome).HasMaxLength(16);
                builder.ToTable("ShopReturnLine");
                builder.IsMultiTenant();
            }
        }
    }

    /// <summary>
    /// An offer that is once per customer, used: the unique index is what stops two orders made in the same
    /// moment from both having it. Deleted when the order it was used on never happened.
    /// </summary>
    public class ShopOfferUse
    {
        public const string OnceIndex = "AK_ShopOfferUse_Once";

        public Guid ShopOfferUseId { get; set; }

        /// <summary>
        /// Set by the tenant filter on save
        /// </summary>
        public string TenantId { get; set; }

        public Guid ShopDiscountId { get; set; }
        public Guid ShopOrderId { get; set; }
        public string Email { get; set; }
        public DateTimeOffset At { get; set; }

        public class Configuration : IEntityTypeConfiguration<ShopOfferUse>
        {
            public void Configure(EntityTypeBuilder<ShopOfferUse> builder)
            {
                builder.HasKey(k => k.ShopOfferUseId);
                builder.Property(e => e.ShopOfferUseId).ValueGeneratedNever();
                builder.Property(e => e.Email).IsRequired().HasMaxLength(254);
                builder.HasIndex(["TenantId", nameof(ShopDiscountId), nameof(Email)]).IsUnique().HasDatabaseName(OnceIndex);
                builder.HasIndex(["TenantId", nameof(ShopOrderId)]).HasDatabaseName("IX_ShopOfferUse_Order");
                builder.ToTable("ShopOfferUse");
                builder.IsMultiTenant();
            }
        }
    }
}
