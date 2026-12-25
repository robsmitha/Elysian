using System.Text.Json.Serialization;
using Elysian.Application.Features.Platform;
using Elysian.Application.Features.SiteContent;
using Elysian.Application.Interfaces;
using Elysian.Domain.Data;
using Elysian.Domain.Platforms;
using Elysian.Domain.Security;
using Elysian.Infrastructure.Context;
using Elysian.Infrastructure.Settings;
using FluentValidation;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Elysian.Application.Features.Billing
{
    // ---- The sign-up page. Anonymous by design: these arrive from the public site that sells sites.

    /// <summary>
    /// Whether whoever is asking may buy a site, and what there is to buy. Says nothing of the plans to
    /// someone who may not.
    /// </summary>
    /// <param name="PreviewKey">The key from the owner's private link, when the page was opened with one</param>
    /// <param name="Platform">The kind of site the page sells: "stays", or nothing for photography</param>
    public record GetSignupStateQuery(string? PreviewKey = null, string? Platform = null) : IRequest<SignupStateModel>
    {
        public override string ToString() => nameof(GetSignupStateQuery);
    }

    public class GetSignupStateQueryHandler(SiteOrders orders) : IRequestHandler<GetSignupStateQuery, SignupStateModel>
    {
        public async Task<SignupStateModel> Handle(GetSignupStateQuery request, CancellationToken cancellationToken)
        {
            orders.EnsureSignupTenant();
            return await orders.StateAsync(request.PreviewKey, cancellationToken, request.Platform);
        }
    }

    /// <summary>Whether a name is free for a new site, asked as it is typed. Hosts should rate limit it per client.</summary>
    /// <param name="Platform">The kind of site, which decides the address shown: "stays", or nothing for photography</param>
    public record CheckSiteAddressQuery(string? Name, string? PreviewKey = null, string? Platform = null) : IRequest<SiteAddressModel>
    {
        public override string ToString() => nameof(CheckSiteAddressQuery);
    }

    public class CheckSiteAddressQueryHandler(SiteOrders orders) : IRequestHandler<CheckSiteAddressQuery, SiteAddressModel>
    {
        public async Task<SiteAddressModel> Handle(CheckSiteAddressQuery request, CancellationToken cancellationToken)
        {
            orders.EnsureSignupTenant();
            // Which names are taken is only for someone who could take one
            if (!await orders.MayBuyAsync(request.PreviewKey, cancellationToken))
            {
                throw SiteOrders.Invalid(nameof(request.Name), StartSiteOrderCommandHandler.NotOpen);
            }

            return await orders.CheckAddressAsync(request.Name, cancellationToken, platformKey: request.Platform);
        }
    }

    /// <summary>
    /// The sign-up form: holds the site's name and answers with the payment page to send the buyer to.
    /// Protected by a honeypot (<see cref="Website"/>) and human verification (<see cref="TurnstileToken"/>).
    /// Hosts should also rate limit it per client. Nothing is made and nobody is charged here.
    /// </summary>
    /// <param name="Identifier">The name the site will have, and the first part of its address</param>
    /// <param name="Name">The buyer's own name</param>
    /// <param name="DomainNote">A domain they own or want, in their own words. Optional.</param>
    /// <param name="Samples">Start the site with sample content, so it looks finished from the first visit</param>
    /// <param name="Specialty">What they mostly photograph, which decides the samples. One this host doesn't know gets its usual ones.</param>
    /// <param name="City">Where they work, for the sample wording. Optional.</param>
    /// <param name="Template">The shared template they chose to start with, from a template's preview. Left out, the platform's default.</param>
    public record StartSiteOrderCommand(
        string? Plan,
        string? Interval,
        string? SiteName,
        string? Identifier,
        string? Name,
        string? Email,
        string? DomainNote,
        bool AcceptTerms,
        string? TurnstileToken,
        string? Website = null,
        string? PreviewKey = null,
        bool Samples = false,
        string? Specialty = null,
        string? City = null,
        string? Template = null) : IRequest<StartedSiteOrder>
    {
        /// <summary>Caller's IP, passed to the verification provider. Set by the host, never read from the request body.</summary>
        [JsonIgnore]
        public string? RemoteIp { get; init; }

        /// <summary>Honeypot: hidden from people, so anything filled in here came from a bot</summary>
        public bool IsBot => !string.IsNullOrWhiteSpace(Website);

        // Keeps the buyer's details, the single-use token and the preview key out of request logging
        public override string ToString() => $"{nameof(StartSiteOrderCommand)} {{ Plan = {Plan}, Interval = {Interval}, IsBot = {IsBot} }}";
    }

    /// <param name="templates">The templates this host draws sites with. A host given none offers no choice of template.</param>
    public class StartSiteOrderCommandValidator : AbstractValidator<StartSiteOrderCommand>
    {
        public const string TemplateUnavailable = "That template isn't available. Choose another.";

        public StartSiteOrderCommandValidator(SiteTemplateCatalog? templates = null)
        {
            // Bots get a quiet answer from the handler rather than a list of what to fix
            When(v => !v.IsBot, () =>
            {
                RuleFor(v => v.Plan)
                    .Must(p => SitePlanCatalog.Find(p) != null).WithMessage("Please choose a plan.");
                RuleFor(v => v.Interval)
                    .Must(i => BillingIntervals.Find(i) != null).WithMessage("Please choose monthly or yearly.");
                RuleFor(v => v.SiteName)
                    .NotEmpty().WithMessage("Please enter your site's name.")
                    .MaximumLength(100).WithMessage("The site's name must be 100 characters or fewer.");
                RuleFor(v => v.Identifier)
                    .Must(i => TenantIdentifiers.IsWellFormed(TenantIdentifiers.Normalize(i)))
                    .WithMessage("Use 3 to 63 lowercase letters, digits and dashes, starting and ending with a letter or digit.")
                    .Must(i => !TenantIdentifiers.IsReserved(TenantIdentifiers.Normalize(i)))
                    .WithMessage("That name is reserved. Please choose another.");
                RuleFor(v => v.Name)
                    .NotEmpty().WithMessage("Please enter your name.")
                    .MaximumLength(200).WithMessage("Your name must be 200 characters or fewer.");
                RuleFor(v => v.Email)
                    .NotEmpty().WithMessage("Please enter your email.")
                    .EmailAddress().WithMessage("Please enter a valid email address.")
                    .MaximumLength(320).WithMessage("Email must be 320 characters or fewer.");
                RuleFor(v => v.DomainNote)
                    .MaximumLength(500).WithMessage("The note about your domain must be 500 characters or fewer.");
                RuleFor(v => v.Specialty)
                    .MaximumLength(32).WithMessage("Please choose what you mostly photograph from the list.");
                RuleFor(v => v.City)
                    .MaximumLength(40).WithMessage("The city must be 40 characters or fewer.");
                // Checked now, while the buyer can still choose another, rather than once they have paid
                RuleFor(v => v.Template)
                    // One of the plan's own kind: a stays site is never started on a photographer's template
                    .Must((v, t) => templates?.Latest(SiteOrders.TemplateKeyOf(t), SitePlanCatalog.Find(v.Plan)?.Platform ?? PlatformNames.Photography) != null).WithMessage(TemplateUnavailable)
                    .When(v => SiteOrders.TemplateKeyOf(v.Template) != null);
                RuleFor(v => v.AcceptTerms)
                    .Equal(true).WithMessage("Please agree to the terms to continue.");
                RuleFor(v => v.TurnstileToken)
                    .NotEmpty().WithMessage("Please complete the verification.");
            });
        }
    }

    public class StartSiteOrderCommandHandler(SiteOrders orders, IHumanVerificationService humanVerificationService,
        IOptions<BillingSettings> options, ILogger<StartSiteOrderCommandHandler> logger) : IRequestHandler<StartSiteOrderCommand, StartedSiteOrder>
    {
        public const string NotOpen = "Sign-up isn't open yet. Please get in touch and we'll set your site up with you.";

        public async Task<StartedSiteOrder> Handle(StartSiteOrderCommand request, CancellationToken cancellationToken)
        {
            orders.EnsureSignupTenant();

            if (request.IsBot)
            {
                logger.LogInformation("Sign-up dropped by honeypot");
                return new StartedSiteOrder(options.Value.Page(SiteOrderLinks.StartPath));
            }

            if (!await orders.MayBuyAsync(request.PreviewKey, cancellationToken))
            {
                throw SiteOrders.Invalid(nameof(request.Plan), NotOpen);
            }

            if (!await humanVerificationService.VerifyAsync(request.TurnstileToken!, request.RemoteIp, cancellationToken))
            {
                throw SiteOrders.Invalid(nameof(request.TurnstileToken), "We couldn't verify you're human. Please complete the verification again and resubmit.");
            }

            var (_, _, checkoutUrl) = await orders.StartAsync(request, cancellationToken);
            return new StartedSiteOrder(checkoutUrl);
        }
    }

    /// <summary>
    /// What became of an order, for the page its buyer lands on. It asks Stripe first, so the page never
    /// depends on Stripe's own word having arrived, and it is what makes the site when it gets there first.
    /// </summary>
    /// <param name="Token">From the buyer's own link. Whoever holds it may see the order and the way in to its site.</param>
    public record CheckSiteOrderCommand(string? Token) : IRequest<SiteOrderModel>
    {
        public override string ToString() => nameof(CheckSiteOrderCommand);
    }

    public class CheckSiteOrderCommandHandler(SiteOrders orders, ILogger<CheckSiteOrderCommandHandler> logger)
        : IRequestHandler<CheckSiteOrderCommand, SiteOrderModel>
    {
        public async Task<SiteOrderModel> Handle(CheckSiteOrderCommand request, CancellationToken cancellationToken)
        {
            orders.EnsureSignupTenant();
            var order = await orders.FindAsync(request.Token, cancellationToken) ?? throw new Exceptions.NotFoundException("Order", "that link");

            try
            {
                await orders.SettleAsync(order, cancellationToken);
            }
            catch (PaymentGatewayException ex)
            {
                // The page shows what is known and asks again shortly
                logger.LogWarning(ex, "Order {Order}: Stripe couldn't be asked about it", order.SiteOrderId);
            }

            return orders.Model(order, request.Token!);
        }
    }

    /// <summary>The buyer came back from the payment page without paying: the page is closed and the name is free</summary>
    public record CancelSiteOrderCommand(string? Token) : IRequest<SiteOrderModel>
    {
        public override string ToString() => nameof(CancelSiteOrderCommand);
    }

    public class CancelSiteOrderCommandHandler(SiteOrders orders, ILogger<CancelSiteOrderCommandHandler> logger)
        : IRequestHandler<CancelSiteOrderCommand, SiteOrderModel>
    {
        public async Task<SiteOrderModel> Handle(CancelSiteOrderCommand request, CancellationToken cancellationToken)
        {
            orders.EnsureSignupTenant();
            var order = await orders.FindAsync(request.Token, cancellationToken) ?? throw new Exceptions.NotFoundException("Order", "that link");

            try
            {
                await orders.CancelAsync(order, cancellationToken);
            }
            catch (PaymentGatewayException ex)
            {
                // Left as it is: its payment page runs out on its own, and the sweep closes it then
                logger.LogWarning(ex, "Order {Order}: its payment page couldn't be closed", order.SiteOrderId);
            }

            return orders.Model(order, request.Token!);
        }
    }

    // ---- A bill for a site that already exists, from the link its owner was sent

    public static class SiteBillStates
    {
        public const string Open = "open";
        public const string Paid = "paid";

        /// <summary>Its link has run out</summary>
        public const string Closed = "closed";
    }

    /// <param name="State">One of <see cref="SiteBillStates"/></param>
    /// <param name="Interval">"monthly", "yearly" or "once"</param>
    /// <param name="Description">What a bill paid once is for</param>
    public record SiteBillModel(string State, string SiteName, string Interval, int RecurringCents, int SetupCents, bool TestMode, string? Description = null);

    /// <summary>What a bill is for, for the page its link leads to. Whoever holds the link may see it.</summary>
    public record GetSiteBillQuery(string? Token) : IRequest<SiteBillModel>
    {
        public override string ToString() => nameof(GetSiteBillQuery);
    }

    public class GetSiteBillQueryHandler(SiteOrders orders, TimeProvider timeProvider) : IRequestHandler<GetSiteBillQuery, SiteBillModel>
    {
        public async Task<SiteBillModel> Handle(GetSiteBillQuery request, CancellationToken cancellationToken)
        {
            orders.EnsureSignupTenant();
            var order = await orders.FindAsync(request.Token, cancellationToken);
            if (order is not { Kind: SiteOrderKinds.Bill })
            {
                throw new Exceptions.NotFoundException("Bill", "that link");
            }

            var state = order.Status switch
            {
                SiteOrderStatuses.Offered or SiteOrderStatuses.Pending => order.OfferEndsAt > timeProvider.GetUtcNow() || order.Status == SiteOrderStatuses.Pending
                    ? SiteBillStates.Open
                    : SiteBillStates.Closed,
                SiteOrderStatuses.Closed => SiteBillStates.Closed,
                _ => SiteBillStates.Paid,
            };
            return new SiteBillModel(state, order.SiteName, order.Interval, order.RecurringCents, order.SetupCents, !order.IsLive, order.Description);
        }
    }

    /// <summary>The bill's payer pressed the button: answers with Stripe's page to pay on</summary>
    public record StartSiteBillCommand(string? Token) : IRequest<StartedSiteOrder>
    {
        public override string ToString() => nameof(StartSiteBillCommand);
    }

    public class StartSiteBillCommandHandler(SiteOrders orders, ILogger<StartSiteBillCommandHandler> logger) : IRequestHandler<StartSiteBillCommand, StartedSiteOrder>
    {
        public async Task<StartedSiteOrder> Handle(StartSiteBillCommand request, CancellationToken cancellationToken)
        {
            orders.EnsureSignupTenant();
            var order = await orders.FindAsync(request.Token, cancellationToken) ?? throw new Exceptions.NotFoundException("Bill", "that link");

            try
            {
                return new StartedSiteOrder(await orders.StartBillAsync(order, request.Token!, cancellationToken));
            }
            catch (PaymentGatewayException ex)
            {
                logger.LogError(ex, "Order {Order}: the payment page for its bill could not be made", order.SiteOrderId);
                throw SiteOrders.Invalid("Bill", "The payment page couldn't be opened. Please try again in a moment.");
            }
        }
    }

    // ---- The queue

    /// <param name="Settled">How many orders were looked at</param>
    /// <param name="Failed">How many of them Stripe couldn't be asked about</param>
    public record SettledSiteOrders(int Settled, int Failed);

    /// <summary>
    /// The queued job (TenantJobCatalog.SiteOrderSettle): settles every order still waiting to be paid, and
    /// every one with part of its site still to make. Stripe's events say only that something happened to
    /// some order; this asks Stripe what.
    /// </summary>
    public record SettleSiteOrdersCommand : IRequest<SettledSiteOrders>;

    public class SettleSiteOrdersCommandHandler(SiteOrders orders, PlatformContext platform, TimeProvider timeProvider,
        ILogger<SettleSiteOrdersCommandHandler> logger) : IRequestHandler<SettleSiteOrdersCommand, SettledSiteOrders>
    {
        public async Task<SettledSiteOrders> Handle(SettleSiteOrdersCommand request, CancellationToken cancellationToken)
        {
            orders.EnsureSignupTenant();
            if (!orders.ProviderReady)
            {
                return new SettledSiteOrders(0, 0);
            }

            var live = orders.IsLive;
            var ids = await platform.SiteOrders.AsNoTracking()
                .Where(o => o.IsLive == live && o.Status == SiteOrderStatuses.Pending && o.CheckoutId != null)
                .Select(o => o.SiteOrderId)
                .Union(orders.Due(timeProvider.GetUtcNow()).Select(o => o.SiteOrderId))
                .ToListAsync(cancellationToken);

            var failed = 0;
            foreach (var id in ids)
            {
                // Each order starts from what is saved, with nothing left over from the one before
                platform.ChangeTracker.Clear();
                var order = await platform.SiteOrders.FirstOrDefaultAsync(o => o.SiteOrderId == id, cancellationToken);
                if (order == null)
                {
                    continue;
                }

                try
                {
                    await orders.SettleAsync(order, cancellationToken);
                }
                catch (PaymentGatewayException ex)
                {
                    failed++;
                    logger.LogWarning(ex, "Order {Order}: Stripe couldn't be asked about it", id);
                }
            }

            if (failed > 0)
            {
                // Thrown so the queue runs the job again: settling twice is safe, and never settling is not
                throw new InvalidOperationException($"{failed} of {ids.Count} orders couldn't be settled because Stripe couldn't be asked.");
            }

            return new SettledSiteOrders(ids.Count, failed);
        }
    }

    /// <summary>
    /// The sweep, run every few minutes outside any tenant: queues the settling job when some order's payment
    /// page has run out, or some paid order's site is not finished, in case Stripe's event never came.
    /// Queues nothing when there is nothing to do.
    /// </summary>
    /// <returns>Whether the job was queued</returns>
    public record EnqueueDueSiteOrdersCommand : IRequest<bool>;

    public class EnqueueDueSiteOrdersCommandHandler(PlatformContext platform, ITenantJobQueue queue, TimeProvider timeProvider,
        IOptions<BillingSettings> options, IBillingGateway? gateway = null) : IRequestHandler<EnqueueDueSiteOrdersCommand, bool>
    {
        public async Task<bool> Handle(EnqueueDueSiteOrdersCommand request, CancellationToken cancellationToken)
        {
            var settings = options.Value;
            if (gateway is not { IsConfigured: true } || string.IsNullOrWhiteSpace(settings.SignupTenant))
            {
                return false;
            }

            var due = await SiteOrders.Due(platform, timeProvider.GetUtcNow(), gateway.IsLive, settings).AsNoTracking().AnyAsync(cancellationToken);
            if (!due)
            {
                return false;
            }

            await queue.EnqueueAsync(new TenantJobMessage(settings.SignupTenant.Trim(), TenantJobCatalog.SiteOrderSettle), cancellationToken);
            return true;
        }
    }

    /// <summary>
    /// An event Stripe posted about the platform's own account. It is believed only once its signature checks
    /// out, and even then only as a nudge: the settling job is queued, and that asks Stripe what happened.
    /// </summary>
    public record HandleBillingEventCommand(string Payload, string? Signature) : IRequest<WebhookResult>
    {
        public override string ToString() => nameof(HandleBillingEventCommand);
    }

    public class HandleBillingEventCommandHandler(ITenantJobQueue queue, IOptions<BillingSettings> options,
        ILogger<HandleBillingEventCommandHandler> logger, IBillingGateway? gateway = null, PlatformContext? platform = null,
        TimeProvider? timeProvider = null) : IRequestHandler<HandleBillingEventCommand, WebhookResult>
    {
        /// <summary>
        /// The events that are followed, and the job each one queues. An order's events mean it may have been
        /// paid, or its page closed. The rest mean something about a subscription or one of its bills may
        /// have changed.
        /// </summary>
        public static readonly IReadOnlyDictionary<string, string> Handled = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["checkout.session.completed"] = TenantJobCatalog.SiteOrderSettle,
            ["checkout.session.expired"] = TenantJobCatalog.SiteOrderSettle,
            ["checkout.session.async_payment_succeeded"] = TenantJobCatalog.SiteOrderSettle,
            ["checkout.session.async_payment_failed"] = TenantJobCatalog.SiteOrderSettle,
            ["invoice.paid"] = TenantJobCatalog.SiteBillingSync,
            ["invoice.payment_failed"] = TenantJobCatalog.SiteBillingSync,
            ["customer.subscription.updated"] = TenantJobCatalog.SiteBillingSync,
            ["customer.subscription.deleted"] = TenantJobCatalog.SiteBillingSync,
            ["charge.refunded"] = TenantJobCatalog.SiteBillingSync,
            ["charge.dispute.created"] = TenantJobCatalog.SiteBillingSync,
        };

        public async Task<WebhookResult> Handle(HandleBillingEventCommand request, CancellationToken cancellationToken)
        {
            var billingEvent = gateway?.ReadEvent(request.Payload, request.Signature);
            if (billingEvent == null)
            {
                logger.LogWarning("An event claiming to be from Stripe was refused: its signature didn't check out");
                return WebhookResult.Rejected;
            }

            // A sandbox event reaching a live deployment (or the other way round), one about a connected
            // account, or one of a kind nothing here follows: received, and nothing to do
            var tenant = options.Value.SignupTenant?.Trim();
            if (billingEvent.IsLive != gateway!.IsLive || !billingEvent.OwnAccount || !Handled.TryGetValue(billingEvent.Type, out var job) || string.IsNullOrEmpty(tenant))
            {
                return WebhookResult.Accepted;
            }

            if (job == TenantJobCatalog.SiteBillingSync)
            {
                // Which subscription it is about is all that is taken from the event: it is marked, and the
                // job asks Stripe what is true of it. One about nobody's subscription here needs no job.
                if (platform == null || !await MarkAsync(billingEvent, cancellationToken))
                {
                    return WebhookResult.Accepted;
                }
            }

            // A failure here is thrown, so Stripe is told and sends the event again
            await queue.EnqueueAsync(new TenantJobMessage(tenant, job), cancellationToken);
            logger.LogInformation("Stripe event {Event} ({Type}): queued {Job}", billingEvent.Id, billingEvent.Type, job);
            return WebhookResult.Accepted;
        }

        /// <returns>False when the event is about no subscription recorded here</returns>
        private async Task<bool> MarkAsync(BillingEvent billingEvent, CancellationToken cancellationToken)
        {
            // A refund or a dispute of a payment made once, which no subscription will lead to
            if (billingEvent.PaymentId is { } paymentId && await platform!.SitePayments
                .FirstOrDefaultAsync(p => p.ProviderInvoiceId == paymentId && p.ProviderSubscriptionId == null && p.IsLive == billingEvent.IsLive, cancellationToken) is { } payment)
            {
                payment.SyncRequestedAt ??= (timeProvider ?? TimeProvider.System).GetUtcNow();
                await platform.SaveChangesAsync(cancellationToken);
                return true;
            }

            var subscription = billingEvent.SubscriptionId;
            var customer = billingEvent.CustomerId;
            if (subscription == null && customer == null)
            {
                return false;
            }

            var live = billingEvent.IsLive;
            var rows = await platform!.SiteSubscriptions
                .Where(s => s.Kind == SiteBillingKinds.Subscription && s.IsLive == live
                    && ((subscription != null && s.ProviderSubscriptionId == subscription) || (subscription == null && s.ProviderCustomerId == customer)))
                .ToListAsync(cancellationToken);
            if (rows.Count == 0)
            {
                // No record, but an order here made a site with this subscription: one bought before these
                // records were kept, or whose record could not be saved with it. The job gives it its
                // record, marked, and then asks Stripe. Without this its events would go unheard until the
                // daily look. A site still being made needs nothing: its record is made marked.
                return await platform.SiteOrders.AnyAsync(o => o.IsLive == live && o.Status == SiteOrderStatuses.Provisioned
                    && ((subscription != null && o.ProviderSubscriptionId == subscription) || (subscription == null && o.ProviderCustomerId == customer)),
                    cancellationToken);
            }

            var now = (timeProvider ?? TimeProvider.System).GetUtcNow();
            foreach (var row in rows)
            {
                row.SyncRequestedAt ??= now;
                row.LastEventAt = now;
            }
            await platform.SaveChangesAsync(cancellationToken);
            return true;
        }
    }

    // ---- The platform's owner

    /// <param name="Mode">"closed", "preview" or "open": who may buy a site right now</param>
    /// <param name="HasPreviewLink">A private link to the sign-up page has been made, and still works</param>
    public record SignupSettingsModel(string Mode, bool HasPreviewLink);

    [RequiresPlatformAdmin]
    public record GetSignupSettingsQuery : IRequest<SignupSettingsModel>;

    public class GetSignupSettingsQueryHandler(SiteOrders orders, PlatformContext platform) : IRequestHandler<GetSignupSettingsQuery, SignupSettingsModel>
    {
        public async Task<SignupSettingsModel> Handle(GetSignupSettingsQuery request, CancellationToken cancellationToken) =>
            new(orders.Mode, await platform.SignupPreviewKeys.AnyAsync(cancellationToken));
    }

    /// <param name="Url">Shown once: only a hash of its key is kept</param>
    public record SignupPreviewLinkModel(string Url)
    {
        public override string ToString() => nameof(SignupPreviewLinkModel);
    }

    /// <summary>
    /// Makes the owner's private link to the sign-up page, for while that page is not open to everyone.
    /// A new link ends the one before it.
    /// </summary>
    [RequiresPlatformAdmin]
    public record CreateSignupPreviewLinkCommand : IRequest<SignupPreviewLinkModel>;

    public class CreateSignupPreviewLinkCommandHandler(PlatformContext platform, IClaimsPrincipalAccessor claimsPrincipalAccessor,
        TimeProvider timeProvider, IOptions<BillingSettings> options) : IRequestHandler<CreateSignupPreviewLinkCommand, SignupPreviewLinkModel>
    {
        public async Task<SignupPreviewLinkModel> Handle(CreateSignupPreviewLinkCommand request, CancellationToken cancellationToken)
        {
            var settings = options.Value;
            if (!settings.HasSite)
            {
                throw SiteOrders.Invalid("Signup", "This platform has no site that sells sites yet, so there is nowhere for a link to lead.");
            }

            var actor = claimsPrincipalAccessor.UserId ?? "system";
            var now = timeProvider.GetUtcNow();
            foreach (var old in await platform.SignupPreviewKeys.ToListAsync(cancellationToken))
            {
                old.IsDeleted = true;
                old.ModifiedByUserId = actor;
                old.ModifiedAt = now;
            }

            var key = SiteOrderTokens.New();
            platform.SignupPreviewKeys.Add(PlatformContext.Stamp(new SignupPreviewKey { KeyHash = SiteOrderTokens.Hash(key) }, actor, now));
            await platform.SaveChangesAsync(cancellationToken);

            return new SignupPreviewLinkModel($"{settings.Page(SiteOrderLinks.StartPath)}?{SiteOrderLinks.PreviewParameter}={key}");
        }
    }
}
