using Elysian.Application.Exceptions;
using Elysian.Application.Features.Platform;
using Elysian.Application.Interfaces;
using Elysian.Domain.Data;
using Elysian.Domain.Platforms;
using Elysian.Domain.Security;
using Elysian.Infrastructure.Context;
using Elysian.Infrastructure.Settings;
using Finbuckle.MultiTenant.Abstractions;
using FluentValidation;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Elysian.Application.Features.Billing
{
    /// <summary>
    /// What a plan gives a site, put on a site that already exists: when its plan changes, or when a bill for
    /// it is paid. The modules the plan includes are switched on and the add-ons it doesn't are switched off;
    /// what the platform includes for every site is never touched. Nothing is saved here: the caller saves.
    /// </summary>
    public static class SitePlans
    {
        /// <param name="samePlan">
        /// The site is already on the plan and only how it is paid for changes, by the month or by the year: what
        /// it was given by hand beyond the plan is then left on.
        /// </param>
        /// <returns>False when there is no such site</returns>
        public static async Task<bool> ApplyAsync(PlatformContext platform, string identifier, SitePlanDefinition plan, string? billingReference,
            string actor, DateTimeOffset now, CancellationToken cancellationToken, bool samePlan = false)
        {
            var tenant = await platform.Tenants.FirstOrDefaultAsync(t => t.Identifier == identifier, cancellationToken);
            var definition = PlatformCatalog.Find(tenant?.Platform);
            if (tenant == null || definition == null)
            {
                return false;
            }

            var rows = await platform.TenantModules.Where(m => m.TenantId == tenant.Id).ToListAsync(cancellationToken);
            foreach (var module in definition.IncludedModules.Concat(definition.AddOnModules).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                var wanted = definition.IncludedModules.Contains(module, StringComparer.OrdinalIgnoreCase)
                    || plan.Modules.Contains(module, StringComparer.OrdinalIgnoreCase);
                var row = rows.FirstOrDefault(m => string.Equals(m.ModuleKey, module, StringComparison.OrdinalIgnoreCase));

                // A module no plan sells is given to a site by hand, so a plan has no say over it: without
                // this, changing a site's plan would switch off what the platform owner switched on
                // (a plan of this kind of site: what a photographer's plan sells says nothing about a stays site)
                if (!wanted && samePlan)
                {
                    continue;
                }
                if (!wanted && !SitePlanCatalog.All.Any(p => SitePlanCatalog.Suits(p, tenant.Platform) && p.Modules.Contains(module, StringComparer.OrdinalIgnoreCase)))
                {
                    continue;
                }

                if (wanted && row == null)
                {
                    platform.TenantModules.Add(PlatformContext.Stamp(new TenantModule
                    {
                        TenantId = tenant.Id!,
                        ModuleKey = module,
                        Status = TenantModuleStatus.Active,
                        BillingReference = billingReference,
                    }, actor, now));
                }
                else if (row != null)
                {
                    row.Status = wanted ? TenantModuleStatus.Active : TenantModuleStatus.Suspended;
                    row.BillingReference = wanted ? billingReference ?? row.BillingReference : row.BillingReference;
                    row.ModifiedByUserId = actor;
                    row.ModifiedAt = now;
                }
            }

            var storage = await platform.BillingPlans.AsNoTracking().Where(p => p.PlanKey == plan.Key).Select(p => p.StorageQuotaGb).FirstOrDefaultAsync(cancellationToken);
            if (storage != null)
            {
                tenant.StorageQuotaGb = storage;
            }

            return true;
        }
    }

    /// <summary>
    /// What a person does to how a site is paid for. Each one is asked of Stripe first, written down with who
    /// did it and why, and then the site's record is marked so the job brings it level with what Stripe now
    /// says: nothing here guesses at the result.
    /// </summary>
    public class SiteBillingActions(PlatformContext platform, IOptions<BillingSettings> billingOptions, TimeProvider timeProvider,
        IClaimsPrincipalAccessor claimsPrincipalAccessor, ITenantJobQueue queue, ILogger<SiteBillingActions> logger,
        IBillingGateway? gateway = null, IEdgeHostMap? hostMap = null)
    {
        public const string StripeFailed = "Stripe couldn't do that, so nothing was changed. Please try again in a moment.";

        public bool IsLive => gateway is { IsLive: true };

        private string Actor => claimsPrincipalAccessor.UserId ?? "system";

        public IBillingGateway Gateway => gateway is { IsConfigured: true }
            ? gateway
            : throw SiteOrders.Invalid("Billing", "Stripe isn't set up on this platform.");

        /// <summary>The subscription that pays for a site now: the newest one, made in the mode the platform runs in, that hasn't ended</summary>
        public async Task<SiteSubscription> CurrentAsync(string? identifier, CancellationToken cancellationToken)
        {
            var site = TenantIdentifiers.Normalize(identifier);
            var live = IsLive;
            var rows = await platform.SiteSubscriptions
                .Where(s => s.TenantIdentifier == site && s.Kind == SiteBillingKinds.Subscription && s.IsLive == live && s.ProviderSubscriptionId != null)
                .OrderByDescending(s => s.SiteSubscriptionId)
                .ToListAsync(cancellationToken);
            return rows.FirstOrDefault(r => !SubscriptionStatuses.IsOver(r.Status))
                ?? throw SiteOrders.Invalid("Billing", "This site has no subscription to change.");
        }

        /// <summary>Asks Stripe, and says so plainly when it can't be done. Stripe's own words stay in the log.</summary>
        public async Task<T> AskAsync<T>(Func<IBillingGateway, Task<T>> ask, string doing)
        {
            var stripe = Gateway;
            try
            {
                return await ask(stripe);
            }
            catch (PaymentGatewayException ex)
            {
                logger.LogError(ex, "Stripe couldn't {Doing}", doing);
                throw SiteOrders.Invalid("Billing", StripeFailed);
            }
        }

        public Task AskAsync(Func<IBillingGateway, Task> ask, string doing) =>
            AskAsync(async stripe => { await ask(stripe); return true; }, doing);

        public void Log(string identifier, string action, string detail, string? reason, int? amountCents = null)
        {
            var now = timeProvider.GetUtcNow();
            platform.BillingActions.Add(PlatformContext.Stamp(new BillingAction
            {
                TenantIdentifier = identifier,
                Action = action,
                Detail = detail.Length > 500 ? detail[..500] : detail,
                Reason = string.IsNullOrWhiteSpace(reason) ? null : reason.Trim(),
                AmountCents = amountCents,
                ActorName = claimsPrincipalAccessor.UserName,
            }, Actor, now));
        }

        /// <summary>Saves what was done, marks the record to be brought level with Stripe and queues the job that does it</summary>
        public async Task FinishAsync(SiteSubscription? row, CancellationToken cancellationToken)
        {
            if (row != null)
            {
                row.SyncRequestedAt ??= timeProvider.GetUtcNow();
            }
            await platform.SaveChangesAsync(cancellationToken);

            var tenant = billingOptions.Value.SignupTenant?.Trim();
            if (row == null || string.IsNullOrEmpty(tenant))
            {
                return;
            }

            try
            {
                await queue.EnqueueAsync(new TenantJobMessage(tenant, TenantJobCatalog.SiteBillingSync), cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // The record stays marked, so the daily look brings it level if nothing sooner does
                logger.LogError(ex, "{Tenant}: the job that brings its record level could not be queued", row.TenantIdentifier);
            }
        }

        /// <summary>The price Stripe holds for a plan's amount, in the mode the platform runs in</summary>
        public async Task<(BillingPlanModel Plan, BillingPrice Price)> PriceAsync(string? planKey, string? interval, CancellationToken cancellationToken)
        {
            var wanted = BillingIntervals.Find(interval) ?? throw SiteOrders.Invalid("Interval", "Please choose monthly or yearly.");
            var plan = (await BillingPlanReader.ReadAsync(platform, gateway, cancellationToken))
                .FirstOrDefault(p => string.Equals(p.Key, planKey?.Trim(), StringComparison.OrdinalIgnoreCase))
                ?? throw SiteOrders.Invalid("Plan", "Please choose a plan.");

            var cents = wanted == BillingIntervals.Yearly ? plan.YearlyCents : plan.MonthlyCents;
            var live = IsLive;
            var price = await platform.BillingPrices.AsNoTracking()
                .FirstOrDefaultAsync(p => p.PlanKey == plan.Key && p.Kind == wanted && p.IsLive == live && p.RetiredAt == null && p.AmountCents == cents, cancellationToken)
                ?? throw SiteOrders.Invalid("Plan", "Stripe has no price for that plan yet. Save it on Plans and pricing first.");
            return (plan, price);
        }

        /// <summary>
        /// Stripe's own page for a subscription. When it is on one of a plan's own prices, the page also moves it
        /// between that plan's monthly and yearly price, and to no other plan: moving up a plan is done from here,
        /// because it can cost a setup difference and switches features on.
        /// </summary>
        /// <param name="maySwitch">False while a payment is owed or the subscription is ending</param>
        public async Task<string> PortalLinkAsync(SiteSubscription row, string returnUrl, bool maySwitch, CancellationToken cancellationToken)
        {
            if (maySwitch && await SwitchingAsync(row, cancellationToken) is { } switching)
            {
                try
                {
                    return await Gateway.CreatePortalLinkAsync(row.ProviderCustomerId!, returnUrl, switching, cancellationToken);
                }
                catch (PaymentGatewayException ex)
                {
                    // Changing a card or cancelling must not wait on this
                    logger.LogError(ex, "{Tenant}: its billing page could not offer monthly and yearly, so it is opened without", row.TenantIdentifier);
                }
            }

            return await AskAsync(stripe => stripe.CreatePortalLinkAsync(row.ProviderCustomerId!, returnUrl, null, cancellationToken), "open the billing page");
        }

        /// <summary>
        /// The two prices a subscription may move between: its plan's, as they are now. Null when Stripe doesn't
        /// hold both, and for an amount agreed by hand, whose payer could otherwise swap it for the plan's.
        /// </summary>
        private async Task<PortalSwitching?> SwitchingAsync(SiteSubscription row, CancellationToken cancellationToken)
        {
            var plan = (await BillingPlanReader.ReadAsync(platform, gateway, cancellationToken))
                .FirstOrDefault(p => string.Equals(p.Key, row.PlanKey, StringComparison.OrdinalIgnoreCase));
            if (plan == null)
            {
                return null;
            }

            var live = IsLive;
            var prices = await platform.BillingPrices.AsNoTracking()
                .Where(p => p.PlanKey == plan.Key && p.IsLive == live && p.Kind != BillingPriceKinds.Setup)
                .ToListAsync(cancellationToken);

            // A retired price counts: whoever signed up at it goes on paying it, and may still switch
            if (!prices.Any(p => p.Kind == row.Interval && p.AmountCents == row.AmountCents))
            {
                return null;
            }

            string? Now(string kind, int cents) => prices.FirstOrDefault(p => p.Kind == kind && p.AmountCents == cents && p.RetiredAt == null)?.ProviderPriceId;
            return Now(BillingPriceKinds.Monthly, plan.MonthlyCents) is { } monthly && Now(BillingPriceKinds.Yearly, plan.YearlyCents) is { } yearly
                ? new PortalSwitching(plan.Key, plan.Name, monthly, yearly)
                : null;
        }

        public const string OtherKind = "That plan is for another kind of site.";

        /// <summary>
        /// Moves a site's subscription to a plan and gives the site what that plan includes.
        /// </summary>
        /// <param name="chargeSetupDifference">Bill, once, what the new plan's setup fee is above the old one's</param>
        /// <returns>What was charged once for the move</returns>
        public async Task<int> ChangePlanAsync(SiteSubscription row, string? planKey, string? interval, bool chargeSetupDifference, string? reason,
            CancellationToken cancellationToken)
        {
            var (plan, price) = await PriceAsync(planKey, interval ?? row.Interval, cancellationToken);
            var definition = SitePlanCatalog.Find(plan.Key)!;
            var kind = await platform.Tenants.AsNoTracking().Where(t => t.Identifier == row.TenantIdentifier).Select(t => t.Platform).FirstOrDefaultAsync(cancellationToken);
            if (!SitePlanCatalog.Suits(definition, kind))
            {
                throw SiteOrders.Invalid("Plan", OtherKind);
            }
            if (string.Equals(row.PlanKey, plan.Key, StringComparison.OrdinalIgnoreCase) && row.Interval == price.Kind && row.AmountCents == price.AmountCents)
            {
                throw SiteOrders.Invalid("Plan", "The site is already on that plan at that price.");
            }

            var before = (await BillingPlanReader.ReadAsync(platform, gateway, cancellationToken))
                .FirstOrDefault(p => string.Equals(p.Key, row.PlanKey, StringComparison.OrdinalIgnoreCase));
            var once = chargeSetupDifference ? Math.Max(0, plan.SetupCents - (before?.SetupCents ?? 0)) : 0;

            await AskAsync(stripe => stripe.ChangeSubscriptionAsync(new SubscriptionChange(row.ProviderSubscriptionId!, price.ProviderPriceId, once,
                once > 0 ? $"{plan.Name} setup" : null, plan.Key), cancellationToken), "change a plan");

            var now = timeProvider.GetUtcNow();
            var from = $"{before?.Name ?? row.PlanKey ?? "no plan"}, {row.Interval}";
            var samePlan = string.Equals(row.PlanKey, plan.Key, StringComparison.OrdinalIgnoreCase);
            row.PlanKey = plan.Key;
            row.Interval = price.Kind;
            row.AmountCents = price.AmountCents;
            row.ModifiedAt = now;
            await SitePlans.ApplyAsync(platform, row.TenantIdentifier, definition, row.ProviderSubscriptionId, Actor, now, cancellationToken, samePlan);
            Log(row.TenantIdentifier, BillingActionKinds.ChangePlan,
                $"Moved from {from} to {plan.Name}, {price.Kind}{(once > 0 ? $", charging {SiteOrderEmails.Dollars(once)} once" : "")}", reason, once > 0 ? once : null);
            await FinishAsync(row, cancellationToken);
            await TellEdgeAsync(row.TenantIdentifier, cancellationToken);
            return once;
        }

        /// <summary>A site's modules are read at the edge by the Worker that serves it. What was saved stands whether or not this works.</summary>
        public async Task TellEdgeAsync(string identifier, CancellationToken cancellationToken)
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
                logger.LogError(ex, "{Tenant}'s plan changed, but the edge could not be told", identifier);
            }
        }
    }

    // ---- The back office

    public abstract class ReasonValidator<T> : AbstractValidator<T>
    {
        protected void RequireReason(System.Linq.Expressions.Expression<Func<T, string?>> reason) =>
            RuleFor(reason)
                .NotEmpty().WithMessage("Please say why, for the record.")
                .MaximumLength(500).WithMessage("The reason must be 500 characters or fewer.");
    }

    /// <summary>
    /// Gives back some or all of a payment, and optionally ends the subscription in the same step.
    /// </summary>
    /// <param name="PaymentId">The payment, as the list of a site's payments gives it</param>
    /// <param name="AmountCents">How much to give back; null for all that is left of it</param>
    [RequiresPlatformAdmin]
    public record RefundSitePaymentCommand(string? Identifier, int PaymentId, int? AmountCents, string? Reason, bool EndSubscription = false) : IRequest;

    public class RefundSitePaymentCommandValidator : ReasonValidator<RefundSitePaymentCommand>
    {
        public RefundSitePaymentCommandValidator()
        {
            RequireReason(v => v.Reason);
            RuleFor(v => v.AmountCents).Must(a => a is null or > 0).WithMessage("Enter how much to give back.");
        }
    }

    public class RefundSitePaymentCommandHandler(SiteBillingActions actions, PlatformContext platform) : IRequestHandler<RefundSitePaymentCommand>
    {
        public async Task Handle(RefundSitePaymentCommand request, CancellationToken cancellationToken)
        {
            var site = TenantIdentifiers.Normalize(request.Identifier);
            var live = actions.IsLive;
            var payment = await platform.SitePayments.FirstOrDefaultAsync(p => p.SitePaymentId == request.PaymentId && p.TenantIdentifier == site && p.IsLive == live, cancellationToken)
                ?? throw new NotFoundException("Payment", request.PaymentId.ToString());

            var left = payment.AmountPaidCents - payment.RefundedCents;
            if (payment.Status != "paid" || left <= 0)
            {
                throw SiteOrders.Invalid(nameof(request.AmountCents), "There is nothing left of that payment to give back.");
            }
            var amount = request.AmountCents ?? left;
            if (amount > left)
            {
                throw SiteOrders.Invalid(nameof(request.AmountCents), $"Only {SiteOrderEmails.Dollars(left)} of that payment is left to give back.");
            }

            var refunded = await actions.AskAsync(stripe => stripe.RefundInvoiceAsync(payment.ProviderInvoiceId, amount, $"site:{site}", cancellationToken), "give a payment back");
            payment.RefundedCents += refunded;
            var what = payment.ProviderSubscriptionId == null ? $"the payment for {payment.Description}" : $"invoice {payment.Number ?? payment.ProviderInvoiceId}";
            actions.Log(site, BillingActionKinds.Refund, $"Refunded {SiteOrderEmails.Dollars(refunded)} of {what}", request.Reason, refunded);

            // A payment made once belongs to no subscription: there is none to end, or to bring level
            var row = payment.ProviderSubscriptionId == null
                ? null
                : await platform.SiteSubscriptions.FirstOrDefaultAsync(s => s.ProviderSubscriptionId == payment.ProviderSubscriptionId, cancellationToken);
            if (request.EndSubscription && row != null && !SubscriptionStatuses.IsOver(row.Status))
            {
                // The refund is made and recorded whatever happens to this
                await platform.SaveChangesAsync(cancellationToken);
                await actions.AskAsync(stripe => stripe.CancelSubscriptionAsync(row.ProviderSubscriptionId!, atPeriodEnd: false, cancellationToken), "cancel a subscription");
                actions.Log(site, BillingActionKinds.Cancel, "Ended the subscription at once, with the refund", request.Reason);
            }

            await actions.FinishAsync(row, cancellationToken);
        }
    }

    /// <summary>
    /// Ends a site's subscription now, which takes the site off the web, or stops it renewing so that it
    /// runs to the end of what was paid for.
    /// </summary>
    [RequiresPlatformAdmin]
    public record CancelSiteSubscriptionCommand(string? Identifier, bool AtPeriodEnd, string? Reason) : IRequest;

    public class CancelSiteSubscriptionCommandValidator : ReasonValidator<CancelSiteSubscriptionCommand>
    {
        public CancelSiteSubscriptionCommandValidator() => RequireReason(v => v.Reason);
    }

    public class CancelSiteSubscriptionCommandHandler(SiteBillingActions actions) : IRequestHandler<CancelSiteSubscriptionCommand>
    {
        public async Task Handle(CancelSiteSubscriptionCommand request, CancellationToken cancellationToken)
        {
            var row = await actions.CurrentAsync(request.Identifier, cancellationToken);
            await actions.AskAsync(stripe => stripe.CancelSubscriptionAsync(row.ProviderSubscriptionId!, request.AtPeriodEnd, cancellationToken), "cancel a subscription");
            actions.Log(row.TenantIdentifier, BillingActionKinds.Cancel,
                request.AtPeriodEnd ? "Stopped the subscription renewing: it runs to the end of what was paid for" : "Ended the subscription at once", request.Reason);
            await actions.FinishAsync(row, cancellationToken);
        }
    }

    /// <summary>Takes back a cancellation that hasn't taken effect yet</summary>
    [RequiresPlatformAdmin]
    public record ResumeSiteSubscriptionCommand(string? Identifier, string? Reason) : IRequest;

    public class ResumeSiteSubscriptionCommandValidator : ReasonValidator<ResumeSiteSubscriptionCommand>
    {
        public ResumeSiteSubscriptionCommandValidator() => RequireReason(v => v.Reason);
    }

    public class ResumeSiteSubscriptionCommandHandler(SiteBillingActions actions) : IRequestHandler<ResumeSiteSubscriptionCommand>
    {
        public async Task Handle(ResumeSiteSubscriptionCommand request, CancellationToken cancellationToken)
        {
            var row = await actions.CurrentAsync(request.Identifier, cancellationToken);
            if (!row.CancelAtPeriodEnd)
            {
                throw SiteOrders.Invalid("Billing", "This subscription isn't set to stop, so there is nothing to take back.");
            }

            await actions.AskAsync(stripe => stripe.ResumeSubscriptionAsync(row.ProviderSubscriptionId!, cancellationToken), "take back a cancellation");
            actions.Log(row.TenantIdentifier, BillingActionKinds.Resume, "Took back the cancellation: the subscription renews again", request.Reason);
            await actions.FinishAsync(row, cancellationToken);
        }
    }

    /// <summary>Moves a site to another plan, or between monthly and yearly, and gives it what the plan includes</summary>
    /// <param name="ChargeSetupDifference">Bill, once, what the new plan's setup fee is above the old one's</param>
    [RequiresPlatformAdmin]
    public record ChangeSitePlanCommand(string? Identifier, string? Plan, string? Interval, bool ChargeSetupDifference, string? Reason) : IRequest;

    public class ChangeSitePlanCommandValidator : ReasonValidator<ChangeSitePlanCommand>
    {
        public ChangeSitePlanCommandValidator() => RequireReason(v => v.Reason);
    }

    public class ChangeSitePlanCommandHandler(SiteBillingActions actions) : IRequestHandler<ChangeSitePlanCommand>
    {
        public async Task Handle(ChangeSitePlanCommand request, CancellationToken cancellationToken)
        {
            var row = await actions.CurrentAsync(request.Identifier, cancellationToken);
            await actions.ChangePlanAsync(row, request.Plan, request.Interval, request.ChargeSetupDifference, request.Reason, cancellationToken);
        }
    }

    /// <summary>Pushes a site's next charge back to a date: nothing is charged until then</summary>
    [RequiresPlatformAdmin]
    public record GiveFreeTimeCommand(string? Identifier, DateTimeOffset Until, string? Reason) : IRequest;

    public class GiveFreeTimeCommandValidator : ReasonValidator<GiveFreeTimeCommand>
    {
        public GiveFreeTimeCommandValidator() => RequireReason(v => v.Reason);
    }

    public class GiveFreeTimeCommandHandler(SiteBillingActions actions, TimeProvider timeProvider) : IRequestHandler<GiveFreeTimeCommand>
    {
        public async Task Handle(GiveFreeTimeCommand request, CancellationToken cancellationToken)
        {
            var now = timeProvider.GetUtcNow();
            var row = await actions.CurrentAsync(request.Identifier, cancellationToken);
            if (request.Until <= now.AddDays(1) || request.Until > now.AddYears(2))
            {
                throw SiteOrders.Invalid(nameof(request.Until), "Choose a date from tomorrow to two years from now.");
            }
            if (row.CurrentPeriodEnd != null && request.Until <= row.CurrentPeriodEnd)
            {
                throw SiteOrders.Invalid(nameof(request.Until), $"The site is already paid through {row.CurrentPeriodEnd:d MMMM yyyy}. Choose a later date.");
            }

            await actions.AskAsync(stripe => stripe.ExtendSubscriptionAsync(row.ProviderSubscriptionId!, request.Until, cancellationToken), "push a charge back");
            actions.Log(row.TenantIdentifier, BillingActionKinds.FreeTime, $"Nothing is charged until {request.Until:d MMMM yyyy}", request.Reason);
            await actions.FinishAsync(row, cancellationToken);
        }
    }

    /// <param name="Url">The link that was emailed. Shown once: only a hash of its token is kept.</param>
    public record SentSiteBill(string Url)
    {
        public override string ToString() => nameof(SentSiteBill);
    }

    /// <summary>
    /// Sends the owner of a site that already exists a link to start paying for it: a plan's price or an
    /// amount agreed by hand, monthly or yearly, with or without a setup fee. This is how a custom build, and
    /// a site that existed before billing did, comes to be paid for. Nothing changes until it is paid.
    ///
    /// With the interval "once" it is a bill for a piece of work (setting up a domain) instead: one amount,
    /// paid once. Any site can be sent one, whether it pays for a plan, is free or neither, and paying it
    /// changes nothing about how the site itself is paid for.
    /// </summary>
    /// <param name="Plan">"basic" or "pro" to give the site that plan once it is paid; "custom" to leave the site as it is</param>
    /// <param name="Interval">"monthly", "yearly" or "once"</param>
    /// <param name="RecurringCents">What is charged each month or year; zero for a bill paid once</param>
    /// <param name="SetupCents">What is charged once: with the first payment, or all there is of a bill paid once</param>
    /// <param name="Email">Who to send it to. Left out, the site's first owner.</param>
    /// <param name="Description">What a bill paid once is for, as its payer reads it</param>
    [RequiresPlatformAdmin]
    public record SendSiteBillCommand(string? Identifier, string? Plan, string? Interval, int RecurringCents, int SetupCents, string? Email = null,
        string? Name = null, string? Reason = null, string? Description = null) : IRequest<SentSiteBill>
    {
        public override string ToString() => $"{nameof(SendSiteBillCommand)} {{ Identifier = {Identifier}, Plan = {Plan} }}";
    }

    public class SendSiteBillCommandValidator : AbstractValidator<SendSiteBillCommand>
    {
        public const string Custom = "custom";

        public SendSiteBillCommandValidator()
        {
            RuleFor(v => v.Plan)
                .Must(p => string.Equals(p?.Trim(), Custom, StringComparison.OrdinalIgnoreCase) || SitePlanCatalog.Find(p) != null)
                .WithMessage("Choose a plan, or custom.");
            RuleFor(v => v.Interval)
                .Must(i => BillingIntervals.IsOnce(i) || BillingIntervals.Find(i) != null).WithMessage("Please choose one time, monthly or yearly.");
            When(v => BillingIntervals.IsOnce(v.Interval), () =>
            {
                RuleFor(v => v.Plan)
                    .Must(p => SitePlanCatalog.Find(p) == null).WithMessage("A plan is paid each month or year, so it can't be billed once.");
                RuleFor(v => v.RecurringCents)
                    .Equal(0).WithMessage("A bill paid once has nothing to pay each month or year.");
                RuleFor(v => v.SetupCents)
                    .InclusiveBetween(SaveBillingPlanCommandValidator.MinimumCents, SaveBillingPlanCommandValidator.MaximumCents)
                    .WithMessage("The amount must be from $1 to $10,000.");
                RuleFor(v => v.Description)
                    .NotEmpty().WithMessage("Say what the bill is for. Whoever pays it sees this.")
                    .MaximumLength(200).WithMessage("What it is for must be 200 characters or fewer.");
            }).Otherwise(() =>
            {
                RuleFor(v => v.RecurringCents)
                    .InclusiveBetween(SaveBillingPlanCommandValidator.MinimumCents, SaveBillingPlanCommandValidator.MaximumCents)
                    .WithMessage("The price must be from $1 to $10,000.");
                RuleFor(v => v.SetupCents)
                    .Must(c => c == 0 || (c >= SaveBillingPlanCommandValidator.MinimumCents && c <= SaveBillingPlanCommandValidator.MaximumCents))
                    .WithMessage("The setup fee must be nothing, or from $1 to $10,000.");
            });
            RuleFor(v => v.Email)
                .EmailAddress().WithMessage("Please enter a valid email address.")
                .MaximumLength(320).WithMessage("Email must be 320 characters or fewer.")
                .When(v => !string.IsNullOrWhiteSpace(v.Email));
            RuleFor(v => v.Name).MaximumLength(200).WithMessage("The name must be 200 characters or fewer.");
            RuleFor(v => v.Reason).MaximumLength(500).WithMessage("The note must be 500 characters or fewer.");
        }
    }

    public class SendSiteBillCommandHandler(SiteBillingActions actions, PlatformContext platform, IOptions<BillingSettings> options, TimeProvider timeProvider,
        ILogger<SendSiteBillCommandHandler> logger, IEmailService? emailService = null) : IRequestHandler<SendSiteBillCommand, SentSiteBill>
    {
        public async Task<SentSiteBill> Handle(SendSiteBillCommand request, CancellationToken cancellationToken)
        {
            _ = actions.Gateway;
            var settings = options.Value;
            if (!settings.HasSite)
            {
                throw SiteOrders.Invalid("Billing", "This platform has no site that sells sites yet, so there is nowhere for the link to lead.");
            }

            var site = TenantIdentifiers.Normalize(request.Identifier);
            var tenant = await platform.Tenants.AsNoTracking().FirstOrDefaultAsync(t => t.Identifier == site && t.SandboxOf == null, cancellationToken)
                ?? throw new NotFoundException("Site", site);
            if (tenant.Status == TenantStatusNames.Deleting)
            {
                throw new ConflictException("This site is being deleted, so it can't be billed.");
            }

            var live = actions.IsLive;
            var once = BillingIntervals.IsOnce(request.Interval);
            // Two subscriptions would charge the site twice. Work paid for once is on top of whatever it pays.
            var paying = !once && await platform.SiteSubscriptions.AnyAsync(s => s.TenantIdentifier == site && s.Kind == SiteBillingKinds.Subscription && s.IsLive == live
                && s.Status != SubscriptionStatuses.Canceled && s.Status != SubscriptionStatuses.IncompleteExpired, cancellationToken);
            if (paying)
            {
                throw SiteOrders.Invalid("Billing", "This site already has a subscription. Change its plan, or end it first.");
            }

            var email = request.Email?.Trim();
            if (string.IsNullOrEmpty(email))
            {
                email = await platform.TenantMemberships.AsNoTracking()
                    .Where(m => m.TenantId == tenant.Id && m.Role == RoleNames.Owner && m.Email != null)
                    .OrderBy(m => m.TenantMembershipId).Select(m => m.Email).FirstOrDefaultAsync(cancellationToken);
            }
            if (string.IsNullOrEmpty(email))
            {
                throw SiteOrders.Invalid(nameof(request.Email), "This site has no owner with an email address on record. Enter who to send it to.");
            }
            if (emailService == null)
            {
                throw SiteOrders.Invalid("Billing", "This host can't send email, so the bill can't be sent.");
            }

            var plan = SitePlanCatalog.Find(request.Plan);
            if (plan != null && !SitePlanCatalog.Suits(plan, tenant.Platform))
            {
                throw SiteOrders.Invalid(nameof(request.Plan), SiteBillingActions.OtherKind);
            }
            var interval = once ? BillingIntervals.Once : BillingIntervals.Find(request.Interval)!;
            var now = timeProvider.GetUtcNow();
            var token = SiteOrderTokens.New();
            var order = PlatformContext.Stamp(new SiteOrder
            {
                SiteOrderId = Guid.NewGuid(),
                Kind = SiteOrderKinds.Bill,
                PlanKey = plan?.Key ?? SendSiteBillCommandValidator.Custom,
                Interval = interval,
                Description = once ? request.Description!.Trim() : null,
                SiteName = tenant.Name ?? site,
                Identifier = site,
                OwnerName = string.IsNullOrWhiteSpace(request.Name) ? tenant.Name ?? site : request.Name.Trim(),
                OwnerEmail = email,
                Status = SiteOrderStatuses.Offered,
                TokenHash = SiteOrderTokens.Hash(token),
                InviteCodeHash = InviteCodes.Hash(SiteOrderTokens.InviteCode(token)),
                IsLive = live,
                SetupCents = request.SetupCents,
                RecurringCents = request.RecurringCents,
                HoldEndsAt = now,
                OfferEndsAt = now.AddDays(Math.Max(1, settings.BillLifetimeDays)),
                // A site that exists has its owner already: there is no way in to send or to remind of
                InviteEmailedAt = now,
                InviteRemindedAt = now,
            }, SiteOrders.Actor, now);
            platform.SiteOrders.Add(order);

            var url = $"{settings.Page(SiteOrderLinks.PayPath)}?{SiteOrderLinks.BillParameter}={token}";
            var period = interval == BillingIntervals.Yearly ? "year" : "month";
            actions.Log(site, BillingActionKinds.Bill, once
                    ? $"Sent {email} a one-time bill: {SiteOrderEmails.Dollars(order.SetupCents)} for {order.Description}"
                    : $"Sent {email} a bill: {SiteOrderEmails.Dollars(request.RecurringCents)} a {period}{(request.SetupCents > 0 ? $" plus {SiteOrderEmails.Dollars(request.SetupCents)} once" : "")}, {plan?.Name ?? "custom"}",
                request.Reason, request.RecurringCents + request.SetupCents);
            await platform.SaveChangesAsync(cancellationToken);

            try
            {
                await emailService.SendAsync(SiteOrderEmails.Bill(order, url, Math.Max(1, settings.BillLifetimeDays)), cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // The link is shown to whoever sent it, so it can still reach its payer
                logger.LogError(ex, "The bill for {Tenant} was made, but could not be emailed", site);
            }

            return new SentSiteBill(url);
        }
    }

    /// <param name="Actor">Who did it, as they are known</param>
    public record BillingActionModel(DateTimeOffset At, string Action, string Detail, string? Reason, int? AmountCents, string? Actor);

    /// <summary>Everything a person has done to how a site is paid for, newest first</summary>
    [RequiresPlatformAdmin]
    public record GetBillingActionsQuery(string? Identifier) : IRequest<List<BillingActionModel>>;

    public class GetBillingActionsQueryHandler(PlatformContext platform) : IRequestHandler<GetBillingActionsQuery, List<BillingActionModel>>
    {
        public async Task<List<BillingActionModel>> Handle(GetBillingActionsQuery request, CancellationToken cancellationToken)
        {
            var site = TenantIdentifiers.Normalize(request.Identifier);
            return await platform.BillingActions.AsNoTracking()
                .Where(a => a.TenantIdentifier == site)
                .OrderByDescending(a => a.BillingActionId)
                .Select(a => new BillingActionModel(a.CreatedAt, a.Action, a.Detail, a.Reason, a.AmountCents, a.ActorName))
                .ToListAsync(cancellationToken);
        }
    }

    // ---- A site's own owner

    /// <param name="OnceCents">Charged once for the move: the difference in setup fee</param>
    /// <param name="AmountCents">What the site then pays each period</param>
    public record SitePlanUpgrade(string PlanKey, string Name, int OnceCents, int AmountCents);

    /// <param name="State">One of SiteBillingStates</param>
    /// <param name="CanManage">There is a subscription whose card, invoices and renewal its owner can manage on Stripe's pages</param>
    /// <param name="Upgrade">The plan above, when the site can move to it itself</param>
    public record SitePlanModel(string State, string? PlanKey, string? PlanName, string? Interval, int AmountCents, DateTimeOffset? PaidThrough,
        bool CancelAtPeriodEnd, bool CanManage, SitePlanUpgrade? Upgrade, bool TestMode);

    /// <summary>What the site in hand is on and what it pays, for its owner</summary>
    [Authorize(Policy = PolicyNames.MemberWrite)]
    [Elysian.Domain.Platforms.NotInSandbox("Your plan isn't shown")]
    public record GetSitePlanQuery : IRequest<SitePlanModel>;

    /// <param name="Url">A single-use address on Stripe's pages. Open it straight away.</param>
    public record BillingPortalLink(string Url)
    {
        public override string ToString() => nameof(BillingPortalLink);
    }

    /// <summary>
    /// Opens Stripe's own page for the site's subscription: change the card, see invoices, switch between
    /// monthly and yearly, cancel.
    /// </summary>
    [Authorize(Policy = PolicyNames.MemberWrite)]
    [Elysian.Domain.Platforms.NotInSandbox("Billing can't be opened")]
    public record OpenBillingPortalCommand : IRequest<BillingPortalLink>;

    /// <summary>
    /// Moves the site in hand up a plan, by its own owner. The difference in setup fee is charged at once
    /// and what the plan adds is switched on.
    /// </summary>
    /// <param name="Plan">The plan to move to: the one GetSitePlanQuery offered</param>
    [Authorize(Policy = PolicyNames.MemberWrite)]
    [Elysian.Domain.Platforms.NotInSandbox("Your plan can't be changed")]
    public record UpgradeSitePlanCommand(string? Plan) : IRequest<SitePlanModel>;

    /// <summary>The three things a site's owner does about its plan share how they find the site and its subscription</summary>
    public class SitePlanReader(PlatformContext platform, SiteBillingActions actions, IMultiTenantContextAccessor<ElysianTenantInfo> multiTenantContextAccessor,
        IBillingGateway? gateway = null)
    {
        public string Site => multiTenantContextAccessor.MultiTenantContext?.TenantInfo?.Identifier
            ?? throw new NotFoundException("Site", "this one");

        public async Task<(SitePlanModel Model, SiteSubscription? Row)> ReadAsync(CancellationToken cancellationToken)
        {
            var site = Site;
            var live = actions.IsLive;
            var rows = await platform.SiteSubscriptions
                .Where(s => s.TenantIdentifier == site && (s.Kind == SiteBillingKinds.Complimentary || s.IsLive == live))
                .OrderByDescending(s => s.SiteSubscriptionId)
                .ToListAsync(cancellationToken);
            if (rows.Any(r => r.Kind == SiteBillingKinds.Complimentary))
            {
                return (new SitePlanModel(SiteBillingStates.Free, null, null, null, 0, null, false, false, null, false), null);
            }

            var row = rows.FirstOrDefault(r => !SubscriptionStatuses.IsOver(r.Status)) ?? rows.FirstOrDefault();
            if (row == null)
            {
                return (new SitePlanModel(SiteBillingStates.None, null, null, null, 0, null, false, false, null, false), null);
            }

            var state = row.Status switch
            {
                SubscriptionStatuses.PastDue => SiteBillingStates.PastDue,
                SubscriptionStatuses.Unpaid => SiteBillingStates.Unpaid,
                SubscriptionStatuses.Canceled or SubscriptionStatuses.IncompleteExpired => SiteBillingStates.Ended,
                _ when row.CancelAtPeriodEnd => SiteBillingStates.Cancelling,
                _ => SiteBillingStates.Ok,
            };

            var plans = await BillingPlanReader.ReadAsync(platform, gateway, cancellationToken);
            var plan = plans.FirstOrDefault(p => string.Equals(p.Key, row.PlanKey, StringComparison.OrdinalIgnoreCase));

            // Up one plan, for a site that is paying as agreed, when Stripe can sell the plan above
            SitePlanUpgrade? upgrade = null;
            var index = plan == null ? -1 : plans.IndexOf(plan);
            if (state == SiteBillingStates.Ok && index >= 0 && index + 1 < plans.Count && plans[index + 1] is { IsOffered: true, AtProvider: true } above
                // The plan above of its own kind: a photographer is never offered the stays plan
                && string.Equals(above.Platform, plan!.Platform, StringComparison.OrdinalIgnoreCase))
            {
                upgrade = new SitePlanUpgrade(above.Key, above.Name, Math.Max(0, above.SetupCents - plan!.SetupCents),
                    row.Interval == BillingIntervals.Yearly ? above.YearlyCents : above.MonthlyCents);
            }

            var ongoing = !SubscriptionStatuses.IsOver(row.Status);
            return (new SitePlanModel(state, row.PlanKey, plan?.Name ?? (row.PlanKey == null ? null : "Custom"), row.Interval, row.AmountCents, row.CurrentPeriodEnd,
                row.CancelAtPeriodEnd, ongoing && row.ProviderCustomerId != null, upgrade, !row.IsLive), row);
        }
    }

    public class GetSitePlanQueryHandler(SitePlanReader reader) : IRequestHandler<GetSitePlanQuery, SitePlanModel>
    {
        public async Task<SitePlanModel> Handle(GetSitePlanQuery request, CancellationToken cancellationToken) =>
            (await reader.ReadAsync(cancellationToken)).Model;
    }

    public class OpenBillingPortalCommandHandler(SitePlanReader reader, SiteBillingActions actions, IOptions<StripeSettings> stripeOptions)
        : IRequestHandler<OpenBillingPortalCommand, BillingPortalLink>
    {
        public async Task<BillingPortalLink> Handle(OpenBillingPortalCommand request, CancellationToken cancellationToken)
        {
            var (model, row) = await reader.ReadAsync(cancellationToken);
            if (!model.CanManage || row?.ProviderCustomerId == null)
            {
                throw SiteOrders.Invalid("Billing", "This site has no subscription to manage.");
            }

            var back = $"{stripeOptions.Value.AdminAppUrl.TrimEnd('/')}/s/{row.TenantIdentifier}/plan";
            var url = await actions.PortalLinkAsync(row, back, maySwitch: model.State == SiteBillingStates.Ok, cancellationToken);
            // Whatever is done there, the record is brought level afterwards
            await actions.FinishAsync(row, cancellationToken);
            return new BillingPortalLink(url);
        }
    }

    public class UpgradeSitePlanCommandHandler(SitePlanReader reader, SiteBillingActions actions) : IRequestHandler<UpgradeSitePlanCommand, SitePlanModel>
    {
        public async Task<SitePlanModel> Handle(UpgradeSitePlanCommand request, CancellationToken cancellationToken)
        {
            var (model, row) = await reader.ReadAsync(cancellationToken);
            if (row == null || model.Upgrade == null || !string.Equals(model.Upgrade.PlanKey, request.Plan?.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                throw SiteOrders.Invalid(nameof(request.Plan), "This site can't move to that plan from here. Get in touch and we'll help.");
            }

            await actions.ChangePlanAsync(row, model.Upgrade.PlanKey, row.Interval, chargeSetupDifference: true, "Moved up by the site's owner", cancellationToken);
            return (await reader.ReadAsync(cancellationToken)).Model;
        }
    }
}
