using Elysian.Application.Exceptions;
using Elysian.Application.Features.Shop;
using Elysian.Domain.Data;
using Microsoft.EntityFrameworkCore;

namespace Elysian.Tests.Shop
{
    /// <summary>What an order's lines keep for later, and money going back from an order that was paid for more than once</summary>
    public partial class ShopOrderTests
    {
        [Fact]
        public async Task Each_line_keeps_what_the_thing_cost_the_shop_that_day_and_its_own_part_of_the_discount()
        {
            (await host.Context.ShopVariants.SingleAsync(v => v.ShopVariantId == bouquetVariant)).CostCents = 1550;
            host.Context.ShopDiscounts.Add(new ShopDiscount { ShopDiscountId = Guid.NewGuid(), Code = "TENTH", Kind = ShopDiscountKinds.Percent, Value = 10 });
            await host.Context.SaveChangesAsync();
            var placed = await Place(Cart(code: "tenth", expected: 8154,
                lines: [new ShopCartLineInput(bouquet, bouquetVariant, null, 2, null), new ShopCartLineInput(card, cardVariant, null, 1, null)]));
            Assert.Equal(ShopOrderOutcomes.Pay, placed.Outcome);

            // The price it costs the shop goes up afterwards; what this sale made doesn't change
            (await host.Context.ShopVariants.SingleAsync(v => v.ShopVariantId == bouquetVariant)).CostCents = 9999;
            await host.Context.SaveChangesAsync();
            var lines = (await host.OtherContext().ShopOrders.Include(o => o.Lines).SingleAsync()).Lines.OrderBy(l => l.SortOrder).ToList();
            Assert.Equal((1550L, 800L), (lines[0].UnitCostCents!.Value, lines[0].DiscountCents!.Value));
            Assert.Equal(((long?)null, 50L), (lines[1].UnitCostCents, lines[1].DiscountCents!.Value));
        }

        /// <summary>A second card payment on the order, as a change that costs more makes</summary>
        private async Task PaidAgain(int cents)
        {
            var order = await host.Context.ShopOrders.SingleAsync();
            await gateway.CreateCheckoutAsync(new Elysian.Application.Interfaces.NewCheckout("acct_1", order.ShopOrderId, "test", cents, "More", "More", "ana@example.com",
                "https://x", "https://y", clock.Now.AddHours(1), 1, Elysian.Application.Interfaces.NewCheckout.OrderPurpose, false, 0));
            host.Context.ShopPayments.Add(new ShopPayment
            {
                ShopPaymentId = Guid.NewGuid(), ShopOrderId = order.ShopOrderId, AmountCents = cents, StripeAccountId = "acct_1", CheckoutSessionId = "cs_test_2",
                StripePaymentId = "pi_cs_test_2", Status = ShopPaymentStatuses.Paid, PaidAt = clock.Now, Attempt = 1, ShopOrderChangeId = Guid.NewGuid(), ExpiresAt = clock.Now,
            });
            (order.PaidCents, order.TotalCents) = (order.PaidCents + cents, order.TotalCents + cents);
            await host.Context.SaveChangesAsync();
        }

        [Fact]
        public async Task A_refund_draws_on_the_newest_payment_first_and_then_on_the_one_before()
        {
            await PaidOrder();
            await PaidAgain(1000);

            var after = await Refund(2500, reason: "Late");

            Assert.Equal([("pi_cs_test_2", 1000L), ("pi_cs_test_1", 1500L)], gateway.OrderRefunds.Select(r => (r.PaymentId, r.Cents)));
            Assert.Equal((2500L, 7560L), (after.Summary.RefundedCents, after.RefundableCents));
            Assert.Contains("$25.00", Assert.Single(sent).TextBody);
            Assert.Equal("$25.00 refunded: Late", Assert.Single(after.Events, e => e.Kind == ShopOrderEventKinds.Refund).Detail);

            // The same press again gives nothing more
            await Refund(2500, reason: "Late");
            Assert.Equal(2, gateway.OrderRefunds.Count);
            // And everything that is left is all of the first payment's
            await Refund(requestId: "refund-request-0002");
            Assert.Equal(("pi_cs_test_1", 7560L), (gateway.OrderRefunds[^1].PaymentId, gateway.OrderRefunds[^1].Cents));
            await Assert.ThrowsAsync<ConflictException>(() => Refund(requestId: "refund-request-0003"));
        }

        [Fact]
        public async Task When_the_second_half_of_a_refund_fails_what_went_back_is_kept_and_the_shop_is_told_how_much_is_left()
        {
            await PaidOrder();
            await PaidAgain(1000);
            // Stripe gives the first part and then stops
            gateway.AfterRefund = () => gateway.FailRefunds = true;

            var refused = await Assert.ThrowsAnyAsync<ConflictException>(() => Refund(2500));

            Assert.Contains("$10.00 was refunded. The other $15.00", refused.Message);
            var order = await host.OtherContext().ShopOrders.SingleAsync();
            Assert.Equal(1000, order.RefundedCents);
            Assert.Contains("$10.00", Assert.Single(sent).TextBody);
            Assert.Contains(await host.OtherContext().ShopOrderEvents.ToListAsync(), e => e.Detail!.Contains("$15.00 more couldn't be sent just then"));

            (gateway.FailRefunds, gateway.AfterRefund) = (false, null);
            await Refund(1500, requestId: "refund-request-0002");
            Assert.Equal(2500, gateway.OrderRefunds.Sum(r => r.Cents));
            Assert.Equal(2500, (await host.OtherContext().ShopOrders.SingleAsync()).RefundedCents);
        }

        [Fact]
        public async Task When_even_the_first_part_fails_nothing_is_changed()
        {
            await PaidOrder();
            await PaidAgain(1000);
            gateway.FailRefunds = true;

            Assert.Equal(ShopPayments.RefundFailed, (await Assert.ThrowsAsync<ConflictException>(() => Refund(2500))).Message);
            Assert.Equal(0, (await host.OtherContext().ShopOrders.SingleAsync()).RefundedCents);
            Assert.Empty(sent);
        }

        [Fact]
        public async Task Calling_an_order_off_gives_back_both_payments_and_says_so()
        {
            await PaidOrder();
            await PaidAgain(1000);

            await CancelByShop("Sold out");

            Assert.Equal(10060, gateway.OrderRefunds.Sum(r => r.Cents));
            Assert.Contains("$100.60", Assert.Single(sent).TextBody);
        }
    }
}
