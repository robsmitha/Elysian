using Elysian.Application.Features.Shop;
using Elysian.Domain.Data;

namespace Elysian.Tests.Shop
{
    /// <summary>What offers take off a cart, from plain values</summary>
    public class ShopOffersTests
    {
        private static readonly Guid Mug = Guid.NewGuid(), Bowl = Guid.NewGuid(), Card = Guid.NewGuid(), Pots = Guid.NewGuid();

        private static ShopOfferThing Thing(Guid item, long cents, int quantity = 1, long extra = 0, bool onSale = false, bool taxed = true) =>
            new(item, item == Card ? null : Pots, cents, extra, quantity, taxed, onSale);

        private static ShopDiscount Offer(string gives, string? code = null, long percent = 0, long amount = 0, Guid[]? items = null, Guid[]? categories = null, int buy = 0, int get = 0,
            int? times = null, bool combines = false, bool skips = false, long minimum = 0) => new()
        {
            ShopDiscountId = Guid.NewGuid(), Code = code, Name = code == null ? "Spring" : null, Gives = gives, Kind = percent > 0 ? ShopDiscountKinds.Percent : ShopDiscountKinds.Amount,
            Value = percent > 0 ? percent : amount, ItemIdsJson = ShopOffers.IdsJson(items), CategoryIdsJson = ShopOffers.IdsJson(categories), BuyQuantity = buy, GetQuantity = get,
            MaxTimes = times, Combines = combines, SkipsSales = skips, MinimumCents = minimum, IsRunning = true,
        };

        private static long Off(ShopOfferSums sums) => sums.OffCents.Sum();

        /// <summary>Thousands of made-up carts, each with a code as codes have always been: to the cent what they came to before there were offers</summary>
        [Fact]
        public void A_code_that_existed_before_takes_off_exactly_what_it_did()
        {
            var random = new Random(20261231);
            for (var n = 0; n < 20_000; n++)
            {
                var things = Enumerable.Range(0, random.Next(1, 7)).Select(_ => new ShopOfferThing(Guid.NewGuid(), Guid.NewGuid(), random.Next(1, 20_000), random.Next(3) == 0 ? random.Next(1, 900) : 0,
                    random.Next(1, 6), random.Next(4) != 0, random.Next(5) == 0)).ToList();
                var code = random.Next(2) == 0 ? Offer(ShopOfferGives.Order, "OLD", percent: random.Next(1, 101)) : Offer(ShopOfferGives.Order, "OLD", amount: random.Next(1, 30_000));
                var rate = random.Next(0, 1200) / 100m;
                var charge = random.Next(0, 2000);
                var (taxFee, tip) = (random.Next(2) == 0, random.Next(0, 3) * 10);
                List<ShopPricedLine> old = [.. things.Select(t => new ShopPricedLine(t.UnitCents, t.Quantity, t.Taxable))];
                var terms = new ShopDiscountTerms(code.Kind, code.Value);
                var before = ShopQuoteCalculator.Sum(old, new ShopSumTerms(rate, charge, taxFee, terms, tip, null, 250));

                var best = ShopOffers.Best(things, [code], _ => charge);
                var now = ShopQuoteCalculator.Sum([.. old.Select((l, i) => l with { OffCents = best.OffCents[i] })], new ShopSumTerms(rate, best.FeeCents, taxFee, null, tip, null, 250));

                Assert.Equal(before, now);
                Assert.Equal(ShopQuoteCalculator.Spread(old, terms), best.OffCents);
                Assert.Equal(before.DiscountCents, best.Used.Sum(u => u.Cents));
                Assert.Null(ShopOffers.ToName(best.Used));
            }
        }

        /// <summary>Whatever is put together, nothing goes below nothing, what is named is what came off, and no other way costs the customer less</summary>
        [Fact]
        public void The_customer_gets_the_way_that_costs_least_and_it_always_adds_up()
        {
            var random = new Random(7);
            var gives = new[] { ShopOfferGives.Order, ShopOfferGives.Items, ShopOfferGives.Some, ShopOfferGives.Delivery };
            for (var n = 0; n < 5_000; n++)
            {
                var ids = new[] { Mug, Bowl, Card };
                var things = Enumerable.Range(0, random.Next(1, 5)).Select(_ => Thing(ids[random.Next(3)], random.Next(1, 9000), random.Next(1, 7), random.Next(0, 300), random.Next(4) == 0)).ToList();
                var offers = Enumerable.Range(0, random.Next(0, 6)).Select(i => Offer(gives[random.Next(4)], i == 0 && random.Next(2) == 0 ? "CODE" : null, percent: random.Next(2) * random.Next(1, 100),
                    amount: random.Next(1, 4000), items: [ids[random.Next(3)]], buy: random.Next(1, 4), get: random.Next(1, 3), times: random.Next(3) == 0 ? 1 : null, combines: random.Next(2) == 0,
                    skips: random.Next(3) == 0, minimum: random.Next(3) == 0 ? random.Next(0, 20_000) : 0)).ToList();
                foreach (var price in offers.Where(o => o.IsPrice())) { price.MinimumCents = 0; }

                var best = ShopOffers.Best(things, offers, _ => 700);

                Assert.All(best.OffCents.Select((off, i) => (off, whole: best.UnitCents[i] * things[i].Quantity)), l => Assert.InRange(l.off, 0, l.whole));
                Assert.Equal(best.Used.Sum(u => u.Cents), Off(best) + 700 - best.FeeCents);
                Assert.True(best.LeftCents <= ShopOffers.Of(things, [], _ => 700).LeftCents);
                var prices = offers.Where(o => o.IsPrice()).ToList();
                Assert.All(offers.Where(o => !o.Combines && !o.IsPrice()), o => Assert.True(best.LeftCents <= ShopOffers.Of(things, [o, .. prices], _ => 700).LeftCents));
                // Whatever else is used, nothing costs more than its page says
                Assert.Equal(things.Select(t => ShopOffers.Price(offers, t.ItemId, t.CategoryId, t.BaseCents, t.OnSale) + t.ExtraCents), best.UnitCents);
                Assert.True(best.Used.Count <= 1 || best.Used.All(u => u.Offer.Combines));
            }
        }

        [Fact]
        public void Buy_two_get_one_free_gives_the_cheapest_and_repeats_up_to_its_most()
        {
            var offer = Offer(ShopOfferGives.Some, percent: 100, categories: [Pots], buy: 2, get: 1);
            Assert.Equal("Buy 2, get 1 free", offer.Words());
            var things = new[] { Thing(Mug, 1800, 2), Thing(Bowl, 2400, 1), Thing(Card, 100, 5) };
            var sums = ShopOffers.Best(things, [offer], _ => 0);
            Assert.Equal([1800L, 0L, 0L], sums.OffCents);

            // Six: the two cheapest. Five: one lot, and two of the next aren't enough for another.
            Assert.Equal(3600, Off(ShopOffers.Best([Thing(Mug, 1800, 2), Thing(Bowl, 2400, 4)], [offer], _ => 0)));
            Assert.Equal(1800, Off(ShopOffers.Best([Thing(Mug, 1800, 2), Thing(Bowl, 2400, 3)], [offer], _ => 0)));
            offer.MaxTimes = 1;
            Assert.Equal(1800, Off(ShopOffers.Best([Thing(Mug, 1800, 2), Thing(Bowl, 2400, 4)], [offer], _ => 0)));

            // Extras are paid for, and a thing on sale is left out when the shop says so
            Assert.Equal(1800, Off(ShopOffers.Best([Thing(Mug, 1800, 3, extra: 500)], [offer], _ => 0)));
            offer.SkipsSales = true;
            Assert.Equal(0, Off(ShopOffers.Best([Thing(Mug, 1800, 3, onSale: true)], [offer], _ => 0)));
            Assert.Equal("Buy 1, get 2 half price", Offer(ShopOfferGives.Some, percent: 50, buy: 1, get: 2).Words());
            Assert.Equal("Buy 3, get 1 for $5 less", Offer(ShopOfferGives.Some, amount: 500, buy: 3, get: 1).Words());
        }

        [Fact]
        public void An_offer_that_is_a_price_always_holds_and_a_code_that_cant_go_with_it_takes_only_what_it_would_save_beyond_it()
        {
            var sale = Offer(ShopOfferGives.Items, percent: 20, items: [Mug]);
            var code = Offer(ShopOfferGives.Order, "TEN", percent: 10);
            var few = ShopOffers.Best([Thing(Mug, 1000, 1), Thing(Card, 500, 1)], [code, sale], _ => 0);
            Assert.Equal((800L, true, 50L, code), (few.UnitCents[0], few.Prices, Off(few), Assert.Single(few.Used).Offer));

            // On that thing alone the code saves less than its price does, and one that saves more takes the rest
            Assert.Empty(ShopOffers.Best([Thing(Mug, 1000, 2)], [code, sale], _ => 0).Used);
            var more = ShopOffers.Best([Thing(Mug, 1000, 2)], [Offer(ShopOfferGives.Order, "HALF", percent: 50), sale], _ => 0);
            Assert.Equal((800L, 600L, 600L), (more.UnitCents[0], Off(more), Assert.Single(more.Used).Cents));

            // Free delivery is worth more here, and is had as well: the mug still costs what its page says
            var sent = ShopOffers.Best([Thing(Mug, 1000, 1)], [sale, Offer(ShopOfferGives.Delivery, percent: 100)], _ => 700);
            Assert.Equal((800L, 0L, 0L), (sent.UnitCents[0], Off(sent), sent.FeeCents));

            var many = ShopOffers.Best([Thing(Mug, 1000, 1), Thing(Card, 500, 10)], [code, sale], _ => 0);
            Assert.Equal((800L, 500L, code), (many.UnitCents[0], Off(many), Assert.Single(many.Used).Offer));

            (sale.Combines, code.Combines) = (true, true);
            var both = ShopOffers.Best([Thing(Mug, 1000, 1), Thing(Card, 500, 10)], [code, sale], _ => 0);
            Assert.Equal((800L, 580L), (both.UnitCents[0], Off(both)));
        }

        [Fact]
        public void Free_delivery_is_worth_its_charge_and_an_offer_waits_for_its_smallest_order()
        {
            var free = Offer(ShopOfferGives.Delivery, percent: 100, minimum: 5000);
            Assert.Equal(700, ShopOffers.Best([Thing(Mug, 4999)], [free], _ => 700).FeeCents);
            var sums = ShopOffers.Best([Thing(Mug, 5000)], [free], _ => 700);
            Assert.Equal((0L, 0L, 700L), (sums.FeeCents, Off(sums), Assert.Single(sums.Used).Cents));
            // $5 off and free delivery, which can't go together: the $7 one
            Assert.Equal(free, Assert.Single(ShopOffers.Best([Thing(Mug, 5000)], [Offer(ShopOfferGives.Order, "FIVE", amount: 500), free], _ => 700).Used).Offer);
        }
    }
}
