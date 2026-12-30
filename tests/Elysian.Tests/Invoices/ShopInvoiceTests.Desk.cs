using Elysian.Application.Exceptions;
using Elysian.Application.Features.Booking;
using Elysian.Application.Features.Invoices;
using Elysian.Application.Features.Payments;
using Elysian.Application.Features.Shop;
using Elysian.Application.Features.Studio.Queries;
using Elysian.Application.Interfaces;
using Elysian.Domain.Constants;
using Elysian.Domain.Data;
using Elysian.Infrastructure.Context;
using Elysian.Infrastructure.Services;
using Elysian.Infrastructure.Settings;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace Elysian.Tests.Invoices
{
    /// <summary>
    /// A shop's invoice on its order desk: one order at most, whose money is never its own, and what each
    /// end does when the other is called off.
    /// </summary>
    public sealed partial class ShopInvoiceTests
    {
        private static readonly ShopInvoiceWhen May = new("pickup", "2027-05-01", "14:00", "15:00");

        [Fact]
        public async Task The_first_payment_puts_it_on_the_desk_once_with_what_is_still_owed_and_no_money_of_its_own()
        {
            var out_ = await Out(new(8.875m, 1000, 0, false, downtown, May), 3000, 6639);
            Assert.Equal((true, null), (out_.Shop!.CanPutOnDesk, out_.Shop.Order));
            Assert.Empty(await Desk());
            var token = Token(sent[0]);
            sent.Clear();
            await PayByCard(token, 1);

            var row = Assert.Single(await Desk());
            Assert.Equal((1001, ShopOrderStatuses.New, ShopMethods.Pickup, "Downtown", "Ana Lima", 9639L, false, false, (DateTimeOffset?)null),
                (row.Number, row.Status, row.Method, row.LocationName, row.CustomerName, row.TotalCents, row.NeedsAccepting, row.NeedsALook, row.PaidAt));
            Assert.Equal("Saturday, May 1, 2:00 PM to 3:00 PM", row.When);
            Assert.Equal(new ShopOrderInvoice(out_.InvoiceId, 1, false, 6639, false), row.Invoice);
            // The receipt and the owner's own email have said it: nothing says "order received"
            Assert.Equal(["Receipt for invoice 1 from Petal Bakery", "Ana Lima paid $30.00 on invoice 1"], sent.Select(e => e.Subject));

            var order = await One(row.Id);
            Assert.Equal([("Cake", 1, 8000L, true), ("Candles", 2, 2000L, false)], order.Lines.Select(l => (l.Name, l.Quantity, l.TotalCents, l.Taxable)));
            Assert.Equal((10000L, 1000L, 639L, 0L, 0L), (order.SubtotalCents, order.DiscountCents, order.TaxCents, order.PaidCents, order.RefundableCents));
            Assert.Equal("From invoice 1.", Assert.Single(order.Events).Detail);
            Assert.Empty(await site.ShopStockMoves.ToListAsync());
            Assert.Empty(await site.ShopSlots.ToListAsync());

            // The balance is paid: the same order, with nothing owed
            await PayByCard(token, 2);
            Assert.Equal((row.Id, 0L), ((await Desk()).Single().Id, (await Desk()).Single().Invoice!.OwedCents));
            var shown = (await new GetInvoiceQueryHandler(site).Handle(new GetInvoiceQuery(out_.InvoiceId), default)).Shop!;
            Assert.Equal((new InvoiceOrderModel(row.Id, 1001, "new"), false), (shown.Order, shown.CanPutOnDesk));
        }

        [Fact]
        public async Task A_payment_recorded_by_hand_puts_it_there_too_and_one_for_no_day_or_no_desk_stays_off()
        {
            var forNoDay = await Out(new());
            await Record(forNoDay);
            Assert.Empty(await Desk());
            Assert.Equal(PutInvoiceOnDeskCommandHandler.NoDay, (await Assert.ThrowsAsync<ConflictException>(() => Put(forNoDay.InvoiceId))).Message);

            var forADay = await Out(new(0, 0, 0, false, downtown, May));
            await Record(forADay);
            Assert.Equal(2, Assert.Single(await Desk()).Invoice!.Number);

            // Taken back and recorded again: still the one order
            await new RecordInvoicePaymentCommandHandler(site, Clock(), null, Online(site)).Handle(new RecordInvoicePaymentCommand(forADay.InvoiceId, forADay.Payments[0].PaymentId, false, null, null), default);
            Assert.Equal(10000, Assert.Single(await Desk()).Invoice!.OwedCents);
            await Record(forADay);
            Assert.Single(await Desk());

            // A plan with no Ordering has no desk to put it on
            site.TenantModules.RemoveRange(await site.TenantModules.ToListAsync());
            await site.SaveChangesAsync();
            var website = await Out(new(0, 0, 0, false, downtown, May));
            await Record(website);
            Assert.Single(await Desk());
            Assert.False(website.Shop!.CanPutOnDesk);
            Assert.Equal(PutInvoiceOnDeskCommandHandler.NoOrdering, (await Assert.ThrowsAsync<ConflictException>(() => Put(website.InvoiceId))).Message);
        }

        [Fact]
        public async Task The_shop_puts_one_on_the_desk_before_it_is_paid_takes_it_off_and_puts_it_back()
        {
            var out_ = await Out(new(0, 0, 1500, false, downtown, new("delivery", "2027-05-01", "14:00", "15:00", "12 Mill Street", null, "Albany", "NY", "12207")));
            var put = await Put(out_.InvoiceId);
            Assert.Equal(1001, (await Put(out_.InvoiceId)).Shop!.Order!.Number);
            var order = await One(put.Shop!.Order!.Id);
            Assert.Equal(("12 Mill Street, Albany, NY 12207", 1500L, 11500L), (order.Address, order.FeeCents, order.Summary.Invoice!.OwedCents));
            sent.Clear();

            // Cancelling the order leaves the invoice, and tells nobody of money going back that isn't
            var cancelled = await new CancelShopOrderByShopCommandHandler(site, Actions(), host.ClaimsPrincipalAccessor).Handle(new CancelShopOrderByShopCommand(order.Summary.Id, "Wrong day"), default);
            Assert.Equal((ShopOrderStatuses.Cancelled, false), (cancelled.Summary.Status, cancelled.Summary.NeedsALook));
            Assert.Empty(sent);
            Assert.Equal(InvoiceStatuses.Sent, (await site.Invoices.AsNoTracking().SingleAsync()).Status);
            Assert.Empty(await Desk());
            Assert.Single(await Desk(ShopOrderViews.Done));

            // A payment doesn't bring back what the shop took off; the shop does
            await Record(out_);
            Assert.Empty(await Desk());
            var back = await Put(out_.InvoiceId);
            Assert.Equal(new InvoiceOrderModel(order.Summary.Id, 1001, "new"), back.Shop!.Order);
            Assert.Null((await One(order.Summary.Id)).CancelReason);
        }

        [Fact]
        public async Task Its_money_is_refunded_and_its_receipt_sent_from_the_invoice_and_its_customer_cant_cancel_it_themselves()
        {
            var out_ = await Out(new(0, 0, 0, false, downtown, May));
            await PayByCard(Token(sent[0]), 1);
            var id = (await Desk()).Single().Id;

            Assert.Equal(ShopOrders.MoneyOnInvoice, (await Assert.ThrowsAsync<ConflictException>(() => new RefundShopOrderCommandHandler(site, Shop(), host.ClaimsPrincipalAccessor)
                .Handle(new RefundShopOrderCommand(id, null, null, false, null, "press-0001-0001-0001"), default))).Message);
            Assert.Equal(ShopOrders.MoneyOnInvoice, (await Assert.ThrowsAsync<ConflictException>(() => new ResendShopOrderEmailCommandHandler(site, Shop(), host.ClaimsPrincipalAccessor, Clock())
                .Handle(new ResendShopOrderEmailCommand(id), default))).Message);
            Assert.Empty(gateway.Refunds);

            // Ready is told as any order's is, and its link shows it with no way to call it off
            sent.Clear();
            await Actions().MoveAsync(await site.ShopOrderAsync(id, default), ShopOrderStatuses.Ready, null, default);
            var ready = Assert.Single(sent);
            Assert.Equal("Your order #1001 is ready to collect", ready.Subject);
            var token = ready.TextBody![(ready.TextBody.IndexOf("#o=", StringComparison.Ordinal) + 3)..][..43];
            var order = await site.ShopOrderByTokenAsync(token, default);
            Assert.False((await site.ToCustomerModelAsync(order, null, default, Clock())).CanCancel);
            await Actions().MoveAsync(order, ShopOrderStatuses.Preparing, null, default);
            await Actions().MoveAsync(order, ShopOrderStatuses.New, null, default);
            Assert.False((await site.ToCustomerModelAsync(order, null, default, Clock())).CanCancel);
            Assert.Equal(ShopOrders.FromInvoice, (await Assert.ThrowsAsync<ConflictException>(() => new CancelShopOrderCommandHandler(site, Shop(), Actions())
                .Handle(new CancelShopOrderCommand(token), default))).Message);
        }

        [Fact]
        public async Task Withdrawing_it_calls_off_an_order_nobody_started_and_asks_about_one_that_was()
        {
            var first = await Out(new(0, 0, 0, false, downtown, May));
            await Put(first.InvoiceId);
            await Withdraw(first.InvoiceId);
            Assert.Empty(await Desk());
            Assert.Equal("Cancelled: invoice 1 was withdrawn.", (await One((await Desk(ShopOrderViews.Done)).Single().Id)).Events[^1].Detail);
            // Kept with the order it put on the desk
            Assert.Equal(DeleteInvoiceCommandHandler.HasOrder, (await Assert.ThrowsAsync<ConflictException>(() => new DeleteInvoiceCommandHandler(site).Handle(new DeleteInvoiceCommand(first.InvoiceId), default))).Message);

            var second = await Out(new(0, 0, 0, false, downtown, May));
            var id = (await Put(second.InvoiceId)).Shop!.Order!.Id;
            await Actions().MoveAsync(await site.ShopOrderAsync(id, default), ShopOrderStatuses.Preparing, null, default);
            var asked = await Assert.ThrowsAsync<ConflictException>(() => Withdraw(second.InvoiceId));
            Assert.Contains("Order #1002", asked.Message);
            Assert.Equal(InvoiceStatuses.Sent, (await site.Invoices.AsNoTracking().SingleAsync(i => i.InvoiceId == second.InvoiceId)).Status);

            await Withdraw(second.InvoiceId, WithdrawnOrders.Keep);
            var kept = Assert.Single(await Desk());
            Assert.Equal((ShopOrderStatuses.Preparing, new ShopOrderInvoice(second.InvoiceId, 2, false, 0, true)), (kept.Status, kept.Invoice));

            var third = await Out(new(0, 0, 0, false, downtown, May));
            await Actions().MoveAsync(await site.ShopOrderAsync((await Put(third.InvoiceId)).Shop!.Order!.Id, default), ShopOrderStatuses.Preparing, null, default);
            await Withdraw(third.InvoiceId, WithdrawnOrders.Cancel);
            Assert.Equal(id, Assert.Single(await Desk()).Id);
        }

        [Fact]
        public async Task An_order_a_failure_kept_off_the_desk_is_put_there_when_payments_are_next_settled()
        {
            var out_ = await Out(new(0, 0, 0, false, downtown, May));
            var payment = await site.InvoicePayments.SingleAsync();
            (payment.PaidAt, payment.Method) = (now, InvoicePaymentMethods.Cash);
            (await site.Invoices.SingleAsync()).Status = InvoiceStatuses.Paid;
            await site.SaveChangesAsync();
            Assert.Empty(await Desk());

            for (var i = 0; i < 2; i++)
            {
                await new SettleInvoicePaymentsCommandHandler(site, Online(site), gateway, NullLogger<SettleInvoicePaymentsCommandHandler>.Instance).Handle(new SettleInvoicePaymentsCommand(), default);
            }
            Assert.Equal(out_.InvoiceId, Assert.Single(await Desk()).Invoice!.Id);
        }

        [Fact]
        public async Task A_test_invoices_order_is_a_test_and_goes_with_it()
        {
            var real = await Out(new(0, 0, 0, false, downtown, May));
            await Put(real.InvoiceId);
            var test = await Out(new(0, 0, 0, false, downtown, May));
            (await site.Invoices.SingleAsync(i => i.InvoiceId == test.InvoiceId)).IsTest = true;
            await site.SaveChangesAsync();
            await Put(test.InvoiceId);
            Assert.Equal([false, true], (await Desk()).OrderBy(o => o.Number).Select(o => o.Test));

            Assert.Equal(1, await new TestCleanup(site, Connections(site), NullLogger<TestCleanup>.Instance).RemoveInvoicesAsync(default));
            Assert.Equal(real.InvoiceId, Assert.Single(await Desk()).Invoice!.Id);
            Assert.Equal(2, await site.ShopOrderLines.CountAsync());
        }

        [Fact]
        public async Task It_is_in_the_customers_history_as_any_order_is()
        {
            var out_ = await Out(new(0, 0, 0, false, downtown, May));
            await Put(out_.InvoiceId);
            var contact = await new GetStudioContactQueryHandler(site).Handle(new GetStudioContactQuery(customer.ContactId), default);
            Assert.Contains(contact.History, h => h.Kind == "order" && h.Title == "Order #1001");
        }

        // ---- Plumbing

        private InvoiceOrders Orders(ElysianContext context) => new(context, new ShopHolds(context, Clock()), Clock(), NullLogger<InvoiceOrders>.Instance);

        private ShopPayments Shop() => new(site, gateway, Connections(site),
            new BookingMailer(site, Emails(), new FixedTenantSettings<BookingSettings>(new BookingSettings()), Resend(), NullLogger<BookingMailer>.Instance),
            new ShopHolds(site, Clock()), Clock(), NullLogger<ShopPayments>.Instance);

        private ShopOrderActions Actions() => new(site, Shop(), new ShopHolds(site, Clock()), Clock());

        private async Task<IReadOnlyList<ShopOrderSummaryModel>> Desk(string view = ShopOrderViews.Open) =>
            (await new GetShopOrdersQueryHandler(site, Clock()).Handle(new GetShopOrdersQuery(view), default)).Orders;

        private Task<ShopOrderModel> One(Guid id) => new GetShopOrderDetailQueryHandler(site).Handle(new GetShopOrderDetailQuery(id), default);

        private Task<InvoiceModel> Put(Guid id) => new PutInvoiceOnDeskCommandHandler(site, Orders(site)).Handle(new PutInvoiceOnDeskCommand(id), default);

        private Task<InvoiceModel> Withdraw(Guid id, string? order = null) =>
            new VoidInvoiceCommandHandler(site, Clock(), null, Online(site), Orders(site)).Handle(new VoidInvoiceCommand(id, order), default);

        private Task<InvoiceModel> Record(InvoiceModel invoice) => new RecordInvoicePaymentCommandHandler(site, Clock(), null, Online(site)).Handle(
            new RecordInvoicePaymentCommand(invoice.InvoiceId, invoice.Payments[0].PaymentId, true, InvoicePaymentMethods.Cash, null), default);

        private async Task PayByCard(string token, int number)
        {
            await Pay(token);
            gateway.CheckoutStates[$"cs_test_{number}"] = CheckoutStatus.Paid;
            await Open(token);
        }
    }
}
