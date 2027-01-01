using Elysian.Application.Exceptions;
using Elysian.Application.Features.Shop;
using Elysian.Application.Interfaces;
using Elysian.Domain.Data;
using Microsoft.EntityFrameworkCore;

namespace Elysian.Tests.Shop
{
    /// <summary>An order that is shipped going out whole, in parts, and back when it was marked by mistake</summary>
    public partial class ShopOrderTests
    {
        /// <summary>A paid order for two bouquets and a card, to be shipped for $8.95: $85 of goods, $5.60 of tax</summary>
        private async Task<string> ShippedOrder(string requestId = "shipped-request-001", string? code = null, long expected = 9955)
        {
            if (!await host.Context.ShopSettings.AnyAsync())
            {
                host.Context.ShopSettings.Add(new ShopSetting { ShopSettingId = Guid.NewGuid(), ShippingEnabled = true, ShippingRateCents = 895 });
                await host.Context.SaveChangesAsync();
            }
            var cart = Cart(ShopMethods.Shipping, zip: "12534", code: code, expected: expected, requestId: requestId,
                lines: [new ShopCartLineInput(bouquet, bouquetVariant, null, 2, null), new ShopCartLineInput(card, cardVariant, null, 1, "With love")]) with { Region = "NY" };
            var placed = await Place(cart);
            Assert.Equal((ShopOrderOutcomes.Pay, (string?)null), (placed.Outcome, placed.Message));
            Pay();
            await Mine(placed.Token);
            sent.Clear();
            return placed.Token!;
        }

        private async Task<ShopOrderModel> Parcel(string key, int bouquets, int cards, string? carrier = null, string? tracking = null)
        {
            var id = await OrderId();
            var lines = await host.OtherContext().ShopOrderLines.Where(l => l.ShopOrderId == id).ToListAsync();
            return await new SendShopParcelCommandHandler(host.Context, Payments(host.Context), Holds(host.Context), host.ClaimsPrincipalAccessor, clock).Handle(new(await OrderId(), key,
                [new(lines.Single(l => l.ShopItemId == bouquet).ShopOrderLineId, bouquets), new(lines.Single(l => l.ShopItemId == card).ShopOrderLineId, cards)], carrier, tracking), default);
        }

        private async Task<ShopOrderModel> UndoParcel(Guid parcel) =>
            await new UndoShopParcelCommandHandler(host.Context, Payments(host.Context), Holds(host.Context), host.ClaimsPrincipalAccessor, clock).Handle(new(await OrderId(), parcel), default);

        private async Task<int> Promised() => (await host.OtherContext().PromisedAsync(mill, [bouquetVariant], default)).GetValueOrDefault(bouquetVariant);

        [Fact]
        public async Task An_order_goes_out_in_two_parcels_and_the_customer_is_told_of_each_and_what_is_still_to_come()
        {
            var token = await ShippedOrder();
            Assert.Equal(2, await Promised());

            var first = await Parcel("parcel-request-00001", 1, 1, "ups", " 1Z999AA10123456784 ");
            Assert.Equal((ShopOrderStatuses.Preparing, true, false), (first.Summary.Status, first.Summary.PartlySent, first.CanCancel));
            Assert.Equal([(1, 1), (1, 0)], first.Lines.Select(l => (l.SentQuantity, l.ToSend)));
            Assert.Equal(("ups", "1Z999AA10123456784", true), (first.Parcels[0].Carrier, first.Parcels[0].TrackingNumber, first.Parcels[0].CanUndo));
            // One is still on the shelf for it, and the order can't go back to new with a parcel in the post
            Assert.Equal(1, await Promised());
            Assert.Equal([ShopOrderStatuses.Ready, ShopOrderStatuses.Completed], first.MoveTo);
            var told = Assert.Single(sent);
            Assert.Equal("Part of your order #1001 has been sent", told.Subject);
            Assert.Contains("with UPS. Its tracking number is 1Z999AA10123456784.", told.TextBody);
            Assert.Contains("In this parcel:\n1 x Garden bouquet\n1 x Greeting card", told.TextBody.Replace("\r", ""));
            Assert.Contains("Still to come. We'll email you when it has been sent:\n1 x Garden bouquet", told.TextBody.Replace("\r", ""));
            Assert.DoesNotContain("$", told.HtmlBody);

            var mine = await Mine(token);
            Assert.Equal(("UPS", 2), (Assert.Single(mine.Parcels!).Carrier, mine.Parcels![0].Lines.Count));
            Assert.Equal(("Garden bouquet", 1), (Assert.Single(mine.ToCome!).Name, mine.ToCome![0].Quantity));

            // The same press again, more than is left, and calling it off with some of it in the post
            Assert.Single((await Parcel("parcel-request-00001", 1, 1)).Parcels);
            Assert.Equal(ShopParcels.MoreThanLeft, await Refusal(() => Parcel("parcel-request-00002", 2, 0)));
            Assert.Equal(ShopParcels.PartSent, (await Assert.ThrowsAsync<ConflictException>(() => CancelByShop("No"))).Message);
            Assert.Single(sent);

            // The rest goes with the usual button
            var all = await Move(ShopOrderStatuses.Ready);
            Assert.Equal((ShopOrderStatuses.Ready, false, 2, (string?)null), (all.Summary.Status, all.Summary.PartlySent, all.Parcels.Count, all.TrackingNumber));
            Assert.Equal("The last of your order #1001 has been sent", sent[^1].Subject);
            Assert.DoesNotContain("Still to come", sent[^1].TextBody);
            Assert.NotEqual(sent[0].IdempotencyKey, sent[1].IdempotencyKey);
            Assert.Equal(0, await Promised());
            mine = await Mine(token);
            Assert.Equal((2, true), (mine.Parcels!.Count, mine.ToCome == null));

            // Its tracking comes later, and goes on the last parcel; the first one's can be put right by name
            async Task<ShopOrderModel> Track(string carrier, string number, Guid? parcel) =>
                await new SetShopOrderTrackingCommandHandler(host.Context, Payments(host.Context), Holds(host.Context), host.ClaimsPrincipalAccessor).Handle(new(await OrderId(), carrier, number, parcel), default);
            var tracked = await Track("usps", "94001000", null);
            Assert.Equal(["1Z999AA10123456784", "94001000"], tracked.Parcels.Select(p => p.TrackingNumber));
            tracked = await Track("fedex", "7777777", tracked.Parcels[0].Id);
            Assert.Equal(["7777777", "94001000"], tracked.Parcels.Select(p => p.TrackingNumber));
            Assert.Equal("94001000", tracked.TrackingNumber);
        }

        [Fact]
        public async Task An_order_sent_whole_is_one_press_with_the_email_and_the_page_it_always_had()
        {
            var token = await ShippedOrder();
            await new SetShopOrderTrackingCommandHandler(host.Context, Payments(host.Context), Holds(host.Context), host.ClaimsPrincipalAccessor).Handle(new(await OrderId(), "usps", "94001000"), default);

            var ready = await Move(ShopOrderStatuses.Ready);

            var parcel = Assert.Single(ready.Parcels);
            Assert.Equal(("usps", "94001000", 2), (parcel.Carrier, parcel.TrackingNumber, parcel.Lines.Count));
            Assert.Equal(("Your order #1001 has been sent", true), (Assert.Single(sent).Subject, sent[0].TextBody.Contains("with USPS. Its tracking number is 94001000.")));
            var mine = await Mine(token);
            Assert.Equal((true, true, "94001000"), (mine.Parcels == null, mine.ToCome == null, mine.TrackingNumber));

            // Pressed by mistake: put back it is all here again, and its tracking is still there for when it goes
            var back = await Move(ShopOrderStatuses.Preparing);
            Assert.Equal((0, "94001000", true), (back.Parcels.Count, back.TrackingNumber, back.CanCancel));
            Assert.Equal(2, await Promised());
            Assert.Equal("94001000", Assert.Single((await Move(ShopOrderStatuses.Ready)).Parcels).TrackingNumber);
            // Told once
            Assert.Single(sent);
            Assert.Equal(ShopOrderStatuses.Completed, (await Move(ShopOrderStatuses.Completed)).Summary.Status);
            Assert.Single((await Detail(1001)).Parcels);
        }

        [Fact]
        public async Task A_parcel_marked_by_mistake_is_undone_within_the_hour_and_not_after()
        {
            await ShippedOrder();
            var one = await Parcel("parcel-request-00001", 1, 0);
            var both = await Parcel("parcel-request-00002", 1, 1);
            Assert.Equal((ShopOrderStatuses.Ready, 2), (both.Summary.Status, both.Parcels.Count));
            // With several there is no one step back
            Assert.Equal([ShopOrderStatuses.Completed], both.MoveTo);
            Assert.Equal(ShopParcels.SeveralParcels, (await Assert.ThrowsAsync<ConflictException>(() => Move(ShopOrderStatuses.Preparing))).Message);

            var undone = await UndoParcel(one.Parcels[0].Id!.Value);
            Assert.Equal((ShopOrderStatuses.Preparing, 2, 1), (undone.Summary.Status, undone.Parcels[0].Number, undone.Parcels.Count));
            Assert.Equal(1, await Promised());
            // Undone twice is undone once
            Assert.Single((await UndoParcel(one.Parcels[0].Id!.Value)).Parcels);

            clock.Now = clock.Now.AddMinutes(61);
            Assert.False((await new GetShopOrderDetailQueryHandler(host.OtherContext(), clock).Handle(new(await OrderId()), default)).Parcels[0].CanUndo);
            Assert.Equal(ShopParcels.TooLate, (await Assert.ThrowsAsync<ConflictException>(() => UndoParcel(undone.Parcels[0].Id!.Value))).Message);
            Assert.Equal(3, (await Parcel("parcel-request-00003", 1, 0)).Parcels[^1].Number);
        }

        [Fact]
        public async Task Refunding_part_of_an_order_gives_up_what_hasnt_been_sent_first()
        {
            await ShippedOrder();
            var sentOne = await Parcel("parcel-request-00001", 1, 1);
            var bouquets = sentOne.Lines[0].Id;

            await Refund(lines: [new(bouquets, 1)], restock: true);

            var after = await Detail(1001);
            Assert.Equal((1, 0, false), (after.Lines[0].SentQuantity, after.Lines[0].ToSend, after.Summary.PartlySent));
            Assert.Equal((0, 2), (await Promised(), (await OnShelf()).Available!.Value));
            // Nothing is left to send, so finishing it makes no empty parcel
            Assert.Single((await Move(ShopOrderStatuses.Ready)).Parcels);
        }

        [Fact]
        public async Task An_order_that_is_collected_has_no_parcels_and_its_things_leave_when_it_is_finished()
        {
            await PaidOrder();
            Assert.Equal(ShopParcels.ShippedOnly, (await Assert.ThrowsAsync<ConflictException>(() => Parcel("parcel-request-00001", 1, 1))).Message);
            await Move(ShopOrderStatuses.Ready);
            Assert.Equal(2, await Promised());

            var done = await Move(ShopOrderStatuses.Completed);
            Assert.Equal((0, 2), (done.Parcels.Count, done.Lines[0].SentQuantity));
            Assert.Equal(0, await Promised());

            Assert.Equal(0, (await Move(ShopOrderStatuses.Ready)).Lines[0].SentQuantity);
            Assert.Equal(2, await Promised());
        }

        [Fact]
        public async Task An_order_sent_before_there_were_parcels_reads_as_one()
        {
            var token = await ShippedOrder();
            var order = await host.Context.ShopOrders.Include(o => o.Lines).SingleAsync();
            (order.Status, order.TrackingCarrier, order.TrackingNumber, order.ReadyAt) = (ShopOrderStatuses.Ready, "dhl", "1234567", clock.Now);
            order.Lines.ToList().ForEach(l => l.SentQuantity = l.Quantity);
            await host.Context.SaveChangesAsync();

            var parcel = Assert.Single((await Detail(1001)).Parcels);
            Assert.Equal((true, "dhl", 2, false), (parcel.Id == null, parcel.Carrier, parcel.Lines.Count, parcel.CanUndo));
            var said = await Mine(token);
            Assert.Equal(("DHL", true), (said.TrackingCarrier, said.Parcels == null));
            Assert.Equal(2, (await Move(ShopOrderStatuses.Preparing)).Lines[0].ToSend);
        }

        [Fact]
        public void What_a_parcel_is_asked_for_with_is_checked()
        {
            var rules = new SendShopParcelCommandValidator();
            var line = new ShopRefundLine(Guid.NewGuid(), 1);
            Assert.True(rules.Validate(new SendShopParcelCommand(Guid.NewGuid(), "parcel-request-00001", [line])).IsValid);
            Assert.False(rules.Validate(new SendShopParcelCommand(Guid.NewGuid(), null, [line])).IsValid);
            Assert.False(rules.Validate(new SendShopParcelCommand(Guid.NewGuid(), "parcel-request-00001", [])).IsValid);
            Assert.False(rules.Validate(new SendShopParcelCommand(Guid.NewGuid(), "parcel-request-00001", [line, line])).IsValid);
            Assert.False(rules.Validate(new SendShopParcelCommand(Guid.NewGuid(), "parcel-request-00001", [line with { Quantity = -1 }, new(Guid.NewGuid(), 1)])).IsValid);
            Assert.False(rules.Validate(new SendShopParcelCommand(Guid.NewGuid(), "parcel-request-00001", [line], "pigeon", "1234567")).IsValid);
            Assert.False(rules.Validate(new SendShopParcelCommand(Guid.NewGuid(), "parcel-request-00001", [line], null, "1234567")).IsValid);
        }
    }
}
