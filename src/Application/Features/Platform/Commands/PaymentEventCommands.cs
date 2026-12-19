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
    /// a job is queued for the tenant that asks Stripe where things stand (its deposits, its refunds, or the
    /// account itself). So an event delivered twice, late or out of order changes nothing, and none needs to
    /// be remembered.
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
            if (paymentEvent.IsLive != gateway.IsLive || paymentEvent.AccountId == null || !Handled.TryGetValue(paymentEvent.Type, out var job))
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
            await queue.EnqueueAsync(new TenantJobMessage(identifier, job), cancellationToken);
            // A checkout may be a deposit's or an invoice's. The event doesn't say which, and neither job
            // minds being asked about nothing: a site without the Clients add-on skips the second.
            if (job == TenantJobCatalog.PaymentSettle)
            {
                await queue.EnqueueAsync(new TenantJobMessage(identifier, TenantJobCatalog.InvoicePaymentSettle), cancellationToken);
            }
            // The same for a refund: it may be a deposit's or an invoice payment's
            if (job == TenantJobCatalog.PaymentRefundCheck)
            {
                await queue.EnqueueAsync(new TenantJobMessage(identifier, TenantJobCatalog.InvoiceRefundCheck), cancellationToken);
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
            var tenantIds = await platform.SessionBookings.AsNoTracking()
                .Where(b => (b.HoldEndsAt != null && b.HoldEndsAt <= now
                        && (b.Status == SessionBookingStatuses.PendingPayment || b.Status == SessionBookingStatuses.AwaitingDeposit))
                    || (follows.Contains(b.Status) && b.CalendarSyncedAt == null && b.ModifiedAt >= since))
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
