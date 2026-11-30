using System.Net;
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

        public async Task<CheckoutPage> CreateSiteCheckoutAsync(NewSiteCheckout checkout, CancellationToken cancellationToken = default)
        {
            try
            {
                var session = await Client.V1.Checkout.Sessions.CreateAsync(CheckoutOptions(checkout), new Stripe.RequestOptions
                {
                    // A request sent twice (a retry after a timeout) gets the first one's page, not a second
                    IdempotencyKey = $"site-order:{checkout.OrderId:N}",
                }, cancellationToken);
                return new CheckoutPage(session.Id, session.Url);
            }
            catch (Stripe.StripeException ex)
            {
                throw Failed("start a checkout", ex);
            }
        }

        /// <summary>Kept separate so tests can check it without calling Stripe</summary>
        public static Stripe.Checkout.SessionCreateOptions CheckoutOptions(NewSiteCheckout checkout)
        {
            var metadata = new Dictionary<string, string>
            {
                ["order"] = checkout.OrderId.ToString(),
                ["plan"] = checkout.PlanKey,
                ["site"] = checkout.Identifier,
            };

            var items = new List<Stripe.Checkout.SessionLineItemOptions> { new() { Price = checkout.RecurringPriceId, Quantity = 1 } };
            if (!string.IsNullOrWhiteSpace(checkout.SetupPriceId))
            {
                // A price charged once in a subscription checkout goes on the first bill only
                items.Add(new() { Price = checkout.SetupPriceId, Quantity = 1 });
            }

            return new Stripe.Checkout.SessionCreateOptions
            {
                Mode = "subscription",
                LineItems = items,
                CustomerEmail = checkout.Email,
                ClientReferenceId = checkout.OrderId.ToString(),
                SuccessUrl = checkout.SuccessUrl,
                CancelUrl = checkout.CancelUrl,
                ExpiresAt = checkout.ExpiresAt.UtcDateTime,
                // Asked for from the start, so tax can be worked out later without asking anyone again
                BillingAddressCollection = "required",
                // Stripe's merchant-of-record option, at 3.5% more on each payment. An account can have it on
                // by default for every checkout, so it is turned off here by name: the platform is the seller.
                ManagedPayments = new Stripe.Checkout.SessionManagedPaymentsOptions { Enabled = false },
                Metadata = metadata,
                SubscriptionData = new Stripe.Checkout.SessionSubscriptionDataOptions { Metadata = metadata },
            };
        }

        public async Task<SiteCheckoutState> GetSiteCheckoutAsync(string checkoutId, CancellationToken cancellationToken = default)
        {
            try
            {
                var session = await Client.V1.Checkout.Sessions.GetAsync(checkoutId, cancellationToken: cancellationToken);
                return State(session.Status, session.PaymentStatus, session.CustomerId, session.SubscriptionId);
            }
            catch (Stripe.StripeException ex)
            {
                throw Failed("read a checkout", ex);
            }
        }

        public async Task<SiteCheckoutState> ExpireSiteCheckoutAsync(string checkoutId, CancellationToken cancellationToken = default)
        {
            try
            {
                var session = await Client.V1.Checkout.Sessions.ExpireAsync(checkoutId, cancellationToken: cancellationToken);
                return State(session.Status, session.PaymentStatus, session.CustomerId, session.SubscriptionId);
            }
            catch (Stripe.StripeException ex) when (ex.HttpStatusCode == HttpStatusCode.BadRequest)
            {
                // Stripe refuses to expire a checkout that is no longer open: it was paid, or had already
                // expired. Which of the two is for Stripe to say, so it is asked.
                return await GetSiteCheckoutAsync(checkoutId, cancellationToken);
            }
            catch (Stripe.StripeException ex)
            {
                throw Failed("close a checkout", ex);
            }
        }

        /// <summary>
        /// A checkout is paid only when Stripe says it is complete and the money is in (or none was due).
        /// "Complete" alone can mean a payment still on its way.
        /// </summary>
        public static SiteCheckoutState State(string? status, string? paymentStatus, string? customerId, string? subscriptionId) => status switch
        {
            "complete" when paymentStatus is "paid" or "no_payment_required" => new(SiteCheckoutStatus.Paid, customerId, subscriptionId),
            "expired" => new(SiteCheckoutStatus.Closed),
            _ => new(SiteCheckoutStatus.Open),
        };

        public BillingEvent? ReadEvent(string payload, string? signature)
        {
            if (string.IsNullOrWhiteSpace(settings.BillingWebhookSecret) || string.IsNullOrWhiteSpace(signature) || string.IsNullOrEmpty(payload))
            {
                return null;
            }

            try
            {
                // Checks the signature and that the event is recent. Only a few plain fields are read, so
                // the library and the endpoint being on different versions of the API is fine.
                var stripeEvent = Stripe.EventUtility.ConstructEvent(payload, signature, settings.BillingWebhookSecret, throwOnApiVersionMismatch: false);
                var (customer, subscription) = Subject(payload);
                return new BillingEvent(stripeEvent.Id, stripeEvent.Type, stripeEvent.Livemode, string.IsNullOrEmpty(stripeEvent.Account), customer, subscription);
            }
            catch (Exception ex) when (ex is Stripe.StripeException or Newtonsoft.Json.JsonException or System.Text.Json.JsonException or ArgumentException or FormatException)
            {
                return null;
            }
        }

        /// <summary>
        /// Who and what an event is about, read from its body as plain JSON so that it doesn't depend on
        /// which version of the API the event was written in. A subscription's own event carries its
        /// reference as "id"; an invoice names its subscription, in one of two places by version.
        /// </summary>
        public static (string? CustomerId, string? SubscriptionId) Subject(string payload)
        {
            try
            {
                var subject = Newtonsoft.Json.Linq.JObject.Parse(payload)["data"]?["object"] as Newtonsoft.Json.Linq.JObject;
                if (subject == null)
                {
                    return (null, null);
                }

                static string? Text(Newtonsoft.Json.Linq.JToken? token) =>
                    token?.Type == Newtonsoft.Json.Linq.JTokenType.String ? (string?)token : null;

                var subscription = (string?)subject["object"] == "subscription"
                    ? Text(subject["id"])
                    : Text(subject["subscription"]) ?? Text(subject["parent"]?["subscription_details"]?["subscription"]);
                return (Text(subject["customer"]), subscription);
            }
            catch (Newtonsoft.Json.JsonException)
            {
                return (null, null);
            }
        }

        public async Task<SubscriptionState?> GetSubscriptionAsync(string subscriptionId, CancellationToken cancellationToken = default)
        {
            try
            {
                var subscription = await Client.V1.Subscriptions.GetAsync(subscriptionId, cancellationToken: cancellationToken);
                var item = subscription.Items?.Data?.FirstOrDefault();
                var metadata = subscription.Metadata ?? [];

                return new SubscriptionState(subscription.Id, subscription.CustomerId, subscription.Status,
                    When(item?.CurrentPeriodEnd), subscription.CancelAtPeriodEnd, When(subscription.CanceledAt), When(subscription.StartDate),
                    Cents(item?.Price?.UnitAmount), IntervalOf(item?.Price?.Recurring?.Interval),
                    metadata.GetValueOrDefault("site"), metadata.GetValueOrDefault("plan"));
            }
            catch (Stripe.StripeException ex) when (ex.HttpStatusCode == HttpStatusCode.NotFound)
            {
                return null;
            }
            catch (Stripe.StripeException ex)
            {
                throw Failed("read a subscription", ex);
            }
        }

        public async Task<IReadOnlyList<InvoiceState>> ListInvoicesAsync(string subscriptionId, DateTimeOffset chargesSince, CancellationToken cancellationToken = default)
        {
            try
            {
                var invoices = await Client.V1.Invoices.ListAsync(new Stripe.InvoiceListOptions
                {
                    Subscription = subscriptionId,
                    Limit = 100,
                    Expand = ["data.payments"],
                }, cancellationToken: cancellationToken);

                var states = new List<InvoiceState>();
                foreach (var invoice in invoices.Data)
                {
                    var created = When(invoice.Created) ?? DateTimeOffset.MinValue;
                    int? refunded = null;
                    bool? disputed = null;

                    // What was given back or disputed is on the charge, two steps from the invoice. Only
                    // recent bills are followed that far: an old one's refund would long since be recorded.
                    if (invoice.Status == "paid" && created >= chargesSince)
                    {
                        refunded = 0;
                        disputed = false;
                        foreach (var paymentIntentId in (invoice.Payments?.Data ?? []).Select(p => p.Payment?.PaymentIntentId).Where(id => !string.IsNullOrEmpty(id)))
                        {
                            var intent = await Client.V1.PaymentIntents.GetAsync(paymentIntentId,
                                new Stripe.PaymentIntentGetOptions { Expand = ["latest_charge"] }, cancellationToken: cancellationToken);
                            refunded += Cents(intent.LatestCharge?.AmountRefunded);
                            disputed |= intent.LatestCharge?.Disputed == true;
                        }
                    }

                    states.Add(new InvoiceState(invoice.Id, invoice.Number, invoice.Status ?? "draft", Cents(invoice.AmountDue), Cents(invoice.AmountPaid),
                        created, When(invoice.StatusTransitions?.PaidAt), invoice.BillingReason, invoice.HostedInvoiceUrl, refunded, disputed));
                }

                return states;
            }
            catch (Stripe.StripeException ex)
            {
                throw Failed("read a subscription's invoices", ex);
            }
        }

        private static DateTimeOffset? When(DateTime? value) =>
            value is { } time && time > DateTime.UnixEpoch ? new DateTimeOffset(DateTime.SpecifyKind(time, DateTimeKind.Utc)) : null;

        private static int Cents(long? amount) => amount is > 0 and <= int.MaxValue ? (int)amount.Value : 0;

        /// <summary>Stripe's "month" and "year" in this library's words; null for a period no plan here has</summary>
        public static string? IntervalOf(string? interval) => interval switch
        {
            "month" => BillingIntervals.Monthly,
            "year" => BillingIntervals.Yearly,
            _ => null,
        };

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
