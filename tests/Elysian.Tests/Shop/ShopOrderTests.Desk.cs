using Elysian.Application.Exceptions;
using Elysian.Application.Features.Members;
using Elysian.Application.Features.Members.Commands;
using Elysian.Application.Features.Payments;
using Elysian.Application.Features.Platform;
using Elysian.Application.Features.Platform.Commands;
using Elysian.Application.Features.Shop;
using Elysian.Application.Interfaces;
using Elysian.Domain.Data;
using Elysian.Domain.Platforms;
using Elysian.Domain.Security;
using Elysian.Infrastructure.Context;
using Elysian.Infrastructure.Settings;
using Elysian.Tests.Payments;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;

namespace Elysian.Tests.Shop
{
    /// <summary>The shop's side of an order: taking it on, handing it over, calling it off, and giving money back</summary>
    public partial class ShopOrderTests
    {
        /// <summary>A paid order for two bouquets and a card: $85 of goods, $5.60 of tax</summary>
        private async Task<string> PaidOrder(string requestId = "first-request-00001")
        {
            var placed = await Place(Cart(lines: [new ShopCartLineInput(bouquet, bouquetVariant, null, 2, null), new ShopCartLineInput(card, cardVariant, null, 1, "With love")],
                expected: 9060, requestId: requestId));
            Assert.Equal(ShopOrderOutcomes.Pay, placed.Outcome);
            Pay();
            await Mine(placed.Token);
            sent.Clear();
            return placed.Token!;
        }

        // ---- Moving an order along

        [Fact]
        public async Task The_shop_moves_an_order_along_and_the_customer_is_told_once_when_it_is_ready()
        {
            var token = await PaidOrder();

            var preparing = await Move(ShopOrderStatuses.Preparing);
            Assert.Equal(ShopOrderStatuses.Preparing, preparing.Summary.Status);
            Assert.Equal([ShopOrderStatuses.New, ShopOrderStatuses.Ready, ShopOrderStatuses.Completed], preparing.MoveTo);
            Assert.Empty(sent);

            var ready = await Move(ShopOrderStatuses.Ready);
            Assert.Equal(ShopOrderStatuses.Ready, ready.Summary.Status);
            var told = Assert.Single(sent);
            Assert.Equal(("ana@example.com", "Your order #1001 is ready to collect"), (told.To, told.Subject));
            Assert.Contains("ready to collect at Mill Street", told.TextBody);

            // Pressed by mistake, put back, and made ready again: the customer isn't told twice
            await Move(ShopOrderStatuses.Preparing);
            await Move(ShopOrderStatuses.Ready);
            Assert.Single(sent);

            var done = await Move(ShopOrderStatuses.Completed);
            Assert.Equal((ShopOrderStatuses.Completed, false), (done.Summary.Status, done.CanCancel));
            Assert.NotNull((await host.OtherContext().ShopOrders.SingleAsync()).CompletedAt);
            Assert.Equal(["Order placed on the site.", "Paid by card: $90.60.", "Being prepared.", "Ready to collect.", "Being prepared.", "Ready to collect.", "Collected."],
                done.Events.Where(e => e.Kind is ShopOrderEventKinds.Made or ShopOrderEventKinds.Paid or ShopOrderEventKinds.Status).Select(e => e.Detail));

            Assert.Empty((await Desk()).Orders);
            Assert.Equal(1001, Assert.Single((await Desk(ShopOrderViews.Done)).Orders).Number);
            Assert.Equal(ShopOrderStatuses.Completed, (await Mine(token)).Status);

            // Finished by mistake: it can go back to ready, and nowhere else
            Assert.Equal([ShopOrderStatuses.Ready], done.MoveTo);
            await Assert.ThrowsAsync<ConflictException>(() => Move(ShopOrderStatuses.New));
        }

        [Fact]
        public async Task An_order_nobody_paid_for_cant_be_moved()
        {
            await Place(Cart());

            await Assert.ThrowsAsync<ConflictException>(() => Move(ShopOrderStatuses.Preparing));
            Assert.False(new MoveShopOrderCommandValidator().Validate(new MoveShopOrderCommand(Guid.NewGuid(), ShopOrderStatuses.Cancelled)).IsValid);
            Assert.False(new MoveShopOrderCommandValidator().Validate(new MoveShopOrderCommand(Guid.NewGuid(), ShopOrderStatuses.Pending)).IsValid);
            await Assert.ThrowsAsync<NotFoundException>(() =>
                new MoveShopOrderCommandHandler(host.Context, Actions(host.Context), host.ClaimsPrincipalAccessor).Handle(new MoveShopOrderCommand(Guid.NewGuid(), ShopOrderStatuses.Ready), default));
        }

        [Fact]
        public async Task A_shop_that_accepts_by_hand_sees_what_is_waiting_and_is_reminded_once_of_one_left_too_long()
        {
            host.Context.ShopSettings.Add(new ShopSetting { ShopSettingId = Guid.NewGuid(), AcceptByHand = true });
            await host.Context.SaveChangesAsync();
            var placed = await Place(Cart());
            Pay();

            var mine = await Mine(placed.Token);

            Assert.Equal((ShopOrderStatuses.New, true), (mine.Status, mine.Waits));
            Assert.Null((await host.OtherContext().ShopOrders.SingleAsync()).AcceptedAt);
            var desk = await Desk();
            Assert.True(desk.AcceptByHand);
            Assert.True(Assert.Single(desk.Orders).NeedsAccepting);
            sent.Clear();

            clock.Now = clock.Now.AddMinutes(14);
            Assert.Equal("0 settled, 0 to ask about again, 0 reminders", await Sweep());
            clock.Now = clock.Now.AddMinutes(2);
            Assert.Equal("0 settled, 0 to ask about again, 1 reminders", await Sweep());
            var reminder = Assert.Single(sent);
            Assert.Equal(("owner@example.com", "Order #1001 is still waiting to be accepted"), (reminder.To, reminder.Subject));
            clock.Now = clock.Now.AddMinutes(20);
            await Sweep();
            Assert.Single(sent);

            // Taking it on accepts it
            await Move(ShopOrderStatuses.Preparing);
            Assert.Equal((DateTimeOffset?)clock.Now, (await host.OtherContext().ShopOrders.SingleAsync()).AcceptedAt);
            Assert.False((await Mine(placed.Token)).Waits);
        }

        // ---- The shop calls it off

        [Fact]
        public async Task The_shop_cancels_an_order_with_a_reason_and_the_customer_gets_everything_back()
        {
            var token = await PaidOrder();
            await Move(ShopOrderStatuses.Preparing);

            var model = await CancelByShop("We ran out of peonies this morning. So sorry!");

            Assert.Equal((ShopOrderStatuses.Cancelled, 9060L, 0L, ShopActors.Shop, false), (model.Summary.Status, model.Summary.RefundedCents, model.RefundableCents, model.CancelledBy, model.CanCancel));
            Assert.Equal(9060, Assert.Single(gateway.OrderRefunds).Cents);
            Assert.Equal(3, (await host.OtherContext().ShopStock.SingleAsync()).Available);
            Assert.Equal(0, (await host.OtherContext().ShopSlots.SingleAsync()).Taken);
            var told = Assert.Single(sent);
            Assert.Equal(("ana@example.com", "Your order #1001 is cancelled"), (told.To, told.Subject));
            Assert.Contains("We ran out of peonies this morning. So sorry!", told.TextBody);
            Assert.Contains("$90.60 is going back to the card you paid with", told.TextBody);
            Assert.Equal(ShopOrderStatuses.Cancelled, (await Mine(token)).Status);

            // It is over: it can't be cancelled or moved again, and no more money goes back
            await Assert.ThrowsAsync<ConflictException>(() => CancelByShop(null));
            await Assert.ThrowsAsync<ConflictException>(() => Move(ShopOrderStatuses.Ready));
            Assert.Single(gateway.OrderRefunds);
        }

        [Fact]
        public async Task Cancelling_without_restocking_leaves_the_shelf_as_it_is()
        {
            await PaidOrder();

            await CancelByShop("The flowers were damaged.", restock: false);

            // The bouquets were spoiled: they are not for sale again, but the time is free
            Assert.Equal(1, (await host.OtherContext().ShopStock.SingleAsync()).Available);
            Assert.Equal(0, (await host.OtherContext().ShopSlots.SingleAsync()).Taken);
            Assert.False((await host.OtherContext().ShopOrderLines.Where(l => l.ShopVariantId == bouquetVariant).SingleAsync()).StockHeld);
        }

        [Fact]
        public async Task When_Stripe_wont_refund_the_order_is_not_cancelled()
        {
            await PaidOrder();
            gateway.FailRefunds = true;

            var refused = await Assert.ThrowsAsync<ConflictException>(() => CancelByShop("Sorry"));

            Assert.Equal(ShopPayments.RefundFailed, refused.Message);
            var order = await host.OtherContext().ShopOrders.SingleAsync();
            Assert.Equal((ShopOrderStatuses.New, 0L), (order.Status, order.RefundedCents));
            Assert.Equal(1, (await host.OtherContext().ShopStock.SingleAsync()).Available);
            Assert.Empty(sent);
        }

        // ---- Giving money back

        [Fact]
        public async Task A_refund_for_particular_things_gives_back_their_price_and_their_tax_and_can_put_them_back_on_the_shelf()
        {
            var token = await PaidOrder();
            var line = await host.OtherContext().ShopOrderLines.SingleAsync(l => l.ShopVariantId == bouquetVariant);

            var model = await Refund(lines: [new ShopRefundLine(line.ShopOrderLineId, 1)], restock: true, reason: "One bouquet short");

            // One bouquet: $40 and its 7% tax
            Assert.Equal((4280L, 9060L - 4280, ShopOrderStatuses.New), (model.Summary.RefundedCents, model.RefundableCents, model.Summary.Status));
            Assert.Equal(1, model.Lines.Single(l => l.Id == line.ShopOrderLineId).RefundedQuantity);
            Assert.Equal(("pi_cs_test_1", 4280L), (gateway.OrderRefunds[0].PaymentId, gateway.OrderRefunds[0].Cents));
            Assert.Equal(2, (await host.OtherContext().ShopStock.SingleAsync()).Available);
            var refund = Assert.Single(model.Refunds);
            Assert.Equal((4280L, ShopRefundStatuses.Done, "One bouquet short", true), (refund.AmountCents, refund.Status, refund.Reason, refund.Restocked));
            var told = Assert.Single(sent);
            Assert.Equal(("ana@example.com", "A refund for your order #1001"), (told.To, told.Subject));
            Assert.Contains("$42.80", told.TextBody);
            Assert.Equal(4280, (await Mine(token)).RefundedCents);

            // The same press arriving again gives nothing more back, and tells nobody again
            await Refund(lines: [new ShopRefundLine(line.ShopOrderLineId, 1)], restock: true, reason: "One bouquet short");
            Assert.Single(gateway.OrderRefunds);
            Assert.Single(sent);
            Assert.Equal(2, (await host.OtherContext().ShopStock.SingleAsync()).Available);

            // Only one is left of that line to refund
            var tooMany = await Assert.ThrowsAsync<CustomValidationException>(() => Refund(lines: [new ShopRefundLine(line.ShopOrderLineId, 2)], requestId: "refund-request-0002"));
            Assert.Contains("more of something than is left", Assert.Single(tooMany.Errors).Value.Single());

            // When the order is later cancelled, only what is left goes back, and only the bouquet still held is restocked
            await CancelByShop(null);
            Assert.Equal([4280L, 4780L], gateway.OrderRefunds.Select(r => r.Cents));
            Assert.Equal(9060, (await host.OtherContext().ShopOrders.SingleAsync()).RefundedCents);
            Assert.Equal(3, (await host.OtherContext().ShopStock.SingleAsync()).Available);
        }

        [Fact]
        public async Task A_refund_is_never_more_than_was_paid_however_it_is_asked_for()
        {
            await PaidOrder();

            var tooMuch = await Assert.ThrowsAsync<CustomValidationException>(() => Refund(amount: 9061));
            Assert.Equal(ShopPayments.TooMuch, Assert.Single(tooMuch.Errors).Value.Single());
            Assert.Empty(gateway.OrderRefunds);

            await Refund(amount: 9000, requestId: "refund-request-0002");
            await Assert.ThrowsAsync<CustomValidationException>(() => Refund(amount: 61, requestId: "refund-request-0003"));
            await Refund(amount: 60, requestId: "refund-request-0004");
            var nothing = await Assert.ThrowsAsync<ConflictException>(() => Refund(requestId: "refund-request-0005"));
            Assert.Equal(ShopPayments.NothingToRefund, nothing.Message);

            Assert.Equal(9060, gateway.OrderRefunds.Sum(r => r.Cents));
            Assert.Equal(9060, (await host.OtherContext().ShopOrders.SingleAsync()).RefundedCents);
            // A refund never cancels an order by itself
            Assert.Equal(ShopOrderStatuses.New, (await host.OtherContext().ShopOrders.SingleAsync()).Status);

            var validator = new RefundShopOrderCommandValidator();
            Assert.False(validator.Validate(new RefundShopOrderCommand(Guid.NewGuid(), 0, null, false, null, "refund-request-0009")).IsValid);
            Assert.False(validator.Validate(new RefundShopOrderCommand(Guid.NewGuid(), 100, [new ShopRefundLine(Guid.NewGuid(), 1)], false, null, "refund-request-0009")).IsValid);
            Assert.False(validator.Validate(new RefundShopOrderCommand(Guid.NewGuid(), 100, null, false, null, null)).IsValid);
        }

        [Fact]
        public async Task A_refund_Stripe_made_without_answering_is_found_before_any_more_money_goes_back()
        {
            await PaidOrder();
            // Stripe takes the $20 back and the answer is lost on the way
            gateway.RefundThenFail = true;
            await Assert.ThrowsAsync<ConflictException>(() => Refund(amount: 2000));
            Assert.Equal((0L, ShopRefundStatuses.Failed), ((await host.OtherContext().ShopOrders.SingleAsync()).RefundedCents, (await host.OtherContext().ShopRefunds.SingleAsync()).Status));
            Assert.Empty(sent);

            // The shop tries again for everything: Stripe is asked first what really went back
            gateway.RefundThenFail = false;
            var model = await Refund(requestId: "refund-request-0002");

            Assert.Equal([2000L, 7060L], gateway.OrderRefunds.Select(r => r.Cents));
            Assert.Equal((9060L, 0L), (model.Summary.RefundedCents, model.RefundableCents));
            Assert.All(model.Refunds, r => Assert.Equal(ShopRefundStatuses.Done, r.Status));
        }

        [Fact]
        public async Task A_refund_made_in_Stripes_own_dashboard_is_written_down_when_Stripe_says_so()
        {
            await PaidOrder();
            gateway.Refunds["pi_cs_test_1"] = 1500;

            Assert.Equal("1 payments asked about, 1 changed, 0 couldn't be asked", await CheckRefunds());

            var order = await host.OtherContext().ShopOrders.SingleAsync();
            Assert.Equal(1500, order.RefundedCents);
            Assert.Contains(await host.OtherContext().ShopOrderEvents.ToListAsync(), e => e.Kind == ShopOrderEventKinds.Refund && e.Detail == "$15.00 was refunded in Stripe.");
            Assert.Equal("1 payments asked about, 0 changed, 0 couldn't be asked", await CheckRefunds());

            gateway.FailRefundReads = true;
            Assert.Equal("1 payments asked about, 0 changed, 1 couldn't be asked", await CheckRefunds());
            Assert.Equal(1500, (await host.OtherContext().ShopOrders.SingleAsync()).RefundedCents);
        }

        [Fact]
        public async Task An_order_paid_after_it_was_let_go_is_flagged_for_the_shop_and_can_be_refunded()
        {
            var placed = await Place(Cart());
            // The page was open in another tab: what the order held is let go, and then the money arrives anyway
            var order = await host.Context.ShopOrders.Include(o => o.Lines).SingleAsync();
            var payment = await host.Context.ShopPayments.SingleAsync();
            order.Status = ShopOrderStatuses.Expired;
            order.HoldEndsAt = null;
            await host.Context.SaveChangesAsync();
            Pay();

            await Payments(host.Context).SettleAsync(order, default);

            var after = await host.OtherContext().ShopOrders.SingleAsync();
            Assert.Equal((ShopOrderStatuses.Expired, Total), (after.Status, after.PaidCents));
            Assert.Equal(ShopPaymentStatuses.Paid, (await host.OtherContext().ShopPayments.SingleAsync()).Status);
            var told = Assert.Single(sent);
            Assert.Equal(("owner@example.com", "Order #1001 needs a look: it was paid late"), (told.To, told.Subject));
            var row = Assert.Single((await Desk()).Orders);
            Assert.True(row.NeedsALook);

            await Refund();
            Assert.Equal(Total, Assert.Single(gateway.OrderRefunds).Cents);
            Assert.Empty((await Desk()).Orders);
            Assert.NotNull(placed.Token);
            Assert.NotNull(payment);
        }

        // ---- Disputes

        [Fact]
        public async Task A_dispute_on_an_orders_payment_is_written_down_and_the_shop_is_told_once()
        {
            await PaidOrder();
            gateway.Disputes.Add(new PaymentDispute("dp_1", "pi_cs_test_1", 9060, "fraudulent", "needs_response", clock.Now.AddDays(7), clock.Now));
            // And one about something that was never an order: a session's deposit, say
            gateway.Disputes.Add(new PaymentDispute("dp_2", "pi_something_else", 5000, "general", "needs_response", null, clock.Now));

            Assert.Equal("1 disputes on orders, 1 new", await CheckDisputes());

            var dispute = await host.OtherContext().ShopDisputes.SingleAsync();
            Assert.Equal(("dp_1", 9060L, "fraudulent", "needs_response"), (dispute.StripeDisputeId, dispute.AmountCents, dispute.Reason, dispute.Status));
            Assert.NotNull(dispute.ToldAt);
            var told = Assert.Single(sent);
            Assert.Equal(("owner@example.com", "A payment is being disputed: order #1001"), (told.To, told.Subject));
            Assert.Contains("You answer a dispute in your Stripe dashboard, not here.", told.TextBody);
            Assert.True(Assert.Single((await Desk()).Orders).NeedsALook);

            // Stripe says it again, and later that the shop won
            Assert.Equal("1 disputes on orders, 0 new", await CheckDisputes());
            gateway.Disputes[0] = gateway.Disputes[0] with { Status = "won" };
            await CheckDisputes();
            Assert.Single(sent);
            Assert.Equal("won", (await host.OtherContext().ShopDisputes.SingleAsync()).Status);
            Assert.False(Assert.Single((await Desk()).Orders).NeedsALook);
        }

        // ---- The desk

        [Fact]
        public async Task The_desk_lists_what_is_open_soonest_first_and_finds_an_order_by_its_number_or_its_customer()
        {
            await PaidOrder();
            var later = await Place(Cart(lines: [new ShopCartLineInput(card, cardVariant, null, 2, "B")], expected: 1000, requestId: "second-request-0001", window: At(24, 14)) with
            {
                Name = "Ben Okafor", Email = "ben@example.com",
            });
            Pay();
            await Mine(later.Token);
            // And one still being paid for, which the desk never shows
            await Place(Cart(lines: [new ShopCartLineInput(card, cardVariant, null, 1, "C")], expected: 500, requestId: "third-request-00001", window: At(24, 12)));

            var desk = await Desk();

            Assert.Equal([1001, 1002], desk.Orders.Select(o => o.Number));
            Assert.Equal((2, clock.Now), (desk.Total, desk.AsOf));
            var place = Assert.Single(desk.Locations);
            Assert.Equal((mill, "Mill Street", false), (place.Id, place.Name, place.Paused));
            Assert.Equal([1002], (await Desk(search: "Okafor")).Orders.Select(o => o.Number));
            Assert.Equal([1002], (await Desk(search: "#1002")).Orders.Select(o => o.Number));
            Assert.Equal([1001], (await Desk(search: "ana@")).Orders.Select(o => o.Number));
            Assert.Empty((await Desk(search: "1003")).Orders);
            Assert.Empty((await Desk(ShopOrderViews.Done)).Orders);

            var detail = await Detail(1002);
            Assert.Equal(("ben@example.com", 1000L, 1000L, 1), (detail.CustomerEmail, detail.PaidCents, detail.RefundableCents, detail.Lines.Count));
            Assert.Equal(("Greeting card", "What should it say?", "B"), (detail.Lines[0].Name, detail.Lines[0].NoteLabel, detail.Lines[0].Note));
        }

        [Fact]
        public async Task The_shop_adds_tracking_and_notes_and_can_send_the_receipt_again()
        {
            await PaidOrder();

            var tracked = await new SetShopOrderTrackingCommandHandler(host.Context, Payments(host.Context), Holds(host.Context), host.ClaimsPrincipalAccessor)
                .Handle(new SetShopOrderTrackingCommand(await OrderId(), "usps", " 9400 1000 0000 0000 0000 00 "), default);
            Assert.Equal(("usps", "9400 1000 0000 0000 0000 00"), (tracked.TrackingCarrier, tracked.TrackingNumber));
            Assert.StartsWith("https://tools.usps.com/", tracked.TrackingUrl);
            var validator = new SetShopOrderTrackingCommandValidator();
            Assert.False(validator.Validate(new SetShopOrderTrackingCommand(Guid.NewGuid(), "pigeon", "123456")).IsValid);
            Assert.False(validator.Validate(new SetShopOrderTrackingCommand(Guid.NewGuid(), "ups", "<script>")).IsValid);
            Assert.True(validator.Validate(new SetShopOrderTrackingCommand(Guid.NewGuid(), null, null)).IsValid);

            var noted = await new AddShopOrderNoteCommandHandler(host.Context, Payments(host.Context), host.ClaimsPrincipalAccessor)
                .Handle(new AddShopOrderNoteCommand(await OrderId(), "  Called to check the colour.  "), default);
            Assert.Contains(noted.Events, e => e.Kind == ShopOrderEventKinds.Note && e.Detail == "Called to check the colour." && e.By == ShopActors.Shop);
            Assert.False(new AddShopOrderNoteCommandValidator().Validate(new AddShopOrderNoteCommand(Guid.NewGuid(), "  ")).IsValid);
            Assert.Empty(sent);

            await new ResendShopOrderEmailCommandHandler(host.Context, Payments(host.Context), host.ClaimsPrincipalAccessor, clock).Handle(new ResendShopOrderEmailCommand(await OrderId()), default);
            var again = Assert.Single(sent);
            Assert.Equal(("ana@example.com", "Your order #1001 from Test App"), (again.To, again.Subject));
            // Its own name, so the provider doesn't take it for the first one and drop it
            Assert.Contains("-again-", again.IdempotencyKey);
        }

        // ---- Who may do what

        [Fact]
        public void Order_desk_staff_can_work_orders_and_nothing_else()
        {
            // Every request in the shop's own feature folder, with the policy it asks for
            var guarded = typeof(GetShopOrdersQuery).Assembly.GetTypes()
                .Where(t => typeof(MediatR.IBaseRequest).IsAssignableFrom(t) && !t.IsAbstract)
                .Select(t => (Type: t, Policy: t.GetCustomAttributes(typeof(AuthorizeAttribute), true).Cast<AuthorizeAttribute>().FirstOrDefault()?.Policy))
                .Where(t => t.Policy != null)
                .ToList();
            // What staff can do that someone who merely has an account can't
            var anyone = PolicyNames.GetDefaultPolicies([RoleNames.Authenticated]);
            var staff = PolicyNames.GetDefaultPolicies([RoleNames.Staff]).Except(anyone).ToList();

            Assert.Equal(new[] { PolicyNames.OrderRead, PolicyNames.OrderWrite }.Order(), staff.Order());
            var allowed = guarded.Where(t => staff.Contains(t.Policy!)).Select(t => t.Type.Name).Order().ToList();
            Assert.Equal(new[]
            {
                nameof(ArriveShopReturnCommand), nameof(DropShopReturnCommand), nameof(StartShopReturnCommand), nameof(ResendShopOrderChangeCommand),
                nameof(AddShopOrderNoteCommand), nameof(CancelShopOrderByShopCommand), nameof(ChangeShopStockCommand), nameof(GetShopStockHistoryQuery), nameof(GetShopCalendarQuery), nameof(GetShopOrderDetailQuery), nameof(GetShopOrdersQuery), nameof(GetShopStockQuery),
                nameof(MoveShopOrderCommand), nameof(ResendShopOrderEmailCommand), nameof(SaveShopStockCommand), nameof(SetShopLocationPausedCommand),
                nameof(SetShopOrderTrackingCommand),
                // Taking in a delivery, counting and moving stock: approving a count and ordering from a supplier aren't here
                nameof(GetShopPurchasesQuery), nameof(GetShopPurchaseQuery), nameof(ReceiveShopPurchaseCommand), nameof(GetShopReorderQuery),
                nameof(GetShopCountsQuery), nameof(GetShopCountQuery), nameof(StartShopCountCommand), nameof(AddToShopCountCommand), nameof(RemoveFromShopCountCommand),
                nameof(DropShopCountCommand), nameof(MoveShopStockCommand), nameof(SendShopParcelCommand), nameof(UndoShopParcelCommand),
            }.Order(), allowed);

            // Giving part of an order back is for someone who runs the shop
            Assert.Equal(PolicyNames.OrderRefund, guarded.Single(t => t.Type == typeof(RefundShopOrderCommand)).Policy);
            Assert.Contains(PolicyNames.OrderRefund, PolicyNames.GetDefaultPolicies([RoleNames.Editor]));
            Assert.DoesNotContain(PolicyNames.OrderRefund, staff);
            // An editor and an owner can do everything staff can
            Assert.Subset(PolicyNames.GetDefaultPolicies([RoleNames.Editor]).ToHashSet(), staff.ToHashSet());
            Assert.Subset(PolicyNames.GetDefaultPolicies([RoleNames.Owner]).ToHashSet(), staff.ToHashSet());
        }

        [Fact]
        public async Task Only_a_shop_can_invite_order_desk_staff()
        {
            Assert.Equal(RoleNames.Staff, MemberRoles.Normalize(" Staff "));
            Assert.DoesNotContain(RoleNames.Staff, MemberRoles.Assignable);
            Assert.True(new CreateInviteCommandValidator().Validate(new CreateInviteCommand("staff")).IsValid);

            var modules = new Mock<ITenantModuleService>();
            IReadOnlySet<string> has = new HashSet<string> { ModuleNames.Photos, ModuleNames.Booking };
            modules.Setup(m => m.GetActiveModulesAsync(It.IsAny<CancellationToken>())).ReturnsAsync(() => has);
            Task<CreatedInvite> Invite(string role, ITenantModuleService? service) =>
                new CreateInviteCommandHandler(host.Context, clock, Options.Create(new AuthSettings()), service).Handle(new CreateInviteCommand(role), default);

            // A photographer's site, and a host that knows nothing of modules
            var refused = await Assert.ThrowsAsync<CustomValidationException>(() => Invite("staff", modules.Object));
            Assert.Equal(MemberRoles.StaffNeedsShop, Assert.Single(refused.Errors).Value.Single());
            await Assert.ThrowsAsync<CustomValidationException>(() => Invite("staff", null));
            Assert.Equal(RoleNames.Editor, (await Invite("editor", modules.Object)).Role);
            Assert.Equal(RoleNames.Owner, (await Invite("owner", null)).Role);

            has = new HashSet<string> { ModuleNames.Business, ModuleNames.Shop };
            Assert.Equal(RoleNames.Staff, (await Invite("staff", modules.Object)).Role);
        }

        // ---- What Stripe says, and the sweep

        [Fact]
        public void What_Stripe_says_about_a_dispute_asks_the_shop_to_look_and_a_shop_can_use_the_payments_area()
        {
            foreach (var type in new[] { "charge.dispute.created", "charge.dispute.updated", "charge.dispute.closed" })
            {
                Assert.Equal(TenantJobCatalog.ShopDisputeCheck, HandlePaymentEventCommandHandler.Handled[type]);
            }
            foreach (var key in new[] { TenantJobCatalog.ShopOrderSettle, TenantJobCatalog.ShopRefundCheck, TenantJobCatalog.ShopDisputeCheck })
            {
                var job = TenantJobCatalog.Find(key)!;
                Assert.Equal((ModuleNames.Shop, true), (job.Module, job.OnRequest));
            }
            Assert.Contains(ModuleNames.Shop, TenantJobCatalog.Find(TenantJobCatalog.PaymentAccountCheck)!.Also!);
        }

        [Fact]
        public async Task The_platforms_sweep_asks_only_the_shops_with_an_order_to_settle_or_one_nobody_accepted()
        {
            var platform = new PlatformContext(new DbContextOptionsBuilder<PlatformContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
            platform.Tenants.AddRange(
                new ElysianTenantInfo { Id = "t-due", Identifier = "due" },
                new ElysianTenantInfo { Id = "t-paying", Identifier = "paying" },
                new ElysianTenantInfo { Id = "t-waiting", Identifier = "waiting" },
                new ElysianTenantInfo { Id = "t-quiet", Identifier = "quiet" });
            ShopOrder Row(string tenant, string status, DateTimeOffset? holdEnds = null, DateTimeOffset? paidAt = null, DateTimeOffset? accepted = null, DateTimeOffset? told = null) =>
                PlatformContext.Stamp(new ShopOrder
                {
                    ShopOrderId = Guid.NewGuid(), TenantId = tenant, Number = 1001, BusinessLocationId = Guid.NewGuid(), LocationName = "L", TimeZone = "UTC", Status = status,
                    Method = ShopMethods.Pickup, CustomerName = "C", CustomerEmail = "c@example.com", Currency = "usd", HoldEndsAt = holdEnds, PaidAt = paidAt, AcceptedAt = accepted,
                    UnacceptedToldAt = told,
                }, "test", clock.Now);
            platform.ShopOrders.AddRange(
                Row("t-due", ShopOrderStatuses.Pending, clock.Now.AddMinutes(-1)),
                Row("t-due", ShopOrderStatuses.Pending, clock.Now.AddMinutes(-9)),
                Row("t-paying", ShopOrderStatuses.Pending, clock.Now.AddMinutes(20)),
                Row("t-waiting", ShopOrderStatuses.New, paidAt: clock.Now.AddMinutes(-16)),
                Row("t-quiet", ShopOrderStatuses.New, paidAt: clock.Now.AddMinutes(-5)),
                Row("t-quiet", ShopOrderStatuses.New, paidAt: clock.Now.AddMinutes(-60), accepted: clock.Now.AddMinutes(-60)),
                Row("t-quiet", ShopOrderStatuses.New, paidAt: clock.Now.AddMinutes(-60), told: clock.Now.AddMinutes(-40)),
                Row("t-quiet", ShopOrderStatuses.Expired),
                Row("t-quiet", ShopOrderStatuses.Completed, paidAt: clock.Now.AddDays(-1), accepted: clock.Now.AddDays(-1)));
            await platform.SaveChangesAsync();

            var queue = new RecordingQueue();
            var result = await new EnqueueDuePaymentSettlesCommandHandler(platform, queue, clock, NullLogger<EnqueueDuePaymentSettlesCommandHandler>.Instance)
                .Handle(new EnqueueDuePaymentSettlesCommand(), default);

            Assert.Equal(new EnqueueTenantJobsResult(2, 0), result);
            Assert.Equal(new[] { new TenantJobMessage("due", TenantJobCatalog.ShopOrderSettle), new TenantJobMessage("waiting", TenantJobCatalog.ShopOrderSettle) },
                queue.Messages.OrderBy(m => m.Tenant));
        }

        // ---- Helpers

        private async Task<ShopOrderModel> CancelByShop(string? reason, bool restock = true) =>
            await new CancelShopOrderByShopCommandHandler(host.Context, Actions(host.Context), host.ClaimsPrincipalAccessor)
                .Handle(new CancelShopOrderByShopCommand(await OrderId(), reason, restock), default);

        private async Task<ShopOrderModel> Detail(int number) =>
            await new GetShopOrderDetailQueryHandler(host.OtherContext())
                .Handle(new GetShopOrderDetailQuery((await host.OtherContext().ShopOrders.SingleAsync(o => o.Number == number)).ShopOrderId), default);

        private Task<string> CheckRefunds() => new CheckShopRefundsCommandHandler(Payments(host.Context)).Handle(new CheckShopRefundsCommand(), default);

        private Task<string> CheckDisputes() => new CheckShopDisputesCommandHandler(Payments(host.Context)).Handle(new CheckShopDisputesCommand(), default);
    }
}
