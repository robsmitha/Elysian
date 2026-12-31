using Elysian.Domain.Seedwork;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Elysian.Domain.Data
{
    /// <summary>
    /// A heading a shop's things for sale are listed under: "Bread", "Bouquets", "Back issues". Each has a
    /// page on the site. One set for the whole site, whatever its locations
    /// (elysian-platform docs/plans/local-shops.md).
    /// </summary>
    public class ShopCategory : AuditableEntity
    {
        public const int MaxNameLength = 80;
        public const int MaxSlugLength = 80;
        public const int MaxDescriptionLength = 600;

        /// <summary>The most headings one site has, shown or not</summary>
        public const int MaxPerSite = 40;

        public Guid ShopCategoryId { get; set; }

        /// <summary>
        /// Set by the tenant filter on save
        /// </summary>
        public string TenantId { get; set; }

        /// <summary>The last part of its page's address: /shop/{slug}</summary>
        public string Slug { get; set; }

        public string Name { get; set; }

        public string? Description { get; set; }

        /// <summary>Hidden with everything under it: neither it nor its items are on the site</summary>
        public bool IsHidden { get; set; }

        public int SortOrder { get; set; }

        public class Configuration : AuditableEntityConfiguration<ShopCategory>
        {
            public override void Configure(EntityTypeBuilder<ShopCategory> builder)
            {
                base.Configure(builder);

                builder.HasKey(k => k.ShopCategoryId);
                builder.Property(e => e.ShopCategoryId).ValueGeneratedNever();
                builder.Property(e => e.Slug).IsRequired().HasMaxLength(MaxSlugLength);
                builder.Property(e => e.Name).IsRequired().HasMaxLength(MaxNameLength);
                builder.Property(e => e.Description).HasMaxLength(MaxDescriptionLength);

                builder.HasIndex(["TenantId", nameof(Slug)]).IsUnique().HasFilter("[IsDeleted] = 0").HasDatabaseName("AK_ShopCategory_Slug");
                builder.HasIndex(["TenantId", nameof(SortOrder)]).HasDatabaseName("IX_ShopCategory_Order");

                builder.IsMultiTenant();
                builder.ToTable("ShopCategory");
            }
        }
    }

    public static class ShopItemStatuses
    {
        /// <summary>Kept, and not on the site: how every item begins</summary>
        public const string Hidden = "hidden";

        /// <summary>On the site</summary>
        public const string Active = "active";

        public static readonly IReadOnlyList<string> All = [Hidden, Active];
    }

    /// <summary>What happens when a location has none of a thing left to sell</summary>
    public static class ShopWhenOut
    {
        /// <summary>It is sold out: how every item begins</summary>
        public const string Stop = "stop";

        /// <summary>Orders are still taken, and take longer to be ready</summary>
        public const string Continue = "continue";

        /// <summary>Orders are taken for a day to come</summary>
        public const string Preorder = "preorder";

        public static readonly IReadOnlyList<string> All = [Stop, Continue, Preorder];
    }

    /// <summary>Where a service is done</summary>
    public static class ShopServicePlaces
    {
        /// <summary>At the business's own location</summary>
        public const string Shop = "shop";

        /// <summary>At the customer's address, which the booking then asks for</summary>
        public const string Customer = "customer";

        /// <summary>Whichever the customer chooses</summary>
        public const string Either = "either";

        public static readonly IReadOnlyList<string> All = [Shop, Customer, Either];
    }

    public static class ShopItemKinds
    {
        /// <summary>Something handed over, delivered or posted</summary>
        public const string Good = "good";

        /// <summary>Something done at a time the customer books</summary>
        public const string Service = "service";

        public static readonly IReadOnlyList<string> All = [Good, Service];
    }

    /// <summary>
    /// One thing a shop sells. Its price, photos and words are the whole site's; what a location has of it is
    /// kept per location (<c>ShopStock</c>). What a customer chooses between (a size, a colour) is kept as
    /// <see cref="OptionsJson"/>, and each combination that can be bought is a <see cref="ShopVariant"/>: an
    /// item with nothing to choose has exactly one. Paid extras are <see cref="AddOnsJson"/>.
    /// </summary>
    public class ShopItem : AuditableEntity
    {
        public const int MaxNameLength = 120;
        public const int MaxSlugLength = 120;
        public const int MaxSummaryLength = 200;
        public const int MaxDescriptionLength = 4000;
        public const int MaxNoteLabelLength = 80;

        /// <summary>The most items one site has, on the site or not. Keeps what the edge holds for a list of them small.</summary>
        public const int MaxPerSite = 500;

        public const int MaxPhotos = 8;

        /// <summary>The most things to choose between: size, colour and one more</summary>
        public const int MaxOptionGroups = 3;

        public const int MaxOptionValues = 20;

        /// <summary>The most combinations of choices one item can be bought in</summary>
        public const int MaxVariants = 100;

        public const int MaxAddOnGroups = 5;

        public const int MaxAddOns = 20;

        /// <summary>The most one of anything costs: a typing slip of a few noughts is refused, not charged</summary>
        public const long MaxPriceCents = 100_000_00;

        public Guid ShopItemId { get; set; }

        /// <summary>
        /// Set by the tenant filter on save
        /// </summary>
        public string TenantId { get; set; }

        /// <summary>The last part of its page's address: /item/{slug}</summary>
        public string Slug { get; set; }

        public string Name { get; set; }

        /// <summary>A line under its name on a list</summary>
        public string? Summary { get; set; }

        /// <summary>Plain words, in paragraphs</summary>
        public string? Description { get; set; }

        /// <summary>The heading it is listed under; null for one listed under none</summary>
        public Guid? ShopCategoryId { get; set; }

        /// <summary>One of <see cref="ShopItemKinds"/></summary>
        public string Kind { get; set; } = ShopItemKinds.Good;

        /// <summary>One of <see cref="ShopItemStatuses"/></summary>
        public string Status { get; set; } = ShopItemStatuses.Hidden;

        /// <summary>What it costs, in whole cents, unless a combination has a price of its own</summary>
        public long PriceCents { get; set; }

        /// <summary>Sales tax is added to it where the shop charges any</summary>
        public bool Taxable { get; set; } = true;

        /// <summary>Each location keeps a count of it, and it can't be bought where the count is nought</summary>
        public bool TracksStock { get; set; }

        /// <summary>What a customer is asked to write with it ("Message on the cake"); null for an item that asks nothing</summary>
        public string? NoteLabel { get; set; }

        public bool NoteRequired { get; set; }

        /// <summary>It can be collected</summary>
        public bool Pickup { get; set; } = true;

        /// <summary>It can be brought to an address nearby</summary>
        public bool Delivery { get; set; } = true;

        /// <summary>It can be posted</summary>
        public bool Shipping { get; set; }

        /// <summary>How long it takes to have ready, when that is longer than the shop's usual; null for the usual</summary>
        public int? PrepMinutes { get; set; }

        /// <summary>For a service: how long it takes</summary>
        public int? DurationMinutes { get; set; }

        /// <summary>For a service: one of <see cref="ShopServicePlaces"/>, where it is done. Null is at the business.</summary>
        public string? ServicePlace { get; set; }

        /// <summary>
        /// For a service: what is paid when booking, when that is less than its price. The rest is paid to the
        /// business in person. Null to pay in full when booking.
        /// </summary>
        public long? DepositCents { get; set; }

        /// <summary>What there is to choose between, as JSON (ShopOptions): null for an item with nothing to choose</summary>
        public string? OptionsJson { get; set; }

        /// <summary>Paid extras, as JSON (ShopAddOns): null for an item with none</summary>
        public string? AddOnsJson { get; set; }

        // ---- On sale

        /// <summary>What it costs while it is on sale, in whole cents; null for an item with no sale price</summary>
        public long? SalePriceCents { get; set; }

        /// <summary>The first and last day of the sale, on the shop's own calendar; null for one that has begun, or that has no end</summary>
        public DateOnly? SaleStartsOn { get; set; }
        public DateOnly? SaleEndsOn { get; set; }

        /// <summary>
        /// The sale is on now. The page and the cart both read this and never the dates, so they can't disagree:
        /// a page is kept at the edge, and only a publish changes it. Set when the item is saved, and by the
        /// job that watches for the days (<c>RunShopDatesCommand</c>).
        /// </summary>
        public bool SaleOn { get; set; }

        // ---- When it runs out

        /// <summary>One of <see cref="ShopWhenOut"/>: what happens once a location has none left to sell</summary>
        public string WhenOut { get; set; } = ShopWhenOut.Stop;

        /// <summary>For one that keeps taking orders: how many days one of those takes to be ready</summary>
        public int? LeadDays { get; set; }

        /// <summary>For a preorder: the day it is ready from. Once the day comes it stops at nought like anything else.</summary>
        public DateOnly? AvailableOn { get; set; }

        /// <summary>The most each location sells beyond what it has; null for no limit</summary>
        public int? MostPastZero { get; set; }

        /// <summary>At this many or fewer it is running low; null for the shop's own number</summary>
        public int? LowStockAt { get; set; }

        /// <summary>Who the shop buys it from</summary>
        public Guid? ShopSupplierId { get; set; }

        public int SortOrder { get; set; }

        /// <summary>
        /// The mark of the item's page as the edge was last given it. A publish writes an item's document only
        /// when its mark differs, so changing one item of five hundred writes one.
        /// </summary>
        public string? EdgeRev { get; set; }

        public List<ShopVariant> Variants { get; set; } = [];

        public List<ShopItemPhoto> Photos { get; set; } = [];

        public class Configuration : AuditableEntityConfiguration<ShopItem>
        {
            public override void Configure(EntityTypeBuilder<ShopItem> builder)
            {
                base.Configure(builder);

                builder.HasKey(k => k.ShopItemId);
                builder.Property(e => e.ShopItemId).ValueGeneratedNever();
                builder.Property(e => e.Slug).IsRequired().HasMaxLength(MaxSlugLength);
                builder.Property(e => e.Name).IsRequired().HasMaxLength(MaxNameLength);
                builder.Property(e => e.Summary).HasMaxLength(MaxSummaryLength);
                builder.Property(e => e.Description).HasMaxLength(MaxDescriptionLength);
                builder.Property(e => e.Kind).IsRequired().HasMaxLength(16);
                builder.Property(e => e.Status).IsRequired().HasMaxLength(16);
                builder.Property(e => e.NoteLabel).HasMaxLength(MaxNoteLabelLength);
                builder.Property(e => e.EdgeRev).HasMaxLength(32);
                builder.Property(e => e.ServicePlace).HasMaxLength(16);
                builder.Property(e => e.WhenOut).IsRequired().HasMaxLength(16).HasDefaultValue(ShopWhenOut.Stop);

                builder.HasIndex(["TenantId", nameof(Slug)]).IsUnique().HasFilter("[IsDeleted] = 0").HasDatabaseName("AK_ShopItem_Slug");
                builder.HasIndex(["TenantId", nameof(ShopCategoryId), nameof(SortOrder)]).HasDatabaseName("IX_ShopItem_Category");

                builder.IsMultiTenant();
                builder.ToTable("ShopItem");
            }
        }
    }

    /// <summary>
    /// One combination of an item's choices that can be bought: "Large, red". An item with nothing to choose
    /// has one, with an empty <see cref="Key"/>. Stock and an order's lines always point at one of these, so a
    /// combination that is taken away is kept, marked deleted, for the orders that name it.
    /// </summary>
    public class ShopVariant : AuditableEntity
    {
        public const int MaxSkuLength = 64;
        public const int MaxBarcodeLength = 14;

        public Guid ShopVariantId { get; set; }

        /// <summary>
        /// Set by the tenant filter on save
        /// </summary>
        public string TenantId { get; set; }

        public Guid ShopItemId { get; set; }

        public ShopItem Item { get; set; }

        /// <summary>The ids of the values it is made of, one for each thing to choose, in order, joined with "." — empty for an item with nothing to choose</summary>
        public string Key { get; set; } = string.Empty;

        /// <summary>A price of its own, in whole cents; null for the item's</summary>
        public long? PriceCents { get; set; }

        /// <summary>The shop's own code for it</summary>
        public string? Sku { get; set; }

        /// <summary>The number under its barcode (UPC, EAN or GTIN), as digits with its check digit right</summary>
        public string? Barcode { get; set; }

        /// <summary>What it cost the shop, in whole cents. Only for those who manage the catalogue: never published, and never sent to staff.</summary>
        public long? CostCents { get; set; }

        /// <summary>The supplier's own code for it</summary>
        public string? SupplierCode { get; set; }

        /// <summary>What it costs while the item is on sale, for one with a price of its own; null to stay at that price</summary>
        public long? SalePriceCents { get; set; }

        /// <summary>Not offered: the site doesn't show the combination at all</summary>
        public bool IsHidden { get; set; }

        /// <summary>Shown, and can't be bought anywhere for now</summary>
        public bool IsSoldOut { get; set; }

        public int SortOrder { get; set; }

        public class Configuration : AuditableEntityConfiguration<ShopVariant>
        {
            public override void Configure(EntityTypeBuilder<ShopVariant> builder)
            {
                base.Configure(builder);

                builder.HasKey(k => k.ShopVariantId);
                builder.Property(e => e.ShopVariantId).ValueGeneratedNever();
                builder.Property(e => e.Key).IsRequired().HasMaxLength(64);
                builder.Property(e => e.Sku).HasMaxLength(MaxSkuLength);
                builder.Property(e => e.Barcode).HasMaxLength(MaxBarcodeLength);
                builder.Property(e => e.SupplierCode).HasMaxLength(ShopSupplier.MaxCodeLength);

                builder.HasOne(e => e.Item).WithMany(i => i.Variants).HasForeignKey(e => e.ShopItemId).OnDelete(DeleteBehavior.Cascade);
                builder.HasIndex(["TenantId", nameof(ShopItemId), nameof(Key)]).IsUnique().HasFilter("[IsDeleted] = 0").HasDatabaseName("AK_ShopVariant_Key");
                builder.HasIndex(["TenantId", nameof(Sku)]).HasFilter("[Sku] IS NOT NULL").HasDatabaseName("IX_ShopVariant_Sku");
                builder.HasIndex(["TenantId", nameof(Barcode)]).HasFilter("[Barcode] IS NOT NULL").HasDatabaseName("IX_ShopVariant_Barcode");

                builder.IsMultiTenant();
                builder.ToTable("ShopVariant");
            }
        }
    }

    /// <summary>
    /// Which of the site's photos an item shows, in order; the first is the one a list shows. The photo
    /// itself is the library's (<see cref="Photo"/>): this row only says where it is used.
    /// </summary>
    public class ShopItemPhoto
    {
        public Guid ShopItemPhotoId { get; set; }

        /// <summary>
        /// Set by the tenant filter on save
        /// </summary>
        public string TenantId { get; set; }

        public Guid ShopItemId { get; set; }

        public ShopItem Item { get; set; }

        public Guid PhotoId { get; set; }

        public int SortOrder { get; set; }

        public class Configuration : IEntityTypeConfiguration<ShopItemPhoto>
        {
            public void Configure(EntityTypeBuilder<ShopItemPhoto> builder)
            {
                builder.HasKey(k => k.ShopItemPhotoId);
                builder.Property(e => e.ShopItemPhotoId).ValueGeneratedNever();

                builder.HasOne(e => e.Item).WithMany(i => i.Photos).HasForeignKey(e => e.ShopItemId).OnDelete(DeleteBehavior.Cascade);
                builder.HasIndex(["TenantId", nameof(ShopItemId), nameof(PhotoId)]).IsUnique().HasDatabaseName("AK_ShopItemPhoto_Photo");
                builder.HasIndex(["TenantId", nameof(PhotoId)]).HasDatabaseName("IX_ShopItemPhoto_Photo");

                builder.IsMultiTenant();
                builder.ToTable("ShopItemPhoto");
            }
        }
    }
}
