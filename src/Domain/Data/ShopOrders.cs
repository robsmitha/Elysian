using Elysian.Domain.Seedwork;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Elysian.Domain.Data
{
    /// <summary>How an order reaches its customer. One order goes one way.</summary>
    public static class ShopMethods
    {
        public const string Pickup = "pickup";
        public const string Delivery = "delivery";
        public const string Shipping = "shipping";

        /// <summary>Not a way of getting goods: a service, done at a time the customer books</summary>
        public const string Service = "service";

        public static readonly IReadOnlyList<string> All = [Pickup, Delivery, Shipping, Service];

        /// <summary>The ways goods reach a customer</summary>
        public static readonly IReadOnlyList<string> Goods = [Pickup, Delivery, Shipping];

        /// <summary>The ways that happen at a time the customer chooses</summary>
        public static readonly IReadOnlyList<string> Timed = [Pickup, Delivery, Service];
    }

    /// <summary>
    /// How one of a business's locations takes orders: one row per <see cref="BusinessLocation"/>, made the
    /// first time its owner opens its ordering settings. A location with no row takes no orders.
    /// </summary>
    public class ShopLocation : AuditableEntity
    {
        public const int MaxPrepMinutes = 14 * 24 * 60;
        public const int MaxPerSlot = 500;
        public const int MaxDaysAhead = 60;
        public static readonly IReadOnlyList<int> SlotLengths = [15, 30, 60, 120, 180, 240];

        public Guid ShopLocationId { get; set; }

        /// <summary>
        /// Set by the tenant filter on save
        /// </summary>
        public string TenantId { get; set; }

        public Guid BusinessLocationId { get; set; }

        /// <summary>Not taking orders for now: its catalogue is still shown, and a cart for it is refused</summary>
        public bool IsPaused { get; set; }

        public bool PickupEnabled { get; set; }

        /// <summary>How long an order takes to have ready, unless an item says longer</summary>
        public int PickupPrepMinutes { get; set; } = 30;

        /// <summary>How long each time a customer can choose is: one of <see cref="SlotLengths"/></summary>
        public int PickupSlotMinutes { get; set; } = 30;

        /// <summary>The most orders one time takes; 0 for no limit</summary>
        public int PickupPerSlot { get; set; } = 10;

        public int PickupDaysAhead { get; set; } = 14;

        /// <summary>After this time of day, where the location is, the first time offered is tomorrow's; null for no cutoff</summary>
        public TimeOnly? PickupCutoff { get; set; }

        public bool DeliveryEnabled { get; set; }
        public int DeliveryPrepMinutes { get; set; } = 60;
        public int DeliverySlotMinutes { get; set; } = 120;
        public int DeliveryPerSlot { get; set; } = 5;
        public int DeliveryDaysAhead { get; set; } = 14;
        public TimeOnly? DeliveryCutoff { get; set; }

        /// <summary>An order of at least this much is delivered for nothing; null when delivery is always charged</summary>
        public long? DeliveryFreeOverCents { get; set; }

        /// <summary>Sales tax charged here on items marked taxable, as a percentage: 6.5 is 6.5%</summary>
        public decimal TaxRate { get; set; }

        /// <summary>Services can be booked here, in its opening hours</summary>
        public bool ServicesEnabled { get; set; }

        /// <summary>How many customers can be served here at the same moment: people, chairs, bays</summary>
        public int ServiceCapacity { get; set; } = 1;

        /// <summary>How far apart the times on offer start, in minutes</summary>
        public int ServiceStepMinutes { get; set; } = 30;

        /// <summary>How much notice a booking needs, in minutes</summary>
        public int ServiceLeadMinutes { get; set; } = 120;

        /// <summary>How many days ahead a service can be booked</summary>
        public int ServiceDaysAhead { get; set; } = 30;

        public class Configuration : AuditableEntityConfiguration<ShopLocation>
        {
            public override void Configure(EntityTypeBuilder<ShopLocation> builder)
            {
                base.Configure(builder);
                builder.HasKey(k => k.ShopLocationId);
                builder.Property(e => e.ShopLocationId).ValueGeneratedNever();
                builder.Property(e => e.TaxRate).HasPrecision(6, 3);

                builder.HasIndex(["TenantId", nameof(BusinessLocationId)]).IsUnique().HasFilter("[IsDeleted] = 0").HasDatabaseName("AK_ShopLocation_Location");

                builder.ToTable("ShopLocation");
                builder.IsMultiTenant();
            }
        }
    }

    /// <summary>
    /// What a shop's owner chooses for the whole site: one row a site, made the first time something here is
    /// saved. A site with no row gets these values: orders are accepted as they are paid, nobody is asked for
    /// a tip, and nothing is shipped. What belongs to one location is on <see cref="ShopLocation"/>.
    /// </summary>
    public class ShopSetting
    {
        /// <summary>How long a shop that accepts orders by hand has before it is reminded of one it hasn't</summary>
        public const int AcceptMinutes = 15;

        public const long MaxShippingCents = 500_00;
        public const int MaxShippingDays = 30;
        public const string UniqueIndex = "AK_ShopSetting_Tenant";

        /// <summary>The carriers a shop can say it shipped with</summary>
        public static readonly IReadOnlyList<string> Carriers = ["usps", "ups", "fedex", "dhl"];

        public Guid ShopSettingId { get; set; }

        /// <summary>
        /// Set by the tenant filter on save
        /// </summary>
        public string TenantId { get; set; }

        /// <summary>An order waits for the shop to take it on, in place of being accepted as it is paid</summary>
        public bool AcceptByHand { get; set; }

        /// <summary>Whether a customer is asked for a tip, by how their order reaches them</summary>
        public bool TipsOnPickup { get; set; }
        public bool TipsOnDelivery { get; set; }
        public bool TipsOnShipping { get; set; }

        /// <summary>Whether the delivery or shipping charge is taxed, where the shop is</summary>
        public bool TaxDeliveryFee { get; set; }

        public bool ShippingEnabled { get; set; }

        /// <summary>One rate for every order that is shipped, in cents</summary>
        public long ShippingRateCents { get; set; }

        /// <summary>An order of at least this much is shipped for nothing; null when shipping is always charged</summary>
        public long? ShippingFreeOverCents { get; set; }

        /// <summary>The location orders are shipped from: its stock is what is sold, and its state's buyers are the ones taxed</summary>
        public Guid? ShipFromLocationId { get; set; }

        /// <summary>How many working days an order takes to be sent, said beside the rate; 0 to say nothing</summary>
        public int ShippingDays { get; set; }

        public const int MaxServiceCancelHours = 14 * 24;

        /// <summary>A customer is offered a tip when booking a service</summary>
        public bool TipsOnServices { get; set; }

        /// <summary>A customer can call their own appointment off until this many hours before it; 0 for right up to its start</summary>
        public int ServiceCancelHours { get; set; } = 24;

        /// <summary>
        /// The site's connected calendar, when it has one, takes times away while it shows the business busy,
        /// and is given a copy of each appointment. Off, the calendar is never read or written.
        /// </summary>
        public bool ServicesFollowCalendar { get; set; }

        /// <summary>At this many or fewer a thing is running low; null for a shop that doesn't want to be told</summary>
        public int? LowStockAt { get; set; }

        /// <summary>The item's page says "Only 4 left" once it is running low</summary>
        public bool ShowFewLeft { get; set; }

        /// <summary>The day the shop was last emailed what is running low: once a day at most</summary>
        public DateOnly? LowStockToldOn { get; set; }

        public const int DefaultReorderWeeks = 4;
        public const int MaxReorderWeeks = 26;
        public const int MaxReturnsTextLength = 1000;

        /// <summary>How many weeks a suggested order to a supplier covers, past the days it takes to come</summary>
        public int ReorderWeeks { get; set; } = DefaultReorderWeeks;

        /// <summary>A sold-out item's page offers to tell a customer when it is back</summary>
        public bool TellWhenBack { get; set; } = true;

        /// <summary>What the shop says about returns: on an order's own page and in its emails. Plain text.</summary>
        public string? ReturnsText { get; set; }

        public class Configuration : IEntityTypeConfiguration<ShopSetting>
        {
            public void Configure(EntityTypeBuilder<ShopSetting> builder)
            {
                builder.HasKey(k => k.ShopSettingId);
                builder.Property(e => e.ShopSettingId).ValueGeneratedNever();
                builder.Property(e => e.ReorderWeeks).HasDefaultValue(DefaultReorderWeeks);
                // A row written by a host that knows nothing of it has it on, as a new one does
                builder.Property(e => e.TellWhenBack).HasDefaultValue(true).HasSentinel(true);
                builder.Property(e => e.ReturnsText).HasMaxLength(MaxReturnsTextLength);

                builder.HasIndex(["TenantId"]).IsUnique().HasDatabaseName(UniqueIndex);

                builder.ToTable("ShopSetting");
                builder.IsMultiTenant();
            }
        }
    }

    /// <summary>
    /// A ZIP code a location delivers to, with what it charges there. A ZIP belongs to one location of a site
    /// at most, which is how a delivery address chooses the location its order goes to.
    /// </summary>
    public class ShopDeliveryZone
    {
        public const int MaxPerLocation = 200;
        public const string ZipIndex = "AK_ShopDeliveryZone_Zip";

        public Guid ShopDeliveryZoneId { get; set; }

        /// <summary>
        /// Set by the tenant filter on save
        /// </summary>
        public string TenantId { get; set; }

        public Guid BusinessLocationId { get; set; }

        /// <summary>Five digits</summary>
        public string Zip { get; set; }

        public long FeeCents { get; set; }

        /// <summary>The least an order's goods must come to before it is delivered here; 0 for none</summary>
        public long MinimumCents { get; set; }

        /// <summary>A tax rate of its own, where the ZIP's differs from the location's; null to use the location's</summary>
        public decimal? TaxRate { get; set; }

        public class Configuration : IEntityTypeConfiguration<ShopDeliveryZone>
        {
            public void Configure(EntityTypeBuilder<ShopDeliveryZone> builder)
            {
                builder.HasKey(k => k.ShopDeliveryZoneId);
                builder.Property(e => e.ShopDeliveryZoneId).ValueGeneratedNever();
                builder.Property(e => e.Zip).IsRequired().HasMaxLength(5);
                builder.Property(e => e.TaxRate).HasPrecision(6, 3);

                builder.HasIndex(["TenantId", nameof(Zip)]).IsUnique().HasDatabaseName(ZipIndex);
                builder.HasIndex(["TenantId", nameof(BusinessLocationId)]).HasDatabaseName("IX_ShopDeliveryZone_Location");

                builder.ToTable("ShopDeliveryZone");
                builder.IsMultiTenant();
            }
        }
    }

    /// <summary>
    /// What one location has to say about one combination of an item: how many it has, that it has run out,
    /// or that it doesn't sell it. No row means it is sold there and not counted.
    ///
    /// <see cref="Available"/> is only ever lowered by an update that checks there are enough left, inside
    /// the transaction that makes the order, so the last one is sold once whatever two customers do at the
    /// same moment.
    /// </summary>
    public class ShopStock
    {
        public const int MaxCount = 1_000_000;

        public Guid ShopStockId { get; set; }

        /// <summary>
        /// Set by the tenant filter on save
        /// </summary>
        public string TenantId { get; set; }

        public Guid ShopVariantId { get; set; }
        public Guid BusinessLocationId { get; set; }

        /// <summary>
        /// How many can still be sold; null when this location doesn't count it. Below zero when more are
        /// promised than there are: a preorder, or a count that found fewer than were thought.
        /// What is on the shelf is this, and what is promised to orders, and what is set aside.
        /// </summary>
        public int? Available { get; set; }

        /// <summary>The location's own switch, whatever the count says</summary>
        public bool IsSoldOut { get; set; }

        /// <summary>This location doesn't sell it at all</summary>
        public bool NotSold { get; set; }

        /// <summary>There, and not for sale: damaged, or kept for someone</summary>
        public int SetAside { get; set; }

        /// <summary>On the way, as the shop typed it, and the day it is expected</summary>
        public int Incoming { get; set; }
        public DateOnly? IncomingOn { get; set; }

        /// <summary>When the shop was told it is running low. Told once: cleared when there is more.</summary>
        public DateTimeOffset? LowToldAt { get; set; }

        public class Configuration : IEntityTypeConfiguration<ShopStock>
        {
            public void Configure(EntityTypeBuilder<ShopStock> builder)
            {
                builder.HasKey(k => k.ShopStockId);
                builder.Property(e => e.ShopStockId).ValueGeneratedNever();

                builder.HasIndex(["TenantId", nameof(ShopVariantId), nameof(BusinessLocationId)]).IsUnique().HasDatabaseName("AK_ShopStock_Variant");
                builder.HasIndex(["TenantId", nameof(BusinessLocationId)]).HasDatabaseName("IX_ShopStock_Location");

                builder.ToTable("ShopStock");
                builder.IsMultiTenant();
            }
        }
    }

    public static class ShopStockReasons
    {
        /// <summary>Taken for an order while its customer pays</summary>
        public const string Held = "held";

        /// <summary>Given back: the order was never paid for</summary>
        public const string Released = "released";

        /// <summary>The owner typed a new count</summary>
        public const string Counted = "counted";

        /// <summary>Given back with a refund or a cancelled order</summary>
        public const string Returned = "returned";

        // ---- What someone at the shop says when they add or take away
        public const string Received = "received";
        public const string Damaged = "damaged";
        public const string Lost = "lost";
        public const string Used = "used";
        public const string SoldInPerson = "in-person";
        public const string BroughtBack = "brought-back";
        public const string Correction = "correction";

        /// <summary>Moved between what can be sold and what is set aside</summary>
        public const string SetAside = "set-aside";
        public const string PutBack = "put-back";

        /// <summary>What is on the way was typed</summary>
        public const string Expected = "expected";

        /// <summary>Gone to, or come from, another of the shop's locations</summary>
        public const string Moved = "moved";

        /// <summary>More on the shelf than there should have been, when it was counted</summary>
        public const string Found = "found";

        /// <summary>Came in with a file, or from another shop system</summary>
        public const string Imported = "imported";

        /// <summary>The shop stopped counting it here</summary>
        public const string Stopped = "stopped";

        public static readonly IReadOnlyList<string> ForAdding = [Received, BroughtBack, Correction];
        public static readonly IReadOnlyList<string> ForTaking = [SoldInPerson, Damaged, Lost, Used, Correction];
    }

    /// <summary>Which of a location's numbers a line of the history is about</summary>
    public static class ShopStockBuckets
    {
        public const string Sell = "sell";
        public const string Aside = "aside";
        public const string Incoming = "incoming";
    }

    /// <summary>Every change to a count, so a count can be explained. Only ever added to.</summary>
    public class ShopStockMove
    {
        public Guid ShopStockMoveId { get; set; }

        /// <summary>
        /// Set by the tenant filter on save
        /// </summary>
        public string TenantId { get; set; }

        public Guid ShopVariantId { get; set; }
        public Guid BusinessLocationId { get; set; }

        /// <summary>How the count changed: below zero when some were taken</summary>
        public int Quantity { get; set; }

        /// <summary>One of <see cref="ShopStockReasons"/></summary>
        public string Reason { get; set; }

        public Guid? ShopOrderId { get; set; }

        /// <summary>Who: a member's name, or nothing for the site itself</summary>
        public string? By { get; set; }

        public DateTimeOffset At { get; set; }

        /// <summary>One of <see cref="ShopStockBuckets"/></summary>
        public string Bucket { get; set; } = ShopStockBuckets.Sell;

        /// <summary>What the number came to; null for a line written before this was kept, and for an order's</summary>
        public int? After { get; set; }

        public string? Note { get; set; }

        /// <summary>Made by the browser for one press of a button: the same change arriving twice is made once</summary>
        public string? RequestKey { get; set; }

        /// <summary>The other place, for a thing moved between two</summary>
        public Guid? OtherLocationId { get; set; }

        /// <summary>What it was part of: a supplier order, a count or a return. The reason says which kind.</summary>
        public Guid? SourceId { get; set; }

        public const int MaxNoteLength = 200;
        public const int MaxKeyLength = 64;
        public const string RequestIndex = "AK_ShopStockMove_Request";

        public class Configuration : IEntityTypeConfiguration<ShopStockMove>
        {
            public void Configure(EntityTypeBuilder<ShopStockMove> builder)
            {
                builder.HasKey(k => k.ShopStockMoveId);
                builder.Property(e => e.ShopStockMoveId).ValueGeneratedNever();
                builder.Property(e => e.Reason).IsRequired().HasMaxLength(16);
                builder.Property(e => e.By).HasMaxLength(120);

                builder.Property(e => e.Bucket).IsRequired().HasMaxLength(16).HasDefaultValue(ShopStockBuckets.Sell);
                builder.Property(e => e.Note).HasMaxLength(MaxNoteLength);
                builder.Property(e => e.RequestKey).HasMaxLength(MaxKeyLength);

                builder.HasIndex(["TenantId", nameof(RequestKey), nameof(ShopVariantId), nameof(BusinessLocationId), nameof(Bucket)]).IsUnique()
                    .HasFilter("[RequestKey] IS NOT NULL").HasDatabaseName(RequestIndex);
                builder.HasIndex(["TenantId", nameof(BusinessLocationId), nameof(At)]).HasDatabaseName("IX_ShopStockMove_Location");
                builder.HasIndex(["TenantId", nameof(ShopVariantId), nameof(At)]).HasDatabaseName("IX_ShopStockMove_Variant");
                builder.HasIndex(["TenantId", nameof(ShopOrderId)]).HasDatabaseName("IX_ShopStockMove_Order");

                builder.ToTable("ShopStockMove");
                builder.IsMultiTenant();
            }
        }
    }

    /// <summary>
    /// A quarter of an hour of one lane at one location, taken by an appointment. An appointment has a row
    /// for each quarter hour it touches, all on one lane. The unique index is what makes a double booking
    /// impossible whatever two customers do in the same moment, as <see cref="StayNight"/> does for a night.
    /// Rows are deleted, not marked, when an appointment is called off: the time is free again at once.
    /// </summary>
    public class ShopAppointmentSlot
    {
        public const string UniqueIndex = "AK_ShopAppointmentSlot_Start";

        public Guid ShopAppointmentSlotId { get; set; }

        /// <summary>
        /// Set by the tenant filter on save
        /// </summary>
        public string TenantId { get; set; }

        public Guid BusinessLocationId { get; set; }

        /// <summary>The quarter hour, in UTC</summary>
        public DateTimeOffset Start { get; set; }

        /// <summary>Which of the location's lanes: 0 for a location that serves one customer at a time</summary>
        public int Lane { get; set; }

        public Guid ShopOrderId { get; set; }

        public class Configuration : IEntityTypeConfiguration<ShopAppointmentSlot>
        {
            public void Configure(EntityTypeBuilder<ShopAppointmentSlot> builder)
            {
                builder.HasKey(k => k.ShopAppointmentSlotId);
                builder.Property(e => e.ShopAppointmentSlotId).ValueGeneratedNever();

                builder.HasIndex(["TenantId", nameof(BusinessLocationId), nameof(Start), nameof(Lane)]).IsUnique().HasDatabaseName(UniqueIndex);
                builder.HasIndex(["TenantId", nameof(ShopOrderId)]).HasDatabaseName("IX_ShopAppointmentSlot_Order");

                builder.ToTable("ShopAppointmentSlot");
                builder.IsMultiTenant();
            }
        }
    }

    /// <summary>
    /// How many orders a location has for one time, by one way of getting them. <see cref="Taken"/> is only
    /// ever raised by an update that checks the time is not full, in the transaction that makes the order.
    /// </summary>
    public class ShopSlot
    {
        public const string UniqueIndex = "AK_ShopSlot_Start";

        public Guid ShopSlotId { get; set; }

        /// <summary>
        /// Set by the tenant filter on save
        /// </summary>
        public string TenantId { get; set; }

        public Guid BusinessLocationId { get; set; }

        /// <summary>One of <see cref="ShopMethods.Timed"/></summary>
        public string Method { get; set; }

        public DateTimeOffset Start { get; set; }

        public int Taken { get; set; }

        public class Configuration : IEntityTypeConfiguration<ShopSlot>
        {
            public void Configure(EntityTypeBuilder<ShopSlot> builder)
            {
                builder.HasKey(k => k.ShopSlotId);
                builder.Property(e => e.ShopSlotId).ValueGeneratedNever();
                builder.Property(e => e.Method).IsRequired().HasMaxLength(16);

                builder.HasIndex(["TenantId", nameof(BusinessLocationId), nameof(Method), nameof(Start)]).IsUnique().HasDatabaseName(UniqueIndex);

                builder.ToTable("ShopSlot");
                builder.IsMultiTenant();
            }
        }
    }

    public static class ShopDiscountKinds
    {
        /// <summary>A share of the goods: <see cref="ShopDiscount.Value"/> is a whole percentage, 1 to 100</summary>
        public const string Percent = "percent";

        /// <summary>An amount off the goods: <see cref="ShopDiscount.Value"/> is cents</summary>
        public const string Amount = "amount";

        public static readonly IReadOnlyList<string> All = [Percent, Amount];
    }

    public static class ShopOfferGives
    {
        /// <summary>Money off the whole order</summary>
        public const string Order = "order";

        /// <summary>Money off each of certain items</summary>
        public const string Items = "items";

        /// <summary>Buy so many of certain items and get some more of them free, or for less</summary>
        public const string Some = "some";

        /// <summary>No charge for delivery or shipping</summary>
        public const string Delivery = "delivery";

        public static readonly IReadOnlyList<string> All = [Order, Items, Some, Delivery];

        /// <summary>The ones that are about certain items</summary>
        public static readonly IReadOnlyList<string> Chosen = [Items, Some];
    }

    /// <summary>
    /// An offer: money off the goods or the delivery, with a code a customer types or by itself. At most one
    /// code an order. The table keeps the name it had when a code was the only kind.
    /// </summary>
    public class ShopDiscount : AuditableEntity
    {
        public const int MaxPerSite = 100;
        public const int MaxCodeLength = 24;
        public const int MaxNameLength = 80;
        public const int MaxEach = 20;

        public Guid ShopDiscountId { get; set; }

        /// <summary>
        /// Set by the tenant filter on save
        /// </summary>
        public string TenantId { get; set; }

        /// <summary>Capital letters, numbers and hyphens. A customer may type it in any case. Null for an offer that works by itself.</summary>
        public string? Code { get; set; }

        /// <summary>What a customer sees it called, for one that works by itself</summary>
        public string? Name { get; set; }

        /// <summary>One of <see cref="ShopOfferGives"/></summary>
        public string Gives { get; set; } = ShopOfferGives.Order;

        /// <summary>For an offer on certain items: the categories and the items it is on, as lists of ids</summary>
        public string? CategoryIdsJson { get; set; }
        public string? ItemIdsJson { get; set; }

        /// <summary>For "buy some, get some": how many are paid for, and how many more then cost less by <see cref="Kind"/> and <see cref="Value"/></summary>
        public int BuyQuantity { get; set; }
        public int GetQuantity { get; set; }

        /// <summary>How many times over it works in one order; null for no limit</summary>
        public int? MaxTimes { get; set; }

        /// <summary>It does nothing for a thing that is already on sale</summary>
        public bool SkipsSales { get; set; }

        /// <summary>It can be had together with another offer that says the same</summary>
        public bool Combines { get; set; }

        public bool OncePerCustomer { get; set; }

        /// <summary>
        /// For an offer by itself on certain items: it is running. Turned on and off with the sales
        /// (RunShopDatesCommand), so the page and the cart always agree.
        /// </summary>
        public bool IsRunning { get; set; }

        /// <summary>One of <see cref="ShopDiscountKinds"/></summary>
        public string Kind { get; set; } = ShopDiscountKinds.Percent;

        public long Value { get; set; }

        /// <summary>The least an order's goods must come to; 0 for none</summary>
        public long MinimumCents { get; set; }

        /// <summary>The first and last day it works, where the order's location is; null for no limit</summary>
        public DateOnly? StartsOn { get; set; }
        public DateOnly? EndsOn { get; set; }

        /// <summary>How many orders may use it; null for no limit</summary>
        public int? MaxUses { get; set; }

        /// <summary>How many have. Raised under the same kind of guard as a count of stock.</summary>
        public int Uses { get; set; }

        public bool IsActive { get; set; } = true;

        public class Configuration : AuditableEntityConfiguration<ShopDiscount>
        {
            public override void Configure(EntityTypeBuilder<ShopDiscount> builder)
            {
                base.Configure(builder);
                builder.HasKey(k => k.ShopDiscountId);
                builder.Property(e => e.ShopDiscountId).ValueGeneratedNever();
                builder.Property(e => e.Code).HasMaxLength(MaxCodeLength);
                builder.Property(e => e.Name).HasMaxLength(MaxNameLength);
                builder.Property(e => e.Kind).IsRequired().HasMaxLength(16);
                builder.Property(e => e.Gives).IsRequired().HasMaxLength(16).HasDefaultValue(ShopOfferGives.Order);

                builder.HasIndex(["TenantId", nameof(Code)]).IsUnique().HasFilter("[IsDeleted] = 0 AND [Code] IS NOT NULL").HasDatabaseName("AK_ShopDiscount_Code");

                builder.ToTable("ShopDiscount");
                builder.IsMultiTenant();
            }
        }
    }

    /// <summary>A number a site counts up by itself: its orders are numbered from <see cref="FirstOrderNumber"/></summary>
    public class ShopSequence
    {
        public const string Orders = "orders";
        public const int FirstOrderNumber = 1001;
        public const string UniqueIndex = "AK_ShopSequence_Name";

        public Guid ShopSequenceId { get; set; }

        /// <summary>
        /// Set by the tenant filter on save
        /// </summary>
        public string TenantId { get; set; }

        public string Name { get; set; }

        /// <summary>The number the next one gets</summary>
        public int Next { get; set; }

        public class Configuration : IEntityTypeConfiguration<ShopSequence>
        {
            public void Configure(EntityTypeBuilder<ShopSequence> builder)
            {
                builder.HasKey(k => k.ShopSequenceId);
                builder.Property(e => e.ShopSequenceId).ValueGeneratedNever();
                builder.Property(e => e.Name).IsRequired().HasMaxLength(16);

                builder.HasIndex(["TenantId", nameof(Name)]).IsUnique().HasDatabaseName(UniqueIndex);

                builder.ToTable("ShopSequence");
                builder.IsMultiTenant();
            }
        }
    }

    /// <summary>One set of statuses for every way an order goes; the site and the admin app word them by method</summary>
    public static class ShopOrderStatuses
    {
        /// <summary>Waiting for payment: its stock and its time are held</summary>
        public const string Pending = "pending";

        /// <summary>Paid, and not yet seen (or not yet accepted, where the shop accepts by hand)</summary>
        public const string New = "new";

        /// <summary>Being made or packed</summary>
        public const string Preparing = "preparing";

        /// <summary>Ready to collect, out for delivery, or shipped</summary>
        public const string Ready = "ready";

        /// <summary>Collected, delivered, or closed</summary>
        public const string Completed = "completed";

        public const string Cancelled = "cancelled";

        /// <summary>Never paid: its stock and its time were given back</summary>
        public const string Expired = "expired";

        public static readonly IReadOnlyList<string> All = [Pending, New, Preparing, Ready, Completed, Cancelled, Expired];

        /// <summary>Paid for and not yet finished: what the order desk shows</summary>
        public static readonly IReadOnlyList<string> Open = [New, Preparing, Ready];

        /// <summary>Paid for, finished or not: what has stock and a time of its own</summary>
        public static readonly IReadOnlyList<string> Paid = [New, Preparing, Ready, Completed];

        /// <summary>
        /// Where each status may go next, by the shop's hand. An appointment is booked and then done: there is
        /// nothing to prepare or to have ready.
        /// </summary>
        public static bool CanMove(string from, string to, string? method = null) => method == ShopMethods.Service
            ? (from, to) is (New, Completed) or (Completed, New)
            : CanMove(from, to);

        private static bool CanMove(string from, string to) => (from, to) switch
        {
            (New, Preparing) or (New, Ready) or (New, Completed) => true,
            (Preparing, Ready) or (Preparing, Completed) or (Preparing, New) => true,
            (Ready, Completed) or (Ready, Preparing) => true,
            (Completed, Ready) => true,
            _ => false,
        };
    }

    /// <summary>
    /// An order: who, what, how it reaches them, when, and what it came to. It belongs to one location, goes
    /// one way and has one time. Its lines hold their own copy of what was sold, so it still reads right
    /// when the catalogue changes. An order is never deleted.
    /// </summary>
    public class ShopOrder : AuditableEntity
    {
        public const int MaxNoteLength = 500;
        public const int MaxCardMessageLength = 300;
        public const int MaxLines = 50;
        public const int MaxQuantity = 99;
        public const string RequestIndex = "AK_ShopOrder_Request";
        public const string NumberIndex = "AK_ShopOrder_Number";
        public const string InvoiceIndex = "AK_ShopOrder_Invoice";

        public Guid ShopOrderId { get; set; }

        /// <summary>
        /// Set by the tenant filter on save
        /// </summary>
        public string TenantId { get; set; }

        /// <summary>What the shop and the customer call it by, counted per site from 1001</summary>
        public int Number { get; set; }

        public Guid BusinessLocationId { get; set; }

        /// <summary>The location's name and time zone as they were, so the order still reads right if it is renamed or removed</summary>
        public string LocationName { get; set; }
        public string TimeZone { get; set; }

        /// <summary>One of <see cref="ShopOrderStatuses"/>. Checked as it is saved, so two things settling an order at once make one change.</summary>
        public string Status { get; set; } = ShopOrderStatuses.Pending;

        /// <summary>One of <see cref="ShopMethods"/></summary>
        public string Method { get; set; }

        public string CustomerName { get; set; }
        public string CustomerEmail { get; set; }
        public string? CustomerPhone { get; set; }

        /// <summary>When it is collected or delivered: the time the customer chose. Null for an order that is shipped.</summary>
        public DateTimeOffset? WindowStart { get; set; }
        public DateTimeOffset? WindowEnd { get; set; }

        /// <summary>The time taken for it, given back if it is never paid for</summary>
        public Guid? ShopSlotId { get; set; }

        /// <summary>Where it is delivered or shipped to</summary>
        public string? AddressLine1 { get; set; }
        public string? AddressLine2 { get; set; }
        public string? City { get; set; }
        public string? Region { get; set; }
        public string? PostalCode { get; set; }
        public string? Country { get; set; }

        /// <summary>Who it is for, when that isn't who ordered it</summary>
        public string? RecipientName { get; set; }
        public string? RecipientPhone { get; set; }

        /// <summary>What to write on the card that goes with it. Always shown as text.</summary>
        public string? CardMessage { get; set; }

        /// <summary>A gift: the slip that goes with it shows no prices</summary>
        public bool HidePrices { get; set; }

        /// <summary>What the customer asked: "ring the bell twice"</summary>
        public string? Instructions { get; set; }

        /// <summary>The quote as it was made, for the record (ShopQuote)</summary>
        public string? QuoteJson { get; set; }

        public long SubtotalCents { get; set; }
        public long DiscountCents { get; set; }
        public string? DiscountCode { get; set; }
        public Guid? ShopDiscountId { get; set; }

        /// <summary>Every offer it had: [{ id, name, code, cents }]. An order made before there were offers has only its code.</summary>
        public string? OffersJson { get; set; }

        /// <summary>The delivery or shipping charge</summary>
        public long FeeCents { get; set; }
        public long TaxCents { get; set; }

        /// <summary>The rate the tax was worked out at, as a percentage, so a refund by line gives back the tax that line was charged</summary>
        public decimal TaxRate { get; set; }

        /// <summary>Whether the delivery or shipping charge was taxed</summary>
        public bool FeeTaxed { get; set; }

        public long TipCents { get; set; }
        public long TotalCents { get; set; }

        /// <summary>
        /// For a service booked with a deposit: what is paid online, less than the total. The rest is paid to
        /// the business in person. Null for everything paid in full, which is every order for goods.
        /// </summary>
        public long? DepositCents { get; set; }

        /// <summary>What the customer's card is asked for: the deposit when there is one, and otherwise all of it</summary>
        public long DueNowCents => DepositCents ?? TotalCents;

        /// <summary>For a service: one of <see cref="ShopServicePlaces"/>, where it is done</summary>
        public string? ServiceAt { get; set; }

        /// <summary>For a service on a site that follows its calendar: the copy of the appointment there</summary>
        public string? CalendarEventId { get; set; }

        /// <summary>When the customer was reminded of their appointment</summary>
        public DateTimeOffset? RemindedAt { get; set; }

        /// <summary>The platform's share, taken by Stripe as the order is paid; 0 while there is none</summary>
        public long PlatformFeeCents { get; set; }

        public long PaidCents { get; set; }
        public long RefundedCents { get; set; }
        public string Currency { get; set; } = "usd";

        /// <summary>Made up by the customer's browser for one press of the button: the same request twice is the same order</summary>
        public string? ClientRequestId { get; set; }

        /// <summary>Until when its stock and time are kept while the customer pays; null once it is paid or over</summary>
        public DateTimeOffset? HoldEndsAt { get; set; }

        public DateTimeOffset? PaidAt { get; set; }

        /// <summary>When the shop took it on, where it accepts orders by hand; set as it is paid where it doesn't</summary>
        public DateTimeOffset? AcceptedAt { get; set; }

        /// <summary>When the shop was reminded of an order it had not accepted. Told once.</summary>
        public DateTimeOffset? UnacceptedToldAt { get; set; }

        public DateTimeOffset? ReadyAt { get; set; }
        public DateTimeOffset? CompletedAt { get; set; }
        public DateTimeOffset? CancelledAt { get; set; }
        public string? CancelReason { get; set; }

        /// <summary>"customer" or "shop"</summary>
        public string? CancelledBy { get; set; }

        /// <summary>
        /// The day all of it is ready from, when something in it was sold before the shop had it: what the
        /// customer was told before paying. Null for an order of things that were there.
        /// </summary>
        public DateOnly? ReadyFrom { get; set; }

        /// <summary>One of the carriers the shop can choose, and the number it typed</summary>
        public string? TrackingCarrier { get; set; }
        public string? TrackingNumber { get; set; }

        /// <summary>Made by the owner trying payments out, in the sandbox: it says so everywhere, and is removed when the site goes live</summary>
        public bool IsTest { get; set; }

        /// <summary>
        /// The invoice it is for, when it came from one and not from a cart. Its money is then the invoice's:
        /// <see cref="PaidCents"/> stays 0 and <see cref="PaidAt"/> null, it holds no stock and no time, and
        /// nothing is refunded on it.
        /// </summary>
        public Guid? InvoiceId { get; set; }

        public ICollection<ShopOrderLine> Lines { get; set; } = [];

        public class Configuration : AuditableEntityConfiguration<ShopOrder>
        {
            public override void Configure(EntityTypeBuilder<ShopOrder> builder)
            {
                base.Configure(builder);
                ConfigureColumns(builder);

                builder.HasMany(e => e.Lines).WithOne(l => l.Order).HasForeignKey(l => l.ShopOrderId).OnDelete(DeleteBehavior.Cascade);
                builder.IsMultiTenant();
            }

            /// <summary>
            /// Shared with PlatformContext, which maps the same table without the tenant filter
            /// </summary>
            public static void ConfigureColumns(EntityTypeBuilder<ShopOrder> builder)
            {
                builder.Property(e => e.TenantId).IsRequired().HasMaxLength(64);
                builder.HasKey(k => k.ShopOrderId);
                builder.Property(e => e.ShopOrderId).ValueGeneratedNever();

                builder.Property(e => e.LocationName).IsRequired().HasMaxLength(BusinessLocation.MaxNameLength);
                builder.Property(e => e.TimeZone).IsRequired().HasMaxLength(64);
                builder.Property(e => e.Status).IsRequired().HasMaxLength(16).IsConcurrencyToken();
                builder.Property(e => e.Method).IsRequired().HasMaxLength(16);
                builder.Property(e => e.CustomerName).IsRequired().HasMaxLength(120);
                builder.Property(e => e.CustomerEmail).IsRequired().HasMaxLength(254);
                builder.Property(e => e.CustomerPhone).HasMaxLength(40);
                builder.Property(e => e.AddressLine1).HasMaxLength(120);
                builder.Property(e => e.AddressLine2).HasMaxLength(120);
                builder.Property(e => e.City).HasMaxLength(80);
                builder.Property(e => e.Region).HasMaxLength(80);
                builder.Property(e => e.PostalCode).HasMaxLength(16);
                builder.Property(e => e.Country).HasMaxLength(2);
                builder.Property(e => e.RecipientName).HasMaxLength(120);
                builder.Property(e => e.RecipientPhone).HasMaxLength(40);
                builder.Property(e => e.CardMessage).HasMaxLength(MaxCardMessageLength);
                builder.Property(e => e.Instructions).HasMaxLength(MaxNoteLength);
                builder.Property(e => e.DiscountCode).HasMaxLength(ShopDiscount.MaxCodeLength);
                builder.Property(e => e.Currency).IsRequired().HasMaxLength(3);
                builder.Property(e => e.TaxRate).HasPrecision(6, 3);
                builder.Property(e => e.ClientRequestId).HasMaxLength(64);
                builder.Property(e => e.CancelReason).HasMaxLength(MaxNoteLength);
                builder.Property(e => e.CancelledBy).HasMaxLength(16);
                builder.Property(e => e.TrackingCarrier).HasMaxLength(16);
                builder.Property(e => e.TrackingNumber).HasMaxLength(64);
                builder.Property(e => e.ServiceAt).HasMaxLength(16);
                builder.Property(e => e.CalendarEventId).HasMaxLength(200);
                builder.Ignore(e => e.DueNowCents);

                builder.HasIndex(["TenantId", nameof(Number)]).IsUnique().HasDatabaseName(NumberIndex);
                // The order desk: what is open at a location, soonest first
                builder.HasIndex(["TenantId", nameof(Status), nameof(WindowStart)]).HasDatabaseName("IX_ShopOrder_Status");
                builder.HasIndex(["TenantId", nameof(BusinessLocationId), nameof(CreatedAt)]).HasDatabaseName("IX_ShopOrder_Location");
                // One order per press of the button, however many times the request arrives
                builder.HasIndex(["TenantId", nameof(ClientRequestId)]).IsUnique().HasFilter("[ClientRequestId] IS NOT NULL").HasDatabaseName(RequestIndex);
                // One order for one invoice, however many things tell of its payment at once
                builder.HasIndex(["TenantId", nameof(InvoiceId)]).IsUnique().HasFilter("[InvoiceId] IS NOT NULL").HasDatabaseName(InvoiceIndex);
                // The sweep, outside any tenant: which sites have an order whose time to pay has run out
                builder.HasIndex(e => new { e.Status, e.HoldEndsAt }).HasDatabaseName("IX_ShopOrder_Hold");

                builder.ToTable("ShopOrder");
            }
        }
    }

    /// <summary>One thing on an order, as it was sold: nothing here is read from the catalogue again</summary>
    public class ShopOrderLine
    {
        public Guid ShopOrderLineId { get; set; }

        /// <summary>
        /// Set by the tenant filter on save
        /// </summary>
        public string TenantId { get; set; }

        public Guid ShopOrderId { get; set; }
        public ShopOrder Order { get; set; }

        public Guid ShopItemId { get; set; }
        public Guid ShopVariantId { get; set; }

        public string Name { get; set; }

        /// <summary>What was chosen, in words: "Size: 8 inch, Flavour: Lemon"</summary>
        public string? Options { get; set; }

        /// <summary>The paid extras chosen: [{ name, priceCents }]</summary>
        public string? AddOnsJson { get; set; }

        /// <summary>What one costs, extras included</summary>
        public long UnitCents { get; set; }

        public int Quantity { get; set; }

        /// <summary>What the customer wrote where the item asked them something. Always shown as text.</summary>
        public string? Note { get; set; }
        public string? NoteLabel { get; set; }

        public long TotalCents { get; set; }
        public bool Taxable { get; set; }

        /// <summary>
        /// This line's part of the order's discount. Null on an order made before it was kept: its discount
        /// is spread over every line in proportion.
        /// </summary>
        public long? DiscountCents { get; set; }

        /// <summary>What one cost the shop when it was sold; null when nobody had said. Never sent to a customer or to staff.</summary>
        public long? UnitCostCents { get; set; }

        /// <summary>
        /// How many have left the shop and are with the customer: sent, delivered or collected, and not
        /// since given back. The rest of the line, less what was refunded, is still to go.
        /// </summary>
        public int SentQuantity { get; set; }

        /// <summary>Its count at the location was lowered for it, so it is raised again if the order is not kept</summary>
        public bool StockHeld { get; set; }

        /// <summary>The day this was promised from, when it was sold before the shop had it; null for a thing that was there</summary>
        public DateOnly? ReadyFrom { get; set; }

        /// <summary>It was a preorder, not one more of something that had run out</summary>
        public bool Preorder { get; set; }

        public int RefundedQuantity { get; set; }
        public long RefundedCents { get; set; }
        public int SortOrder { get; set; }

        public class Configuration : IEntityTypeConfiguration<ShopOrderLine>
        {
            public void Configure(EntityTypeBuilder<ShopOrderLine> builder)
            {
                builder.HasKey(k => k.ShopOrderLineId);
                builder.Property(e => e.ShopOrderLineId).ValueGeneratedNever();
                // An invoice's line can say more than an item's name does
                builder.Property(e => e.Name).IsRequired().HasMaxLength(Invoice.MaxLineLength);
                builder.Property(e => e.Options).HasMaxLength(400);
                builder.Property(e => e.Note).HasMaxLength(ShopOrder.MaxNoteLength);
                builder.Property(e => e.NoteLabel).HasMaxLength(ShopItem.MaxNoteLabelLength);
                // Two people working on one order at once: the second is told to look again, never written over the first
                builder.Property(e => e.Quantity).IsConcurrencyToken();
                builder.Property(e => e.SentQuantity).IsConcurrencyToken();
                builder.Property(e => e.RefundedQuantity).IsConcurrencyToken();

                builder.HasIndex(["TenantId", nameof(ShopOrderId), nameof(SortOrder)]).HasDatabaseName("IX_ShopOrderLine_Order");
                builder.HasIndex(["TenantId", nameof(ShopVariantId)]).HasDatabaseName("IX_ShopOrderLine_Variant");

                builder.ToTable("ShopOrderLine");
                builder.IsMultiTenant();
            }
        }
    }

    public static class ShopOrderEventKinds
    {
        public const string Made = "made";
        public const string Paid = "paid";
        public const string Status = "status";
        public const string Refund = "refund";
        public const string Note = "note";
        public const string Tracking = "tracking";
        public const string Email = "email";
        public const string EmailFailed = "email-failed";
        public const string Dispute = "dispute";
        public const string Released = "released";
        public const string Parcel = "parcel";
        public const string Change = "change";
        public const string Return = "return";
    }

    public static class ShopActors
    {
        public const string Customer = "customer";
        public const string Shop = "shop";
        public const string System = "system";
    }

    /// <summary>An order's history. Only ever added to.</summary>
    public class ShopOrderEvent
    {
        public Guid ShopOrderEventId { get; set; }

        /// <summary>
        /// Set by the tenant filter on save
        /// </summary>
        public string TenantId { get; set; }

        public Guid ShopOrderId { get; set; }
        public DateTimeOffset At { get; set; }

        /// <summary>One of <see cref="ShopOrderEventKinds"/></summary>
        public string Kind { get; set; }

        /// <summary>What happened, in words the shop reads. Anything a person typed in it is shown as text.</summary>
        public string? Detail { get; set; }

        /// <summary>One of <see cref="ShopActors"/></summary>
        public string By { get; set; } = ShopActors.System;

        /// <summary>The member's name, when a member did it</summary>
        public string? ByName { get; set; }

        public class Configuration : IEntityTypeConfiguration<ShopOrderEvent>
        {
            public void Configure(EntityTypeBuilder<ShopOrderEvent> builder)
            {
                builder.HasKey(k => k.ShopOrderEventId);
                builder.Property(e => e.ShopOrderEventId).ValueGeneratedNever();
                builder.Property(e => e.Kind).IsRequired().HasMaxLength(16);
                builder.Property(e => e.Detail).HasMaxLength(600);
                builder.Property(e => e.By).IsRequired().HasMaxLength(16);
                builder.Property(e => e.ByName).HasMaxLength(120);

                builder.HasIndex(["TenantId", nameof(ShopOrderId), nameof(At)]).HasDatabaseName("IX_ShopOrderEvent_Order");

                builder.ToTable("ShopOrderEvent");
                builder.IsMultiTenant();
            }
        }
    }

    /// <summary>
    /// A key to an order's own page on the site, as <see cref="StayBookingLink"/> is to a stay's. Only the
    /// key's hash is kept; the key itself is in the customer's browser or inbox and nowhere here.
    /// </summary>
    public class ShopOrderLink
    {
        public Guid ShopOrderLinkId { get; set; }

        /// <summary>
        /// Set by the tenant filter on save
        /// </summary>
        public string TenantId { get; set; }

        public Guid ShopOrderId { get; set; }

        /// <summary>SHA-256 of the key, in hex</summary>
        public string TokenHash { get; set; }

        public DateTimeOffset CreatedAt { get; set; }

        public class Configuration : IEntityTypeConfiguration<ShopOrderLink>
        {
            public void Configure(EntityTypeBuilder<ShopOrderLink> builder)
            {
                builder.HasKey(k => k.ShopOrderLinkId);
                builder.Property(e => e.ShopOrderLinkId).ValueGeneratedNever();
                builder.Property(e => e.TokenHash).IsRequired().HasMaxLength(64);

                builder.HasIndex(e => e.TokenHash).IsUnique().HasDatabaseName("AK_ShopOrderLink_Token");
                builder.HasIndex(["TenantId", nameof(ShopOrderId)]).HasDatabaseName("IX_ShopOrderLink_Order");

                builder.ToTable("ShopOrderLink");
                builder.IsMultiTenant();
            }
        }
    }

    public static class ShopPaymentStatuses
    {
        public const string Open = "open";
        public const string Paid = "paid";
        public const string Expired = "expired";
    }

    /// <summary>One page at Stripe an order is paid on, as <see cref="StayPayment"/> is for a stay</summary>
    public class ShopPayment
    {
        public Guid ShopPaymentId { get; set; }

        /// <summary>
        /// Set by the tenant filter on save
        /// </summary>
        public string TenantId { get; set; }

        public Guid ShopOrderId { get; set; }
        public long AmountCents { get; set; }

        /// <summary>The change it pays the difference of; null when it pays for the order itself</summary>
        public Guid? ShopOrderChangeId { get; set; }

        /// <summary>The platform's share Stripe was asked to take from it</summary>
        public long ApplicationFeeCents { get; set; }

        /// <summary>Which kind of key made it: a page made with the other kind is never asked about</summary>
        public bool IsLive { get; set; }
        public bool IsTest { get; set; }

        public string StripeAccountId { get; set; }
        public string CheckoutSessionId { get; set; }
        public string? StripePaymentId { get; set; }

        /// <summary>One of <see cref="ShopPaymentStatuses"/>. Checked as it is saved.</summary>
        public string Status { get; set; } = ShopPaymentStatuses.Open;

        public int Attempt { get; set; }
        public DateTimeOffset ExpiresAt { get; set; }
        public DateTimeOffset? PaidAt { get; set; }
        public long RefundedCents { get; set; }
        public DateTimeOffset? RefundedAt { get; set; }

        public class Configuration : IEntityTypeConfiguration<ShopPayment>
        {
            public void Configure(EntityTypeBuilder<ShopPayment> builder)
            {
                builder.HasKey(k => k.ShopPaymentId);
                builder.Property(e => e.ShopPaymentId).ValueGeneratedNever();
                builder.Property(e => e.StripeAccountId).IsRequired().HasMaxLength(64);
                builder.Property(e => e.CheckoutSessionId).IsRequired().HasMaxLength(128);
                builder.Property(e => e.StripePaymentId).HasMaxLength(128);
                builder.Property(e => e.Status).IsRequired().HasMaxLength(16).IsConcurrencyToken();
                // Two refunds of one payment at the same moment: the second to save is refused, and reads from Stripe what really went back
                builder.Property(e => e.RefundedCents).IsConcurrencyToken();

                builder.HasIndex(e => e.CheckoutSessionId).IsUnique().HasDatabaseName("AK_ShopPayment_Session");
                builder.HasIndex(["TenantId", nameof(ShopOrderId), nameof(Attempt)]).IsUnique().HasDatabaseName("AK_ShopPayment_Attempt");
                builder.HasIndex(["TenantId", nameof(Status)]).HasDatabaseName("IX_ShopPayment_Status");

                builder.ToTable("ShopPayment");
                builder.IsMultiTenant();
            }
        }
    }

    public static class ShopRefundStatuses
    {
        /// <summary>Written down, and Stripe not yet asked (or not yet answered)</summary>
        public const string Pending = "pending";
        public const string Done = "done";

        /// <summary>Stripe would not make it, or took it back afterwards</summary>
        public const string Failed = "failed";
    }

    /// <summary>
    /// One refund of an order, in whole or by line. It is written down before Stripe is asked and Stripe is
    /// asked under this row's own id, so a press repeated or a request retried gives the money back once.
    /// </summary>
    public class ShopRefund
    {
        public Guid ShopRefundId { get; set; }

        /// <summary>
        /// Set by the tenant filter on save
        /// </summary>
        public string TenantId { get; set; }

        public Guid ShopOrderId { get; set; }
        public Guid ShopPaymentId { get; set; }
        public long AmountCents { get; set; }

        /// <summary>The platform's share that came back with it, in proportion</summary>
        public long PlatformFeeCents { get; set; }

        /// <summary>Which lines and how many of each: [{ lineId, quantity }]; empty for things that are said elsewhere (a change to the order, or the refund before it); null for an amount not tied to lines</summary>
        public string? LinesJson { get; set; }

        /// <summary>Whether what was refunded went back on the shelf</summary>
        public bool Restocked { get; set; }

        public string? Reason { get; set; }

        /// <summary>One of <see cref="ShopRefundStatuses"/>. Checked as it is saved.</summary>
        public string Status { get; set; } = ShopRefundStatuses.Pending;

        /// <summary>Made up by the admin app for one press of the button: the same request twice is the same refund</summary>
        public string? ClientRequestId { get; set; }

        public string? ByName { get; set; }
        public DateTimeOffset RequestedAt { get; set; }
        public DateTimeOffset? CompletedAt { get; set; }

        public class Configuration : IEntityTypeConfiguration<ShopRefund>
        {
            public const string RequestIndex = "AK_ShopRefund_Request";

            public void Configure(EntityTypeBuilder<ShopRefund> builder)
            {
                builder.HasKey(k => k.ShopRefundId);
                builder.Property(e => e.ShopRefundId).ValueGeneratedNever();
                builder.Property(e => e.Reason).HasMaxLength(ShopOrder.MaxNoteLength);
                builder.Property(e => e.Status).IsRequired().HasMaxLength(16).IsConcurrencyToken();
                builder.Property(e => e.ClientRequestId).HasMaxLength(64);
                builder.Property(e => e.ByName).HasMaxLength(120);

                builder.HasIndex(["TenantId", nameof(ShopOrderId)]).HasDatabaseName("IX_ShopRefund_Order");
                builder.HasIndex(["TenantId", nameof(ClientRequestId)]).IsUnique().HasFilter("[ClientRequestId] IS NOT NULL").HasDatabaseName(RequestIndex);

                builder.ToTable("ShopRefund");
                builder.IsMultiTenant();
            }
        }
    }

    /// <summary>A customer's bank questioning a payment. Read from Stripe; answered in the shop's Stripe dashboard.</summary>
    public class ShopDispute
    {
        public Guid ShopDisputeId { get; set; }

        /// <summary>
        /// Set by the tenant filter on save
        /// </summary>
        public string TenantId { get; set; }

        public Guid ShopOrderId { get; set; }
        public Guid ShopPaymentId { get; set; }

        public string StripeDisputeId { get; set; }
        public long AmountCents { get; set; }

        /// <summary>Stripe's words for why and where it stands: "fraudulent", "needs_response"</summary>
        public string? Reason { get; set; }
        public string Status { get; set; }

        /// <summary>When the shop must have answered by</summary>
        public DateTimeOffset? RespondBy { get; set; }

        public DateTimeOffset OpenedAt { get; set; }

        /// <summary>When the shop was emailed about it. Told once.</summary>
        public DateTimeOffset? ToldAt { get; set; }

        public class Configuration : IEntityTypeConfiguration<ShopDispute>
        {
            public void Configure(EntityTypeBuilder<ShopDispute> builder)
            {
                builder.HasKey(k => k.ShopDisputeId);
                builder.Property(e => e.ShopDisputeId).ValueGeneratedNever();
                builder.Property(e => e.StripeDisputeId).IsRequired().HasMaxLength(128);
                builder.Property(e => e.Reason).HasMaxLength(64);
                builder.Property(e => e.Status).IsRequired().HasMaxLength(32);

                builder.HasIndex(e => e.StripeDisputeId).IsUnique().HasDatabaseName("AK_ShopDispute_Stripe");
                builder.HasIndex(["TenantId", nameof(ShopOrderId)]).HasDatabaseName("IX_ShopDispute_Order");

                builder.ToTable("ShopDispute");
                builder.IsMultiTenant();
            }
        }
    }
}
