using Elysian.Application.Exceptions;
using Elysian.Application.Features.Payments;
using Elysian.Application.Features.Shop;
using Elysian.Application.Interfaces;
using Elysian.Domain.Data;
using Elysian.Tests.Payments;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace Elysian.Tests.Shop
{
    /// <summary>What is in an order changed after it was paid for, its time and its address, and things that come back</summary>
    public partial class ShopOrderTests
    {
        private ShopOrderChanger Changer() => new(host.Context, Carts(host.Context), Payments(host.Context), Holds(host.Context), clock);

        private async Task<Guid> LineOf(Guid item)
        {
            var id = await OrderId();
            return await host.OtherContext().ShopOrderLines.Where(l => l.ShopOrderId == id && l.ShopItemId == item).Select(l => l.ShopOrderLineId).FirstAsync();
        }

        private async Task<ShopRefundLine[]> Out(int bouquets, int cards = 0)
        {
            var list = new List<ShopRefundLine>();
            if (bouquets > 0) list.Add(new(await LineOf(bouquet), bouquets));
            if (cards > 0) list.Add(new(await LineOf(card), cards));
            return [.. list];
        }

        private ShopCartLineInput[] In(int bouquets, int cards = 0) =>
            [.. new ShopCartLineInput[] { new(bouquet, bouquetVariant, null, bouquets, null), new(card, cardVariant, null, cards, "With love") }.Where(l => l.Quantity > 0)];

        private async Task<ShopChangePreviewModel> Preview(ShopRefundLine[]? takeOut, ShopCartLineInput[]? add) =>
            await new GetShopOrderChangeQueryHandler(host.Context, Changer()).Handle(new(await OrderId(), takeOut, add), default);

        private async Task<ShopOrderModel> Change(ShopRefundLine[]? takeOut, ShopCartLineInput[]? add, long expected, string key = "change-request-0001", string? reason = null) =>
            await new ChangeShopOrderCommandHandler(host.Context, Changer(), host.ClaimsPrincipalAccessor).Handle(new(await OrderId(), key, takeOut, add, expected, reason), default);

        private async Task<ShopOrderModel> DropChange() =>
            await new DropShopOrderChangeCommandHandler(host.Context, Payments(host.Context), host.ClaimsPrincipalAccessor, clock).Handle(new(await OrderId()), default);

        private async Task<int?> Shelf() => (await host.OtherContext().ShopStock.SingleAsync(s => s.ShopVariantId == bouquetVariant)).Available;

        private async Task<ShopOrder> Saved() => await host.OtherContext().ShopOrders.Include(o => o.Lines).OrderByDescending(o => o.Number).FirstAsync();

        [Fact]
        public async Task A_change_that_costs_more_is_made_when_the_customer_pays_and_not_before()
        {
            platformShare.OrderFeeBps = 250;
            var token = (await Place(Cart())).Token;
            Pay();
            await Mine(token);
            sent.Clear();

            // Looking changes nothing
            var preview = await Preview(null, In(1, 1));
            Assert.Equal((8560L, 13340L, 4780L, 0L, (string?)null), (preview.OldTotalCents, preview.NewTotalCents, preview.AskCents, preview.RefundCents, preview.Problem));
            Assert.Equal((1, 0), (await Shelf(), await host.OtherContext().ShopOrderChanges.CountAsync()));

            var order = await Change(null, In(1, 1), 13340, reason: "One more, as we said on the phone");
            Assert.Equal((8560L, false, 4780L, 13340L), (order.Summary.TotalCents, order.CanChange, order.Change!.DifferenceCents, order.Change.NewTotalCents));
            Assert.Equal((2, 0), (order.Change.Added.Count, order.Change.TakenOut.Count));
            Assert.Single(order.Lines);
            // The last one is kept for them meanwhile, and is still on the shelf when it is counted
            Assert.Equal((0, 3), (await Shelf(), await Promised()));

            var page = gateway.Checkouts[^1];
            // 2.5% of the $45 of goods, and back at Stripe the customer lands on the order without asking for it to be called off
            Assert.Equal((4780, 113L, $"{Site}/order?paid=1", $"{Site}/order"), (page.AmountCents, page.ApplicationFeeCents, page.SuccessUrl, page.CancelUrl));
            Assert.Equal(clock.Now.AddMinutes(ShopOrderChange.HoldMinutes), page.ExpiresAt);
            var asked = Assert.Single(sent);
            Assert.Equal("A change to your order #1001: $47.80 to pay", asked.Subject);
            Assert.Contains("One more, as we said on the phone", asked.TextBody);
            Assert.Contains("/order#o=", asked.TextBody);

            var mine = await Mine(token);
            Assert.Equal((ShopOrderStatuses.New, 8560L, 4780L, 13340L, FakePaymentGateway.Url("cs_test_2")),
                (mine.Status, mine.TotalCents, mine.Change!.DifferenceCents, mine.Change.NewTotalCents, mine.Change.PayUrl));

            Pay();
            sent.Clear();
            mine = await Mine(token);
            Assert.Equal((13340L, true, 3), (mine.TotalCents, mine.Change == null, mine.Lines.Count));
            var saved = await Saved();
            Assert.Equal((13340L, 13340L, 0L, 12500L, 840L, 313L), (saved.TotalCents, saved.PaidCents, saved.RefundedCents, saved.SubtotalCents, saved.TaxCents, saved.PlatformFeeCents));
            Assert.Equal((0, 3), (await Shelf(), await Promised()));
            Assert.Equal(["Your order #1001 has been changed", "Order #1001 is changed: the difference was paid"], sent.Select(m => m.Subject));

            // Asked again by everything that asks
            await Mine(token);
            await Sweep();
            Assert.Equal((2, 13340L), (sent.Count, (await Saved()).PaidCents));

            // All of it can go back, from both payments
            var refunded = await Refund();
            Assert.Equal((13340L, 2), (refunded.Summary.RefundedCents, gateway.OrderRefunds.Count));
        }

        [Fact]
        public async Task A_change_nobody_pays_for_is_let_go_and_the_order_is_as_it_was()
        {
            var token = (await Place(Cart())).Token;
            Pay();
            await Mine(token);
            await Change(null, In(1), 12840);
            Assert.Equal(0, await Shelf());
            Assert.Equal(ShopHolds.AnotherChange, (await Assert.ThrowsAsync<ConflictException>(() => Change(null, In(0, 1), 9060, "change-request-0002"))).Message);
            sent.Clear();

            clock.Now = clock.Now.AddMinutes(ShopOrderChange.HoldMinutes + 1);
            gateway.CheckoutStates["cs_test_2"] = CheckoutStatus.Expired;
            await Sweep();

            var saved = await Saved();
            Assert.Equal((8560L, 1, 1), (saved.TotalCents, saved.Lines.Count, await Shelf()));
            Assert.Equal("The change to order #1001 wasn't paid for", Assert.Single(sent).Subject);
            Assert.Equal(ShopOrderChangeStatuses.Dropped, (await host.OtherContext().ShopOrderChanges.SingleAsync()).Status);
            Assert.Null((await Detail(1001)).Change);
        }

        [Fact]
        public async Task Calling_a_change_off_closes_its_page_first_and_one_paid_in_that_moment_is_made()
        {
            await PaidOrder();
            var order = await Change(null, In(1), 13340, "change-request-0001");
            var dropped = await DropChange();
            Assert.Equal((true, 1), (dropped.Change == null, await Shelf()));
            Assert.Contains("cs_test_2", gateway.Expired);

            await Change(null, In(1), order.Change!.NewTotalCents, "change-request-0002");
            gateway.PayOnExpire = true;
            var made = await DropChange();
            Assert.Equal((order.Change.NewTotalCents, 0), (made.Summary.TotalCents, await Shelf()));
        }

        [Fact]
        public async Task A_change_that_costs_less_gives_the_difference_back_and_what_came_out_goes_on_the_shelf()
        {
            var token = (await Place(Cart())).Token;
            Pay();
            await Mine(token);
            sent.Clear();

            var order = await Change(await Out(1), null, 4280);

            Assert.Equal((4280L, 0L, 1, 2), (order.Summary.TotalCents, order.Summary.RefundedCents, order.Lines.Single().Quantity, await Shelf()));
            Assert.Equal(4280, Assert.Single(gateway.OrderRefunds).Cents);
            Assert.Equal((4280L, 4280L), ((await Saved()).PaidCents, (await host.OtherContext().ShopPayments.SingleAsync()).RefundedCents));
            Assert.Contains("$42.80 is going back to the card", Assert.Single(sent).TextBody);

            // The same press again changes nothing, and the rest can still be given back in full
            Assert.Equal(4280, (await Change(await Out(1), null, 4280)).Summary.TotalCents);
            Assert.Single(gateway.OrderRefunds);
            Assert.Equal(4280, (await Refund()).Summary.RefundedCents);
        }

        [Fact]
        public async Task When_Stripe_wont_refund_nothing_is_changed_and_when_its_answer_is_lost_the_change_is_made_once()
        {
            var token = (await Place(Cart())).Token;
            Pay();
            await Mine(token);

            gateway.FailRefunds = true;
            Assert.Equal(ShopPayments.RefundFailed, (await Assert.ThrowsAsync<ConflictException>(async () => await Change(await Out(1), null, 4280))).Message);
            Assert.Equal((8560L, 1), ((await Saved()).TotalCents, await Shelf()));

            // The money went and Stripe never said so, and it can't be asked either
            (gateway.FailRefunds, gateway.RefundThenFail, gateway.FailRefundReads) = (false, true, true);
            Assert.Equal(ShopPayments.NoAnswer, (await Assert.ThrowsAsync<ConflictException>(async () => await Change(await Out(1), null, 4280, "change-request-0002"))).Message);
            Assert.Equal(8560L, (await Saved()).TotalCents);

            (gateway.RefundThenFail, gateway.FailRefundReads) = (false, false);
            clock.Now = clock.Now.AddMinutes(6);
            await Sweep();
            await Sweep();
            var saved = await Saved();
            Assert.Equal((4280L, 4280L, 0L, 2), (saved.TotalCents, saved.PaidCents, saved.RefundedCents, await Shelf()));
            Assert.Single(gateway.OrderRefunds);
        }

        [Fact]
        public async Task A_swap_for_the_same_money_is_made_at_once_and_what_cant_be_changed_says_why()
        {
            await PaidOrder();
            Assert.Equal(ShopOrderChanges.Empty, (await Preview(await Out(2, 1), null)).Problem ?? "");
            Assert.Equal(ShopOrderChanges.Nothing, (await Preview(null, null)).Problem);
            Assert.Equal(ShopOrderChanges.MoreThanLeft, await Refusal(async () => await Preview(await Out(3), null)));
            Assert.Equal((ShopOrderChanges.Problems, "Only 1 left."), ((await Preview(null, In(2))).Problem, (await Preview(null, In(2))).Added[0].Problem));
            var checkouts = gateway.Checkouts.Count;

            var total = (await Saved()).TotalCents;
            Assert.Equal(ShopOrderChanges.PriceMoved, (await Assert.ThrowsAsync<ConflictException>(async () => await Change(await Out(1), In(1), total + 1))).Message);
            var order = await Change(await Out(1), In(1), total);
            Assert.Equal((total, 1, checkouts, 0), (order.Summary.TotalCents, await Shelf(), gateway.Checkouts.Count, gateway.OrderRefunds.Count));

            await Move(ShopOrderStatuses.Completed);
            Assert.Equal(ShopOrderChanges.NotNow, (await Assert.ThrowsAsync<ConflictException>(async () => await Preview(await Out(1), null))).Message);
        }

        [Fact]
        public async Task A_discount_stays_with_what_it_was_given_on()
        {
            host.Context.ShopDiscounts.Add(new ShopDiscount { ShopDiscountId = Guid.NewGuid(), Code = "SPRING10", Kind = ShopDiscountKinds.Percent, Value = 10 });
            await host.Context.SaveChangesAsync();
            await ShippedOrder(code: "SPRING10", expected: 9049);

            // $36 of what was paid for each, and its tax; the card keeps its own 50 cents off
            var preview = await Preview(await Out(1), null);
            Assert.Equal(3600 + 252, preview.RefundCents);
            var order = await Change(await Out(1), null, preview.NewTotalCents);
            Assert.Equal((450L, 9049L - 3852), ((await Saved()).DiscountCents, order.Summary.TotalCents));
        }

        [Fact]
        public async Task An_order_can_be_given_another_time_with_a_place_free_and_the_customer_is_told()
        {
            await PaidOrder();
            var times = await new GetShopOrderTimesQueryHandler(host.Context, clock).Handle(new(await OrderId()), default);
            Assert.Contains(times.Windows, w => w.Start == At(24, 14));
            async Task<ShopOrderModel> SetTime(DateTimeOffset start) =>
                await new SetShopOrderTimeCommandHandler(host.Context, Payments(host.Context), Holds(host.Context), host.ClaimsPrincipalAccessor, clock).Handle(new(await OrderId(), start), default);

            sent.Clear();
            await SetTime(At(24, 14));

            Assert.Equal(At(24, 14), (await Saved()).WindowStart);
            Assert.Equal(1, await host.OtherContext().ShopSlots.SumAsync(s => s.Taken));
            Assert.Contains("2:00 PM", Assert.Single(sent).TextBody);
            // The same again tells nobody, and a time that is full or closed is refused
            await SetTime(At(24, 14));
            Assert.Single(sent);
            Assert.Equal(ShopCarts.TimeGone, await Refusal(() => SetTime(At(24, 3))));
            (await host.Context.ShopSlots.FirstAsync(s => s.Taken == 0)).Taken = 2;
            await host.Context.SaveChangesAsync();
            var full = (await host.OtherContext().ShopSlots.FirstAsync(s => s.Taken == 2)).Start;
            Assert.Equal(ShopCarts.TimeGone, await Refusal(() => SetTime(full)));
            Assert.Equal(At(24, 14), (await Saved()).WindowStart);
        }

        [Fact]
        public async Task An_address_can_be_put_right_when_it_costs_the_same_to_go_there()
        {
            await ShippedOrder();
            async Task<ShopOrderModel> SetAddress(string line, string state, string zip) =>
                await new SetShopOrderAddressCommandHandler(host.Context, Payments(host.Context), Holds(host.Context), host.ClaimsPrincipalAccessor, clock)
                    .Handle(new(await OrderId(), line, null, "Albany", state, zip), default);

            await SetAddress("9 State Street", "NY", "12207");
            Assert.Equal(("9 State Street", "12207"), ((await Saved()).AddressLine1, (await Saved()).PostalCode));
            Assert.Contains("9 State Street", Assert.Single(sent).TextBody);
            Assert.Equal(SetShopOrderAddressCommandHandler.OtherCharge, await Refusal(() => SetAddress("1 Main Street", "MA", "02101")));

            await Move(ShopOrderStatuses.Ready);
            Assert.Equal(ShopOrderChanges.Left, (await Assert.ThrowsAsync<ConflictException>(() => SetAddress("10 State Street", "NY", "12207"))).Message);
        }

        // ---- Returns

        private async Task<ShopOrderModel> StartReturn(int bouquets, string wants = ShopReturnWants.Money, string key = "return-request-0001") =>
            await new StartShopReturnCommandHandler(host.Context, Payments(host.Context), host.ClaimsPrincipalAccessor, clock)
                .Handle(new(await OrderId(), key, await Out(bouquets), wants, "Wrong colour"), default);

        private async Task<ShopOrderModel> Arrive(ShopReturnModel back, params ShopReturnLook[] looks) =>
            await new ArriveShopReturnCommandHandler(host.Context, new ShopStockBook(host.Context, clock), host.ClaimsPrincipalAccessor, clock).Handle(new(await OrderId(), back.Id, looks), default);

        private async Task<ShopOrderModel> Settle(ShopReturnModel back, string wants, long keep = 0, string? why = null, ShopCartLineInput[]? instead = null, long expected = 0) =>
            await new SettleShopReturnCommandHandler(host.Context, Payments(host.Context), Holds(host.Context), Changer(), host.ClaimsPrincipalAccessor, clock)
                .Handle(new(await OrderId(), back.Id, wants, keep, why, instead, expected, "settle-request-0001"), default);

        private async Task<string> SentOrder()
        {
            var token = await ShippedOrder();
            await Move(ShopOrderStatuses.Ready);
            await Move(ShopOrderStatuses.Completed);
            sent.Clear();
            return token;
        }

        [Fact]
        public async Task A_return_is_started_looked_at_and_refunded_less_what_is_kept_and_the_customer_sees_why()
        {
            var token = await SentOrder();
            host.Context.ShopSettings.Single().ReturnsText = "Within 30 days, unused.";
            await host.Context.SaveChangesAsync();

            var order = await StartReturn(2);
            var back = Assert.Single(order.Returns);
            Assert.Equal((false, 8560L, false, false), (order.CanReturn, back.WorthCents, back.Arrived, back.Settled));
            Assert.Contains("Within 30 days, unused.", Assert.Single(sent).TextBody);
            Assert.Single((await StartReturn(2)).Returns);
            Assert.Equal(ShopReturns.Open, (await Assert.ThrowsAsync<ConflictException>(() => StartReturn(1, key: "return-request-0002"))).Message);
            Assert.Equal(ShopReturns.RefundThere, (await Assert.ThrowsAsync<ConflictException>(async () => await Refund(lines: await Out(1)))).Message);

            // One is fine and one is broken
            Assert.Equal(ShopReturns.SayAll, await Refusal(() => Arrive(back, new ShopReturnLook(back.Lines[0].Id, ShopReturnOutcomes.Shelf, 1))));
            order = await Arrive(back, new ShopReturnLook(back.Lines[0].Id, ShopReturnOutcomes.Shelf, 1), new ShopReturnLook(back.Lines[0].Id, ShopReturnOutcomes.Damaged, 1));
            Assert.Equal((2, true, ShopReturnStatuses.Waiting), (order.Returns[0].Lines.Count, order.Returns[0].Arrived, order.Returns[0].Status));
            var row = await host.OtherContext().ShopStock.SingleAsync(s => s.ShopVariantId == bouquetVariant);
            Assert.Equal((2, 1), (row.Available, row.SetAside));

            Assert.Equal(ShopReturns.KeepsAll, await Refusal(() => Settle(back, ShopReturnWants.Money, 8560, "All of it")));
            sent.Clear();
            order = await Settle(back, ShopReturnWants.Money, 1000, "One came back broken");
            Assert.Equal((ShopReturnStatuses.Done, 7560L, 1000L), (order.Returns[0].Status, order.Returns[0].RefundedCents, order.Returns[0].KeptCents));
            Assert.Equal((7560L, 2, 0), (order.Summary.RefundedCents, order.Lines[0].RefundedQuantity, order.Lines[0].SentQuantity));
            Assert.Contains("$10.00 was kept back: One came back broken", Assert.Single(sent).TextBody);
            Assert.Equal("One came back broken", Assert.Single((await Mine(token)).Returns!).KeptWhy);

            // Again: nothing more goes back, on the shelf or to the card
            await Settle(back, ShopReturnWants.Money);
            await Arrive(back, new ShopReturnLook(back.Lines[0].Id, ShopReturnOutcomes.Shelf));
            Assert.Equal((7560L, 2), (gateway.OrderRefunds.Sum(r => r.Cents), await Shelf()));
        }

        [Fact]
        public async Task A_refund_for_a_return_that_Stripe_refused_can_be_asked_for_again_and_one_that_went_through_isnt_made_twice()
        {
            await SentOrder();
            var back = (await StartReturn(1)).Returns[0];
            gateway.FailRefunds = true;
            await Assert.ThrowsAsync<ConflictException>(() => Settle(back, ShopReturnWants.Money));
            Assert.False((await Detail(1001)).Returns[0].Settled);

            // Next Stripe makes it and its answer is lost: the customer can't be given another as well
            (gateway.FailRefunds, gateway.RefundThenFail, gateway.FailRefundReads) = (false, true, true);
            Assert.Equal(ShopPayments.NoAnswer, (await Assert.ThrowsAsync<ConflictException>(() => Settle(back, ShopReturnWants.Money))).Message);
            (gateway.RefundThenFail, gateway.FailRefundReads) = (false, false);
            Assert.Equal(ShopReturns.MoneyWent, (await Assert.ThrowsAsync<ConflictException>(() => Settle(back, ShopReturnWants.Another))).Message);
            var order = await Settle(back, ShopReturnWants.Money);
            Assert.Equal((4280L, 4280L, 4280L), (order.Summary.RefundedCents, order.Returns[0].RefundedCents, Assert.Single(gateway.OrderRefunds).Cents));
        }

        [Fact]
        public async Task Another_of_the_same_costs_nothing_and_puts_the_order_back_to_be_sent()
        {
            var token = await SentOrder();
            var back = (await StartReturn(1, ShopReturnWants.Another)).Returns[0];
            sent.Clear();

            var order = await Settle(back, ShopReturnWants.Another);

            Assert.Equal((ShopOrderStatuses.Preparing, true, 1, 9955L), (order.Summary.Status, order.Summary.PartlySent, order.Lines[0].ToSend, order.Summary.TotalCents));
            Assert.Equal((0, 1), (await Shelf(), await Promised()));
            Assert.Contains("at no charge", Assert.Single(sent).TextBody);
            Assert.Empty(gateway.OrderRefunds);

            order = await Move(ShopOrderStatuses.Ready);
            Assert.Equal((2, 0), (order.Parcels.Count, await Promised()));
            order = await Arrive(back, new ShopReturnLook(back.Lines[0].Id, ShopReturnOutcomes.Gone));
            Assert.Equal((ShopReturnStatuses.Done, 0), (order.Returns[0].Status, await Shelf()));

            // The shelf is empty now, so there isn't one to send
            clock.Now = clock.Now.AddMinutes(1);
            var next = (await StartReturn(1, ShopReturnWants.Another, "return-request-0002")).Returns[0];
            Assert.Equal(ShopReturns.NoneLeft, await Refusal(() => Settle(next, ShopReturnWants.Another)));
            Assert.Equal(2, (await Saved()).Lines.Single(l => l.ShopItemId == bouquet).SentQuantity);
            Assert.NotNull(await Mine(token));
        }

        [Fact]
        public async Task Something_else_instead_gives_back_or_asks_for_the_difference()
        {
            var token = await SentOrder();
            var back = (await StartReturn(1, ShopReturnWants.Other)).Returns[0];
            var preview = await new GetShopReturnExchangeQueryHandler(host.Context, Changer()).Handle(new(await OrderId(), back.Id, In(0, 2)), default);
            Assert.Equal(4280 - 1000, preview.RefundCents);

            var order = await Settle(back, ShopReturnWants.Other, instead: In(0, 2), expected: preview.NewTotalCents);

            Assert.Equal((ShopOrderStatuses.Preparing, 9955L - 3280, true), (order.Summary.Status, order.Summary.TotalCents, order.Returns[0].Settled));
            Assert.Equal((1, 1, 0), (order.Lines[0].Quantity, order.Lines[0].SentQuantity, order.Lines[0].ToSend));
            Assert.Equal(1, await Shelf());
            order = await Arrive(back, new ShopReturnLook(back.Lines[0].Id, ShopReturnOutcomes.Shelf));
            Assert.Equal((ShopReturnStatuses.Done, 2), (order.Returns[0].Status, await Shelf()));

            // A card back for a bouquet costs more: the return waits with it
            await Move(ShopOrderStatuses.Ready);
            var cards = await new StartShopReturnCommandHandler(host.Context, Payments(host.Context), host.ClaimsPrincipalAccessor, clock)
                .Handle(new(await OrderId(), "return-request-0002", [new((await Saved()).Lines.First(l => l.ShopItemId == card).ShopOrderLineId, 1)], ShopReturnWants.Other, null), default);
            var second = cards.Returns.Single(r => r.Status == ShopReturnStatuses.Waiting);
            var total = (await Saved()).TotalCents;
            order = await new SettleShopReturnCommandHandler(host.Context, Payments(host.Context), Holds(host.Context), Changer(), host.ClaimsPrincipalAccessor, clock)
                .Handle(new(await OrderId(), second.Id, ShopReturnWants.Other, 0, null, In(1), total + 3780, "settle-request-0002"), default);
            Assert.Equal((3780L, false), (order.Change!.DifferenceCents, order.Returns.Single(r => r.Id == second.Id).Settled));
            Pay();
            await Mine(token);
            order = await Detail(1001);
            Assert.Equal((total + 3780, true, ShopOrderStatuses.Preparing), (order.Summary.TotalCents, order.Returns.Single(r => r.Id == second.Id).Settled, order.Summary.Status));
        }

        [Fact]
        public async Task A_return_that_isnt_going_ahead_is_closed_and_nothing_can_be_returned_that_hasnt_left()
        {
            await ShippedOrder();
            Assert.Equal(ShopReturns.NothingSent, (await Assert.ThrowsAsync<ConflictException>(() => StartReturn(1))).Message);
            await Move(ShopOrderStatuses.Ready);
            Assert.Equal(ShopReturns.MoreThanSent, await Refusal(() => StartReturn(3)));
            var back = (await StartReturn(1)).Returns[0];

            var order = await new DropShopReturnCommandHandler(host.Context, Payments(host.Context), Holds(host.Context), host.ClaimsPrincipalAccessor, clock).Handle(new(await OrderId(), back.Id), default);
            Assert.Equal((ShopReturnStatuses.Dropped, true, 1), (order.Returns[0].Status, order.CanReturn, await Shelf()));
        }

        [Fact]
        public async Task Removing_tests_takes_their_changes_and_returns_and_puts_the_shelf_back()
        {
            await SentOrder();
            var back = (await StartReturn(2)).Returns[0];
            await Arrive(back, new ShopReturnLook(back.Lines[0].Id, ShopReturnOutcomes.Shelf, 1), new ShopReturnLook(back.Lines[0].Id, ShopReturnOutcomes.Damaged, 1));
            await host.Context.ShopOrders.ForEachAsync(o => o.IsTest = true);
            await host.Context.SaveChangesAsync();

            await new TestCleanup(host.Context, Connections(host.Context), NullLogger<TestCleanup>.Instance).RemoveOrdersAsync(default);

            var context = host.OtherContext();
            Assert.Equal((0, 0, 0), (await context.ShopReturnCases.CountAsync(), await context.ShopReturnLines.CountAsync(), await context.ShopOrderChanges.CountAsync()));
            var row = await context.ShopStock.SingleAsync(s => s.ShopVariantId == bouquetVariant);
            Assert.Equal((3, 0), (row.Available, row.SetAside));
        }
    }
}
