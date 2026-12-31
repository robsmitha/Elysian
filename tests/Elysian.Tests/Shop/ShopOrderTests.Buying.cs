using Elysian.Application.Exceptions;
using Elysian.Application.Features.Booking;
using Elysian.Application.Features.Shop;
using Elysian.Application.Interfaces;
using Elysian.Domain.Data;
using Elysian.Domain.Security;
using Elysian.Infrastructure.Settings;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Elysian.Infrastructure.Services;
using Elysian.Tests.Payments;
using Moq;

namespace Elysian.Tests.Shop
{
    /// <summary>
    /// Suppliers, orders to them and what comes of those; what to buy next; counting the shelves; and moving stock.
    /// The bouquets of <see cref="ShopOrderTests"/>: three at Mill Street.
    /// </summary>
    public partial class ShopOrderTests
    {
        private bool seesCosts = true;

        private IIdentityService Eyes()
        {
            var identity = new Mock<IIdentityService>();
            identity.Setup(i => i.AuthorizeAsync(It.IsAny<User>(), It.IsAny<string>())).ReturnsAsync(() => seesCosts);
            return identity.Object;
        }

        private BookingMailer Mail() => new(host.Context, email.Object, new FixedTenantSettings<BookingSettings>(bookingSettings),
            new FixedTenantSettings<ResendSettings>(new ResendSettings { ToEmailAddress = "owner@example.com" }), NullLogger<BookingMailer>.Instance);

        private int presses;

        private string Press() => $"press-number-{++presses:D6}";

        private async Task<Guid> Supplier(string name = "Field & Stem", int? days = 7, string? address = "orders@field.example.com") =>
            (await new SaveShopSupplierCommandHandler(host.Context).Handle(new(null, name, address, null, days, 10000, null), default)).Single(s => s.Name == name).Id;

        private SaveShopPurchaseCommandHandler Buyer() => new(host.Context, new ShopHolds(host.Context, clock));

        private async Task<ShopPurchaseModel> Buy(int quantity = 10, long? cost = 1500, bool send = true)
        {
            var supplier = await host.Context.ShopSuppliers.Select(s => (Guid?)s.ShopSupplierId).FirstOrDefaultAsync() ?? await Supplier();
            var draft = await Buyer().Handle(new(null, supplier, mill, "Leave at the back", null, [new(bouquetVariant, quantity, cost, "FS-1")], Press()), default);
            return send ? await Send(draft.Summary.Id) : draft;
        }

        private Task<ShopPurchaseModel> Send(Guid id, bool byEmail = false) =>
            new SendShopPurchaseCommandHandler(host.Context, new ShopHolds(host.Context, clock), Mail(), Payments(host.Context), host.ClaimsPrincipalAccessor, clock).Handle(new(id, byEmail), default);

        private Task<ShopPurchaseModel> Receive(ShopPurchaseModel order, int arrived, int damaged = 0, long? cost = null, string? key = null, bool more = false, bool keep = true) =>
            new ReceiveShopPurchaseCommandHandler(host.Context, host.ClaimsPrincipalAccessor, Eyes(), clock)
                .Handle(new(order.Summary.Id, key ?? Press(), [new(order.Lines[0].Id, arrived, damaged, cost)], keep, more, "INV-9"), default);

        private async Task<ShopStockRow> OnShelf(Guid? place = null) =>
            (await host.OtherContext().ShopStockAsync(place ?? mill, default)).Rows.Single(r => r.VariantId == bouquetVariant);

        private async Task<string> Refusal(Func<Task> act) => (await Assert.ThrowsAsync<CustomValidationException>(act)).Errors.Values.First()[0];

        [Fact]
        public async Task An_order_to_a_supplier_comes_in_two_parts_and_what_is_good_can_be_sold()
        {
            var order = await Buy();
            Assert.Equal((101, ShopPurchaseStatuses.Ordered, 15000L, new DateOnly(2026, 12, 31)), (order.Summary.Number, order.Summary.Status, order.Summary.TotalCents, order.Summary.ExpectedOn!.Value));
            Assert.Equal((3, 0, 10, new DateOnly(2026, 12, 31)), ((await OnShelf()).Available, (await OnShelf()).Incoming, (await OnShelf()).Owed, (await OnShelf()).OwedOn!.Value));

            var part = await Receive(order, 6, damaged: 2, cost: 1600);
            Assert.Equal((ShopPurchaseStatuses.Partly, 6, 2, "INV-9"), (part.Summary.Status, part.Lines[0].Arrived, part.Lines[0].Damaged, part.TheirInvoice));
            var row = await OnShelf();
            Assert.Equal((7, 2, 9, 4), (row.Available, row.SetAside, row.OnHand, row.Owed));
            // What it really cost is what it costs from now on
            Assert.Equal(1600, (await host.OtherContext().ShopVariants.SingleAsync(v => v.ShopVariantId == bouquetVariant)).CostCents);

            var rest = await Receive(part, 4);
            Assert.Equal((ShopPurchaseStatuses.Done, 2), (rest.Summary.Status, rest.Receipts.Count));
            Assert.Equal((11, 0), ((await OnShelf()).Available, (await OnShelf()).Owed));
            await Assert.ThrowsAsync<ConflictException>(() => Receive(rest, 1));
            var history = await new GetShopStockHistoryQueryHandler(host.OtherContext()).Handle(new(mill), default);
            Assert.All(history.Lines, l => Assert.Equal((101, ShopStockReasons.Received, true), (l.PurchaseNumber, l.Reason == ShopStockReasons.Damaged ? ShopStockReasons.Received : l.Reason, l.PurchaseId != null)));
        }

        [Fact]
        public async Task The_same_delivery_sent_twice_is_received_once_and_more_than_was_ordered_is_asked_about()
        {
            var order = await Buy();
            await Receive(order, 4, key: "the-same-press-1");
            await Receive(order, 4, key: "the-same-press-1");
            Assert.Equal(7, (await OnShelf()).Available);

            Assert.Equal(ShopPurchases.More, await Refusal(() => Receive(order, 7)));
            Assert.Equal((7, 6), ((await OnShelf()).Available, (await OnShelf()).Owed));
            var all = await Receive(order, 7, more: true);
            Assert.Equal((ShopPurchaseStatuses.Done, 11, 14), (all.Summary.Status, all.Lines[0].Arrived, (await OnShelf()).Available!.Value));
        }

        [Fact]
        public async Task Someone_behind_the_counter_receives_a_delivery_and_is_never_sent_a_cost_nor_able_to_change_one()
        {
            var order = await Buy();
            seesCosts = false;
            var seen = await new GetShopPurchaseQueryHandler(host.OtherContext(), host.ClaimsPrincipalAccessor, Eyes()).Handle(new(order.Summary.Id), default);
            Assert.Equal((null, null, null, null), (seen.Lines[0].CostCents, seen.Summary.TotalCents, seen.SupplierEmail, seen.MinimumCents));
            Assert.Null((await Receive(order, 10, cost: 1)).Lines[0].CostCents);
            Assert.Equal(1500, (await host.OtherContext().ShopVariants.SingleAsync(v => v.ShopVariantId == bouquetVariant)).CostCents);
            var list = await new GetShopPurchasesQueryHandler(host.OtherContext(), host.ClaimsPrincipalAccessor, Eyes()).Handle(new(ShopPurchaseViews.Done), default);
            Assert.Null(Assert.Single(list.Purchases).TotalCents);
            Assert.False((await Reorder()).SeesCosts);
        }

        [Fact]
        public async Task An_order_is_emailed_to_the_saved_address_with_a_copy_to_the_shop_and_says_when_it_couldnt_be()
        {
            (await host.Context.ShopItems.SingleAsync(i => i.ShopItemId == bouquet)).Name = "Bouquet <b>";
            await host.Context.SaveChangesAsync();
            var draft = await Buy(send: false);
            Assert.Equal(0, (await OnShelf()).Owed);

            await Send(draft.Summary.Id, byEmail: true);
            Assert.Equal(["owner@example.com", "orders@field.example.com"], sent.Select(m => m.To));
            Assert.Equal(("Order 101 from Test App", "owner@example.com"), (sent[1].Subject, sent[1].ReplyTo));
            Assert.Contains("10 x Bouquet <b>, your code FS-1", sent[1].TextBody);
            Assert.Contains("Bouquet &lt;b&gt;", sent[1].HtmlBody);
            // What the shop pays is the shop's to say, not something to send by surprise
            Assert.DoesNotContain("15.00", sent[1].TextBody + sent[1].HtmlBody);

            email.Setup(e => e.SendAsync(It.IsAny<OutgoingEmail>(), It.IsAny<CancellationToken>())).ThrowsAsync(new InvalidOperationException("no"));
            var second = await Buy(send: false);
            var failed = await Send(second.Summary.Id, byEmail: true);
            Assert.Equal((true, ShopPurchaseStatuses.Ordered), (failed.Summary.EmailFailed, failed.Summary.Status));
            email.Setup(e => e.SendAsync(It.IsAny<OutgoingEmail>(), It.IsAny<CancellationToken>())).ReturnsAsync((string?)null);
            Assert.False((await Send(second.Summary.Id, byEmail: true)).Summary.EmailFailed);
            await Assert.ThrowsAsync<ConflictException>(() => Send(second.Summary.Id, byEmail: true));
        }

        [Fact]
        public async Task A_draft_is_changed_freely_and_an_order_is_called_off_or_finished_as_it_should_be()
        {
            var draft = await Buy(send: false);
            var changed = await Buyer().Handle(new(draft.Summary.Id, draft.Summary.SupplierId, mill, null, null, [new(cardVariant, 5, null), new(bouquetVariant, 2, 100)], null), default);
            Assert.Equal((2, 7, null), (changed.Lines.Count, changed.Summary.Ordered, changed.Summary.TotalCents));
            var end = new EndShopPurchaseCommandHandler(host.Context, new ShopHolds(host.Context, clock), clock);
            await Send(draft.Summary.Id);
            await Assert.ThrowsAsync<ConflictException>(() => Buyer().Handle(new(draft.Summary.Id, draft.Summary.SupplierId, mill, null, null, [new(cardVariant, 1)], null), default));
            Assert.Equal(ShopPurchaseStatuses.Cancelled, (await end.Handle(new(draft.Summary.Id, false), default)).Summary.Status);

            var order = await Buy();
            await Receive(order, 1);
            Assert.Equal(ShopPurchases.SomeCame, (await Assert.ThrowsAsync<ConflictException>(() => end.Handle(new(order.Summary.Id, false), default))).Message);
            Assert.Equal(ShopPurchaseStatuses.Done, (await end.Handle(new(order.Summary.Id, true), default)).Summary.Status);
            Assert.Equal(0, (await OnShelf()).Owed);
            Assert.Contains("Garden bouquet,,FS-1,10,15.00,150.00", (await new DownloadShopPurchaseQueryHandler(host.OtherContext()).Handle(new(order.Summary.Id), default)).Text);
        }

        [Fact]
        public async Task Deleting_a_supplier_leaves_its_orders_and_takes_it_off_its_items()
        {
            var order = await Buy();
            await new SaveShopItemSupplierCommandHandler(host.Context, null!).Awaiting(h => h.Handle(new(bouquet, order.Summary.SupplierId, [new(bouquetVariant, "X1")]), default));
            Assert.Equal(1, Assert.Single(await host.OtherContext().ShopSuppliersAsync(default)).Items);
            Assert.Empty(await new DeleteShopSupplierCommandHandler(host.Context).Handle(new(order.Summary.SupplierId), default));
            Assert.Null((await host.OtherContext().ShopItems.SingleAsync(i => i.ShopItemId == bouquet)).ShopSupplierId);
            Assert.Equal("Field & Stem", (await host.OtherContext().ShopPurchaseAsync(order.Summary.Id, default)).SupplierName);
        }

        // ---- What to buy next

        private Task<ShopReorderModel> Reorder() => new GetShopReorderQueryHandler(host.OtherContext(), host.ClaimsPrincipalAccessor, Eyes(), clock).Handle(new(mill), default);

        [Theory]
        [InlineData(0, 56, null)]
        [InlineData(20, 13.9, null)]
        [InlineData(20, 56, 2.5)]
        [InlineData(20, 28, 5.0)]
        public void What_sells_a_week_goes_by_the_days_there_was_any(int sold, double days, double? weekly) => Assert.Equal((decimal?)weekly, ShopReorder.Weekly(sold, days));

        [Fact]
        public void A_suggestion_covers_the_suppliers_days_and_the_weeks_wanted_less_what_is_there_and_coming()
        {
            // Two and a half a week for five weeks is twelve and a half
            Assert.Equal(13 - 3 - 4, ShopReorder.Suggested(2.5m, 7, 4, 3, 4));
            Assert.Equal(0, ShopReorder.Suggested(2.5m, 7, 4, 30, 0));
            Assert.Equal(13 + 2, ShopReorder.Suggested(2.5m, 7, 4, -2, 0));
            Assert.Null(ShopReorder.Suggested(null, 7, 4, 0, 0));
            Assert.Equal((8, 0, null), (ShopReorder.DaysLeft(2.5m, 3), ShopReorder.DaysLeft(2.5m, -1), ShopReorder.DaysLeft(null, 3)));
        }

        [Fact]
        public void Days_sold_out_are_not_days_nobody_wanted_it()
        {
            var now = clock.Now;
            // Ten there for 20 days, sold out for 26, and more came ten days ago
            Assert.Equal(30, ShopReorder.DaysInStock(5, [(now.AddDays(-10), 5), (now.AddDays(-36), -10)], now.AddDays(-56), now), 3);
            Assert.Equal(56, ShopReorder.DaysInStock(5, [], now.AddDays(-56), now), 3);
            Assert.Equal(0, ShopReorder.DaysInStock(0, [], now.AddDays(-56), now), 3);
        }

        [Fact]
        public async Task What_is_low_is_listed_by_supplier_with_what_sold_less_what_came_back()
        {
            Assert.Empty((await Reorder()).Groups);
            var supplier = await Supplier();
            var item = await host.Context.ShopItems.SingleAsync(i => i.ShopItemId == bouquet);
            (item.ShopSupplierId, item.CreatedAt, item.LowStockAt) = (supplier, clock.Now.AddDays(-100), 3);
            host.Context.ShopStockMoves.Add(new ShopStockMove
            {
                ShopStockMoveId = Guid.NewGuid(), ShopVariantId = bouquetVariant, BusinessLocationId = mill, Quantity = -14, Reason = ShopStockReasons.SoldInPerson, At = clock.Now.AddDays(-1),
            });
            await host.Context.SaveChangesAsync();
            var placed = await Place(Cart());
            Pay();
            await Mine(placed.Token);

            var group = Assert.Single((await Reorder()).Groups);
            var row = Assert.Single(group.Rows);
            Assert.Equal((supplier, 7, true, 1, 0), (group.Id!.Value, group.LeadDays!.Value, row.Low, row.Available, row.OnTheWay));
            // 16 in eight weeks, and five weeks to cover
            Assert.Equal((2.0m, 3, 9), (row.Weekly!.Value, row.DaysLeft!.Value, row.Suggested!.Value));

            await Buy(quantity: 9);
            Assert.Equal((9, 0), (Assert.Single((await Reorder()).Groups).Rows[0].OnTheWay, Assert.Single((await Reorder()).Groups).Rows[0].Suggested!.Value));
        }

        // ---- Counting

        private Task<ShopCountModel> Start(string scope = ShopCountScopes.All, Guid? id = null) =>
            new StartShopCountCommandHandler(host.Context, host.ClaimsPrincipalAccessor, Eyes(), clock).Handle(new(mill, scope, id), default);

        private Task<ShopCountModel> Found(ShopCountModel count, int quantity, string? key = null) =>
            new AddToShopCountCommandHandler(host.Context, host.ClaimsPrincipalAccessor, Eyes(), clock).Handle(new(count.Summary.Id, key ?? Press(), [new(bouquetVariant, quantity)]), default);

        private Task<ShopCountModel> Approve(ShopCountModel count, string? why = null) =>
            new ApproveShopCountCommandHandler(host.Context, host.ClaimsPrincipalAccessor, clock).Handle(new(count.Summary.Id, why == null ? null : [new(bouquetVariant, why)]), default);

        [Fact]
        public async Task A_sale_made_after_something_was_counted_is_still_sold_once_the_count_is_approved()
        {
            var count = await Start();
            await Found(count, 1);
            clock.Now = clock.Now.AddMinutes(1);
            count = await Found(count, 1);
            var row = Assert.Single(count.Rows);
            Assert.Equal((2, 3, -1, false, 2), (row.Total, row.Expected, row.Difference, row.Moved, row.Entries.Count));
            Assert.Equal(3, (await OnShelf()).Available);

            await Place(Cart(quantity: 1, expected: 4280, window: At(24, 11)));
            var done = await Approve(count, ShopStockReasons.Damaged);
            Assert.Equal(ShopCountStatuses.Done, done.Summary.Status);
            // One was broken and one is promised to a customer: one left to sell
            Assert.Equal((1, 1, 2), ((await OnShelf()).Available, (await OnShelf()).Promised, (await OnShelf()).OnHand));
            await Approve(count);
            Assert.Equal(1, (await OnShelf()).Available);
            Assert.Equal(-1, (await host.OtherContext().ShopStockMoves.SingleAsync(m => m.Reason == ShopStockReasons.Damaged)).Quantity);
            await Assert.ThrowsAsync<ConflictException>(() => Found(count, 1));
        }

        [Fact]
        public async Task Things_that_moved_between_entries_are_marked_and_can_be_counted_again()
        {
            var count = await Start();
            await Found(count, 2);
            await Place(Cart(quantity: 1, expected: 4280));
            // Collected meanwhile, so the shelf is one lighter
            var order = await host.Context.ShopOrders.Include(o => o.Lines).SingleAsync();
            (order.Status, order.Lines.First().SentQuantity) = (ShopOrderStatuses.Completed, 1);
            await host.Context.SaveChangesAsync();
            clock.Now = clock.Now.AddMinutes(1);
            count = await Found(count, 1);
            Assert.True(count.Rows[0].Moved);

            var remove = new RemoveFromShopCountCommandHandler(host.Context, host.ClaimsPrincipalAccessor, Eyes());
            count = await remove.Handle(new(count.Summary.Id, VariantIds: [bouquetVariant]), default);
            Assert.Equal((null, 0), (count.Rows[0].Total, count.Summary.Counted));
            count = await Found(count, 2);
            Assert.Equal((0, false), (count.Rows[0].Difference, count.Rows[0].Moved));
            await Approve(count);
            Assert.Equal(2, (await OnShelf()).Available);
        }

        [Fact]
        public async Task What_nobody_counted_is_left_alone_and_nothing_is_ever_taken_as_none()
        {
            var count = await Start();
            await Assert.ThrowsAsync<ConflictException>(() => Approve(count));
            Assert.Equal(3, (await OnShelf()).Available);
            Assert.Equal(ShopCounts.AlreadyOpen, (await Assert.ThrowsAsync<ConflictException>(() => Start())).Message);

            // After a month it is closed by itself, and another can begin
            clock.Now = clock.Now.AddDays(31);
            await Start();
            var counts = await new GetShopCountsQueryHandler(host.OtherContext()).Handle(new(), default);
            Assert.Equal([ShopCountStatuses.Open, ShopCountStatuses.Dropped], counts.Select(c => c.Status));
            Assert.Equal(3, (await OnShelf()).Available);
        }

        [Fact]
        public async Task Something_not_counted_here_before_starts_at_what_was_found_and_the_same_press_counts_once()
        {
            (await host.Context.ShopStock.SingleAsync()).Available = null;
            await host.Context.SaveChangesAsync();
            seesCosts = false;
            var count = await Start();
            await Found(count, 8, "one-press-only-1");
            count = await Found(count, 8, "one-press-only-1");
            // Someone who can't approve isn't told what was expected
            Assert.Equal((8, null, null, false), (count.Rows[0].Total, count.Rows[0].Expected, count.Rows[0].Difference, count.CanApprove));
            await Approve(count, ShopStockReasons.Lost);
            Assert.Equal(8, (await OnShelf()).Available);
            Assert.Equal(ShopStockReasons.Counted, (await host.OtherContext().ShopStockMoves.SingleAsync()).Reason);
        }

        // ---- Moving

        [Fact]
        public async Task Stock_moves_from_one_location_to_another_in_one_step_and_never_what_is_promised()
        {
            var quay = Guid.NewGuid();
            host.Context.BusinessLocations.Add(new BusinessLocation { BusinessLocationId = quay, Slug = "quay", Name = "Quay Road", AddressLine1 = "1", City = "Hudson", Region = "NY", PostalCode = "12534", Country = "US", TimeZone = "America/New_York", HoursJson = "[]" });
            await host.Context.SaveChangesAsync();
            await Place(Cart(quantity: 1, expected: 4280));
            var move = new MoveShopStockCommandHandler(host.Context, host.ClaimsPrincipalAccessor, clock);

            await Refusal(() => move.Handle(new(mill, quay, Press(), [new(bouquetVariant, 3)]), default));
            Assert.Equal(2, (await OnShelf()).Available);
            var key = Press();
            await move.Handle(new(mill, quay, key, [new(bouquetVariant, 2)], "For Saturday"), default);
            await move.Handle(new(mill, quay, key, [new(bouquetVariant, 2)], "For Saturday"), default);
            Assert.Equal((0, 1, 2), ((await OnShelf()).Available, (await OnShelf()).Promised, (await OnShelf(quay)).Available));
            var lines = (await new GetShopStockHistoryQueryHandler(host.OtherContext()).Handle(new(), default)).Lines.Where(l => l.Reason == ShopStockReasons.Moved).ToList();
            Assert.Equal([("Mill Street", "Quay Road", -2), ("Quay Road", "Mill Street", 2)], lines.OrderBy(l => l.Quantity).Select(l => (l.LocationName, l.OtherLocation!, l.Quantity)));
            Assert.False(new MoveShopStockCommandValidator().Validate(new MoveShopStockCommand(mill, mill, key, [new(bouquetVariant, 1)])).IsValid);
        }
    }

    internal static class Awaited
    {
        /// <summary>Runs a handler whose answer needs a reader the test doesn't have: what it saved is what is looked at</summary>
        public static async Task Awaiting<T, TResult>(this T handler, Func<T, Task<TResult>> act)
        {
            try { await act(handler); } catch (NullReferenceException) { }
        }
    }
}
