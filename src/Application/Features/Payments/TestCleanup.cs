using Elysian.Application.Features.Shop;
using Elysian.Application.Features.Platform;
using Elysian.Application.Interfaces;
using Elysian.Domain.Constants;
using Elysian.Domain.Data;
using Elysian.Domain.Platforms;
using Elysian.Domain.Security;
using Elysian.Infrastructure.Context;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Elysian.Application.Features.Payments
{
    /// <summary>How many of each were removed</summary>
    public sealed record RemovedTestsModel(int Bookings, int Stays, int Invoices, int Orders = 0)
    {
        public int Total => Bookings + Stays + Invoices + Orders;
    }

    /// <summary>
    /// Removes what was made through a site's test link: test bookings, test stays and test invoices, with
    /// everything that hangs off them. Only ever rows marked as tests; nothing real is looked at. A page at
    /// Stripe that could still be paid is closed first, in the sandbox, and a page that can't be closed is
    /// left to run out by itself there: it can take no real money either way.
    /// </summary>
    /// <param name="calendarService">Left out on a host with no calendar: there is then no event to take off it</param>
    public class TestCleanup(ElysianContext context, PaymentConnections connections, ILogger<TestCleanup> logger, IGoogleCalendarService? calendarService = null)
    {
        public async Task<int> RemoveSessionsAsync(CancellationToken cancellationToken)
        {
            var bookings = await context.SessionBookings.Where(b => b.IsTest).ToListAsync(cancellationToken);
            if (bookings.Count == 0)
            {
                return 0;
            }

            var ids = bookings.Select(b => b.SessionBookingId).ToList();
            var payments = await context.BookingPayments.Where(p => ids.Contains(p.SessionBookingId)).ToListAsync(cancellationToken);
            var practice = connections.PracticeAccount()?.StripeAccountId;
            foreach (var payment in payments.Where(p => p.IsTest && p.Status == BookingPaymentStatuses.Pending))
            {
                await CloseAsync(practice, payment.CheckoutSessionId, cancellationToken);
            }

            foreach (var booking in bookings.Where(b => !SessionBookingStatuses.Ended.Contains(b.Status)))
            {
                try
                {
                    if (calendarService != null)
                    {
                        await calendarService.DeleteEventAsync(booking.CalendarEventId, cancellationToken);
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
                {
                    // Its title says TEST, so it can be taken off by hand; the record still goes
                    logger.LogWarning(ex, "A test booking's calendar event couldn't be removed");
                }
            }

            context.BookingPayments.RemoveRange(payments);
            context.SessionBookings.RemoveRange(bookings);
            await context.SaveChangesAsync(cancellationToken);
            return bookings.Count;
        }

        public async Task<int> RemoveStaysAsync(CancellationToken cancellationToken)
        {
            var stays = await context.StayBookings.Where(b => b.IsTest).ToListAsync(cancellationToken);
            if (stays.Count == 0)
            {
                return 0;
            }

            var ids = stays.Select(b => b.StayBookingId).ToList();
            var payments = await context.StayPayments.Where(p => ids.Contains(p.StayBookingId)).ToListAsync(cancellationToken);
            foreach (var payment in payments.Where(p => p.IsTest && p.Status == StayPaymentStatuses.Open))
            {
                await CloseAsync(payment.StripeAccountId, payment.CheckoutSessionId, cancellationToken);
            }

            // Their agreements, which nobody agreed to, with their signatures and links
            var agreements = await context.Contracts.Where(c => c.IsTest && c.StayBookingId != null && ids.Contains(c.StayBookingId.Value)).ToListAsync(cancellationToken);
            var agreementIds = agreements.Select(c => c.ContractId).ToList();
            context.ContractSignatures.RemoveRange(await context.ContractSignatures.Where(s => agreementIds.Contains(s.ContractId)).ToListAsync(cancellationToken));
            context.ClientLinks.RemoveRange(await context.ClientLinks.Where(l => l.Kind == ClientLinkKinds.Contract && agreementIds.Contains(l.RefId)).ToListAsync(cancellationToken));
            context.Contracts.RemoveRange(agreements);

            // Their nights open again for real guests
            context.StayNights.RemoveRange(await context.StayNights.Where(n => n.StayBookingId != null && ids.Contains(n.StayBookingId.Value)).ToListAsync(cancellationToken));
            context.StayChanges.RemoveRange(await context.StayChanges.Where(c => ids.Contains(c.StayBookingId)).ToListAsync(cancellationToken));
            context.StayCharges.RemoveRange(await context.StayCharges.Where(c => ids.Contains(c.StayBookingId)).ToListAsync(cancellationToken));
            context.StayMessages.RemoveRange(await context.StayMessages.Where(m => ids.Contains(m.StayBookingId)).ToListAsync(cancellationToken));
            context.StayReviews.RemoveRange(await context.StayReviews.Where(r => r.StayBookingId != null && ids.Contains(r.StayBookingId.Value)).ToListAsync(cancellationToken));
            context.StayRefunds.RemoveRange(await context.StayRefunds.Where(r => ids.Contains(r.StayBookingId)).ToListAsync(cancellationToken));
            context.StayBookingLinks.RemoveRange(await context.StayBookingLinks.Where(l => ids.Contains(l.StayBookingId)).ToListAsync(cancellationToken));
            context.StayPayments.RemoveRange(payments);
            context.StayBookings.RemoveRange(stays);
            await context.SaveChangesAsync(cancellationToken);
            return stays.Count;
        }

        /// <summary>
        /// A shop's test orders, with their history, payments and refunds. What one still held goes back
        /// first: its things on the shelf, its place in a time, its use of a discount code.
        /// </summary>
        public Task<int> RemoveOrdersAsync(CancellationToken cancellationToken) => RemoveOrdersAsync(null, cancellationToken);

        /// <param name="invoices">Only the ones these invoices put on the desk; null for every test order</param>
        private async Task<int> RemoveOrdersAsync(IReadOnlyList<Guid>? invoices, CancellationToken cancellationToken)
        {
            var orders = await context.ShopOrders.Include(o => o.Lines)
                .Where(o => o.IsTest && (invoices == null || (o.InvoiceId != null && invoices.Contains(o.InvoiceId.Value)))).ToListAsync(cancellationToken);
            if (orders.Count == 0)
            {
                return 0;
            }

            var ids = orders.Select(o => o.ShopOrderId).ToList();
            var payments = await context.ShopPayments.Where(p => ids.Contains(p.ShopOrderId)).ToListAsync(cancellationToken);
            foreach (var payment in payments.Where(p => p.IsTest && p.Status == ShopPaymentStatuses.Open))
            {
                await CloseAsync(payment.StripeAccountId, payment.CheckoutSessionId, cancellationToken);
            }

            foreach (var order in orders)
            {
                foreach (var line in order.Lines.Where(l => l.StockHeld && l.Quantity > l.RefundedQuantity))
                {
                    var stock = await context.ShopStock.FirstOrDefaultAsync(s => s.BusinessLocationId == order.BusinessLocationId && s.ShopVariantId == line.ShopVariantId
                        && s.Available != null, cancellationToken);
                    if (stock != null)
                    {
                        stock.Available += line.Quantity - line.RefundedQuantity;
                    }
                }
                // And what a change to it was holding while the difference was to be paid
                foreach (var change in await context.ShopOrderChanges.AsNoTracking().Where(c => c.ShopOrderId == order.ShopOrderId && c.Status == ShopOrderChangeStatuses.Waiting).ToListAsync(cancellationToken))
                {
                    foreach (var thing in change.Ins().Where(i => i.Held))
                    {
                        if (await context.ShopStock.FirstOrDefaultAsync(s => s.BusinessLocationId == order.BusinessLocationId && s.ShopVariantId == thing.VariantId && s.Available != null,
                                cancellationToken) is { } stock)
                        {
                            stock.Available += thing.Quantity;
                        }
                    }
                }
                if (order.ShopSlotId is { } slotId && await context.ShopSlots.FirstOrDefaultAsync(s => s.ShopSlotId == slotId && s.Taken > 0, cancellationToken) is { } slot)
                {
                    slot.Taken--;
                }
                var offers = order.Held();
                if (offers.Count > 0)
                {
                    (await context.ShopDiscounts.Where(d => offers.Contains(d.ShopDiscountId) && d.Uses > 0).ToListAsync(cancellationToken)).ForEach(d => d.Uses--);
                }
            }

            // A test booking's time is free again
            context.ShopAppointmentSlots.RemoveRange(await context.ShopAppointmentSlots.Where(s => ids.Contains(s.ShopOrderId)).ToListAsync(cancellationToken));
            context.ShopStockMoves.RemoveRange(await context.ShopStockMoves.Where(m => m.ShopOrderId != null && ids.Contains(m.ShopOrderId.Value)).ToListAsync(cancellationToken));
            context.ShopOrderEvents.RemoveRange(await context.ShopOrderEvents.Where(e => ids.Contains(e.ShopOrderId)).ToListAsync(cancellationToken));
            context.ShopOrderLinks.RemoveRange(await context.ShopOrderLinks.Where(l => ids.Contains(l.ShopOrderId)).ToListAsync(cancellationToken));
            // Something damaged that came back was set aside: it was never really there
            foreach (var move in await context.ShopStockMoves.AsNoTracking()
                .Where(m => m.ShopOrderId != null && ids.Contains(m.ShopOrderId.Value) && (m.Bucket == ShopStockBuckets.Aside || m.Reason == ShopStockReasons.BroughtBack)).ToListAsync(cancellationToken))
            {
                if (await context.ShopStock.FirstOrDefaultAsync(s => s.BusinessLocationId == move.BusinessLocationId && s.ShopVariantId == move.ShopVariantId, cancellationToken) is { } stock)
                {
                    if (move.Bucket == ShopStockBuckets.Aside)
                    {
                        stock.SetAside = Math.Max(0, stock.SetAside - move.Quantity);
                    }
                    else if (stock.Available != null)
                    {
                        stock.Available -= move.Quantity;
                    }
                }
            }
            context.ShopOfferUses.RemoveRange(await context.ShopOfferUses.Where(u => ids.Contains(u.ShopOrderId)).ToListAsync(cancellationToken));
            context.ShopReturnCases.RemoveRange(await context.ShopReturnCases.Include(r => r.Lines).Where(r => ids.Contains(r.ShopOrderId)).ToListAsync(cancellationToken));
            context.ShopOrderChanges.RemoveRange(await context.ShopOrderChanges.Where(c => ids.Contains(c.ShopOrderId)).ToListAsync(cancellationToken));
            context.ShopParcels.RemoveRange(await context.ShopParcels.Include(p => p.Lines).Where(p => ids.Contains(p.ShopOrderId)).ToListAsync(cancellationToken));
            context.ShopRefunds.RemoveRange(await context.ShopRefunds.Where(r => ids.Contains(r.ShopOrderId)).ToListAsync(cancellationToken));
            context.ShopDisputes.RemoveRange(await context.ShopDisputes.Where(d => ids.Contains(d.ShopOrderId)).ToListAsync(cancellationToken));
            context.ShopPayments.RemoveRange(payments);
            context.ShopOrderLines.RemoveRange(orders.SelectMany(o => o.Lines));
            context.ShopOrders.RemoveRange(orders);
            await context.SaveChangesAsync(cancellationToken);
            return orders.Count;
        }

        public async Task<int> RemoveInvoicesAsync(CancellationToken cancellationToken)
        {
            var invoices = await context.Invoices.Where(i => i.IsTest).ToListAsync(cancellationToken);
            if (invoices.Count == 0)
            {
                return 0;
            }

            var ids = invoices.Select(i => i.InvoiceId).ToList();
            await RemoveOrdersAsync(ids, cancellationToken);
            var checkouts = await context.InvoiceCheckouts.Where(c => ids.Contains(c.InvoiceId)).ToListAsync(cancellationToken);
            foreach (var checkout in checkouts.Where(c => c.IsTest && c.Status == InvoiceCheckoutStatuses.Open))
            {
                await CloseAsync(checkout.StripeAccountId, checkout.CheckoutSessionId, cancellationToken);
            }

            context.ClientLinks.RemoveRange(await context.ClientLinks.Where(l => l.Kind == ClientLinkKinds.Invoice && ids.Contains(l.RefId)).ToListAsync(cancellationToken));
            context.InvoiceCheckouts.RemoveRange(checkouts);
            context.InvoicePayments.RemoveRange(await context.InvoicePayments.Where(p => ids.Contains(p.InvoiceId)).ToListAsync(cancellationToken));
            context.Invoices.RemoveRange(invoices);
            await context.SaveChangesAsync(cancellationToken);
            return invoices.Count;
        }

        /// <summary>Closes a test payment's page in the sandbox. Never throws: a page that can't be closed takes no real money, and runs out by itself.</summary>
        private async Task CloseAsync(string? accountId, string checkoutId, CancellationToken cancellationToken)
        {
            var sandbox = connections.Gateway(test: true);
            if (accountId == null || !sandbox.IsConfigured)
            {
                return;
            }

            try
            {
                await sandbox.ExpireCheckoutAsync(accountId, checkoutId, cancellationToken);
            }
            catch (PaymentGatewayException ex)
            {
                logger.LogWarning(ex, "A test payment's page couldn't be closed in the sandbox; it runs out by itself");
            }
        }
    }

    /// <summary>
    /// Removes every test booking the site holds: sessions booked through its test link, and on a stays site
    /// the test stays, whose nights open again. Nothing real is touched. Anyone who manages the site's
    /// bookings may: there is nothing in a test to lose.
    /// </summary>
    [Authorize(Policy = PolicyNames.ProductWrite)]
    public record RemoveTestBookingsCommand : IRequest<RemovedTestsModel>;

    public class RemoveTestBookingsCommandHandler(TestCleanup cleanup) : IRequestHandler<RemoveTestBookingsCommand, RemovedTestsModel>
    {
        public async Task<RemovedTestsModel> Handle(RemoveTestBookingsCommand request, CancellationToken cancellationToken) =>
            new(await cleanup.RemoveSessionsAsync(cancellationToken), await cleanup.RemoveStaysAsync(cancellationToken), 0, await cleanup.RemoveOrdersAsync(cancellationToken));
    }

    /// <summary>
    /// The owner asks for payments to be switched on for their visitors. Only the people who run the platform
    /// can do that; this notes the request on the site and tells them. Refused until the site's own Stripe
    /// account can take a payment: there would be nothing to switch on. Asking twice is asking once.
    /// </summary>
    [Authorize(Policy = PolicyNames.MemberWrite)]
    [Elysian.Domain.Platforms.NotInSandbox("Live payments can't be asked for")]
    public record RequestLivePaymentsCommand : IRequest<PaymentConnectionModel>;

    public class RequestLivePaymentsCommandHandler(PaymentConnections connections, PlatformContext platform, ITenantJobQueue queue,
        Microsoft.Extensions.Options.IOptions<Infrastructure.Settings.BillingSettings> billing, TimeProvider timeProvider,
        ILogger<RequestLivePaymentsCommandHandler> logger) : IRequestHandler<RequestLivePaymentsCommand, PaymentConnectionModel>
    {
        public const string NotReady = "Connect your Stripe account and finish setting it up first. Payments can be switched on for your visitors once it can take one.";

        public async Task<PaymentConnectionModel> Handle(RequestLivePaymentsCommand request, CancellationToken cancellationToken)
        {
            connections.EnsureAvailable();

            var account = await connections.FindAccountAsync(cancellationToken);
            if (connections.Live)
            {
                return connections.Model(account);
            }
            if (account is not { DisconnectedAt: null, CanTakePayments: true })
            {
                throw new Exceptions.ConflictException(NotReady);
            }

            var now = timeProvider.GetUtcNow();
            var tenant = await platform.Tenants.FirstOrDefaultAsync(t => t.Id == connections.Tenant.Id, cancellationToken)
                ?? throw new Exceptions.NotFoundException();
            var first = tenant.PaymentsLiveRequestedAt == null;
            tenant.PaymentsLiveRequestedAt ??= now;
            await platform.SaveChangesAsync(cancellationToken);

            // The platform's own site is where its people's email goes. Told once per request; the request
            // itself is on the site either way, and shows under Platform > Sites.
            var home = billing.Value.SignupTenant?.Trim();
            if (first && !string.IsNullOrEmpty(home))
            {
                try
                {
                    await queue.EnqueueAsync(new TenantJobMessage(home, Platform.TenantJobCatalog.PaymentsLiveAsked), cancellationToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
                {
                    logger.LogError(ex, "{Tenant} asked for live payments, and the platform couldn't be told by email", connections.Tenant.Identifier);
                }
            }

            return connections.Model(account) with { LiveRequestedAt = tenant.PaymentsLiveRequestedAt };
        }
    }

    /// <summary>
    /// Runs in a site once its payments have been switched to live (TenantJobCatalog.PaymentsWentLive):
    /// removes everything that was made while testing, so nothing marked "test" is left beside real
    /// bookings, and tells the owner their visitors can now pay. Safe to run twice: the second run finds
    /// nothing to remove and says nothing. Sent by the host's tenant-jobs queue, never from a route.
    /// </summary>
    [RequiresModule(null)]
    public record FinishGoingLiveCommand : IRequest<string>;

    public class FinishGoingLiveCommandHandler(TestCleanup cleanup, PaymentConnections connections, Booking.BookingMailer mailer,
        ILogger<FinishGoingLiveCommandHandler> logger) : IRequestHandler<FinishGoingLiveCommand, string>
    {
        public async Task<string> Handle(FinishGoingLiveCommand request, CancellationToken cancellationToken)
        {
            // Put back in sandbox before this ran: nothing went live after all, and the tests are still the owner's
            if (!connections.Live)
            {
                return "Not live";
            }

            var removed = new RemovedTestsModel(await cleanup.RemoveSessionsAsync(cancellationToken), await cleanup.RemoveStaysAsync(cancellationToken),
                await cleanup.RemoveInvoicesAsync(cancellationToken), await cleanup.RemoveOrdersAsync(cancellationToken));

            var stays = connections.Tenant.Platform == PlatformNames.Stays;
            var shop = connections.Tenant.Platform == PlatformNames.Shop;
            var told = await mailer.TellOwnerAsync(to => WentLive(to, stays, removed.Total, mailer.Settings, shop), cancellationToken);
            if (!told)
            {
                logger.LogWarning("{Tenant} went live for payments and its owner couldn't be told by email", connections.Tenant.Identifier);
            }
            return $"{removed.Bookings} test bookings, {removed.Stays} test stays, {removed.Invoices} test invoices and {removed.Orders} test orders removed";
        }

        /// <param name="shop">A shop's site: its customers pay for orders</param>
        public static OutgoingEmail WentLive(string to, bool stays, int removed, Infrastructure.Settings.BookingSettings settings, bool shop = false)
        {
            var who = shop ? "customers" : stays ? "guests" : "clients";
            var lines = new List<string>
            {
                $"Payments are now live on your site. From now on your {who} can pay by card, and the money goes into your own Stripe account.",
                shop ? "Customers pay for their orders as they place them. Look at Ordering once more, so pickup, delivery and tax are set as you want them."
                : stays
                    ? "Guests pay the way you chose under Booking and payment. Look there once more, so it is set as you want it."
                    : "Clients are asked for the deposit you set under Integrations > Payments. Look there once more, so it is set as you want it.",
            };
            if (removed > 0)
            {
                lines.Add(shop ? "Everything you made while testing has been removed, so only real orders are left."
                    : "Everything you made while testing has been removed, so only real bookings are left.");
            }
            lines.Add("Your test link no longer does anything.");
            var text = string.Join("\n\n", lines);
            return new OutgoingEmail(to, "Payments are live on your site", Billing.SiteOrderEmails.Paragraphs(lines), text,
                From: Booking.BookingEmails.FromAddress(settings));
        }
    }

    /// <summary>
    /// Runs in the platform's own site when an owner asks for live payments (TenantJobCatalog.PaymentsLiveAsked):
    /// emails the platform's people which sites are waiting. It lists every site that is waiting, so a
    /// message that arrives twice says the same thing twice and misses nobody.
    /// </summary>
    [RequiresModule(null)]
    public record TellPlatformLiveAskedCommand : IRequest<string>;

    public class TellPlatformLiveAskedCommandHandler(PlatformContext platform, Microsoft.Extensions.Options.IOptions<Infrastructure.Settings.StripeSettings> stripe,
        IEmailService? emailService = null, ITenantSettings<Infrastructure.Settings.ResendSettings>? resendSettings = null)
        : IRequestHandler<TellPlatformLiveAskedCommand, string>
    {
        public async Task<string> Handle(TellPlatformLiveAskedCommand request, CancellationToken cancellationToken)
        {
            var to = resendSettings?.Value.ToEmailAddress;
            if (emailService == null || string.IsNullOrWhiteSpace(to))
            {
                return "Nowhere to send it";
            }

            var waiting = (await platform.Tenants.AsNoTracking()
                    .Where(t => t.PaymentsLiveRequestedAt != null && t.Status != TenantStatusNames.Deleting)
                    .Select(t => new { t.Identifier, t.Name, t.PaymentsMode })
                    .ToListAsync(cancellationToken))
                .Where(t => !PaymentsModes.IsLive(t.PaymentsMode))
                .OrderBy(t => t.Identifier, StringComparer.Ordinal).ToList();
            if (waiting.Count == 0)
            {
                return "Nobody is waiting";
            }

            var lines = new List<string>
            {
                waiting.Count == 1 ? "A site's owner has asked for payments to be switched on for their visitors:" : "These sites' owners have asked for payments to be switched on for their visitors:",
            };
            lines.AddRange(waiting.Select(t => $"{t.Name ?? t.Identifier} ({t.Identifier})"));
            lines.Add($"Switch each one under Platform > Sites > Manage: {stripe.Value.AdminAppUrl.TrimEnd('/')}/platform/sites");
            await emailService.SendAsync(new OutgoingEmail(to.Trim(), waiting.Count == 1 ? $"{waiting[0].Name ?? waiting[0].Identifier} asked for live payments" : $"{waiting.Count} sites asked for live payments",
                Billing.SiteOrderEmails.Paragraphs(lines), string.Join("\n\n", lines)), cancellationToken);
            return $"{waiting.Count} waiting";
        }
    }
}
