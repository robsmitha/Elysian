using Elysian.Application.Features.Shop;
using Elysian.Domain.Data;
using Microsoft.EntityFrameworkCore;

namespace Elysian.Tests.Shop
{
    /// <summary>Offers in a cart, on an order, and on the site's pages</summary>
    public partial class ShopOrderTests
    {
        private async Task<ShopDiscount> AddOffer(Action<ShopDiscount> set)
        {
            var offer = new ShopDiscount { ShopDiscountId = Guid.NewGuid(), Name = "Winter offer", Kind = ShopDiscountKinds.Percent, Value = 100, IsRunning = true };
            set(offer);
            host.Context.ShopDiscounts.Add(offer);
            await host.Context.SaveChangesAsync();
            return offer;
        }

        [Fact]
        public async Task An_offer_that_is_a_price_is_the_same_on_the_page_in_the_cart_and_on_the_order()
        {
            var before = (await host.OtherContext().PublishedShopAsync(default)).Catalog.ToJson();
            var offer = await AddOffer(o => { (o.Gives, o.Value, o.ItemIdsJson) = (ShopOfferGives.Items, 25, ShopOffers.IdsJson([bouquet])); });

            var page = (await host.OtherContext().PublishedShopAsync(default)).Catalog.Items.Single(i => i.Id == bouquet);
            Assert.Equal((3000L, 4000L, true), (page.FromCents, page.WasCents, page.OnSale));
            var quote = await Quote(Cart());
            Assert.Equal((3000L, 4000L, 6000L, 0L, true), (quote.Lines[0].UnitCents, quote.Lines[0].WasCents, quote.SubtotalCents, quote.DiscountCents, quote.Offers == null));
            await Place(Cart(expected: quote.TotalCents));
            var order = await Saved();
            Assert.Equal((3000L, 0L, 6420L), (order.Lines.Single().UnitCents, order.Lines.Single().DiscountCents, order.TotalCents));

            // Its last day passes: the next run turns it off, and the site publishes to the letter what it did before
            offer.EndsOn = new DateOnly(2026, 12, 23);
            await host.Context.SaveChangesAsync();
            await new RunShopDatesCommandHandler(host.Context, new ShopCatalogReader(host.Context, null!, host.TenantAccessor), clock).Handle(new RunShopDatesCommand(), default);
            Assert.False((await host.OtherContext().ShopDiscounts.SingleAsync()).IsRunning);
            Assert.Equal(before, (await host.OtherContext().PublishedShopAsync(default)).Catalog.ToJson());
            Assert.Equal(4000, (await Quote(Cart(quantity: 1))).Lines[0].UnitCents);
        }

        [Fact]
        public async Task Buy_some_get_some_is_named_in_the_cart_the_email_and_the_order_and_part_of_it_refunds_what_was_paid()
        {
            await AddOffer(o => { (o.Gives, o.BuyQuantity, o.GetQuantity, o.ItemIdsJson, o.MaxUses) = (ShopOfferGives.Some, 2, 1, ShopOffers.IdsJson([bouquet]), 1); });
            Assert.Equal("Buy 2, get 1 free", (await host.OtherContext().PublishedShopAsync(default)).Catalog.Items.Single(i => i.Id == bouquet).Offer);

            var quote = await Quote(Cart(quantity: 3));
            Assert.Equal((12000L, 4000L, 8560L), (quote.SubtotalCents, quote.DiscountCents, quote.TotalCents));
            Assert.Equal(("Winter offer", 4000L, (Guid?)null), (Assert.Single(quote.Offers!).Name, quote.Offers![0].Cents, quote.Offers[0].Id));

            var placed = await Place(Cart(quantity: 3, expected: quote.TotalCents));
            Pay();
            var mine = await Mine(placed.Token);
            Assert.Equal("Winter offer", Assert.Single(mine.Offers!).Name);
            Assert.Contains("Discount (Winter offer)", sent[0].TextBody);
            Assert.Equal(1, (await host.OtherContext().ShopDiscounts.SingleAsync()).Uses);
            // One of the three back: a third of what was paid for them
            Assert.Equal(2854, (await Refund(lines: await Out(1))).Summary.RefundedCents);
            // It has been used as many times as it can be
            Assert.Equal(0, (await Quote(Cart(quantity: 1))).DiscountCents);
        }

        [Fact]
        public async Task An_order_never_paid_for_gives_its_offers_back_and_once_per_customer_is_once()
        {
            await AddOffer(o => { (o.Gives, o.Value, o.OncePerCustomer) = (ShopOfferGives.Order, 10, true); });
            var expected = (await Quote(Cart())).TotalCents;
            Assert.Equal(7704, expected);
            var placed = await Place(Cart(expected: expected));
            Assert.Equal((1, 1), ((await host.OtherContext().ShopDiscounts.SingleAsync()).Uses, await host.OtherContext().ShopOfferUses.CountAsync()));

            // The same person again, whatever case they type it in: shown the total without it, and charged nothing yet
            var again = await Place(Cart(quantity: 1, expected: 3852, requestId: "second-request-0001"));
            Assert.Equal((ShopOrderOutcomes.Changed, 4280L), (again.Outcome, again.Quote!.TotalCents));

            await CancelMine(placed.Token);
            Assert.Equal((0, 0), ((await host.OtherContext().ShopDiscounts.SingleAsync()).Uses, await host.OtherContext().ShopOfferUses.CountAsync()));
            Assert.Equal("Winter offer", Assert.Single((await Saved()).Offers()).Name);
            Assert.Equal(ShopOrderOutcomes.Pay, (await Place(Cart(quantity: 1, expected: 3852, requestId: "second-request-0002"))).Outcome);
        }

        [Fact]
        public async Task A_code_that_loses_to_an_offer_or_is_for_other_things_says_so()
        {
            await AddOffer(o => { (o.Gives, o.Kind, o.Value) = (ShopOfferGives.Order, ShopDiscountKinds.Amount, 2000); });
            await AddOffer(o => { (o.Code, o.Name, o.Gives, o.Value) = ("TEN", null, ShopOfferGives.Order, 10); });
            await AddOffer(o => { (o.Code, o.Name, o.Gives, o.ItemIdsJson) = ("CARDS", null, ShopOfferGives.Items, ShopOffers.IdsJson([card])); });
            await AddOffer(o => { (o.Code, o.Name, o.Gives) = ("FREESHIP", null, ShopOfferGives.Delivery); });

            var quote = await Quote(Cart(code: "TEN"));
            Assert.Equal((2000L, (string?)null, "Winter offer saves you more than that code, and they can't be used together."), (quote.DiscountCents, quote.DiscountCode, quote.DiscountProblem));
            Assert.Equal(ShopDiscounts.TakesNothing, (await Quote(Cart(code: "CARDS"))).DiscountProblem);

            host.Context.ShopDiscounts.Remove(await host.Context.ShopDiscounts.SingleAsync(d => d.Name == "Winter offer"));
            await host.Context.SaveChangesAsync();
            var free = await Quote(Cart(ShopMethods.Delivery, zip: "12534", code: "FREESHIP"));
            Assert.Equal((0L, 0L, "FREESHIP", 8560L), (free.FeeCents, free.DiscountCents, free.DiscountCode, free.TotalCents));
            Assert.Equal(("FREESHIP", 500L), (Assert.Single(free.Offers!).Name, free.Offers![0].Cents));
        }

        [Fact]
        public void An_offer_that_changes_prices_cant_depend_on_the_cart_or_the_customer()
        {
            var validator = new SaveShopDiscountCommandValidator();
            string[] Problems(SaveShopDiscountCommand c) => [.. validator.Validate(c).Errors.Select(e => e.ErrorMessage).Distinct()];
            var good = new SaveShopDiscountCommand(null, null, ShopDiscountKinds.Percent, 20, 0, null, null, null) { Name = "Sale", Gives = ShopOfferGives.Items, ItemIds = [bouquet] };
            Assert.Empty(Problems(good));
            Assert.Equal([SaveShopDiscountCommandValidator.PriceForAll], Problems(good with { MinimumCents = 5000, MaxUses = 3, OncePerCustomer = true }));
            Assert.Empty(Problems(good with { Code = "SALE", MinimumCents = 5000, MaxUses = 3, OncePerCustomer = true }));
            Assert.Single(Problems(good with { Name = " " }));
            Assert.Single(Problems(good with { ItemIds = [] }));
            Assert.Equal(2, Problems(good with { Gives = ShopOfferGives.Some }).Length);
            Assert.Empty(Problems(good with { Gives = ShopOfferGives.Some, BuyQuantity = 2, GetQuantity = 1, Value = 100 }));
        }
    }
}
