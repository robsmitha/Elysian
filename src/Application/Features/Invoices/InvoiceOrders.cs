using Elysian.Application.Exceptions;
using Elysian.Application.Features.Booking;
using Elysian.Application.Features.Shop;
using Elysian.Application.Features.Studio;
using Elysian.Application.Features.Testimonials;
using Elysian.Application.Interfaces;
using Elysian.Domain.Constants;
using Elysian.Domain.Data;
using Elysian.Domain.Security;
using Elysian.Infrastructure.Context;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Elysian.Application.Features.Invoices
{
    /// <summary>The order an invoice put on the desk, as the invoice's own page shows it</summary>
    public sealed record InvoiceOrderModel(Guid Id, int Number, string Status);

    /// <summary>What becomes of a started order when the invoice it is from is withdrawn</summary>
    public static class WithdrawnOrders
    {
        public const string Keep = "keep";
        public const string Cancel = "cancel";
    }

    /// <summary>
    /// Puts a shop's invoice on its order desk, so the people making it see it under its day. One invoice has
    /// one order at most, which the database holds to, however many things tell of a payment at once.
    ///
    /// The order is an ordinary one but for its money, which stays the invoice's: nothing is ever paid or
    /// refunded on the order itself. It takes nothing off the shelf and no place in a time.
    /// </summary>
    public class InvoiceOrders(ElysianContext context, ShopHolds holds, TimeProvider timeProvider, ILogger<InvoiceOrders> logger)
    {
        /// <summary>Whether an invoice has all an order needs: it is a shop's, is out, and is for a day at a location</summary>
        public static bool CanBeOrdered(Invoice invoice) => invoice.IsShops() && invoice.Status is (InvoiceStatuses.Sent or InvoiceStatuses.Paid)
            && invoice is { Method: not null, ReadyFrom: not null, ReadyTo: not null, BusinessLocationId: not null };

        /// <summary>
        /// After a payment: the invoice goes on the desk if it is for a day and isn't there already. One the
        /// shop took off the desk stays off. The payment is already recorded, so nothing here throws; what
        /// couldn't be done now is done when the site's payments are next settled.
        /// </summary>
        public async Task AfterPaymentAsync(Invoice invoice, CancellationToken cancellationToken)
        {
            try
            {
                if (CanBeOrdered(invoice) && await ShopInvoices.HasOrderingAsync(context, cancellationToken)
                    && !await context.ShopOrders.AnyAsync(o => o.InvoiceId == invoice.InvoiceId, cancellationToken))
                {
                    await MakeAsync(invoice, ShopActors.System, null, cancellationToken);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                logger.LogError(ex, "Invoice {Number} was paid and couldn't be put on the order desk", invoice.Number);
            }
        }

        /// <summary>Paid invoices whose order was never made, because something failed in the moment after the payment</summary>
        public async Task CatchUpAsync(CancellationToken cancellationToken)
        {
            var now = timeProvider.GetUtcNow();
            var missed = await context.Invoices
                .Where(i => (i.Status == InvoiceStatuses.Sent || i.Status == InvoiceStatuses.Paid) && i.TaxRate != null && i.ReadyTo > now
                    && context.InvoicePayments.Any(p => p.InvoiceId == i.InvoiceId && p.PaidAt != null)
                    && !context.ShopOrders.Any(o => o.InvoiceId == i.InvoiceId))
                .OrderBy(i => i.ReadyFrom).Take(50).ToListAsync(cancellationToken);
            foreach (var invoice in missed)
            {
                await AfterPaymentAsync(invoice, cancellationToken);
            }
        }

        /// <summary>By the shop's hand: makes the order, or puts back the one that was taken off</summary>
        public async Task PutAsync(Invoice invoice, string? byName, CancellationToken cancellationToken)
        {
            var order = await context.ShopOrders.Include(o => o.Lines).FirstOrDefaultAsync(o => o.InvoiceId == invoice.InvoiceId, cancellationToken);
            if (order == null)
            {
                await MakeAsync(invoice, ShopActors.Shop, byName, cancellationToken);
                return;
            }
            if (order.Status != ShopOrderStatuses.Cancelled)
            {
                return;
            }
            (order.Status, order.CancelledAt, order.CancelReason, order.CancelledBy) = (ShopOrderStatuses.New, null, null, null);
            (order.ReadyAt, order.CompletedAt) = (null, null);
            Note(order, ShopOrderEventKinds.Status, "Put back on the order desk.", ShopActors.Shop, byName);
            if (!await holds.SaveAsync(cancellationToken))
            {
                throw new ConflictException(ShopOrders.ChangedMeanwhile);
            }
        }

        /// <summary>
        /// What a withdrawn invoice does to its order. One nobody has started is called off with it; a started
        /// one only when the shop says so. Changed here and saved by the caller, with the invoice.
        /// </summary>
        /// <param name="started">One of <see cref="WithdrawnOrders"/>, or null when the shop hasn't been asked</param>
        public async Task WithdrawAsync(Invoice invoice, string? started, string? byName, CancellationToken cancellationToken)
        {
            var order = await context.ShopOrders.FirstOrDefaultAsync(o => o.InvoiceId == invoice.InvoiceId, cancellationToken);
            if (order == null || !ShopOrderStatuses.Open.Contains(order.Status))
            {
                return;
            }
            if (order.Status != ShopOrderStatuses.New && started == null)
            {
                throw new ConflictException($"Order #{order.Number}, which is this invoice's, has been started. Say whether to cancel it too.");
            }
            if (order.Status != ShopOrderStatuses.New && started != WithdrawnOrders.Cancel)
            {
                Note(order, ShopOrderEventKinds.Note, $"{NameOf(invoice)} was withdrawn. This order was kept.", ShopActors.Shop, byName);
                return;
            }
            (order.Status, order.CancelledAt, order.CancelledBy) = (ShopOrderStatuses.Cancelled, timeProvider.GetUtcNow(), ShopActors.Shop);
            Note(order, ShopOrderEventKinds.Status, $"Cancelled: {NameOf(invoice, start: false)} was withdrawn.", ShopActors.Shop, byName);
        }

        public static string NameOf(Invoice invoice, bool start = true) =>
            invoice.IsTest ? $"{(start ? "Test" : "test")} invoice {invoice.Number}" : $"{(start ? "Invoice" : "invoice")} {invoice.Number}";

        private async Task MakeAsync(Invoice invoice, string by, string? byName, CancellationToken cancellationToken)
        {
            var phone = await context.StudioContacts.AsNoTracking().Where(c => c.ContactId == invoice.ContactId).Select(c => c.Phone).FirstOrDefaultAsync(cancellationToken);
            var now = timeProvider.GetUtcNow();
            var sums = invoice.SumsOf();
            var lines = Invoices.LinesOf(invoice).ToList();
            var off = ShopQuoteCalculator.Spread([.. lines.Select(l => new ShopPricedLine(l.UnitAmount, l.Quantity, l.Taxed != false))],
                sums.Discount > 0 ? new ShopDiscountTerms(ShopDiscountKinds.Amount, sums.Discount) : null);
            var order = new ShopOrder
            {
                ShopOrderId = Guid.NewGuid(), InvoiceId = invoice.InvoiceId, BusinessLocationId = invoice.BusinessLocationId!.Value, LocationName = invoice.LocationName ?? string.Empty,
                TimeZone = invoice.TimeZone ?? "UTC", Method = invoice.Method!, WindowStart = invoice.ReadyFrom, WindowEnd = invoice.ReadyTo,
                // The shop wrote it itself, so there is nothing for it to accept
                Status = ShopOrderStatuses.New, AcceptedAt = now,
                CustomerName = invoice.ClientName ?? string.Empty, CustomerEmail = invoice.ClientEmail ?? string.Empty, CustomerPhone = phone,
                AddressLine1 = invoice.AddressLine1, AddressLine2 = invoice.AddressLine2, City = invoice.City, Region = invoice.Region, PostalCode = invoice.PostalCode,
                Country = invoice.AddressLine1 == null ? null : "US",
                // What it comes to, so the slip that goes with it reads right. What was paid stays on the invoice.
                SubtotalCents = sums.Subtotal, DiscountCents = sums.Discount, FeeCents = sums.Delivery, TaxCents = sums.Tax, TaxRate = invoice.TaxRate ?? 0,
                FeeTaxed = invoice.DeliveryTaxed, TotalCents = sums.Total, IsTest = invoice.IsTest,
                Lines = [.. lines.Select((l, i) => new ShopOrderLine
                {
                    // Written by hand, so nothing in the catalogue: no item, no stock, and nothing to put back
                    ShopOrderLineId = Guid.NewGuid(), Name = l.Description, UnitCents = l.UnitAmount, Quantity = l.Quantity, TotalCents = l.UnitAmount * l.Quantity,
                    DiscountCents = off[i], Taxable = l.Taxed != false, StockHeld = false, SortOrder = i,
                })],
            };
            await holds.TakeNumberAsync(order, [new ShopOrderEvent
            {
                ShopOrderEventId = Guid.NewGuid(), ShopOrderId = order.ShopOrderId, At = now, Kind = ShopOrderEventKinds.Made, Detail = $"From {NameOf(invoice, start: false)}.", By = by, ByName = byName,
            }], cancellationToken);
        }

        private void Note(ShopOrder order, string kind, string detail, string by, string? byName) => context.ShopOrderEvents.Add(new ShopOrderEvent
        {
            ShopOrderEventId = Guid.NewGuid(), ShopOrderId = order.ShopOrderId, At = timeProvider.GetUtcNow(), Kind = kind, Detail = detail, By = by, ByName = byName,
        });
    }

    /// <summary>Puts an invoice on the order desk before anything is paid, for a customer who pays afterwards; or back on it when its order was cancelled</summary>
    [Authorize(Policy = PolicyNames.ClientWrite)]
    public record PutInvoiceOnDeskCommand(Guid InvoiceId) : IRequest<InvoiceModel>;

    public class PutInvoiceOnDeskCommandHandler(ElysianContext context, InvoiceOrders orders, IClaimsPrincipalAccessor? user = null, InvoicePayments? online = null)
        : IRequestHandler<PutInvoiceOnDeskCommand, InvoiceModel>
    {
        public const string NoDay = "Only an invoice that has been sent, and is for a day, goes on the order desk.";
        public const string NoOrdering = "Your plan has no order desk. It comes with online ordering.";

        public async Task<InvoiceModel> Handle(PutInvoiceOnDeskCommand request, CancellationToken cancellationToken)
        {
            var invoice = await context.InvoiceAsync(request.InvoiceId, cancellationToken);
            if (!InvoiceOrders.CanBeOrdered(invoice))
            {
                throw new ConflictException(NoDay);
            }
            if (!await ShopInvoices.HasOrderingAsync(context, cancellationToken))
            {
                throw new ConflictException(NoOrdering);
            }
            await orders.PutAsync(invoice, SiteTestimonials.CleanLine(user?.UserName), cancellationToken);
            return await context.ToInvoiceModelAsync(invoice, cancellationToken).WithOnlineAsync(online, cancellationToken);
        }
    }
}
