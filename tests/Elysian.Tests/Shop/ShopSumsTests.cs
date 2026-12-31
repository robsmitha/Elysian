using Elysian.Application.Features.Shop;
using Elysian.Domain.Data;

namespace Elysian.Tests.Shop
{
    /// <summary>
    /// Each line of an order keeps its own discount. The sums an order came to before that are held here as they
    /// were, and run beside the new ones on thousands of made-up carts: nobody's code gives a different total.
    /// </summary>
    public class ShopSumsTests
    {
        private const int Carts = 20_000;

        /// <summary>The sums exactly as they were at Elysian 0.0.168</summary>
        private static ShopSums Before(IReadOnlyList<ShopPricedLine> lines, ShopSumTerms terms)
        {
            var subtotal = lines.Sum(l => l.TotalCents);
            var taxable = lines.Where(l => l.Taxable).Sum(l => l.TotalCents);
            var discount = terms.Discount switch
            {
                { Kind: ShopDiscountKinds.Percent } d => ShopQuoteCalculator.Share(subtotal, Math.Clamp(d.Value, 0, 100), 100),
                { Kind: ShopDiscountKinds.Amount } d => Math.Max(0, d.Value),
                _ => 0,
            };
            discount = Math.Min(discount, subtotal);
            var goods = subtotal - discount;
            var taxableAfter = subtotal == 0 ? 0 : taxable - ShopQuoteCalculator.Share(discount, taxable, subtotal);
            var fee = Math.Max(0, terms.FeeCents);
            var taxBase = taxableAfter + (terms.TaxFee ? fee : 0);
            var tax = terms.TaxRate <= 0 ? 0 : (long)Math.Round(taxBase * terms.TaxRate / 100m, MidpointRounding.AwayFromZero);
            var tip = terms.TipCents is { } typed ? Math.Clamp(typed, 0, ShopQuoteCalculator.MaxTipCents)
                : terms.TipPercent is { } percent ? Math.Min(ShopQuoteCalculator.MaxTipCents, ShopQuoteCalculator.Share(subtotal, Math.Clamp(percent, 0, 100), 100))
                : 0;
            var platform = terms.PlatformFeeBps <= 0 ? 0 : ShopQuoteCalculator.Share(goods, Math.Min(terms.PlatformFeeBps, 10_000), 10_000);
            return new ShopSums(subtotal, discount, fee, tax, tip, goods + fee + tax + tip, platform);
        }

        private static IEnumerable<(List<ShopPricedLine> Lines, ShopSumTerms Terms)> MadeUp()
        {
            var random = new Random(20261231);
            for (var i = 0; i < Carts; i++)
            {
                var lines = Enumerable.Range(0, random.Next(1, 9)).Select(_ => new ShopPricedLine(random.Next(0, 20_000), random.Next(1, 12), random.Next(3) > 0)).ToList();
                var discount = random.Next(4) switch
                {
                    0 => null,
                    1 => new ShopDiscountTerms(ShopDiscountKinds.Amount, random.Next(0, 60_000)),
                    _ => new ShopDiscountTerms(ShopDiscountKinds.Percent, random.Next(0, 101)),
                };
                yield return (lines, new ShopSumTerms(random.Next(0, 2000) / 100m, random.Next(0, 1500), random.Next(2) == 0, discount, random.Next(0, 25), null, random.Next(0, 500)));
            }
        }

        [Fact]
        public void Every_code_there_is_today_gives_the_same_sums_to_the_cent()
        {
            foreach (var (lines, terms) in MadeUp())
            {
                Assert.Equal(Before(lines, terms), ShopQuoteCalculator.Sum(lines, terms));
            }
        }

        [Fact]
        public void The_lines_own_discounts_add_up_to_the_orders_and_never_pass_what_a_line_costs()
        {
            foreach (var (lines, terms) in MadeUp())
            {
                var parts = ShopQuoteCalculator.Spread(lines, terms.Discount);
                var sums = ShopQuoteCalculator.Sum(lines, terms);

                Assert.Equal(sums.DiscountCents, parts.Sum());
                Assert.All(parts.Zip(lines), p => Assert.InRange(p.First, 0, p.Second.TotalCents));
                // And what is left of the taxed ones is exactly what was taxed
                var taxed = lines.Zip(parts).Where(l => l.First.Taxable).Sum(l => l.First.TotalCents - l.Second) + (terms.TaxFee ? terms.FeeCents : 0);
                Assert.Equal(sums.TaxCents, (long)Math.Round(taxed * terms.TaxRate / 100m, MidpointRounding.AwayFromZero));
            }
        }

        [Fact]
        public void An_offer_on_one_thing_comes_off_that_thing_and_an_orders_own_comes_off_what_is_left()
        {
            // A candle at $20 with $5 off, and bread at $20 that isn't taxed; then a tenth off the lot
            List<ShopPricedLine> lines = [new(2000, 1, true) { OffCents = 500 }, new(2000, 1, false)];
            var tenth = new ShopDiscountTerms(ShopDiscountKinds.Percent, 10);

            Assert.Equal([650L, 200L], ShopQuoteCalculator.Spread(lines, tenth));
            var sums = ShopQuoteCalculator.Sum(lines, new ShopSumTerms(10m, Discount: tenth));
            Assert.Equal((4000L, 850L, 135L, 3285L), (sums.SubtotalCents, sums.DiscountCents, sums.TaxCents, sums.TotalCents));
        }

        [Fact]
        public void Refunding_an_order_one_thing_at_a_time_gives_back_exactly_what_its_goods_came_to()
        {
            var random = new Random(7);
            foreach (var (priced, terms) in MadeUp().Take(4000))
            {
                var sums = ShopQuoteCalculator.Sum(priced, terms with { FeeCents = 0, TipPercent = null });
                var parts = ShopQuoteCalculator.Spread(priced, terms.Discount);
                var lines = priced.Select((l, i) => new ShopOrderLine { UnitCents = l.UnitCents, Quantity = l.Quantity, Taxable = l.Taxable, DiscountCents = parts[i] }).ToList();
                var order = new ShopOrder { TaxRate = terms.TaxRate, SubtotalCents = sums.SubtotalCents, DiscountCents = sums.DiscountCents };

                long back = 0;
                while (lines.Where(l => l.RefundedQuantity < l.Quantity).ToList() is { Count: > 0 } left)
                {
                    var line = left[random.Next(left.Count)];
                    var some = random.Next(1, line.Quantity - line.RefundedQuantity + 1);
                    back += ShopQuoteCalculator.RefundFor(order, lines, [(line, some)], sums.TotalCents - back);
                    line.RefundedQuantity += some;
                }
                Assert.Equal(sums.TotalCents, back);
            }
        }

        [Fact]
        public void An_order_from_before_lines_kept_their_discount_is_refunded_as_it_was_then()
        {
            var line = new ShopOrderLine { UnitCents = 1000, Quantity = 4, Taxable = true };
            var order = new ShopOrder { TaxRate = 10, SubtotalCents = 4000, DiscountCents = 800 };

            Assert.Equal(880, ShopQuoteCalculator.RefundFor(order, [line], [(line, 1)], 9999));
        }
    }
}
