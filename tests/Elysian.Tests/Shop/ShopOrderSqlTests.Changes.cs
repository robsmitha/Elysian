using Elysian.Application.Exceptions;
using Elysian.Application.Features.Shop;
using Elysian.Application.Interfaces;
using Elysian.Domain.Data;
using Elysian.Domain.Platforms;
using Elysian.Infrastructure.Context;
using Elysian.Infrastructure.Identity;
using Elysian.Infrastructure.Settings;
using Elysian.Tests.Payments;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Elysian.Tests.Shop
{
    /// <summary>Changes to orders and returns where several requests really are at the same moment</summary>
    public sealed partial class ShopOrderSqlTests
    {
        private async Task<string> Try(Func<Task> act)
        {
            try
            {
                await act();
                return "made";
            }
            catch (Exception ex) when (ex is ConflictException or CustomValidationException)
            {
                return "refused";
            }
        }

        private async Task ChangeNow(Shop shop, Guid orderId, ShopChangeOut[] outs, int add, long expected, string key)
        {
            var context = sql.Context(shop.Tenant);
            var payments = Payments(context, shop.Tenant);
            var changer = new ShopOrderChanger(context, new ShopCarts(context, payments, Options.Create(new ShopPlatformSettings()), clock), payments, new ShopHolds(context, clock), clock);
            var order = await context.ShopOrders.Include(o => o.Lines).SingleAsync(o => o.ShopOrderId == orderId);
            await changer.MakeAsync(order, outs, add == 0 ? [] : [new ShopCartLineInput(shop.Item, shop.Variant, null, add, null)], expected, null, key, "Sam", null, default);
        }

        private async Task<int?> Shelf() => (await sql.Context(TenantA).ShopStock.SingleAsync()).Available;

        [Fact]
        public async Task Of_two_orders_given_the_last_one_at_the_same_moment_one_gets_it()
        {
            if (!SqlTestDatabase.Available) return;
            var shop = await Open(TenantA, stock: 3);
            var orders = new[] { await Paid(shop, 1), await Paid(shop, 2) };

            var answers = await AtOnce(2, i => Try(() => ChangeNow(shop, orders[i - 1].ShopOrderId, [], 1, 8560, $"change-request-000{i}")));

            Assert.Equal(["made", "refused"], answers.Order());
            Assert.Equal((0, 1), (await Shelf(), await sql.Context(TenantA).ShopOrderChanges.CountAsync()));
        }

        [Fact]
        public async Task One_press_sent_five_times_is_one_change_and_two_different_ones_dont_both_wait()
        {
            if (!SqlTestDatabase.Available) return;
            var shop = await Open(TenantA, stock: 9);
            var order = await Paid(shop);

            await AtOnce(5, _ => Try(() => ChangeNow(shop, order.ShopOrderId, [], 1, 8560, "change-request-0001")));
            Assert.Equal((7, 1, 2), (await Shelf(), await sql.Context(TenantA).ShopOrderChanges.CountAsync(), gateway.Checkouts.Count));

            await Try(() => ChangeNow(shop, order.ShopOrderId, [], 2, 12840, "change-request-0002"));
            Assert.Equal((7, 1), (await Shelf(), await sql.Context(TenantA).ShopOrderChanges.CountAsync()));
        }

        [Fact]
        public async Task A_difference_said_to_be_paid_by_five_at_once_while_the_shop_calls_it_off_changes_the_order_once()
        {
            if (!SqlTestDatabase.Available) return;
            var shop = await Open(TenantA, stock: 9);
            var order = await Paid(shop);
            await ChangeNow(shop, order.ShopOrderId, [], 1, 8560, "change-request-0001");
            gateway.CheckoutStates["cs_test_2"] = CheckoutStatus.Paid;
            sent.Clear();

            await AtOnce(6, i => Try(async () =>
            {
                var context = sql.Context(TenantA);
                var payments = Payments(context, TenantA);
                var mine = await context.ShopOrders.Include(o => o.Lines).SingleAsync();
                if (await payments.WaitingChangeAsync(mine.ShopOrderId, default) is not { } change) return;
                if (i == 6) await payments.CallOffChangeAsync(mine, change, "shop", "Sam", default);
                else await payments.SettleChangeAsync(mine, change, default);
            }));

            var after = sql.Context(TenantA);
            var saved = await after.ShopOrders.Include(o => o.Lines).SingleAsync();
            Assert.Equal((8560L, 8560L, 0L, 2, 7), (saved.TotalCents, saved.PaidCents, saved.RefundedCents, saved.Lines.Count, await Shelf()));
            Assert.Equal(ShopOrderChangeStatuses.Done, (await after.ShopOrderChanges.SingleAsync()).Status);
            Assert.Equal((2, 0), (sent.Count, gateway.OrderRefunds.Count));
        }

        [Fact]
        public async Task A_change_that_gives_money_back_asked_for_four_times_at_once_gives_it_back_once()
        {
            if (!SqlTestDatabase.Available) return;
            var shop = await Open(TenantA, stock: 3);
            var order = await Paid(shop, quantity: 3);
            var line = (await sql.Context(TenantA).ShopOrderLines.SingleAsync()).ShopOrderLineId;

            await AtOnce(4, _ => Try(() => ChangeNow(shop, order.ShopOrderId, [new(line, 1)], 0, 8560, "change-request-0001")));

            var after = sql.Context(TenantA);
            var saved = await after.ShopOrders.Include(o => o.Lines).SingleAsync();
            Assert.Equal((8560L, 8560L, 0L, 2, 1), (saved.TotalCents, saved.PaidCents, saved.RefundedCents, saved.Lines.Single().Quantity, await Shelf()));
            Assert.Equal(4280, Assert.Single(gateway.OrderRefunds).Cents);
        }

        [Fact]
        public async Task Two_orders_moved_to_a_time_with_one_place_at_the_same_moment_one_gets_it()
        {
            if (!SqlTestDatabase.Available) return;
            var shop = await Open(TenantA, stock: 9, perSlot: 2);
            var orders = new[] { await Paid(shop, 1), await Paid(shop, 2) };
            var context = sql.Context(TenantA);
            var start = First.AddHours(2);
            context.ShopSlots.Add(new ShopSlot { ShopSlotId = Guid.NewGuid(), BusinessLocationId = shop.Location, Method = ShopMethods.Pickup, Start = start, Taken = 1 });
            await context.SaveChangesAsync();

            var answers = await AtOnce(2, async i =>
            {
                var own = sql.Context(TenantA);
                var order = await own.ShopOrders.SingleAsync(o => o.ShopOrderId == orders[i - 1].ShopOrderId);
                try
                {
                    return await new ShopHolds(own, clock).MoveTimeAsync(order, new ShopWindow(start, start.AddMinutes(30), false), 2, "Sam", default) ? "moved" : "lost";
                }
                catch (ShopTakenException)
                {
                    return "full";
                }
            });

            Assert.Equal(["full", "moved"], answers.Order());
            var slots = await sql.Context(TenantA).ShopSlots.OrderBy(s => s.Start).Select(s => s.Taken).ToListAsync();
            Assert.Equal([1, 2], slots);
            Assert.Equal(1, await sql.Context(TenantA).ShopOrders.CountAsync(o => o.WindowStart == start));
        }

        private async Task<ShopReturnCase> Returned(Shop shop, int quantity)
        {
            var order = await Paid(shop, quantity: quantity);
            var context = sql.Context(TenantA);
            var line = await context.ShopOrderLines.SingleAsync();
            (line.SentQuantity, (await context.ShopOrders.SingleAsync()).Status) = (quantity, ShopOrderStatuses.Completed);
            var back = new ShopReturnCase
            {
                ShopReturnCaseId = Guid.NewGuid(), ShopOrderId = order.ShopOrderId, StartedAt = Now, RequestKey = "return-request-0001",
                Lines = [new ShopReturnLine { ShopReturnLineId = Guid.NewGuid(), ShopOrderLineId = line.ShopOrderLineId, ShopVariantId = shop.Variant, Name = line.Name, Quantity = 1 }],
            };
            context.ShopReturnCases.Add(back);
            await context.SaveChangesAsync();
            return back;
        }

        private async Task SettleNow(ShopReturnCase back, string wants)
        {
            var context = sql.Context(TenantA);
            var payments = Payments(context, TenantA);
            var holds = new ShopHolds(context, clock);
            var changer = new ShopOrderChanger(context, new ShopCarts(context, payments, Options.Create(new ShopPlatformSettings()), clock), payments, holds, clock);
            await new SettleShopReturnCommandHandler(context, payments, holds, changer, new Moq.Mock<IClaimsPrincipalAccessor>().Object, clock)
                .Handle(new(back.ShopOrderId, back.ShopReturnCaseId, wants), default);
        }

        [Fact]
        public async Task A_return_refunded_by_four_at_once_and_looked_at_by_four_at_once_happens_once()
        {
            if (!SqlTestDatabase.Available) return;
            var back = await Returned(await Open(TenantA, stock: 3), 2);

            await AtOnce(4, _ => Try(() => SettleNow(back, ShopReturnWants.Money)));
            await AtOnce(4, _ => Try(async () =>
            {
                var context = sql.Context(TenantA);
                await new ArriveShopReturnCommandHandler(context, new ShopStockBook(context, clock), new Moq.Mock<IClaimsPrincipalAccessor>().Object, clock)
                    .Handle(new(back.ShopOrderId, back.ShopReturnCaseId, [new(back.Lines.First().ShopReturnLineId, ShopReturnOutcomes.Shelf)]), default);
            }));

            var after = sql.Context(TenantA);
            var line = await after.ShopOrderLines.SingleAsync();
            Assert.Equal((1, 1, 2), (line.SentQuantity, line.RefundedQuantity, await Shelf()));
            Assert.Equal(4280, Assert.Single(gateway.OrderRefunds).Cents);
            Assert.Equal((ShopReturnStatuses.Done, 4280L), ((await after.ShopReturnCases.SingleAsync()).Status, (await after.ShopOrders.SingleAsync()).RefundedCents));
        }

        [Fact]
        public async Task Another_one_given_by_four_at_once_is_taken_from_the_shelf_once()
        {
            if (!SqlTestDatabase.Available) return;
            var back = await Returned(await Open(TenantA, stock: 5), 2);

            await AtOnce(4, _ => Try(() => SettleNow(back, ShopReturnWants.Another)));

            var line = await sql.Context(TenantA).ShopOrderLines.SingleAsync();
            Assert.Equal((1, 0, 2), (line.SentQuantity, line.RefundedQuantity, await Shelf()));
            Assert.Empty(gateway.OrderRefunds);
        }

        [Fact]
        public async Task An_offer_each_customer_has_once_is_had_once_by_eight_presses_at_once_and_given_back_when_nobody_pays()
        {
            if (!SqlTestDatabase.Available) return;
            var shop = await Open(TenantA, stock: 50);
            var seed = sql.Context(TenantA);
            seed.ShopDiscounts.AddRange(
                new ShopDiscount { ShopDiscountId = Guid.NewGuid(), Name = "First order", Value = 10, OncePerCustomer = true, IsRunning = true, Combines = true },
                new ShopDiscount { ShopDiscountId = Guid.NewGuid(), Code = "FIVE", Kind = ShopDiscountKinds.Amount, Value = 500, Combines = true, MaxUses = 5 });
            await seed.SaveChangesAsync();

            // $40 less $5 less 10% of the rest, and tax: one customer, pressing in eight windows
            var answers = await AtOnce(8, async i =>
            {
                var context = sql.Context(TenantA);
                var payments = Payments(context, TenantA);
                return (await new CreateShopOrderCommandHandler(context, new ShopCarts(context, payments, Options.Create(new ShopPlatformSettings()), clock), payments, new ShopHolds(context, clock),
                    human.Object, clock, Microsoft.Extensions.Logging.Abstractions.NullLogger<CreateShopOrderCommandHandler>.Instance)
                    .Handle(new CreateShopOrderCommand([new ShopCartLineInput(shop.Item, shop.Variant, null, 1, null)], ShopMethods.Pickup, shop.Location, null, null, "FIVE", null, null, First,
                        "Ana", "ana@example.com", null, null, null, null, null, null, null, false, null, 3371, $"window-{i:D4}-request-0001", "turnstile-token", null), default)).Outcome;
            });

            Assert.Equal(1, answers.Count(a => a == ShopOrderOutcomes.Pay));
            var after = sql.Context(TenantA);
            Assert.Equal((1, 1, 49), (await after.ShopOrders.CountAsync(), await after.ShopOfferUses.CountAsync(), await Shelf()));
            Assert.Equal([1, 1], await after.ShopDiscounts.Select(d => d.Uses).ToListAsync());

            gateway.CheckoutStates["cs_test_1"] = CheckoutStatus.Expired;
            await AtOnce(3, async _ =>
            {
                var context = sql.Context(TenantA);
                return await Payments(context, TenantA).ReleaseAsync(await context.ShopOrders.Include(o => o.Lines).SingleAsync(), false, null, default);
            });
            after = sql.Context(TenantA);
            Assert.Equal((0, 50), (await after.ShopOfferUses.CountAsync(), await Shelf()));
            Assert.Equal([0, 0], await after.ShopDiscounts.Select(d => d.Uses).ToListAsync());
        }
    }
}
