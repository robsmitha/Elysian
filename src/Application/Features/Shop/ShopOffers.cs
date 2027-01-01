using System.Text.Json;
using Elysian.Domain.Data;
using Elysian.Infrastructure.Context;
using Microsoft.EntityFrameworkCore;

namespace Elysian.Application.Features.Shop
{
    /// <summary>One line of a cart, as offers see it</summary>
    /// <param name="BaseCents">What one costs now, its own sale included and its extras not: extras are never on offer</param>
    /// <param name="ExtraCents">What the extras chosen add to one</param>
    /// <param name="OnSale">It is on sale by itself already</param>
    public sealed record ShopOfferThing(Guid ItemId, Guid? CategoryId, long BaseCents, long ExtraCents, int Quantity, bool Taxable, bool OnSale)
    {
        public long UnitCents => BaseCents + ExtraCents;
    }

    /// <param name="Cents">What it took off, the delivery charge included</param>
    public sealed record ShopOfferUsed(ShopDiscount Offer, long Cents);

    /// <summary>A cart with its offers worked out</summary>
    /// <param name="UnitCents">What one of each line costs: less than it did where an offer changed its price</param>
    /// <param name="OffCents">What else is taken off each line. Together they are the order's discount.</param>
    /// <param name="Prices">Some line's price is an offer's</param>
    /// <param name="Used">What took something off, but for the ones that are simply prices</param>
    public sealed record ShopOfferSums(IReadOnlyList<long> UnitCents, IReadOnlyList<long> OffCents, long SubtotalCents, long FeeCents, bool Prices, IReadOnlyList<ShopOfferUsed> Used)
    {
        /// <summary>What the goods and getting them come to, before tax: the least of these is the best for the customer</summary>
        public long LeftCents => SubtotalCents - OffCents.Sum() + FeeCents;
    }

    /// <summary>An offer as an order or a cart keeps it: what it is called and what it took off</summary>
    /// <param name="Id">Whose use it holds; empty once that was given back</param>
    public sealed record ShopOfferLine(string Name, long Cents, Guid? Id = null, string? Code = null);

    /// <summary>
    /// What a shop's offers take off a cart, from plain values.
    /// <list type="bullet">
    /// <item>An offer that works by itself on certain items is their price: the page, the cart and the order all say it,
    /// and nothing more is said of a discount.</item>
    /// <item>That price always holds, so a cart never asks more for a thing than its page did. A second offer takes more off
    /// the same thing only where both say they can be used together, or as far as it would have saved more by itself.</item>
    /// <item>Offers that say they can be used together are; any other is had alone. Of all the ways that leaves, the
    /// customer gets the one that costs them least, delivery included.</item>
    /// <item>What is taken off is kept line by line, so tax, part refunds and returns follow each thing.</item>
    /// </list>
    /// </summary>
    public static class ShopOffers
    {
        private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

        /// <summary>It works by itself, on certain items: it is their price</summary>
        public static bool IsPrice(this ShopDiscount offer) => offer.Code == null && offer.Gives == ShopOfferGives.Items;

        /// <summary>The page shows it before anything is in a cart</summary>
        public static bool IsShown(this ShopDiscount offer) => offer.Code == null && offer.Gives is (ShopOfferGives.Items or ShopOfferGives.Some);

        /// <summary>Whether one that works by itself should be on, on a day</summary>
        public static bool Runs(this ShopDiscount offer, DateOnly today) => offer.Code == null && offer.IsActive && (offer.StartsOn == null || offer.StartsOn <= today)
            && (offer.EndsOn == null || offer.EndsOn >= today) && (offer.MaxUses == null || offer.Uses < offer.MaxUses);

        public static string Title(this ShopDiscount offer) => offer.Name ?? offer.Code ?? "Offer";

        /// <summary>Every offer that is working by itself just now</summary>
        public static Task<List<ShopDiscount>> RunningOffersAsync(this ElysianContext context, CancellationToken cancellationToken) =>
            context.ShopDiscounts.AsNoTracking().Where(d => d.Code == null && d.IsRunning && d.IsActive).OrderBy(d => d.Name).ThenBy(d => d.ShopDiscountId).ToListAsync(cancellationToken);

        public static IReadOnlyList<Guid> Ids(string? json) => string.IsNullOrEmpty(json) ? [] : JsonSerializer.Deserialize<List<Guid>>(json) ?? [];

        public static string? IdsJson(IReadOnlyCollection<Guid>? ids) => ids is not { Count: > 0 } ? null : JsonSerializer.Serialize(ids.Distinct());

        /// <summary>Whether an offer on certain things is on this one</summary>
        public static bool Covers(this ShopDiscount offer, Guid itemId, Guid? categoryId) =>
            Ids(offer.ItemIdsJson).Contains(itemId) || (categoryId is { } category && Ids(offer.CategoryIdsJson).Contains(category));

        private static long Off(ShopDiscount offer, long cents) => offer.Kind == ShopDiscountKinds.Percent
            ? ShopQuoteCalculator.Share(cents, Math.Clamp(offer.Value, 0, 100), 100) : Math.Min(cents, Math.Max(0, offer.Value));

        /// <summary>What one costs with the best of the offers that are its price; never nothing</summary>
        public static long Price(IReadOnlyList<ShopDiscount> offers, Guid itemId, Guid? categoryId, long cents, bool onSale)
        {
            var best = cents;
            foreach (var offer in offers.Where(o => o.IsPrice() && !(o.SkipsSales && onSale) && o.Covers(itemId, categoryId)))
            {
                best = Math.Min(best, Math.Max(1, cents - Off(offer, cents)));
            }
            return best;
        }

        /// <summary>"Buy 2, get 1 free": the line of words an item's page has for it</summary>
        public static string Words(this ShopDiscount offer) => $"Buy {offer.BuyQuantity}, get {offer.GetQuantity} " + offer switch
        {
            { Kind: ShopDiscountKinds.Percent, Value: >= 100 } => "free",
            { Kind: ShopDiscountKinds.Percent, Value: 50 } => "half price",
            { Kind: ShopDiscountKinds.Percent } => $"at {offer.Value}% off",
            _ => $"for {ShopMoney.Format(offer.Value)} less{(offer.GetQuantity > 1 ? " each" : "")}",
        };

        /// <summary>The words for an item, or null when no such offer is on it</summary>
        public static string? WordsFor(IReadOnlyList<ShopDiscount> offers, Guid itemId, Guid? categoryId, bool onSale) =>
            offers.FirstOrDefault(o => o.Code == null && o.Gives == ShopOfferGives.Some && !(o.SkipsSales && onSale) && o.Covers(itemId, categoryId))?.Words();

        /// <param name="offers">The ones that may be used at all: running, or the code that was typed. Their smallest order is looked at here.</param>
        /// <param name="fee">The charge for getting the order there, for goods that come to so much</param>
        public static ShopOfferSums Best(IReadOnlyList<ShopOfferThing> things, IReadOnlyList<ShopDiscount> offers, Func<long, long> fee)
        {
            var ways = new List<IReadOnlyList<ShopDiscount>>();
            var prices = offers.Where(o => o.IsPrice()).ToList();
            var together = offers.Where(o => o.Combines && !o.IsPrice()).ToList();
            // What was typed is asked for, so it goes first and wins a draw
            ways.AddRange(offers.Where(o => o is { Code: not null, Combines: false }).Select(o => (IReadOnlyList<ShopDiscount>)[o]));
            ways.Add(together);
            ways.Add([]);
            ways.AddRange(offers.Where(o => o is { Code: null, Combines: false } && !o.IsPrice()).Select(o => (IReadOnlyList<ShopDiscount>)[o]));
            return ways.Select(way => Of(things, [.. way, .. prices], fee)).MinBy(s => s.LeftCents)!;
        }

        /// <summary>One way of putting offers together, worked out in full. The ones that are prices hold whatever else is in it.</summary>
        public static ShopOfferSums Of(IReadOnlyList<ShopOfferThing> things, IReadOnlyList<ShopDiscount> offers, Func<long, long> fee)
        {
            var prices = things.Select(t => Price(offers, t.ItemId, t.CategoryId, t.BaseCents, t.OnSale)).ToArray();
            // What the others start from: the price where both say they can be used together, and what it was before where not
            var both = offers.Where(o => !o.IsPrice()).All(o => o.Combines) ? offers.Where(o => o.Combines).ToList() : [];
            var from = things.Select(t => Price(both, t.ItemId, t.CategoryId, t.BaseCents, t.OnSale)).ToArray();
            var units = things.Select((t, i) => prices[i] + t.ExtraCents).ToArray();
            var onSale = things.Select((t, i) => t.OnSale || prices[i] < t.BaseCents).ToArray();
            var subtotal = things.Select((t, i) => units[i] * t.Quantity).Sum();
            var off = new long[things.Count];
            var took = new List<(ShopDiscount Offer, long[] Cents)>();
            var used = new List<ShopOfferUsed>();
            var usable = offers.Where(o => !o.IsPrice() && subtotal >= o.MinimumCents).ToList();
            bool On(ShopDiscount offer, int i) => !(offer.SkipsSales && onSale[i]) && (offer.Gives is ShopOfferGives.Order || offer.Covers(things[i].ItemId, things[i].CategoryId));

            // What one of a line costs after what came before, extras not counted
            var each = from.ToArray();
            foreach (var offer in usable.Where(o => o.Gives == ShopOfferGives.Items))
            {
                var cents = new long[things.Count];
                for (var i = 0; i < things.Count; i++)
                {
                    if (On(offer, i))
                    {
                        var less = Off(offer, each[i]);
                        each[i] -= less;
                        cents[i] = less * things[i].Quantity;
                    }
                }
                Took(offer, cents);
            }

            // One of a thing counts toward one of these at most
            var free = things.Select(t => t.Quantity).ToArray();
            foreach (var offer in usable.Where(o => o is { Gives: ShopOfferGives.Some, BuyQuantity: > 0, GetQuantity: > 0 }))
            {
                var on = Enumerable.Range(0, things.Count).Where(i => free[i] > 0 && On(offer, i)).OrderBy(i => each[i]).ToList();
                var have = on.Sum(i => free[i]);
                var set = offer.BuyQuantity + offer.GetQuantity;
                var times = Math.Min(have / set, offer.MaxTimes ?? int.MaxValue);
                // With some of the next lot there, what is past the ones to buy counts too
                var next = times < (offer.MaxTimes ?? int.MaxValue) ? Math.Max(0, (have % set) - offer.BuyQuantity) : 0;
                var gets = (times * offer.GetQuantity) + next;
                var spent = (times * set) + (next > 0 ? offer.BuyQuantity + next : 0);
                var cents = new long[things.Count];
                // The cheapest are the ones that cost less
                foreach (var i in on)
                {
                    var count = Math.Min(gets, free[i]);
                    var less = Off(offer, each[i]) * count;
                    (gets, spent, free[i]) = (gets - count, spent - count, free[i] - count);
                    cents[i] = less;
                }
                foreach (var i in on)
                {
                    var count = Math.Min(spent, free[i]);
                    (spent, free[i]) = (spent - count, free[i] - count);
                }
                Took(offer, cents);
            }

            foreach (var offer in usable.Where(o => o.Gives == ShopOfferGives.Order))
            {
                var on = Enumerable.Range(0, things.Count).Where(i => On(offer, i)).ToList();
                var now = on.Select(i => new ShopPricedLine(from[i] + things[i].ExtraCents, things[i].Quantity, things[i].Taxable) { OffCents = off[i] }).ToList();
                var spread = ShopQuoteCalculator.Spread(now, new ShopDiscountTerms(offer.Kind, offer.Value));
                var cents = new long[things.Count];
                for (var n = 0; n < on.Count; n++)
                {
                    cents[on[n]] = spread[n] - off[on[n]];
                }
                Took(offer, cents);
            }

            // What a thing's own price already takes off comes out of what the others would have taken off it
            for (var i = 0; i < things.Count; i++)
            {
                var already = Math.Min(off[i], (from[i] - prices[i]) * things[i].Quantity);
                off[i] -= already;
                foreach (var (_, cents) in Enumerable.Reverse(took))
                {
                    var less = Math.Min(already, cents[i]);
                    (cents[i], already) = (cents[i] - less, already - less);
                }
            }
            used.AddRange(took.Select(t => new ShopOfferUsed(t.Offer, t.Cents.Sum())).Where(u => u.Cents > 0));

            var charge = fee(subtotal);
            if (usable.FirstOrDefault(o => o.Gives == ShopOfferGives.Delivery) is { } carried)
            {
                if (charge > 0)
                {
                    used.Add(new(carried, charge));
                }
                charge = 0;
            }
            return new(units, off, subtotal, charge, prices.Where((p, i) => p < things[i].BaseCents).Any(), used);

            void Took(ShopDiscount offer, long[] cents)
            {
                took.Add((offer, cents));
                for (var i = 0; i < cents.Length; i++)
                {
                    off[i] += cents[i];
                }
            }
        }

        // ---- What an order keeps

        /// <summary>
        /// The offers to name beside the sums; null when a code took money off and nothing else did, which the sums say
        /// by themselves and always have
        /// </summary>
        public static IReadOnlyList<ShopOfferLine>? ToName(IReadOnlyList<ShopOfferUsed> used) => used.Count == 0 || (used.Count == 1 && used[0].Offer is { Code: not null, Gives: not ShopOfferGives.Delivery })
            ? null : [.. used.Select(u => new ShopOfferLine(u.Offer.Title(), u.Cents, u.Offer.ShopDiscountId, u.Offer.Code))];

        public static string? Write(IReadOnlyList<ShopOfferLine>? lines) => lines is not { Count: > 0 } ? null : JsonSerializer.Serialize(lines, Json);

        public static IReadOnlyList<ShopOfferLine> Offers(this ShopOrder order) => string.IsNullOrEmpty(order.OffersJson) ? [] : JsonSerializer.Deserialize<List<ShopOfferLine>>(order.OffersJson, Json) ?? [];

        /// <summary>For showing: whose use it holds is nobody else's business</summary>
        public static IReadOnlyList<ShopOfferLine>? Named(this ShopOrder order) => order.Offers() is { Count: > 0 } offers ? [.. offers.Select(o => o with { Id = null })] : null;

        /// <summary>The offers whose use an order holds</summary>
        public static IReadOnlyList<Guid> Held(this ShopOrder order) =>
            [.. order.Offers().Where(o => o.Id != null).Select(o => o.Id!.Value).Concat(order.ShopDiscountId is { } code ? [code] : []).Distinct()];

        /// <summary>Takes them off the order, to be given back as it is saved</summary>
        public static IReadOnlyList<Guid> LetGo(this ShopOrder order)
        {
            var held = order.Held();
            order.ShopDiscountId = null;
            order.OffersJson = Write(order.Named());
            return held;
        }
    }
}
