using Elysian.Application.Interfaces;
using Elysian.Domain.Data;
using Elysian.Infrastructure.Settings;
using Microsoft.Extensions.Options;

namespace Elysian.Infrastructure.Services
{
    /// <summary>
    /// Stripe Billing on the platform's own account. Each plan is two products: the site itself, which the
    /// monthly and yearly prices belong to, and its setup, which is charged once. They are separate so that a
    /// subscription holds one product only, which is what lets Stripe's customer portal change it.
    ///
    /// A product's reference is chosen here, not by Stripe, so it is the same in the sandbox and live and
    /// nothing has to be stored to find it again.
    /// </summary>
    public class StripeBillingGateway : IBillingGateway
    {
        /// <summary>Stripe's code for making something whose reference is already taken</summary>
        public const string AlreadyExists = "resource_already_exists";

        private readonly StripeSettings settings;
        private readonly Stripe.StripeClient? client;

        public StripeBillingGateway(IOptions<StripeSettings> options)
        {
            settings = options.Value;
            if (settings.IsConfigured)
            {
                client = new Stripe.StripeClient(settings.SecretKey);
            }
        }

        public bool IsConfigured => client != null;

        public bool IsLive => !settings.IsTestMode;

        private Stripe.StripeClient Client => client ?? throw new PaymentGatewayException("Stripe isn't set up on this platform.");

        public async Task<string> CreatePriceAsync(NewBillingPrice price, CancellationToken cancellationToken = default)
        {
            try
            {
                await Client.V1.Products.CreateAsync(ProductOptions(price), cancellationToken: cancellationToken);
            }
            catch (Stripe.StripeException ex) when (ex.StripeError?.Code == AlreadyExists)
            {
                // Made by an earlier price of this plan
            }
            catch (Stripe.StripeException ex)
            {
                throw Failed("make a product", ex);
            }

            try
            {
                var created = await Client.V1.Prices.CreateAsync(PriceOptions(price), cancellationToken: cancellationToken);
                return created.Id;
            }
            catch (Stripe.StripeException ex)
            {
                throw Failed("make a price", ex);
            }
        }

        public async Task SetPriceActiveAsync(string priceId, bool active, CancellationToken cancellationToken = default)
        {
            try
            {
                await Client.V1.Prices.UpdateAsync(priceId, new Stripe.PriceUpdateOptions { Active = active }, cancellationToken: cancellationToken);
            }
            catch (Stripe.StripeException ex)
            {
                throw Failed(active ? "bring back a price" : "retire a price", ex);
            }
        }

        /// <summary>The product a price belongs to: "site-pro" for what recurs, "site-pro-setup" for what is charged once</summary>
        public static string ProductId(string planKey, string kind) =>
            kind == BillingPriceKinds.Setup ? $"site-{planKey}-setup" : $"site-{planKey}";

        /// <summary>What a photographer reads on the payment page and on each invoice</summary>
        public static string ProductName(string planName, string kind) =>
            kind == BillingPriceKinds.Setup ? $"{planName} site setup" : $"{planName} site";

        /// <summary>Kept separate so tests can check it without calling Stripe</summary>
        public static Stripe.ProductCreateOptions ProductOptions(NewBillingPrice price) => new()
        {
            Id = ProductId(price.PlanKey, price.Kind),
            Name = ProductName(price.PlanName, price.Kind),
            Metadata = new Dictionary<string, string> { ["plan"] = price.PlanKey },
        };

        /// <summary>Kept separate so tests can check it without calling Stripe</summary>
        public static Stripe.PriceCreateOptions PriceOptions(NewBillingPrice price) => new()
        {
            Product = ProductId(price.PlanKey, price.Kind),
            Currency = StripePaymentGateway.Currency,
            UnitAmount = price.AmountCents,
            Recurring = price.Kind switch
            {
                BillingPriceKinds.Monthly => new Stripe.PriceRecurringOptions { Interval = "month" },
                BillingPriceKinds.Yearly => new Stripe.PriceRecurringOptions { Interval = "year" },
                _ => null,
            },
            Nickname = $"{price.PlanName} {price.Kind}",
            Metadata = new Dictionary<string, string> { ["plan"] = price.PlanKey, ["kind"] = price.Kind },
        };

        /// <summary>
        /// Stripe's message can echo what was sent, so it stays in the log's exception and what is thrown on
        /// says only what was being done
        /// </summary>
        private static PaymentGatewayException Failed(string doing, Stripe.StripeException ex) =>
            new($"Stripe couldn't {doing} ({(int)ex.HttpStatusCode} {ex.StripeError?.Code ?? ex.StripeError?.Type ?? "no code"}).", ex);
    }
}
