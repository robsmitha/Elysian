using System.Net;
using Elysian.Application.Exceptions;
using Elysian.Application.Features.Platform;
using Elysian.Application.Interfaces;
using Elysian.Domain.Data;
using Elysian.Domain.Platforms;
using Elysian.Domain.Security;
using Elysian.Infrastructure.Context;
using Elysian.Infrastructure.Settings;
using Finbuckle.MultiTenant.Abstractions;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Elysian.Application.Features.Billing
{
    /// <summary>
    /// The record of how each site is paid for, kept level with Stripe. Nothing here decides anything about
    /// money: Stripe's events only mark a subscription as worth asking about, and what is written is what
    /// Stripe then says. It runs as the tenant whose site sells sites, whose email settings tell the
    /// platform's owner what changed.
    /// </summary>
    public class SiteBilling(PlatformContext platform, TimeProvider timeProvider, ILogger<SiteBilling> logger, IOptions<BillingSettings> billingOptions,
        IMultiTenantContextAccessor<ElysianTenantInfo> multiTenantContextAccessor, IBillingGateway? gateway = null,
        IEmailService? emailService = null, ITenantSettings<ResendSettings>? resendSettings = null, IEdgeHostMap? hostMap = null)
    {
        public const string Actor = "site-billing";

        /// <summary>What a look at a subscription did to its site</summary>
        public enum SiteChange
        {
            None,

            /// <summary>Taken off the web: its subscription is unpaid</summary>
            SuspendedUnpaid,

            /// <summary>Taken off the web: its subscription has ended</summary>
            SuspendedEnded,

            /// <summary>Put back: what was owed is paid</summary>
            Restored,
        }

        /// <summary>How far back a bill's refund or dispute is still looked for. A dispute can arrive months after a payment.</summary>
        public static readonly TimeSpan ChargesWatched = TimeSpan.FromDays(120);

        /// <summary>The reason recorded on a payment made once. A subscription's bills carry Stripe's own word instead.</summary>
        public const string OnceReason = "one_time";

        public bool ProviderReady => gateway is { IsConfigured: true };

        public bool IsLive => gateway is { IsLive: true };

        public void EnsureSignupTenant()
        {
            if (!billingOptions.Value.IsSignupTenant(multiTenantContextAccessor.MultiTenantContext?.TenantInfo?.Identifier))
            {
                throw new NotFoundException("Job", "billing");
            }
        }

        /// <summary>The record of the subscription an order's payment started, before Stripe has been asked about it</summary>
        public static SiteSubscription From(SiteOrder order, DateTimeOffset now) => PlatformContext.Stamp(new SiteSubscription
        {
            TenantIdentifier = order.TenantIdentifier ?? order.Identifier,
            Kind = SiteBillingKinds.Subscription,
            PlanKey = order.PlanKey,
            Interval = order.Interval,
            AmountCents = order.RecurringCents,
            ProviderCustomerId = order.ProviderCustomerId,
            ProviderSubscriptionId = order.ProviderSubscriptionId,
            Status = SubscriptionStatuses.Unknown,
            StartedAt = order.PaidAt,
            IsLive = order.IsLive,
            SiteOrderId = order.SiteOrderId,
            SyncRequestedAt = now,
        }, Actor, now);

        /// <summary>
        /// Gives every site an order made a record of its subscription. An order made before these records
        /// existed has none, and one whose record could not be saved with it gets it here.
        /// </summary>
        /// <returns>How many were added</returns>
        public async Task<int> BackfillAsync(CancellationToken cancellationToken)
        {
            var now = timeProvider.GetUtcNow();
            var orders = await platform.SiteOrders.AsNoTracking()
                .Where(o => o.Status == SiteOrderStatuses.Provisioned && o.ProviderSubscriptionId != null
                    && !platform.SiteSubscriptions.Any(s => s.ProviderSubscriptionId == o.ProviderSubscriptionId))
                .ToListAsync(cancellationToken);

            foreach (var order in orders)
            {
                platform.SiteSubscriptions.Add(From(order, now));
            }
            if (orders.Count > 0)
            {
                await platform.SaveChangesAsync(cancellationToken);
            }
            return orders.Count;
        }

        /// <summary>The payments made once, which belong to no subscription, in the mode this deployment runs in</summary>
        public IQueryable<SitePayment> OncePayments()
        {
            var live = IsLive;
            return platform.SitePayments.Where(p => p.ProviderSubscriptionId == null && p.IsLive == live);
        }

        /// <summary>Asks Stripe about one payment made once, and writes down what was given back or disputed</summary>
        /// <exception cref="PaymentGatewayException">Stripe couldn't be asked. The payment is left marked to be asked about again.</exception>
        public async Task SyncOnceAsync(SitePayment payment, CancellationToken cancellationToken)
        {
            // Cleared before Stripe is asked, so word that arrives while it is being asked marks it again
            var requested = payment.SyncRequestedAt;
            payment.SyncRequestedAt = null;
            await platform.SaveChangesAsync(cancellationToken);

            try
            {
                if (await gateway!.GetOncePaymentAsync(payment.ProviderInvoiceId, cancellationToken) is { } state)
                {
                    payment.AmountPaidCents = state.AmountPaidCents;
                    payment.RefundedCents = state.RefundedCents;
                    payment.IsDisputed = state.Disputed;
                }
            }
            catch (PaymentGatewayException)
            {
                payment.SyncRequestedAt = requested ?? timeProvider.GetUtcNow();
                await platform.SaveChangesAsync(cancellationToken);
                throw;
            }
            payment.ModifiedAt = timeProvider.GetUtcNow();
            payment.ModifiedByUserId = Actor;
            await platform.SaveChangesAsync(cancellationToken);
        }

        /// <summary>
        /// Asks Stripe about one subscription and its bills, and writes down what it says.
        /// </summary>
        /// <returns>What changed that the platform's owner should hear about</returns>
        /// <exception cref="PaymentGatewayException">Stripe couldn't be asked. The subscription is left marked to be asked about again.</exception>
        public async Task<List<string>> SyncAsync(SiteSubscription row, CancellationToken cancellationToken)
        {
            var news = new List<string>();
            if (!ProviderReady || row.Kind != SiteBillingKinds.Subscription || row.ProviderSubscriptionId == null || row.IsLive != IsLive)
            {
                return news;
            }

            // Cleared before Stripe is asked, so word that arrives while it is being asked marks it again
            var requested = row.SyncRequestedAt;
            row.SyncRequestedAt = null;
            await platform.SaveChangesAsync(cancellationToken);

            SubscriptionState? state;
            IReadOnlyList<InvoiceState> invoices;
            var now = timeProvider.GetUtcNow();
            try
            {
                state = await gateway!.GetSubscriptionAsync(row.ProviderSubscriptionId, cancellationToken);
                invoices = state == null ? [] : await gateway.ListInvoicesAsync(row.ProviderSubscriptionId, now - ChargesWatched, cancellationToken);
            }
            catch (PaymentGatewayException)
            {
                row.SyncRequestedAt = requested ?? now;
                await platform.SaveChangesAsync(cancellationToken);
                throw;
            }

            var before = (row.Status, row.CancelAtPeriodEnd);
            if (state == null)
            {
                // Stripe has no such subscription any more: removed there by hand
                logger.LogWarning("Stripe has no subscription {Subscription} for {Tenant} any more", row.ProviderSubscriptionId, row.TenantIdentifier);
                row.Status = SubscriptionStatuses.Canceled;
                row.CanceledAt ??= now;
            }
            else
            {
                row.Status = state.Status;
                row.ProviderCustomerId = state.CustomerId ?? row.ProviderCustomerId;
                row.CurrentPeriodEnd = state.CurrentPeriodEnd;
                row.CancelAtPeriodEnd = state.CancelAtPeriodEnd;
                row.CanceledAt = state.CanceledAt;
                row.StartedAt = state.StartedAt ?? row.StartedAt;
                row.Interval = state.Interval ?? row.Interval;
                if (state.AmountCents > 0)
                {
                    row.AmountCents = state.AmountCents;
                }
            }

            var known = await platform.SitePayments.Where(p => p.ProviderSubscriptionId == row.ProviderSubscriptionId).ToListAsync(cancellationToken);
            foreach (var invoice in invoices)
            {
                var payment = known.FirstOrDefault(p => p.ProviderInvoiceId == invoice.Id);
                if (payment == null)
                {
                    payment = PlatformContext.Stamp(new SitePayment
                    {
                        TenantIdentifier = row.TenantIdentifier,
                        ProviderSubscriptionId = row.ProviderSubscriptionId,
                        ProviderInvoiceId = invoice.Id,
                        IsLive = row.IsLive,
                    }, Actor, now);
                    platform.SitePayments.Add(payment);
                }

                var wasDisputed = payment.IsDisputed;
                payment.Number = invoice.Number;
                payment.Status = invoice.Status;
                payment.AmountDueCents = invoice.AmountDueCents;
                payment.AmountPaidCents = invoice.AmountPaidCents;
                payment.Reason = invoice.Reason;
                payment.InvoicedAt = invoice.CreatedAt;
                payment.PaidAt = invoice.PaidAt;
                payment.InvoiceUrl = invoice.Url is { Length: <= 2000 } ? invoice.Url : null;
                // Left as they were for a bill too old to have been looked into
                payment.RefundedCents = invoice.RefundedCents ?? payment.RefundedCents;
                payment.IsDisputed = invoice.Disputed ?? payment.IsDisputed;
                payment.ModifiedAt = now;

                if (payment.IsDisputed && !wasDisputed)
                {
                    news.Add($"A payment of {SiteOrderEmails.Dollars(payment.AmountPaidCents)} was disputed with the payer's bank. Answer it in Stripe's dashboard.");
                }
            }

            if (row.Status != before.Status && before.Status != SubscriptionStatuses.Unknown)
            {
                if (row.Status == SubscriptionStatuses.Unpaid)
                {
                    news.Add("Stripe has given up collecting a payment. The subscription is unpaid.");
                }
                else if (row.Status == SubscriptionStatuses.Canceled)
                {
                    news.Add("The subscription has ended.");
                }
            }
            var cancelling = row.CancelAtPeriodEnd && !before.CancelAtPeriodEnd && !SubscriptionStatuses.IsOver(row.Status);
            if (cancelling)
            {
                news.Add($"Its owner has cancelled. It runs until {row.CurrentPeriodEnd:d MMMM yyyy} and will not renew.");
            }

            var change = await ApplyToSiteAsync(row, now, cancellationToken);
            if (change is SiteChange.SuspendedUnpaid or SiteChange.SuspendedEnded)
            {
                news.Add("Its site has been taken off the web.");
            }
            else if (change == SiteChange.Restored)
            {
                news.Add("It is paid, and its site is back on the web.");
            }

            row.LastSyncedAt = now;
            row.ModifiedAt = now;
            row.ModifiedByUserId = Actor;
            // The site's state and the record of why are saved together
            await platform.SaveChangesAsync(cancellationToken);

            if (change != SiteChange.None)
            {
                logger.LogInformation("{Tenant}: {Change}, because its subscription is {Status}", row.TenantIdentifier, change, row.Status);
                await TellEdgeAsync(row.TenantIdentifier, cancellationToken);
            }
            if (change != SiteChange.None || cancelling)
            {
                var subscriptionId = row.ProviderSubscriptionId;
                var payUrl = await platform.SitePayments.AsNoTracking()
                    .Where(p => p.ProviderSubscriptionId == subscriptionId && p.Status == "open" && p.InvoiceUrl != null)
                    .OrderByDescending(p => p.InvoicedAt).Select(p => p.InvoiceUrl).FirstOrDefaultAsync(cancellationToken);
                await TellSiteOwnerAsync(row, change, cancelling, payUrl, cancellationToken);
            }
            return news;
        }

        /// <summary>
        /// Makes the site follow its subscription. A subscription that has stopped paying takes its site off
        /// the web, once, unless something else pays for the site or it is marked as free. Paying puts back
        /// a site this took off, and only such a site: one a person suspended stays suspended.
        /// Nothing is deleted here, ever.
        /// </summary>
        private async Task<SiteChange> ApplyToSiteAsync(SiteSubscription row, DateTimeOffset now, CancellationToken cancellationToken)
        {
            var identifier = row.TenantIdentifier;
            var tenant = await platform.Tenants.FirstOrDefaultAsync(t => t.Identifier == identifier, cancellationToken);
            var stopped = row.Status == SubscriptionStatuses.Unpaid || SubscriptionStatuses.IsOver(row.Status);

            if (stopped && row.SuspendedAt == null)
            {
                row.SuspendedAt = now;

                var live = row.IsLive;
                var id = row.SiteSubscriptionId;
                var paidAnotherWay = await platform.SiteSubscriptions.AnyAsync(s => s.TenantIdentifier == identifier && s.SiteSubscriptionId != id
                    && (s.Kind == SiteBillingKinds.Complimentary || (s.IsLive == live
                        && (s.Status == SubscriptionStatuses.Active || s.Status == SubscriptionStatuses.Trialing || s.Status == SubscriptionStatuses.PastDue))),
                    cancellationToken);
                if (paidAnotherWay || tenant == null || (tenant.Status != TenantStatusNames.Active && tenant.Status != TenantStatusNames.Trial))
                {
                    return SiteChange.None;
                }

                tenant.Status = TenantStatusNames.Suspended;
                row.SuspendedByBilling = true;
                return row.Status == SubscriptionStatuses.Unpaid ? SiteChange.SuspendedUnpaid : SiteChange.SuspendedEnded;
            }

            if (SubscriptionStatuses.IsPaying(row.Status) && row.SuspendedAt != null)
            {
                var ours = row.SuspendedByBilling;
                row.SuspendedAt = null;
                row.SuspendedByBilling = false;
                if (ours && tenant?.Status == TenantStatusNames.Suspended)
                {
                    tenant.Status = TenantStatusNames.Active;
                    return SiteChange.Restored;
                }
            }

            return SiteChange.None;
        }

        /// <summary>The Worker that serves shared-template sites reads a site's status from the edge. The site's state is saved whether or not this works.</summary>
        private async Task TellEdgeAsync(string identifier, CancellationToken cancellationToken)
        {
            if (hostMap == null)
            {
                return;
            }

            try
            {
                await hostMap.SyncAsync(identifier, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "{Tenant}'s status changed, but the edge could not be told", identifier);
            }
        }

        /// <summary>Who to write to about a site's billing: whoever bought it, or else its owners</summary>
        public async Task<List<string>> OwnerEmailsAsync(SiteSubscription row, CancellationToken cancellationToken)
        {
            if (row.SiteOrderId is { } orderId)
            {
                var buyer = await platform.SiteOrders.AsNoTracking().Where(o => o.SiteOrderId == orderId).Select(o => o.OwnerEmail).FirstOrDefaultAsync(cancellationToken);
                if (!string.IsNullOrWhiteSpace(buyer))
                {
                    return [buyer];
                }
            }

            var identifier = row.TenantIdentifier;
            var tenantId = await platform.Tenants.AsNoTracking().Where(t => t.Identifier == identifier).Select(t => t.Id).FirstOrDefaultAsync(cancellationToken);
            return tenantId == null
                ? []
                : await platform.TenantMemberships.AsNoTracking()
                    .Where(m => m.TenantId == tenantId && m.Role == RoleNames.Owner && m.Email != null)
                    .Select(m => m.Email!).Distinct().ToListAsync(cancellationToken);
        }

        /// <summary>Never why a sync fails: what happened to the site is recorded whether or not its owner is told</summary>
        private async Task TellSiteOwnerAsync(SiteSubscription row, SiteChange change, bool cancelling, string? payUrl, CancellationToken cancellationToken)
        {
            try
            {
                if (emailService == null)
                {
                    return;
                }

                var identifier = row.TenantIdentifier;
                var siteName = await platform.Tenants.AsNoTracking().Where(t => t.Identifier == identifier).Select(t => t.Name).FirstOrDefaultAsync(cancellationToken) ?? identifier;
                var replyTo = resendSettings?.Value.ToEmailAddress;
                foreach (var to in await OwnerEmailsAsync(row, cancellationToken))
                {
                    var email = SiteBillingEmails.For(to, siteName, change, cancelling, row.CurrentPeriodEnd, payUrl, string.IsNullOrWhiteSpace(replyTo) ? null : replyTo);
                    if (email != null)
                    {
                        await emailService.SendAsync(email, cancellationToken);
                    }
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "The owner of {Tenant} could not be told what happened to their site", row.TenantIdentifier);
            }
        }

        /// <summary>Never why a sync fails: what changed is recorded whether or not anyone is told</summary>
        public async Task TellPlatformOwnerAsync(SiteSubscription row, IReadOnlyList<string> news, CancellationToken cancellationToken)
        {
            try
            {
                var to = resendSettings?.Value.ToEmailAddress;
                if (emailService == null || string.IsNullOrWhiteSpace(to) || news.Count == 0)
                {
                    return;
                }

                var lines = new List<string> { $"About {row.TenantIdentifier}{(row.IsLive ? "" : " (test mode, not real money)")}:" };
                lines.AddRange(news);
                await emailService.SendAsync(new OutgoingEmail(to, $"Billing: {row.TenantIdentifier}",
                    SiteOrderEmails.Paragraphs(lines), string.Join("\n\n", lines)), cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "The platform's owner could not be told what changed for {Tenant}", row.TenantIdentifier);
            }
        }

        /// <summary>The subscriptions that count as this deployment's: made in the mode its key is in</summary>
        public IQueryable<SiteSubscription> Subscriptions()
        {
            var live = IsLive;
            return platform.SiteSubscriptions.Where(s => s.Kind == SiteBillingKinds.Subscription && s.IsLive == live);
        }

        /// <summary>What a subscription brings in each month: a year's price is spread over twelve</summary>
        public static int MonthlyCents(SiteSubscription subscription) =>
            subscription.Interval == BillingIntervals.Yearly ? subscription.AmountCents / 12 : subscription.AmountCents;
    }

    /// <summary>What a site's owner is written about its billing. Each is sent once, when the thing happens.</summary>
    public static class SiteBillingEmails
    {
        public static OutgoingEmail? For(string to, string siteName, SiteBilling.SiteChange change, bool cancelling, DateTimeOffset? paidThrough,
            string? payUrl, string? replyTo)
        {
            var (subject, lines) = change switch
            {
                SiteBilling.SiteChange.SuspendedUnpaid => ($"Your site {siteName} is paused until its payment is made", new List<string>
                {
                    $"We could not collect the payment for {siteName}, and the retries have run out. Your site has been taken off the web for now.",
                    payUrl == null ? "To bring it back, reply to this email and we will send you a link to pay." : $"To bring it back, pay here: {payUrl}",
                    "It comes back as soon as the payment goes through. Nothing has been deleted: your photos, wording and settings are all as you left them.",
                }),
                SiteBilling.SiteChange.SuspendedEnded => ($"Your site {siteName} has come off the web", new List<string>
                {
                    $"The subscription for {siteName} has ended, so your site has been taken off the web.",
                    "Nothing has been deleted. If you would like a copy of your photos and wording, or want your site back, reply to this email.",
                }),
                SiteBilling.SiteChange.Restored => ($"Your site {siteName} is back", new List<string>
                {
                    $"Thank you. The payment for {siteName} went through, and your site is back on the web, just as you left it.",
                }),
                _ when cancelling => ($"Your site {siteName} will not renew", new List<string>
                {
                    paidThrough == null
                        ? $"You have cancelled the subscription for {siteName}. It will not renew."
                        : $"You have cancelled the subscription for {siteName}. Your site stays up until {paidThrough:d MMMM yyyy} and will not renew.",
                    "After that it comes off the web. Nothing is deleted then. If you would like a copy of your photos and wording first, reply to this email.",
                    "Changed your mind? You can undo this from the billing link in any of your receipts, or reply here.",
                }),
                _ => (null, null),
            };

            return subject == null
                ? null
                : new OutgoingEmail(to, subject, SiteOrderEmails.Paragraphs(lines!), string.Join("\n\n", lines!), ReplyTo: replyTo);
        }
    }

    // ---- A site's own view of how it is paid for

    public static class SiteBillingStates
    {
        /// <summary>Nothing is recorded for the site: nothing to say</summary>
        public const string None = "none";
        public const string Free = "free";
        public const string Ok = "ok";

        /// <summary>A payment failed and is being retried. The site is still up.</summary>
        public const string PastDue = "past_due";

        /// <summary>Retries ran out. The site is off the web until it is paid.</summary>
        public const string Unpaid = "unpaid";

        /// <summary>Cancelled by its owner: up until what was paid for runs out</summary>
        public const string Cancelling = "cancelling";
        public const string Ended = "ended";
    }

    /// <param name="State">One of <see cref="SiteBillingStates"/></param>
    /// <param name="PaidThrough">The end of what has been paid for</param>
    /// <param name="PayUrl">Stripe's page for the bill that is owed, when one is</param>
    /// <param name="TestMode">Paid with Stripe's test cards: none of it is real money</param>
    public record SiteBillingModel(string State, DateTimeOffset? PaidThrough = null, string? PayUrl = null, bool TestMode = false);

    /// <summary>
    /// How the site in hand is paid for, for the people who manage it: whether a payment has failed, the
    /// site has been taken off the web for it, or it has been cancelled. Says nothing of amounts.
    /// </summary>
    [Authorize(Policy = PolicyNames.PhotoRead)]
    [Elysian.Domain.Platforms.NotInSandbox("Your plan and billing aren't shown")]
    public record GetSiteBillingQuery : IRequest<SiteBillingModel>;

    public class GetSiteBillingQueryHandler(PlatformContext platform, IMultiTenantContextAccessor<ElysianTenantInfo> multiTenantContextAccessor,
        IBillingGateway? gateway = null) : IRequestHandler<GetSiteBillingQuery, SiteBillingModel>
    {
        public async Task<SiteBillingModel> Handle(GetSiteBillingQuery request, CancellationToken cancellationToken)
        {
            var identifier = multiTenantContextAccessor.MultiTenantContext?.TenantInfo?.Identifier;
            if (string.IsNullOrEmpty(identifier))
            {
                return new SiteBillingModel(SiteBillingStates.None);
            }

            var live = gateway is { IsLive: true };
            var rows = await platform.SiteSubscriptions.AsNoTracking()
                .Where(s => s.TenantIdentifier == identifier && (s.Kind == SiteBillingKinds.Complimentary || s.IsLive == live))
                .OrderByDescending(s => s.SiteSubscriptionId)
                .ToListAsync(cancellationToken);
            if (rows.Any(r => r.Kind == SiteBillingKinds.Complimentary))
            {
                return new SiteBillingModel(SiteBillingStates.Free);
            }

            // The one that pays, if any does; else the newest, which says why none does
            var row = rows.FirstOrDefault(r => !SubscriptionStatuses.IsOver(r.Status)) ?? rows.FirstOrDefault();
            if (row == null)
            {
                return new SiteBillingModel(SiteBillingStates.None);
            }

            var state = row.Status switch
            {
                SubscriptionStatuses.PastDue => SiteBillingStates.PastDue,
                SubscriptionStatuses.Unpaid => SiteBillingStates.Unpaid,
                SubscriptionStatuses.Canceled or SubscriptionStatuses.IncompleteExpired => SiteBillingStates.Ended,
                _ when row.CancelAtPeriodEnd => SiteBillingStates.Cancelling,
                _ => SiteBillingStates.Ok,
            };

            string? payUrl = null;
            if (state is SiteBillingStates.PastDue or SiteBillingStates.Unpaid)
            {
                var subscription = row.ProviderSubscriptionId;
                payUrl = await platform.SitePayments.AsNoTracking()
                    .Where(p => p.ProviderSubscriptionId == subscription && p.Status == "open" && p.InvoiceUrl != null)
                    .OrderByDescending(p => p.InvoicedAt).Select(p => p.InvoiceUrl).FirstOrDefaultAsync(cancellationToken);
            }

            return new SiteBillingModel(state, row.CurrentPeriodEnd, payUrl, !row.IsLive);
        }
    }

    // ---- The queue

    /// <param name="Synced">How many subscriptions Stripe was asked about</param>
    /// <param name="Added">How many sites were given a record they were missing</param>
    public record SyncedSiteBilling(int Synced, int Added);

    /// <summary>
    /// The queued job (TenantJobCatalog.SiteBillingSync): asks Stripe about every subscription marked as
    /// worth asking about, and tells the platform's owner what changed.
    /// </summary>
    public record SyncSiteBillingCommand : IRequest<SyncedSiteBilling>;

    public class SyncSiteBillingCommandHandler(SiteBilling billing, PlatformContext platform, ILogger<SyncSiteBillingCommandHandler> logger)
        : IRequestHandler<SyncSiteBillingCommand, SyncedSiteBilling>
    {
        public async Task<SyncedSiteBilling> Handle(SyncSiteBillingCommand request, CancellationToken cancellationToken)
        {
            billing.EnsureSignupTenant();
            if (!billing.ProviderReady)
            {
                return new SyncedSiteBilling(0, 0);
            }

            var added = await billing.BackfillAsync(cancellationToken);
            var ids = await billing.Subscriptions().Where(s => s.SyncRequestedAt != null).Select(s => s.SiteSubscriptionId).ToListAsync(cancellationToken);

            var failed = 0;
            foreach (var id in ids)
            {
                platform.ChangeTracker.Clear();
                var row = await platform.SiteSubscriptions.FirstOrDefaultAsync(s => s.SiteSubscriptionId == id, cancellationToken);
                if (row == null)
                {
                    continue;
                }

                try
                {
                    var news = await billing.SyncAsync(row, cancellationToken);
                    await billing.TellPlatformOwnerAsync(row, news, cancellationToken);
                }
                catch (PaymentGatewayException ex)
                {
                    failed++;
                    logger.LogWarning(ex, "Stripe couldn't be asked about {Tenant}'s subscription", row.TenantIdentifier);
                }
            }

            var once = await billing.OncePayments().Where(p => p.SyncRequestedAt != null).Select(p => p.SitePaymentId).ToListAsync(cancellationToken);
            foreach (var id in once)
            {
                platform.ChangeTracker.Clear();
                var payment = await platform.SitePayments.FirstOrDefaultAsync(p => p.SitePaymentId == id, cancellationToken);
                if (payment == null)
                {
                    continue;
                }

                try
                {
                    await billing.SyncOnceAsync(payment, cancellationToken);
                }
                catch (PaymentGatewayException ex)
                {
                    failed++;
                    logger.LogWarning(ex, "Stripe couldn't be asked about a payment of {Tenant}'s", payment.TenantIdentifier);
                }
            }

            if (failed > 0)
            {
                // Thrown so the queue runs the job again: the ones that failed are still marked
                throw new InvalidOperationException($"{failed} of {ids.Count + once.Count} subscriptions and payments couldn't be brought level because Stripe couldn't be asked.");
            }

            return new SyncedSiteBilling(ids.Count, added);
        }
    }

    /// <summary>
    /// Once a day, outside any tenant: marks every subscription that could still change as worth asking
    /// about and queues the job, so word from Stripe that never arrived is caught within a day.
    /// </summary>
    /// <returns>Whether the job was queued</returns>
    public record EnqueueBillingReconcileCommand : IRequest<bool>;

    public class EnqueueBillingReconcileCommandHandler(PlatformContext platform, ITenantJobQueue queue, TimeProvider timeProvider,
        IOptions<BillingSettings> options, IBillingGateway? gateway = null) : IRequestHandler<EnqueueBillingReconcileCommand, bool>
    {
        public async Task<bool> Handle(EnqueueBillingReconcileCommand request, CancellationToken cancellationToken)
        {
            var tenant = options.Value.SignupTenant?.Trim();
            if (gateway is not { IsConfigured: true } || string.IsNullOrEmpty(tenant))
            {
                return false;
            }

            var now = timeProvider.GetUtcNow();
            var live = gateway.IsLive;
            var watched = now - SiteBilling.ChargesWatched;
            // One that has ended is still asked about for a while: its last payment can yet be refunded or disputed
            var rows = await platform.SiteSubscriptions
                .Where(s => s.Kind == SiteBillingKinds.Subscription && s.IsLive == live && s.SyncRequestedAt == null
                    && (s.Status != SubscriptionStatuses.Canceled || s.CanceledAt == null || s.CanceledAt > watched))
                .ToListAsync(cancellationToken);
            foreach (var row in rows)
            {
                row.SyncRequestedAt = now;
            }
            // A payment made once can be refunded or disputed for a while too
            var payments = await platform.SitePayments
                .Where(p => p.ProviderSubscriptionId == null && p.IsLive == live && p.SyncRequestedAt == null && p.PaidAt > watched)
                .ToListAsync(cancellationToken);
            foreach (var payment in payments)
            {
                payment.SyncRequestedAt = now;
            }
            if (rows.Count + payments.Count > 0)
            {
                await platform.SaveChangesAsync(cancellationToken);
            }

            var waiting = rows.Count + payments.Count > 0
                || await platform.SitePayments.AnyAsync(p => p.ProviderSubscriptionId == null && p.IsLive == live && p.SyncRequestedAt != null, cancellationToken)
                || await platform.SiteSubscriptions.AnyAsync(s => s.Kind == SiteBillingKinds.Subscription && s.IsLive == live && s.SyncRequestedAt != null, cancellationToken)
                || await platform.SiteOrders.AnyAsync(o => o.IsLive == live && o.Status == SiteOrderStatuses.Provisioned && o.ProviderSubscriptionId != null
                    && !platform.SiteSubscriptions.Any(s => s.ProviderSubscriptionId == o.ProviderSubscriptionId), cancellationToken);
            if (!waiting)
            {
                return false;
            }

            await queue.EnqueueAsync(new TenantJobMessage(tenant, TenantJobCatalog.SiteBillingSync), cancellationToken);
            return true;
        }
    }

    // ---- The weekly summary

    /// <summary>Once a week, outside any tenant: queues the summary for the tenant whose email settings send it</summary>
    public record EnqueueBillingSummaryCommand : IRequest<bool>;

    public class EnqueueBillingSummaryCommandHandler(ITenantJobQueue queue, IOptions<BillingSettings> options, IBillingGateway? gateway = null)
        : IRequestHandler<EnqueueBillingSummaryCommand, bool>
    {
        public async Task<bool> Handle(EnqueueBillingSummaryCommand request, CancellationToken cancellationToken)
        {
            var tenant = options.Value.SignupTenant?.Trim();
            if (gateway is not { IsConfigured: true } || string.IsNullOrEmpty(tenant))
            {
                return false;
            }

            await queue.EnqueueAsync(new TenantJobMessage(tenant, TenantJobCatalog.SiteBillingSummary), cancellationToken);
            return true;
        }
    }

    /// <summary>
    /// The queued job (TenantJobCatalog.SiteBillingSummary): emails the platform's owner the week's money and
    /// what is outstanding. Says nothing in a week with nothing to say and no site that pays.
    /// </summary>
    /// <returns>Whether an email was sent</returns>
    public record SendBillingSummaryCommand : IRequest<bool>;

    public class SendBillingSummaryCommandHandler(SiteBilling billing, PlatformContext platform, TimeProvider timeProvider,
        IEmailService? emailService = null, ITenantSettings<ResendSettings>? resendSettings = null) : IRequestHandler<SendBillingSummaryCommand, bool>
    {
        public async Task<bool> Handle(SendBillingSummaryCommand request, CancellationToken cancellationToken)
        {
            billing.EnsureSignupTenant();
            var to = resendSettings?.Value.ToEmailAddress;
            if (emailService == null || string.IsNullOrWhiteSpace(to) || !billing.ProviderReady)
            {
                return false;
            }

            var overview = await new GetBillingOverviewQueryHandler(billing, platform, timeProvider).Read(TimeSpan.FromDays(7), cancellationToken);
            if (overview.PayingSites == 0 && overview.PaidCents == 0 && overview.Attention.Count == 0)
            {
                return false;
            }

            var lines = new List<string>
            {
                $"The last 7 days{(overview.TestMode ? " (test mode, not real money)" : "")}:",
                $"Paid in: {SiteOrderEmails.Dollars(overview.PaidCents)} across {overview.Payments} payment{(overview.Payments == 1 ? "" : "s")}.",
                $"New sites: {overview.NewSites}. Ended: {overview.EndedSites}.",
                $"Sites paying now: {overview.PayingSites}, bringing in {SiteOrderEmails.Dollars(overview.MonthlyCents)} a month.",
            };
            if (overview.Attention.Count > 0)
            {
                lines.Add("Needs attention:");
                lines.AddRange(overview.Attention.Select(a => $"- {a.Site}: {a.Text}"));
            }

            await emailService.SendAsync(new OutgoingEmail(to, $"Billing this week: {SiteOrderEmails.Dollars(overview.PaidCents)} in",
                SiteOrderEmails.Paragraphs(lines), string.Join("\n\n", lines)), cancellationToken);
            return true;
        }
    }

    // ---- The back office, read only

    public static class BillingAttentionKinds
    {
        /// <summary>Paid for, and the site could not be made</summary>
        public const string Order = "order";
        public const string Unpaid = "unpaid";
        public const string PastDue = "past_due";
        public const string Dispute = "dispute";

        /// <summary>A site nobody pays for and nobody has said is free</summary>
        public const string Unbilled = "unbilled";
    }

    /// <param name="Kind">One of <see cref="BillingAttentionKinds"/></param>
    /// <param name="Site">The site's identifier</param>
    /// <param name="OrderId">The order to try again, for one of that kind</param>
    public record BillingAttentionItem(string Kind, string Site, string Text, DateTimeOffset? Since = null, Guid? OrderId = null);

    /// <param name="SiteStatus">The site's own status ("active", "suspended"...); null when the site is gone</param>
    /// <param name="Kind">One of SiteBillingKinds</param>
    /// <param name="Status">Stripe's word for the subscription; "complimentary" for a site that is never billed</param>
    public record SiteSubscriptionModel(string Site, string? SiteName, string? SiteStatus, string Kind, string? PlanKey, string? Interval, int AmountCents,
        string Status, DateTimeOffset? PaidThrough, bool CancelAtPeriodEnd, DateTimeOffset? StartedAt, DateTimeOffset? LastPaidAt, int LastPaidCents,
        DateTimeOffset? LastSyncedAt, string? ProviderSubscriptionId = null);

    /// <param name="Claimed">Its buyer has signed in and taken the site</param>
    /// <param name="DomainConnected">The site answers on a domain of its own, not only on its address under the platform's</param>
    /// <param name="Published">The site has been published at least once</param>
    public record SiteOrderModelRow(Guid Id, DateTimeOffset CreatedAt, string SiteName, string Identifier, string OwnerName, string OwnerEmail,
        string PlanKey, string Interval, int SetupCents, int RecurringCents, string Status, string? Problem, int Attempts, string? DomainNote,
        bool Claimed, bool Published, string Kind = SiteOrderKinds.Signup, bool DomainConnected = false, string? Description = null)
    {
        // A buyer's name and address
        public override string ToString() => $"{nameof(SiteOrderModelRow)} {{ Id = {Id}, Status = {Status} }}";
    }

    /// <param name="TestMode">Everything here was paid with Stripe's test cards: none of it is real money</param>
    /// <param name="PayingSites">Sites whose subscription is in good standing or being retried</param>
    /// <param name="MonthlyCents">What they bring in each month, a year's price spread over twelve</param>
    /// <param name="PaidCents">Paid in over the period, less what was given back</param>
    /// <param name="LastHeardAt">When Stripe last sent word about any subscription; null when it never has</param>
    public record BillingOverviewModel(bool ProviderAvailable, bool TestMode, int PayingSites, int MonthlyCents, int PaidCents, int Payments,
        int NewSites, int EndedSites, DateTimeOffset? LastHeardAt, IReadOnlyList<BillingAttentionItem> Attention,
        IReadOnlyList<SiteSubscriptionModel> Subscriptions, IReadOnlyList<SiteOrderModelRow> Orders);

    /// <summary>Everything the Billing page shows, over the last 30 days, in one answer</summary>
    [RequiresPlatformAdmin]
    public record GetBillingOverviewQuery : IRequest<BillingOverviewModel>;

    public class GetBillingOverviewQueryHandler(SiteBilling billing, PlatformContext platform, TimeProvider timeProvider)
        : IRequestHandler<GetBillingOverviewQuery, BillingOverviewModel>
    {
        public Task<BillingOverviewModel> Handle(GetBillingOverviewQuery request, CancellationToken cancellationToken) =>
            Read(TimeSpan.FromDays(30), cancellationToken);

        /// <summary>Also read by the weekly summary, over its own seven days</summary>
        public async Task<BillingOverviewModel> Read(TimeSpan period, CancellationToken cancellationToken)
        {
            var now = timeProvider.GetUtcNow();
            var since = now - period;
            var live = billing.IsLive;

            // Nobody pays for a sandbox, and nobody is missing for not doing so
            var tenants = await platform.Tenants.AsNoTracking().Where(t => t.SandboxOf == null).ToListAsync(cancellationToken);
            var rows = await platform.SiteSubscriptions.AsNoTracking()
                .Where(s => s.Kind == SiteBillingKinds.Complimentary || s.IsLive == live)
                .ToListAsync(cancellationToken);
            var payments = await platform.SitePayments.AsNoTracking().Where(p => p.IsLive == live).ToListAsync(cancellationToken);
            var orders = await platform.SiteOrders.AsNoTracking().Where(o => o.IsLive == live)
                .OrderByDescending(o => o.CreatedAt).Take(200).ToListAsync(cancellationToken);

            var subscriptions = rows.Where(r => r.Kind == SiteBillingKinds.Subscription).ToList();
            var paying = subscriptions.Where(s => SubscriptionStatuses.IsPaying(s.Status) || s.Status == SubscriptionStatuses.PastDue).ToList();
            var paid = payments.Where(p => p.PaidAt >= since).ToList();

            // ---- What needs a person
            var attention = new List<BillingAttentionItem>();
            attention.AddRange(orders.Where(o => o.Status == SiteOrderStatuses.NeedsAttention)
                .Select(o => new BillingAttentionItem(BillingAttentionKinds.Order, o.Identifier,
                    $"Paid for by {o.OwnerName} and the site could not be made: {o.Problem}", o.PaidAt, o.SiteOrderId)));
            attention.AddRange(subscriptions.Where(s => s.Status == SubscriptionStatuses.Unpaid)
                .Select(s => new BillingAttentionItem(BillingAttentionKinds.Unpaid, s.TenantIdentifier, "Stripe has given up collecting its payment.", s.CurrentPeriodEnd)));
            attention.AddRange(subscriptions.Where(s => s.Status == SubscriptionStatuses.PastDue)
                .Select(s => new BillingAttentionItem(BillingAttentionKinds.PastDue, s.TenantIdentifier, "A payment failed. Stripe is retrying it and has emailed its owner.", s.CurrentPeriodEnd)));
            attention.AddRange(payments.Where(p => p.IsDisputed)
                .Select(p => new BillingAttentionItem(BillingAttentionKinds.Dispute, p.TenantIdentifier,
                    $"A payment of {SiteOrderEmails.Dollars(p.AmountPaidCents)} was disputed. Answer it in Stripe's dashboard.", p.PaidAt)));

            var covered = rows.Where(r => r.Kind == SiteBillingKinds.Complimentary || !SubscriptionStatuses.IsOver(r.Status))
                .Select(r => r.TenantIdentifier).ToHashSet(StringComparer.OrdinalIgnoreCase);
            attention.AddRange(tenants.Where(t => t.Status != TenantStatusNames.Deleting && !covered.Contains(t.Identifier ?? string.Empty))
                .OrderBy(t => t.Identifier)
                .Select(t => new BillingAttentionItem(BillingAttentionKinds.Unbilled, t.Identifier!, "Nobody pays for this site, and it isn't marked as free.")));

            // ---- Every site and how it is paid for
            var models = rows
                .OrderBy(r => r.TenantIdentifier, StringComparer.OrdinalIgnoreCase).ThenByDescending(r => r.SiteSubscriptionId)
                .Select(r =>
                {
                    var tenant = tenants.FirstOrDefault(t => string.Equals(t.Identifier, r.TenantIdentifier, StringComparison.OrdinalIgnoreCase));
                    // Of the same site as well: one marked as free has no subscription, and neither has a payment made once
                    var last = payments.Where(p => p.ProviderSubscriptionId == r.ProviderSubscriptionId && p.PaidAt != null
                            && string.Equals(p.TenantIdentifier, r.TenantIdentifier, StringComparison.OrdinalIgnoreCase))
                        .OrderByDescending(p => p.PaidAt).FirstOrDefault();
                    return new SiteSubscriptionModel(r.TenantIdentifier, tenant?.Name, tenant?.Status, r.Kind, r.PlanKey, r.Interval, r.AmountCents,
                        r.Status, r.CurrentPeriodEnd, r.CancelAtPeriodEnd, r.StartedAt, last?.PaidAt, last?.AmountPaidCents ?? 0, r.LastSyncedAt,
                        r.ProviderSubscriptionId);
                }).ToList();

            // ---- Sign-ups, and how far each new site has got
            var made = orders.Where(o => o.TenantIdentifier != null).Select(o => o.TenantIdentifier!).ToList();
            var madeIds = tenants.Where(t => made.Contains(t.Identifier ?? string.Empty)).Select(t => t.Id!).ToList();
            var claimed = await platform.TenantMemberships.AsNoTracking()
                .Where(m => madeIds.Contains(m.TenantId) && m.Subject != null).Select(m => m.TenantId).Distinct().ToListAsync(cancellationToken);
            var ownDomain = await platform.TenantDomains.AsNoTracking()
                .Where(d => madeIds.Contains(d.TenantId) && d.Kind == TenantDomainKinds.Custom && d.Status == TenantDomainStatuses.Active)
                .Select(d => d.TenantId).Distinct().ToListAsync(cancellationToken);

            var orderRows = orders.Select(o =>
            {
                var tenant = o.TenantIdentifier == null ? null : tenants.FirstOrDefault(t => t.Identifier == o.TenantIdentifier);
                return new SiteOrderModelRow(o.SiteOrderId, o.CreatedAt, o.SiteName, o.Identifier, o.OwnerName, o.OwnerEmail, o.PlanKey, o.Interval,
                    o.SetupCents, o.RecurringCents, o.Status, o.Problem, o.Attempts, o.DomainNote,
                    tenant != null && claimed.Contains(tenant.Id!), tenant?.ContentVersion != null, o.Kind,
                    tenant != null && ownDomain.Contains(tenant.Id!), o.Description);
            }).ToList();

            return new BillingOverviewModel(billing.ProviderReady, billing.ProviderReady && !live,
                paying.Count, paying.Sum(SiteBilling.MonthlyCents),
                paid.Sum(p => Math.Max(0, p.AmountPaidCents - p.RefundedCents)), paid.Count,
                subscriptions.Count(s => s.StartedAt >= since),
                subscriptions.Count(s => s.Status == SubscriptionStatuses.Canceled && s.CanceledAt >= since),
                subscriptions.Select(s => s.LastEventAt).Max(), attention, models, orderRows);
        }
    }

    /// <param name="InvoiceUrl">Stripe's own page for the invoice</param>
    /// <param name="Id">What to name the payment by when giving it back</param>
    /// <param name="Description">What a payment made once was for; null for a subscription's bill</param>
    public record SitePaymentModel(string? Number, string Status, int AmountDueCents, int AmountPaidCents, int RefundedCents, bool IsDisputed,
        string? Reason, DateTimeOffset InvoicedAt, DateTimeOffset? PaidAt, string? InvoiceUrl, int Id = 0, string? Description = null);

    /// <summary>Every bill for one site, newest first</summary>
    [RequiresPlatformAdmin]
    public record GetSitePaymentsQuery(string? Identifier) : IRequest<List<SitePaymentModel>>;

    public class GetSitePaymentsQueryHandler(PlatformContext platform, SiteBilling billing) : IRequestHandler<GetSitePaymentsQuery, List<SitePaymentModel>>
    {
        public async Task<List<SitePaymentModel>> Handle(GetSitePaymentsQuery request, CancellationToken cancellationToken)
        {
            var identifier = TenantIdentifiers.Normalize(request.Identifier);
            var live = billing.IsLive;
            return await platform.SitePayments.AsNoTracking()
                .Where(p => p.TenantIdentifier == identifier && p.IsLive == live)
                .OrderByDescending(p => p.InvoicedAt)
                .Select(p => new SitePaymentModel(p.Number, p.Status, p.AmountDueCents, p.AmountPaidCents, p.RefundedCents, p.IsDisputed,
                    p.Reason, p.InvoicedAt, p.PaidAt, p.InvoiceUrl, p.SitePaymentId, p.Description))
                .ToListAsync(cancellationToken);
        }
    }

    // ---- The two things the back office can do before step 5

    /// <summary>
    /// Says a site is never billed (the platform's own sites, a gift), or takes that back. A site marked this
    /// way is never suspended for not paying, and is not listed as unbilled.
    /// </summary>
    [RequiresPlatformAdmin]
    public record SetSiteComplimentaryCommand(string? Identifier, bool Complimentary) : IRequest;

    public class SetSiteComplimentaryCommandHandler(PlatformContext platform, IClaimsPrincipalAccessor claimsPrincipalAccessor, TimeProvider timeProvider)
        : IRequestHandler<SetSiteComplimentaryCommand>
    {
        public async Task Handle(SetSiteComplimentaryCommand request, CancellationToken cancellationToken)
        {
            var identifier = TenantIdentifiers.Normalize(request.Identifier);
            if (!await platform.Tenants.AnyAsync(t => t.Identifier == identifier && t.SandboxOf == null, cancellationToken))
            {
                throw new NotFoundException("Site", identifier);
            }

            var actor = claimsPrincipalAccessor.UserId ?? "system";
            var now = timeProvider.GetUtcNow();
            var marks = await platform.SiteSubscriptions
                .Where(s => s.TenantIdentifier == identifier && s.Kind == SiteBillingKinds.Complimentary).ToListAsync(cancellationToken);

            var changed = request.Complimentary ? marks.Count == 0 : marks.Count > 0;
            if (changed)
            {
                // On the record with everything else a person does to how a site is paid for
                platform.BillingActions.Add(PlatformContext.Stamp(new BillingAction
                {
                    TenantIdentifier = identifier,
                    Action = BillingActionKinds.Complimentary,
                    Detail = request.Complimentary ? "Marked as free: never billed, never suspended for not paying" : "No longer marked as free",
                    ActorName = claimsPrincipalAccessor.UserName,
                }, actor, now));
            }

            if (request.Complimentary && marks.Count == 0)
            {
                platform.SiteSubscriptions.Add(PlatformContext.Stamp(new SiteSubscription
                {
                    TenantIdentifier = identifier,
                    Kind = SiteBillingKinds.Complimentary,
                    Status = SiteBillingKinds.Complimentary,
                    IsLive = true,
                    StartedAt = now,
                }, actor, now));
            }
            else if (!request.Complimentary)
            {
                foreach (var mark in marks)
                {
                    mark.IsDeleted = true;
                    mark.ModifiedByUserId = actor;
                    mark.ModifiedAt = now;
                }
            }

            await platform.SaveChangesAsync(cancellationToken);
        }
    }

    /// <summary>
    /// Tries again to make the site of an order that was paid and is waiting for a person: its count of
    /// tries starts over and the settling job is queued.
    /// </summary>
    [RequiresPlatformAdmin]
    public record RetrySiteOrderCommand(Guid Id) : IRequest;

    public class RetrySiteOrderCommandHandler(PlatformContext platform, ITenantJobQueue queue, IOptions<BillingSettings> options, TimeProvider timeProvider)
        : IRequestHandler<RetrySiteOrderCommand>
    {
        public async Task Handle(RetrySiteOrderCommand request, CancellationToken cancellationToken)
        {
            var order = await platform.SiteOrders.FirstOrDefaultAsync(o => o.SiteOrderId == request.Id, cancellationToken)
                ?? throw new NotFoundException("Order", request.Id.ToString());
            if (order.Status != SiteOrderStatuses.NeedsAttention)
            {
                throw new ConflictException("That order isn't waiting to be tried again.");
            }

            var tenant = options.Value.SignupTenant?.Trim();
            if (string.IsNullOrEmpty(tenant))
            {
                throw new ConflictException("This platform has no site that sells sites, so there is nothing to make the order's site.");
            }

            order.Attempts = 0;
            order.ModifiedAt = timeProvider.GetUtcNow();
            await platform.SaveChangesAsync(cancellationToken);
            await queue.EnqueueAsync(new TenantJobMessage(tenant, TenantJobCatalog.SiteOrderSettle), cancellationToken);
        }
    }
}
