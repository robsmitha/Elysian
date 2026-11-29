using Elysian.Application.Interfaces;
using Elysian.Domain.Constants;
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
    /// the tenant's payments are then settled by asking Stripe where each one stands. So an event delivered
    /// twice, late or out of order changes nothing, and none needs to be remembered.
    /// </summary>
    /// <param name="Payload">The request body exactly as it arrived</param>
    /// <param name="Signature">The Stripe-Signature header</param>
    public record HandlePaymentEventCommand(string Payload, string? Signature) : IRequest<WebhookResult>
    {
        // The body holds a client's details
        public override string ToString() => nameof(HandlePaymentEventCommand);
    }

    public class HandlePaymentEventCommandHandler(IPaymentGateway gateway, PlatformContext platform, ITenantJobQueue queue,
        ILogger<HandlePaymentEventCommandHandler> logger) : IRequestHandler<HandlePaymentEventCommand, WebhookResult>
    {
        /// <summary>The events that mean a deposit may have changed</summary>
        public static readonly IReadOnlySet<string> Handled = new HashSet<string>(StringComparer.Ordinal)
        {
            "checkout.session.completed",
            "checkout.session.expired",
            "checkout.session.async_payment_succeeded",
            "checkout.session.async_payment_failed",
        };

        public async Task<WebhookResult> Handle(HandlePaymentEventCommand request, CancellationToken cancellationToken)
        {
            var paymentEvent = gateway.ReadEvent(request.Payload, request.Signature);
            if (paymentEvent == null)
            {
                logger.LogWarning("An event claiming to be from Stripe was refused: its signature didn't check out");
                return WebhookResult.Rejected;
            }

            // A sandbox event reaching a live deployment (or the other way round), one about the platform's
            // own account, or one of a kind nothing here follows: received, and nothing to do
            if (paymentEvent.IsLive != gateway.IsLive || paymentEvent.AccountId == null || !Handled.Contains(paymentEvent.Type))
            {
                return WebhookResult.Accepted;
            }

            var tenantId = await platform.PaymentAccounts.AsNoTracking()
                .Where(a => a.StripeAccountId == paymentEvent.AccountId)
                .Select(a => a.TenantId)
                .FirstOrDefaultAsync(cancellationToken);
            var identifier = tenantId == null
                ? null
                : await platform.Tenants.AsNoTracking().Where(t => t.Id == tenantId).Select(t => t.Identifier).FirstOrDefaultAsync(cancellationToken);

            if (string.IsNullOrEmpty(identifier))
            {
                logger.LogWarning("Stripe event {Event} ({Type}) is for an account no site here uses", paymentEvent.Id, paymentEvent.Type);
                return WebhookResult.Accepted;
            }

            // A failure here is thrown, so Stripe is told and sends the event again
            await queue.EnqueueAsync(new TenantJobMessage(identifier, TenantJobCatalog.PaymentSettle), cancellationToken);
            logger.LogInformation("Stripe event {Event} ({Type}): queued {Tenant}'s payments to be settled", paymentEvent.Id, paymentEvent.Type, identifier);
            return WebhookResult.Accepted;
        }
    }

    /// <summary>
    /// The sweep, run every few minutes outside any tenant: finds the sites with a hold past its end (in case
    /// Stripe's event never came) or a calendar event still waiting to be changed, and queues each one's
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

            var tenantIds = await platform.SessionBookings.AsNoTracking()
                .Where(b => b.HoldEndsAt != null
                    && ((b.Status == SessionBookingStatuses.PendingPayment && b.HoldEndsAt <= now)
                        || ((b.Status == SessionBookingStatuses.Confirmed || b.Status == SessionBookingStatuses.Expired)
                            && b.CalendarSyncedAt == null && b.ModifiedAt >= since)))
                .Select(b => b.TenantId)
                .Distinct()
                .ToListAsync(cancellationToken);

            if (tenantIds.Count == 0)
            {
                return new EnqueueTenantJobsResult(0, 0);
            }

            var identifiers = await platform.Tenants.AsNoTracking()
                .Where(t => tenantIds.Contains(t.Id!))
                .Select(t => t.Identifier)
                .ToListAsync(cancellationToken);

            var queued = 0;
            var failed = 0;
            foreach (var identifier in identifiers.Where(i => !string.IsNullOrEmpty(i)))
            {
                try
                {
                    await queue.EnqueueAsync(new TenantJobMessage(identifier!, TenantJobCatalog.PaymentSettle), cancellationToken);
                    queued++;
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
                {
                    failed++;
                    logger.LogError(ex, "Couldn't queue {Job} for {Tenant}", TenantJobCatalog.PaymentSettle, identifier);
                }
            }

            return new EnqueueTenantJobsResult(queued, failed);
        }
    }
}
