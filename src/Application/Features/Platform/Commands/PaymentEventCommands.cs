using Elysian.Application.Interfaces;
using Elysian.Domain.Constants;
using Elysian.Domain.Platforms;
using Elysian.Infrastructure.Context;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Elysian.Application.Features.Platform.Commands
{
    /// <summary>
    /// An event posted by Stripe. It arrives with no tenant and no sign-in, so nothing in it is believed until
    /// its signature has been checked against the raw body; the tenant is then found from the account the
    /// event names, in our own table.
    ///
    /// The event itself isn't acted on. It only says that something happened on that tenant's account, and
    /// a job is queued for the tenant that asks Stripe where things stand (its deposits, its refunds, or the
    /// account itself). So an event delivered twice, late or out of order changes nothing, and none needs to
    /// be remembered.
    /// </summary>
    /// <param name="Payload">The request body exactly as it arrived</param>
    /// <param name="Signature">The Stripe-Signature header</param>
    /// <param name="Sandbox">
    /// It arrived at the address only the platform's sandbox posts to, so it is checked with the sandbox's
    /// own signing secret. Set by the host from the route, never from anything in the request.
    /// </param>
    public record HandlePaymentEventCommand(string Payload, string? Signature, bool Sandbox = false) : IRequest<WebhookResult>
    {
        // The body holds a client's details
        public override string ToString() => nameof(HandlePaymentEventCommand);
    }

    /// <param name="gateways">Left out on a host with no sandbox: an event at the sandbox's address is then refused</param>
    public class HandlePaymentEventCommandHandler(IPaymentGateway gateway, PlatformContext platform, ITenantJobQueue queue,
        ILogger<HandlePaymentEventCommandHandler> logger, IPaymentGateways? gateways = null,
        Microsoft.Extensions.Options.IOptions<Infrastructure.Settings.StripeSettings>? options = null) : IRequestHandler<HandlePaymentEventCommand, WebhookResult>
    {
        /// <summary>
        /// The events that are followed, and the job each one queues for its site. An event only says that
        /// something of its kind happened: the job asks Stripe what.
        /// </summary>
        public static readonly IReadOnlyDictionary<string, string> Handled = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            // A deposit may have been paid, or its page closed
            ["checkout.session.completed"] = TenantJobCatalog.PaymentSettle,
            ["checkout.session.expired"] = TenantJobCatalog.PaymentSettle,
            ["checkout.session.async_payment_succeeded"] = TenantJobCatalog.PaymentSettle,
            ["checkout.session.async_payment_failed"] = TenantJobCatalog.PaymentSettle,
            // The photographer gave a deposit back, in their Stripe dashboard
            ["charge.refunded"] = TenantJobCatalog.PaymentRefundCheck,
            // Stripe finished checking an account, wants something more for it, or paused it
            ["account.updated"] = TenantJobCatalog.PaymentAccountCheck,
            // The account's owner cut it loose from the platform
            ["account.application.deauthorized"] = TenantJobCatalog.PaymentAccountCheck,
            // A customer's bank is questioning a payment, or has decided. Only a shop's orders are followed:
            // the job asks Stripe which, and a site that is no shop skips it.
            ["charge.dispute.created"] = TenantJobCatalog.ShopDisputeCheck,
            ["charge.dispute.updated"] = TenantJobCatalog.ShopDisputeCheck,
            ["charge.dispute.closed"] = TenantJobCatalog.ShopDisputeCheck,
        };

        public async Task<WebhookResult> Handle(HandlePaymentEventCommand request, CancellationToken cancellationToken)
        {
            // Each address has its own signing secret, and an event is only ever checked with the one of the
            // address it arrived at: the sandbox can't speak at the live address, nor the other way round
            var door = request.Sandbox ? gateways?.Sandbox : gateway;
            var paymentEvent = door?.ReadEvent(request.Payload, request.Signature);
            if (door == null || paymentEvent == null)
            {
                logger.LogWarning("An event claiming to be from Stripe was refused: its signature didn't check out");
                return WebhookResult.Rejected;
            }

            // A sandbox event reaching a live deployment (or the other way round), one about the platform's
            // own account, or one of a kind nothing here follows: received, and nothing to do
            if (paymentEvent.IsLive != door.IsLive || paymentEvent.AccountId == null || !Handled.TryGetValue(paymentEvent.Type, out var job))
            {
                return WebhookResult.Accepted;
            }

            string? identifier;
            if (options?.Value.PracticeAccountId is { } practice && string.Equals(practice, paymentEvent.AccountId, StringComparison.Ordinal))
            {
                // The practice account is shared by every site's test payments, so the account doesn't say
                // whose this is. The checkout does: this platform wrote the site on it when making it, and
                // Stripe signed it back. Only ever for a sandbox event about a checkout; anything else on
                // that account (it is nobody's own to check or refund) is received and left.
                var named = TenantIdentifiers.Normalize(paymentEvent.Tenant);
                if (paymentEvent.IsLive || job != TenantJobCatalog.PaymentSettle || !TenantIdentifiers.IsWellFormed(named))
                {
                    return WebhookResult.Accepted;
                }

                identifier = await platform.Tenants.AsNoTracking().Where(t => t.Identifier == named).Select(t => t.Identifier).FirstOrDefaultAsync(cancellationToken);
            }
            else
            {
                var tenantId = await platform.PaymentAccounts.AsNoTracking()
                    // An account made with a sandbox key is only ever spoken for by the sandbox, and the other way round
                    .Where(a => a.StripeAccountId == paymentEvent.AccountId && a.IsLive == paymentEvent.IsLive)
                    .Select(a => a.TenantId)
                    .FirstOrDefaultAsync(cancellationToken);
                identifier = tenantId == null
                    ? null
                    : await platform.Tenants.AsNoTracking().Where(t => t.Id == tenantId).Select(t => t.Identifier).FirstOrDefaultAsync(cancellationToken);
            }

            if (string.IsNullOrEmpty(identifier))
            {
                logger.LogWarning("Stripe event {Event} ({Type}) is for an account no site here uses", paymentEvent.Id, paymentEvent.Type);
                return WebhookResult.Accepted;
            }

            // A failure here is thrown, so Stripe is told and sends the event again
            await queue.EnqueueAsync(new TenantJobMessage(identifier, job), cancellationToken);
            // A checkout may be a deposit's, an invoice's or a stay's. The event doesn't say which, and no job
            // minds being asked about nothing: a site without the Clients add-on skips the second, and one
            // that isn't a stays site skips the third.
            if (job == TenantJobCatalog.PaymentSettle)
            {
                await queue.EnqueueAsync(new TenantJobMessage(identifier, TenantJobCatalog.InvoicePaymentSettle), cancellationToken);
                await queue.EnqueueAsync(new TenantJobMessage(identifier, TenantJobCatalog.StayPaymentSettle), cancellationToken);
                await queue.EnqueueAsync(new TenantJobMessage(identifier, TenantJobCatalog.ShopOrderSettle), cancellationToken);
            }
            // The same for a refund: it may be a deposit's, an invoice payment's or a stay's
            if (job == TenantJobCatalog.PaymentRefundCheck)
            {
                await queue.EnqueueAsync(new TenantJobMessage(identifier, TenantJobCatalog.InvoiceRefundCheck), cancellationToken);
                await queue.EnqueueAsync(new TenantJobMessage(identifier, TenantJobCatalog.StayRefundCheck), cancellationToken);
                await queue.EnqueueAsync(new TenantJobMessage(identifier, TenantJobCatalog.ShopRefundCheck), cancellationToken);
            }
            logger.LogInformation("Stripe event {Event} ({Type}): queued {Job} for {Tenant}", paymentEvent.Id, paymentEvent.Type, job, identifier);
            return WebhookResult.Accepted;
        }
    }

    /// <summary>
    /// The sweep, run every few minutes outside any tenant: finds the sites with a hold, or a page an approved
    /// client was paying on, past its end (in case Stripe's event never came) or a calendar event still waiting to be changed, and queues each one's
    /// payments to be settled. A site with nothing waiting is never queued.
    /// </summary>
    public record EnqueueDuePaymentSettlesCommand : IRequest<EnqueueTenantJobsResult>;

    public class EnqueueDuePaymentSettlesCommandHandler(PlatformContext platform, ITenantJobQueue queue, TimeProvider timeProvider,
        ILogger<EnqueueDuePaymentSettlesCommandHandler> logger) : IRequestHandler<EnqueueDuePaymentSettlesCommand, EnqueueTenantJobsResult>
    {
        public async Task<EnqueueTenantJobsResult> Handle(EnqueueDuePaymentSettlesCommand request, CancellationToken cancellationToken)
        {
            var now = timeProvider.GetUtcNow();
            var since = now.AddDays(-Payments.SettleBookingPaymentsCommandHandler.CalendarRetryDays);

            var follows = Payments.SettleBookingPaymentsCommandHandler.CalendarFollows;
            var sessions = await platform.SessionBookings.AsNoTracking()
                .Where(b => (b.HoldEndsAt != null && b.HoldEndsAt <= now
                        && (b.Status == SessionBookingStatuses.PendingPayment || b.Status == SessionBookingStatuses.AwaitingDeposit))
                    || (follows.Contains(b.Status) && b.CalendarSyncedAt == null && b.ModifiedAt >= since))
                .Select(b => b.TenantId)
                .Distinct()
                .ToListAsync(cancellationToken);

            // A stays site's stay that waited too long: a guest who never paid, a request nobody answered. Its
            // dates go back when its time runs out, whether or not Stripe said anything.
            var waiting = Elysian.Domain.Data.StayBookingStatuses.Waiting;
            var stays = await platform.StayBookings.AsNoTracking()
                .Where(b => waiting.Contains(b.Status) && (b.HoldEndsAt == null || b.HoldEndsAt <= now))
                .Select(b => b.TenantId)
                .Distinct()
                .ToListAsync(cancellationToken);

            // A shop's order whose time to pay has run out, or that was paid and nobody has accepted
            var unaccepted = now.AddMinutes(-Elysian.Domain.Data.ShopSetting.AcceptMinutes);
            var remindBy = now.AddHours(Elysian.Application.Features.Shop.ShopReminders.HoursBefore);
            var bookedBefore = now.AddHours(-Elysian.Application.Features.Shop.ShopReminders.QuietHoursAfterBooking);
            var orders = await platform.ShopOrders.AsNoTracking()
                .Where(o => (o.Status == Elysian.Domain.Data.ShopOrderStatuses.Pending && (o.HoldEndsAt == null || o.HoldEndsAt <= now))
                    || (o.Status == Elysian.Domain.Data.ShopOrderStatuses.New && o.AcceptedAt == null && o.UnacceptedToldAt == null && o.PaidAt <= unaccepted)
                    // Or an appointment in the next day whose customer hasn't been reminded of it
                    || (o.Method == Elysian.Domain.Data.ShopMethods.Service && o.Status == Elysian.Domain.Data.ShopOrderStatuses.New && o.RemindedAt == null
                        && o.WindowStart > now && o.WindowStart <= remindBy && o.PaidAt <= bookedBefore))
                .Select(o => o.TenantId)
                .Distinct()
                .ToListAsync(cancellationToken);
            // Or a change to one that nobody paid the difference of in time
            orders = [.. orders.Union(await platform.ShopOrderChanges.AsNoTracking()
                .Where(c => c.Status == Elysian.Domain.Data.ShopOrderChangeStatuses.Waiting && (c.HoldEndsAt == null || c.HoldEndsAt <= now))
                .Select(c => c.TenantId).Distinct().ToListAsync(cancellationToken))];

            if (sessions.Count == 0 && stays.Count == 0 && orders.Count == 0)
            {
                return new EnqueueTenantJobsResult(0, 0);
            }

            var tenantIds = sessions.Union(stays).Union(orders).ToList();
            var identifiers = await platform.Tenants.AsNoTracking()
                .Where(t => tenantIds.Contains(t.Id!))
                .Select(t => new { t.Id, t.Identifier })
                .ToListAsync(cancellationToken);

            var queued = 0;
            var failed = 0;
            foreach (var (job, ids) in new[] { (TenantJobCatalog.PaymentSettle, sessions), (TenantJobCatalog.StayPaymentSettle, stays), (TenantJobCatalog.ShopOrderSettle, orders) })
            {
                foreach (var identifier in identifiers.Where(t => ids.Contains(t.Id!) && !string.IsNullOrEmpty(t.Identifier)).Select(t => t.Identifier))
                {
                    try
                    {
                        await queue.EnqueueAsync(new TenantJobMessage(identifier!, job), cancellationToken);
                        queued++;
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
                    {
                        failed++;
                        logger.LogError(ex, "Couldn't queue {Job} for {Tenant}", job, identifier);
                    }
                }
            }

            return new EnqueueTenantJobsResult(queued, failed);
        }
    }
}
