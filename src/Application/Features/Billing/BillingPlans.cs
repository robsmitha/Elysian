using Elysian.Application.Exceptions;
using Elysian.Application.Interfaces;
using Elysian.Domain.Data;
using Elysian.Domain.Platforms;
using Elysian.Domain.Security;
using Elysian.Infrastructure.Context;
using FluentValidation;
using FluentValidation.Results;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json.Linq;

namespace Elysian.Application.Features.Billing
{
    /// <param name="Modules">Every module a site on the plan has</param>
    /// <param name="IsSaved">False while the plan still costs what the catalogue says and nobody has saved it</param>
    /// <param name="AtProvider">
    /// The payment provider has a price for each of these amounts, made with the key the platform is running
    /// on, so the plan can be bought. False until the plan is first saved with a key in place.
    /// </param>
    /// <param name="Platform">The kind of site the plan is for: "photography" or "stays"</param>
    public record BillingPlanModel(string Key, string Name, IReadOnlyList<string> Modules, int SetupCents, int MonthlyCents,
        int YearlyCents, int? StorageQuotaGb, bool IsOffered, bool IsSaved, bool AtProvider, string Platform = PlatformNames.Photography);

    /// <param name="ProviderAvailable">The platform has a key for its payment provider</param>
    /// <param name="TestMode">That key is a sandbox key: the prices made with it are not real</param>
    /// <param name="ShownOnSite">
    /// After a save: whether the public plans page was given the new amounts. Null when nothing was saved.
    /// </param>
    public record BillingPlansModel(bool ProviderAvailable, bool TestMode, IReadOnlyList<BillingPlanModel> Plans, bool? ShownOnSite = null);

    /// <summary>
    /// What each plan costs now: the catalogue's plans, each with the amounts saved for it, or the
    /// catalogue's own where none are.
    /// </summary>
    public static class BillingPlanReader
    {
        public static async Task<List<BillingPlanModel>> ReadAsync(PlatformContext platform, IBillingGateway? gateway, CancellationToken cancellationToken)
        {
            var rows = await platform.BillingPlans.AsNoTracking().ToListAsync(cancellationToken);
            var live = gateway?.IsLive ?? false;
            var prices = gateway is { IsConfigured: true }
                ? await platform.BillingPrices.AsNoTracking().Where(p => p.RetiredAt == null && p.IsLive == live).ToListAsync(cancellationToken)
                : [];

            return SitePlanCatalog.All.Select(definition =>
            {
                var row = rows.FirstOrDefault(r => r.PlanKey == definition.Key);
                var amounts = Amounts(definition, row);
                var atProvider = gateway is { IsConfigured: true } && amounts
                    .Where(a => a.Value > 0)
                    .All(a => prices.Any(p => p.PlanKey == definition.Key && p.Kind == a.Key && p.AmountCents == a.Value));

                return new BillingPlanModel(definition.Key, definition.Name, definition.Modules,
                    amounts[BillingPriceKinds.Setup], amounts[BillingPriceKinds.Monthly], amounts[BillingPriceKinds.Yearly],
                    row?.StorageQuotaGb, row?.IsOffered ?? true, row != null, atProvider, definition.Platform);
            }).ToList();
        }

        public static Dictionary<string, int> Amounts(SitePlanDefinition definition, BillingPlan? row) => new()
        {
            [BillingPriceKinds.Setup] = row?.SetupCents ?? definition.SetupCents,
            [BillingPriceKinds.Monthly] = row?.MonthlyCents ?? definition.MonthlyCents,
            [BillingPriceKinds.Yearly] = row?.YearlyCents ?? definition.YearlyCents,
        };
    }

    /// <summary>
    /// The copy of the amounts kept at the edge, which the public plans page is filled in from so that no
    /// visitor's page waits on this backend. Nothing in it is private: it is what the page shows.
    /// </summary>
    public static class BillingPlanEdge
    {
        public const string Key = "billing:plans";

        /// <param name="version">Changes whenever the amounts may have, so a browser's kept copy of the page is known to be stale</param>
        /// <param name="signupOpen">
        /// Anyone may buy a site: the page's buttons then lead to the sign-up form. Otherwise they lead to
        /// the contact form, as they always did, so nobody is sent to a form that would turn them away.
        /// </param>
        public static string Json(IEnumerable<BillingPlanModel> plans, long version, bool signupOpen = false) => new JObject
        {
            ["version"] = version,
            ["signup"] = signupOpen,
            ["plans"] = new JObject(plans.Select(p => new JProperty(p.Key, new JObject
            {
                ["setup"] = p.SetupCents,
                ["monthly"] = p.MonthlyCents,
                ["yearly"] = p.YearlyCents,
                ["offered"] = p.IsOffered,
            }))),
        }.ToString(Newtonsoft.Json.Formatting.None);
    }

    [RequiresPlatformAdmin]
    public record GetBillingPlansQuery : IRequest<BillingPlansModel>;

    public class GetBillingPlansQueryHandler(PlatformContext platform, IBillingGateway? gateway = null)
        : IRequestHandler<GetBillingPlansQuery, BillingPlansModel>
    {
        public async Task<BillingPlansModel> Handle(GetBillingPlansQuery request, CancellationToken cancellationToken) =>
            new(gateway is { IsConfigured: true }, gateway is { IsConfigured: true, IsLive: false },
                await BillingPlanReader.ReadAsync(platform, gateway, cancellationToken));
    }

    /// <summary>
    /// Sets what a plan costs. The payment provider follows: an amount that changed gets a new price there and
    /// the old one is retired, so new sign-ups pay the new amount and whoever already pays the old one goes on
    /// paying it. The public plans page is then given the amounts.
    ///
    /// Each amount is settled on its own, provider first: if the provider refuses one, the ones before it
    /// stay changed, that one and the ones after it stay as they were, and the request fails saying which.
    /// </summary>
    [RequiresPlatformAdmin]
    public record SaveBillingPlanCommand(string? Key, int SetupCents, int MonthlyCents, int YearlyCents, int? StorageQuotaGb = null,
        bool IsOffered = true) : IRequest<BillingPlansModel>;

    public class SaveBillingPlanCommandValidator : AbstractValidator<SaveBillingPlanCommand>
    {
        /// <summary>$1: below the least a card can be charged there is nothing to bill</summary>
        public const int MinimumCents = 1_00;

        /// <summary>$10,000: far above any plan, and low enough to catch an amount typed in cents</summary>
        public const int MaximumCents = 10_000_00;

        public SaveBillingPlanCommandValidator()
        {
            RuleFor(v => v.Key)
                .Must(k => SitePlanCatalog.Find(k) != null).WithMessage("Choose one of the plans.");
            RuleFor(v => v.SetupCents)
                .Must(c => c == 0 || (c >= MinimumCents && c <= MaximumCents))
                .WithMessage("The setup fee must be nothing, or from $1 to $10,000.");
            RuleFor(v => v.MonthlyCents)
                .InclusiveBetween(MinimumCents, MaximumCents).WithMessage("The monthly price must be from $1 to $10,000.");
            RuleFor(v => v.YearlyCents)
                .InclusiveBetween(MinimumCents, MaximumCents).WithMessage("The yearly price must be from $1 to $10,000.");
            RuleFor(v => v.StorageQuotaGb)
                .Must(q => q is null or (>= 1 and <= 2000))
                .WithMessage("Storage must be a whole number of gigabytes from 1 to 2000, or empty for the usual limit.");
        }
    }

    public class SaveBillingPlanCommandHandler(PlatformContext platform, IClaimsPrincipalAccessor claimsPrincipalAccessor,
        TimeProvider timeProvider, ILogger<SaveBillingPlanCommandHandler> logger, IBillingGateway? gateway = null,
        IEdgeConfigStore? edge = null, Microsoft.Extensions.Options.IOptions<Infrastructure.Settings.BillingSettings>? billing = null)
        : IRequestHandler<SaveBillingPlanCommand, BillingPlansModel>
    {
        public async Task<BillingPlansModel> Handle(SaveBillingPlanCommand request, CancellationToken cancellationToken)
        {
            var definition = SitePlanCatalog.Find(request.Key)!;
            var actor = claimsPrincipalAccessor.UserId ?? "system";
            var now = timeProvider.GetUtcNow();

            var plan = await platform.BillingPlans.FirstOrDefaultAsync(p => p.PlanKey == definition.Key, cancellationToken);
            if (plan == null)
            {
                // Starts at what the plan cost until now, so an amount the provider refuses below is left as it was
                plan = new BillingPlan
                {
                    PlanKey = definition.Key,
                    SetupCents = definition.SetupCents,
                    MonthlyCents = definition.MonthlyCents,
                    YearlyCents = definition.YearlyCents,
                    CreatedByUserId = actor,
                    CreatedAt = now,
                };
                platform.BillingPlans.Add(plan);
            }

            plan.StorageQuotaGb = request.StorageQuotaGb;
            plan.IsOffered = request.IsOffered;
            plan.ModifiedByUserId = actor;
            plan.ModifiedAt = now;
            await platform.SaveChangesAsync(cancellationToken);

            await SettleAsync(definition, plan, BillingPriceKinds.Setup, request.SetupCents, cents => plan.SetupCents = cents, actor, now, cancellationToken);
            await SettleAsync(definition, plan, BillingPriceKinds.Monthly, request.MonthlyCents, cents => plan.MonthlyCents = cents, actor, now, cancellationToken);
            await SettleAsync(definition, plan, BillingPriceKinds.Yearly, request.YearlyCents, cents => plan.YearlyCents = cents, actor, now, cancellationToken);

            var plans = await BillingPlanReader.ReadAsync(platform, gateway, cancellationToken);
            var shown = await ShowOnSiteAsync(plans, now, cancellationToken);

            return new BillingPlansModel(gateway is { IsConfigured: true }, gateway is { IsConfigured: true, IsLive: false }, plans, shown);
        }

        /// <summary>
        /// Makes one amount true at the provider and then here. The new price is made before the old one is
        /// retired, and nothing is saved until both are done, so a failure part way leaves the old price in
        /// use and whole.
        /// </summary>
        private async Task SettleAsync(SitePlanDefinition definition, BillingPlan plan, string kind, int cents, Action<int> set,
            string actor, DateTimeOffset now, CancellationToken cancellationToken)
        {
            if (gateway is { IsConfigured: true })
            {
                var live = gateway.IsLive;
                var prices = await platform.BillingPrices
                    .Where(p => p.PlanKey == definition.Key && p.Kind == kind && p.IsLive == live)
                    .ToListAsync(cancellationToken);
                var current = prices.Where(p => p.RetiredAt == null).ToList();

                try
                {
                    if (cents > 0 && !current.Any(p => p.AmountCents == cents))
                    {
                        // An amount the plan has had before gets its old price back, so the provider never
                        // holds two prices for the same thing
                        var before = prices.Where(p => p.RetiredAt != null && p.AmountCents == cents).OrderByDescending(p => p.RetiredAt).FirstOrDefault();
                        if (before != null)
                        {
                            await gateway.SetPriceActiveAsync(before.ProviderPriceId, true, cancellationToken);
                            before.RetiredAt = null;
                            before.ModifiedByUserId = actor;
                            before.ModifiedAt = now;
                        }
                        else
                        {
                            var priceId = await gateway.CreatePriceAsync(new NewBillingPrice(definition.Key, definition.Name, kind, cents), cancellationToken);
                            platform.BillingPrices.Add(new BillingPrice
                            {
                                PlanKey = definition.Key,
                                Kind = kind,
                                AmountCents = cents,
                                IsLive = live,
                                ProviderPriceId = priceId,
                                CreatedByUserId = actor,
                                CreatedAt = now,
                                ModifiedByUserId = actor,
                                ModifiedAt = now,
                            });
                        }
                    }

                    foreach (var old in current.Where(p => p.AmountCents != cents))
                    {
                        await gateway.SetPriceActiveAsync(old.ProviderPriceId, false, cancellationToken);
                        old.RetiredAt = now;
                        old.ModifiedByUserId = actor;
                        old.ModifiedAt = now;
                    }
                }
                catch (PaymentGatewayException ex)
                {
                    logger.LogError(ex, "The {Kind} price of the {Plan} plan could not be changed to {Cents} cents at the provider", kind, definition.Key, cents);
                    throw new CustomValidationException([new ValidationFailure(nameof(SaveBillingPlanCommand.Key),
                        $"Stripe could not be updated, so the {Label(kind)} was left as it was. Anything above it on the page was saved. Try again in a moment.")]);
                }
            }

            set(cents);
            await platform.SaveChangesAsync(cancellationToken);
        }

        private static string Label(string kind) => kind switch
        {
            BillingPriceKinds.Setup => "setup fee",
            BillingPriceKinds.Monthly => "monthly price",
            _ => "yearly price",
        };

        /// <summary>
        /// Hands the amounts to the edge for the public plans page. The amounts are saved whether or not this
        /// works: saving the plan again sends them again.
        /// </summary>
        private async Task<bool> ShowOnSiteAsync(IReadOnlyList<BillingPlanModel> plans, DateTimeOffset now, CancellationToken cancellationToken)
        {
            if (edge is not { IsConfigured: true })
            {
                return false;
            }

            try
            {
                // Open to all only when the setting says so and the key is a live one, as the sign-up itself decides
                var open = gateway is { IsConfigured: true } && billing?.Value.Mode(gateway.IsLive) == Infrastructure.Settings.BillingSettings.Open;
                await edge.PutAsync(BillingPlanEdge.Key, BillingPlanEdge.Json(plans, now.ToUnixTimeSeconds(), open), cancellationToken);
                return true;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "The plans were saved, but the public plans page could not be given the new amounts");
                return false;
            }
        }
    }
}
