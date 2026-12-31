using Elysian.Application.Features.Business;
using Elysian.Domain.Data;

namespace Elysian.Application.Features.Shop
{
    /// <summary>How one way of getting an order works at one location: what its settings say, read into one shape for pickup and delivery alike</summary>
    /// <param name="PrepMinutes">How long an order takes to have ready</param>
    /// <param name="SlotMinutes">How long each time on offer is</param>
    /// <param name="PerSlot">The most orders one time takes; 0 for no limit</param>
    /// <param name="DaysAhead">How many days from today a time can be chosen on; 0 is today only</param>
    /// <param name="Cutoff">After this time of day the first time on offer is tomorrow's</param>
    public sealed record ShopWindowRules(int PrepMinutes, int SlotMinutes, int PerSlot, int DaysAhead, TimeOnly? Cutoff)
    {
        public static ShopWindowRules For(ShopLocation location, string method) => method == ShopMethods.Delivery
            ? new(location.DeliveryPrepMinutes, location.DeliverySlotMinutes, location.DeliveryPerSlot, location.DeliveryDaysAhead, location.DeliveryCutoff)
            : new(location.PickupPrepMinutes, location.PickupSlotMinutes, location.PickupPerSlot, location.PickupDaysAhead, location.PickupCutoff);
    }

    /// <summary>A time a customer can choose. <paramref name="Full"/> ones are shown, and can't be chosen.</summary>
    public sealed record ShopWindow(DateTimeOffset Start, DateTimeOffset End, bool Full);

    /// <summary>
    /// The times a location offers for collecting or delivering an order, worked out from plain values: its
    /// opening hours and closed dates, how long an order takes, and how many orders each time already has.
    /// Nothing here reads a clock or a database.
    /// </summary>
    public static class ShopWindows
    {
        /// <summary>The shortest piece of an opening that is still offered as a time</summary>
        public const int LeastMinutes = 15;

        /// <summary>No day offers more than this many times, whatever its hours and its slot length</summary>
        public const int MostPerDay = 96;

        /// <summary>
        /// Every time on offer, soonest first. A time is offered when it starts at or after the moment an order
        /// placed now could be ready, inside the location's opening hours on a day it is open.
        /// </summary>
        /// <param name="extraPrepMinutes">The longest any item in the cart takes by itself, when that is longer than the location's own time</param>
        /// <param name="taken">How many orders each time already has, by its start</param>
        /// <param name="notBefore">Something in the cart isn't ready until this day: no time before it</param>
        public static IReadOnlyList<ShopWindow> Offer(IReadOnlyList<HoursWindow> week, IReadOnlyList<SpecialDay> special, TimeZoneInfo zone, ShopWindowRules rules,
            DateTimeOffset now, IReadOnlyDictionary<DateTimeOffset, int>? taken = null, int extraPrepMinutes = 0, DateOnly? notBefore = null)
        {
            var slot = Math.Clamp(rules.SlotMinutes, LeastMinutes, BusinessHours.MinutesInDay);
            var prep = Math.Clamp(Math.Max(rules.PrepMinutes, extraPrepMinutes), 0, ShopLocation.MaxPrepMinutes);
            var localNow = TimeZoneInfo.ConvertTime(now, zone);
            var today = DateOnly.FromDateTime(localNow.DateTime);
            var earliest = now.AddMinutes(prep);
            if (rules.Cutoff is { } cutoff && TimeOnly.FromDateTime(localNow.DateTime) >= cutoff)
            {
                // Too late for today: nothing before tomorrow begins, however quick the order
                var tomorrow = Utc(today.AddDays(1), 0, zone);
                earliest = tomorrow > earliest ? tomorrow : earliest;
            }
            if (notBefore is { } ready && Utc(ready, 0, zone) is var begins && begins > earliest)
            {
                earliest = begins;
            }

            var windows = new List<ShopWindow>();
            // The days on offer are counted from the first day an order could be ready, so something that needs
            // two days' notice is offered for as many days as anything else, only later
            var first = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(earliest, zone).DateTime);
            var last = first.AddDays(Math.Clamp(rules.DaysAhead, 0, ShopLocation.MaxDaysAhead));
            for (var day = first; day <= last; day = day.AddDays(1))
            {
                var count = 0;
                foreach (var span in BusinessHours.SpansOn(week, special, day))
                {
                    for (var start = span.Start; start + LeastMinutes <= span.End && count < MostPerDay; start += slot)
                    {
                        var end = Math.Min(start + slot, span.End);
                        if (!Exists(day, start, zone))
                        {
                            continue;
                        }
                        var from = Utc(day, start, zone);
                        if (from < earliest)
                        {
                            continue;
                        }
                        var have = taken != null && taken.TryGetValue(from, out var n) ? n : 0;
                        windows.Add(new ShopWindow(from, Utc(day, end, zone), rules.PerSlot > 0 && have >= rules.PerSlot));
                        count++;
                    }
                }
            }
            return windows;
        }

        /// <summary>The time on offer that starts at this moment, or nothing: what a customer chose is only ever one of the times offered</summary>
        public static ShopWindow? Find(IReadOnlyList<ShopWindow> offered, DateTimeOffset? start) =>
            start is { } wanted ? offered.FirstOrDefault(w => w.Start == wanted) : null;

        /// <summary>A clock time that a day skips (the hour lost in spring) is no time at all</summary>
        internal static bool Exists(DateOnly day, int minutes, TimeZoneInfo zone) => !zone.IsInvalidTime(Local(day, minutes));

        private static DateTime Local(DateOnly day, int minutes) => day.ToDateTime(TimeOnly.MinValue).AddMinutes(minutes);

        internal static DateTimeOffset Utc(DateOnly day, int minutes, TimeZoneInfo zone)
        {
            var local = Local(day, minutes);
            // A time that ends in the hour a spring day skips ends when the clocks land: 2:00 is 3:00 that night
            for (var moved = 0; zone.IsInvalidTime(local) && moved < 8; moved++)
            {
                local = local.AddMinutes(LeastMinutes);
            }
            // The hour that happens twice in autumn is read as the first of the two
            return new DateTimeOffset(TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(local, DateTimeKind.Unspecified), zone), TimeSpan.Zero);
        }
    }

    /// <summary>One thing in a cart, priced: what the sums are made from</summary>
    /// <param name="UnitCents">What one costs, extras included</param>
    public sealed record ShopPricedLine(long UnitCents, int Quantity, bool Taxable)
    {
        public long TotalCents => UnitCents * Quantity;

        /// <summary>What an offer on this thing takes off it, before anything is taken off the whole order</summary>
        public long OffCents { get; init; }

        public long NetCents => TotalCents - Math.Clamp(OffCents, 0, TotalCents);
    }

    /// <param name="Kind">One of <see cref="ShopDiscountKinds"/></param>
    /// <param name="Value">A whole percentage, or cents</param>
    public sealed record ShopDiscountTerms(string Kind, long Value);

    /// <param name="TipPercent">A share of the goods; left out when the customer typed an amount, or tips nothing</param>
    /// <param name="TipCents">An amount the customer typed</param>
    /// <param name="FeeCents">The delivery or shipping charge</param>
    /// <param name="TaxFee">Whether that charge is taxed, where the shop is: the owner's switch</param>
    /// <param name="TaxRate">A percentage: 6.5 is 6.5%</param>
    /// <param name="PlatformFeeBps">The platform's share of the goods, in hundredths of a percent; 0 while there is none</param>
    public sealed record ShopSumTerms(decimal TaxRate, long FeeCents = 0, bool TaxFee = false, ShopDiscountTerms? Discount = null, int? TipPercent = null,
        long? TipCents = null, int PlatformFeeBps = 0);

    public sealed record ShopSums(long SubtotalCents, long DiscountCents, long FeeCents, long TaxCents, long TipCents, long TotalCents, long PlatformFeeCents);

    /// <summary>
    /// What a cart comes to, from plain values. Money is whole cents throughout; where a share has to be
    /// rounded it is rounded half up, once, on the sum and never line by line.
    /// </summary>
    public static class ShopQuoteCalculator
    {
        public const long MaxTipCents = 1_000_00;
        public static readonly IReadOnlyList<int> TipPercents = [10, 15, 20];

        /// <summary>
        /// The sums of an order:
        /// <list type="bullet">
        /// <item>The discount comes off the goods, and never takes them below nothing.</item>
        /// <item>Tax is charged on the taxable goods after the discount, which is spread across taxable and
        /// untaxed goods in proportion; and on the delivery charge where the shop taxes it.</item>
        /// <item>A tip is a share of the goods before any discount, or an amount; it is never taxed.</item>
        /// <item>The platform's share is of the goods after the discount: not of tax, tips or delivery.</item>
        /// </list>
        /// </summary>
        public static ShopSums Sum(IReadOnlyList<ShopPricedLine> lines, ShopSumTerms terms)
        {
            var subtotal = lines.Sum(l => l.TotalCents);
            // What is left once each thing's own offer has come off it: the rest is worked out from that
            var net = lines.Sum(l => l.NetCents);
            var taxable = lines.Where(l => l.Taxable).Sum(l => l.NetCents);
            var off = OffWhole(net, terms.Discount);
            var goods = net - off;
            var discount = subtotal - goods;

            // The discount's part that fell on taxable goods
            var taxableAfter = net == 0 ? 0 : taxable - Share(off, taxable, net);
            var fee = Math.Max(0, terms.FeeCents);
            var taxBase = taxableAfter + (terms.TaxFee ? fee : 0);
            var tax = terms.TaxRate <= 0 ? 0 : (long)Math.Round(taxBase * terms.TaxRate / 100m, MidpointRounding.AwayFromZero);

            var tip = terms.TipCents is { } typed ? Math.Clamp(typed, 0, MaxTipCents)
                : terms.TipPercent is { } percent ? Math.Min(MaxTipCents, Share(subtotal, Math.Clamp(percent, 0, 100), 100))
                : 0;

            var platform = terms.PlatformFeeBps <= 0 ? 0 : Share(goods, Math.Min(terms.PlatformFeeBps, 10_000), 10_000);
            return new ShopSums(subtotal, discount, fee, tax, tip, goods + fee + tax + tip, platform);
        }

        /// <summary>What comes off a whole order of goods worth <paramref name="net"/>; never more than they are worth</summary>
        public static long OffWhole(long net, ShopDiscountTerms? terms) => Math.Min(net, terms switch
        {
            { Kind: ShopDiscountKinds.Percent } d => Share(net, Math.Clamp(d.Value, 0, 100), 100),
            { Kind: ShopDiscountKinds.Amount } d => Math.Max(0, d.Value),
            _ => 0,
        });

        /// <summary>
        /// Each line's own part of everything taken off an order: its offer, and its share of what came off the
        /// whole order. The parts add up to the discount <see cref="Sum"/> gives, and the parts on taxed goods to
        /// exactly what it took off before tax, so an order's lines and its sums never disagree by a cent.
        /// </summary>
        public static IReadOnlyList<long> Spread(IReadOnlyList<ShopPricedLine> lines, ShopDiscountTerms? terms)
        {
            var parts = lines.Select(l => l.TotalCents - l.NetCents).ToArray();
            var net = lines.Sum(l => l.NetCents);
            var off = OffWhole(net, terms);
            if (off > 0)
            {
                var onTaxed = Share(off, lines.Where(l => l.Taxable).Sum(l => l.NetCents), net);
                Give(onTaxed, true);
                Give(off - onTaxed, false);
            }
            return parts;

            // Whole cents to each line in proportion, and the cents left over to the lines that lost most by the rounding
            void Give(long cents, bool taxed)
            {
                var group = Enumerable.Range(0, lines.Count).Where(i => lines[i].Taxable == taxed && lines[i].NetCents > 0).ToList();
                var worth = group.Sum(i => lines[i].NetCents);
                if (cents <= 0 || worth <= 0)
                {
                    return;
                }
                var shares = group.Select(i => (Index: i, Whole: (long)((decimal)cents * lines[i].NetCents / worth), Lost: (decimal)cents * lines[i].NetCents % worth)).ToList();
                var over = cents - shares.Sum(s => s.Whole);
                foreach (var (share, place) in shares.OrderByDescending(s => s.Lost).ThenBy(s => s.Index).Select((s, i) => (s, i)))
                {
                    parts[share.Index] += share.Whole + (place < over ? 1 : 0);
                }
            }
        }

        /// <summary><paramref name="amount"/> times <paramref name="part"/> over <paramref name="whole"/>, rounded half up</summary>
        public static long Share(long amount, long part, long whole) =>
            whole <= 0 ? 0 : (long)Math.Round((decimal)amount * part / whole, MidpointRounding.AwayFromZero);

        /// <summary>
        /// What goes back when part of an order is refunded by line: the lines' own price, less their share of
        /// the discount, plus the tax that was charged on them. Never more than <paramref name="leftCents"/>.
        /// </summary>
        /// <param name="lineCents">What the refunded quantities cost, before discount and tax</param>
        /// <param name="taxableLineCents">The part of that which was taxed</param>
        public static long RefundFor(long lineCents, long taxableLineCents, long subtotalCents, long discountCents, decimal taxRate, long leftCents)
        {
            var goods = lineCents - Share(discountCents, lineCents, subtotalCents);
            var taxed = taxableLineCents - Share(discountCents, taxableLineCents, subtotalCents);
            var tax = taxRate <= 0 ? 0 : (long)Math.Round(taxed * taxRate / 100m, MidpointRounding.AwayFromZero);
            return Math.Clamp(goods + tax, 0, Math.Max(0, leftCents));
        }

        /// <summary>What so many of a line came to after its discount, before tax: the first of them, then the next, so that all of them come to the whole</summary>
        public static long NetOf(ShopOrderLine line, int quantity) =>
            (line.UnitCents * quantity) - Share(line.DiscountCents ?? 0, quantity, line.Quantity);

        /// <summary>
        /// What goes back for some of an order's lines: what was really paid for them, and the tax on it. Counted
        /// from what has already gone back, so refunding an order thing by thing comes to exactly what its things
        /// and their tax came to. An order made before each line kept its discount is worked out as it was then.
        /// </summary>
        public static long RefundFor(ShopOrder order, IReadOnlyCollection<ShopOrderLine> lines, IReadOnlyList<(ShopOrderLine Line, int Quantity)> picked, long leftCents)
        {
            if (lines.Any(l => l.DiscountCents == null))
            {
                return RefundFor(picked.Sum(p => p.Line.UnitCents * p.Quantity), picked.Where(p => p.Line.Taxable).Sum(p => p.Line.UnitCents * p.Quantity),
                    order.SubtotalCents, order.DiscountCents, order.TaxRate, leftCents);
            }

            long Tax(long cents) => order.TaxRate <= 0 ? 0 : (long)Math.Round(cents * order.TaxRate / 100m, MidpointRounding.AwayFromZero);
            var goods = picked.Sum(p => NetOf(p.Line, p.Line.RefundedQuantity + p.Quantity) - NetOf(p.Line, p.Line.RefundedQuantity));
            var before = lines.Where(l => l.Taxable).Sum(l => NetOf(l, l.RefundedQuantity));
            var now = picked.Where(p => p.Line.Taxable).Sum(p => NetOf(p.Line, p.Line.RefundedQuantity + p.Quantity) - NetOf(p.Line, p.Line.RefundedQuantity));
            return Math.Clamp(goods + Tax(before + now) - Tax(before), 0, Math.Max(0, leftCents));
        }
    }
}
