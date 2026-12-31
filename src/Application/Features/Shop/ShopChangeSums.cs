using System.Text.Json;
using Elysian.Domain.Data;

namespace Elysian.Application.Features.Shop
{
    /// <summary>So many of a line taken out of an order</summary>
    /// <param name="Sent">They were with the customer and have come back, or are on their way: an exchange</param>
    public sealed record ShopChangeOut(Guid LineId, int Quantity, bool Sent = false);

    /// <summary>Something put in an order, priced as it was when the change was asked for</summary>
    /// <param name="Held">The location's count was lowered for it</param>
    public sealed record ShopChangeIn(Guid ItemId, Guid VariantId, string Name, string? Options, IReadOnlyList<ShopQuoteAddOn>? AddOns, long UnitCents, int Quantity,
        string? Note, string? NoteLabel, bool Taxable, bool Held, long? CostCents, DateOnly? ReadyFrom, bool Preorder);

    /// <summary>What an order comes to</summary>
    public sealed record ShopOrderTotals(long SubtotalCents, long DiscountCents, long TaxCents, long TotalCents)
    {
        public long GoodsCents => SubtotalCents - DiscountCents;
    }

    /// <summary>
    /// What an order comes to with something taken out or put in, from its own lines. What was there keeps the price
    /// that was paid and its own part of the discount; what is added is at its price now, with none. The delivery
    /// charge and the tip stay as they were. An order with nothing changed comes to exactly what it came to before.
    /// </summary>
    public static class ShopChangeSums
    {
        public sealed record Piece(Guid? LineId, long UnitCents, int Quantity, long DiscountCents, bool Taxable);

        private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

        public static string Write<T>(IReadOnlyList<T> things) => JsonSerializer.Serialize(things, Json);

        public static IReadOnlyList<ShopChangeOut> Outs(this ShopOrderChange change) => Read<ShopChangeOut>(change.OutJson);

        public static IReadOnlyList<ShopChangeIn> Ins(this ShopOrderChange change) => Read<ShopChangeIn>(change.InJson);

        private static List<T> Read<T>(string? json) => string.IsNullOrEmpty(json) ? [] : JsonSerializer.Deserialize<List<T>>(json, Json) ?? [];

        /// <summary>Each line's part of the discount. An order made before lines kept theirs has it worked out in proportion, as its refunds are.</summary>
        public static IReadOnlyList<long> Discounts(ShopOrder order, IReadOnlyList<ShopOrderLine> lines) => lines.All(l => l.DiscountCents != null)
            ? [.. lines.Select(l => l.DiscountCents!.Value)]
            : ShopQuoteCalculator.Spread([.. lines.Select(l => new ShopPricedLine(l.UnitCents, l.Quantity, l.Taxable))], new ShopDiscountTerms(ShopDiscountKinds.Amount, order.DiscountCents));

        public static IReadOnlyList<Piece> Pieces(ShopOrder order)
        {
            var lines = order.Lines.Where(l => l.Quantity > 0).OrderBy(l => l.SortOrder).ToList();
            var discounts = Discounts(order, lines);
            return [.. lines.Select((l, i) => new Piece(l.ShopOrderLineId, l.UnitCents, l.Quantity, discounts[i], l.Taxable))];
        }

        public static IReadOnlyList<Piece> After(IReadOnlyList<Piece> pieces, IReadOnlyList<ShopChangeOut> outs, IReadOnlyList<ShopChangeIn> ins) =>
        [
            .. pieces.Select(p =>
            {
                var left = p.Quantity - outs.Where(o => o.LineId == p.LineId).Sum(o => o.Quantity);
                return p with { Quantity = left, DiscountCents = ShopQuoteCalculator.Share(p.DiscountCents, left, p.Quantity) };
            }).Where(p => p.Quantity > 0),
            .. ins.Select(i => new Piece(null, i.UnitCents, i.Quantity, 0, i.Taxable)),
        ];

        public static ShopOrderTotals Sum(ShopOrder order, IReadOnlyList<Piece> pieces)
        {
            var subtotal = pieces.Sum(p => p.UnitCents * p.Quantity);
            var discount = pieces.Sum(p => p.DiscountCents);
            var taxed = pieces.Where(p => p.Taxable).Sum(p => (p.UnitCents * p.Quantity) - p.DiscountCents) + (order.FeeTaxed ? order.FeeCents : 0);
            var tax = order.TaxRate <= 0 ? 0 : (long)Math.Round(taxed * order.TaxRate / 100m, MidpointRounding.AwayFromZero);
            return new(subtotal, discount, tax, subtotal - discount + order.FeeCents + tax + order.TipCents);
        }
    }
}
