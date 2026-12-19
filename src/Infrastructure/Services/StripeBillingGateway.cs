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

        /// <summary>Marks the portal settings made here, with the plan they are for</summary>
        public const string PortalPlan = "elysian_plan";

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
                return State(session.Status, session.PaymentStatus, session.CustomerId, session.SubscriptionId, session.PaymentIntentId);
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
                return State(session.Status, session.PaymentStatus, session.CustomerId, session.SubscriptionId, session.PaymentIntentId);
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
        public static SiteCheckoutState State(string? status, string? paymentStatus, string? customerId, string? subscriptionId, string? paymentId = null) => status switch
        {
            "complete" when paymentStatus is "paid" or "no_payment_required" => new(SiteCheckoutStatus.Paid, customerId, subscriptionId, paymentId),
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
                var (customer, subscription, payment) = Subject(payload);
                return new BillingEvent(stripeEvent.Id, stripeEvent.Type, stripeEvent.Livemode, string.IsNullOrEmpty(stripeEvent.Account), customer, subscription, payment);
            }
            catch (Exception ex) when (ex is Stripe.StripeException or Newtonsoft.Json.JsonException or System.Text.Json.JsonException or ArgumentException or FormatException)
            {
                return null;
            }
        }

        /// <summary>
        /// Who and what an event is about, read from its body as plain JSON so that it doesn't depend on
        /// which version of the API the event was written in. A subscription's own event carries its
        /// reference as "id"; an invoice names its subscription, in one of two places by version. A charge and
        /// a dispute name the payment they belong to.
        /// </summary>
        public static (string? CustomerId, string? SubscriptionId, string? PaymentId) Subject(string payload)
        {
            try
            {
                var subject = Newtonsoft.Json.Linq.JObject.Parse(payload)["data"]?["object"] as Newtonsoft.Json.Linq.JObject;
                if (subject == null)
                {
                    return (null, null, null);
                }

                static string? Text(Newtonsoft.Json.Linq.JToken? token) =>
                    token?.Type == Newtonsoft.Json.Linq.JTokenType.String ? (string?)token : null;

                var subscription = (string?)subject["object"] == "subscription"
                    ? Text(subject["id"])
                    : Text(subject["subscription"]) ?? Text(subject["parent"]?["subscription_details"]?["subscription"]);
                return (Text(subject["customer"]), subscription, Text(subject["payment_intent"]));
            }
            catch (Newtonsoft.Json.JsonException)
            {
                return (null, null, null);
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

        public async Task<CheckoutPage> CreateBillCheckoutAsync(NewBillCheckout checkout, CancellationToken cancellationToken = default)
        {
            try
            {
                // The products a bill's amounts belong to, made the first time each is needed. One paid once is
                // for something different each time, so it names what it is for instead.
                string[] kinds = checkout.Interval == BillingIntervals.Once ? []
                    : checkout.SetupCents > 0 ? [BillingPriceKinds.Monthly, BillingPriceKinds.Setup]
                    : [BillingPriceKinds.Monthly];
                foreach (var kind in kinds)
                {
                    try
                    {
                        await Client.V1.Products.CreateAsync(ProductOptions(new NewBillingPrice(checkout.Product, checkout.ProductName, kind, 0)), cancellationToken: cancellationToken);
                    }
                    catch (Stripe.StripeException ex) when (ex.StripeError?.Code == AlreadyExists)
                    {
                    }
                }

                var session = await Client.V1.Checkout.Sessions.CreateAsync(BillOptions(checkout), new Stripe.RequestOptions
                {
                    IdempotencyKey = $"site-bill:{checkout.OrderId:N}:{checkout.Attempt}",
                }, cancellationToken);
                return new CheckoutPage(session.Id, session.Url);
            }
            catch (Stripe.StripeException ex)
            {
                throw Failed("start a checkout", ex);
            }
        }

        /// <summary>Kept separate so tests can check it without calling Stripe</summary>
        public static Stripe.Checkout.SessionCreateOptions BillOptions(NewBillCheckout checkout)
        {
            var metadata = new Dictionary<string, string>
            {
                ["order"] = checkout.OrderId.ToString(),
                ["plan"] = checkout.Product,
                ["site"] = checkout.Identifier,
            };
            if (checkout.Interval == BillingIntervals.Once)
            {
                return OnceOptions(checkout, metadata);
            }

            var items = new List<Stripe.Checkout.SessionLineItemOptions>
            {
                new()
                {
                    Quantity = 1,
                    PriceData = new Stripe.Checkout.SessionLineItemPriceDataOptions
                    {
                        Currency = StripePaymentGateway.Currency,
                        UnitAmount = checkout.RecurringCents,
                        Product = ProductId(checkout.Product, BillingPriceKinds.Monthly),
                        Recurring = new Stripe.Checkout.SessionLineItemPriceDataRecurringOptions { Interval = checkout.Interval == BillingIntervals.Yearly ? "year" : "month" },
                    },
                },
            };
            if (checkout.SetupCents > 0)
            {
                items.Add(new()
                {
                    Quantity = 1,
                    PriceData = new Stripe.Checkout.SessionLineItemPriceDataOptions
                    {
                        Currency = StripePaymentGateway.Currency,
                        UnitAmount = checkout.SetupCents,
                        Product = ProductId(checkout.Product, BillingPriceKinds.Setup),
                    },
                });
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
                BillingAddressCollection = "required",
                ManagedPayments = new Stripe.Checkout.SessionManagedPaymentsOptions { Enabled = false },
                Metadata = metadata,
                SubscriptionData = new Stripe.Checkout.SessionSubscriptionDataOptions { Metadata = metadata },
            };
        }

        /// <summary>A bill paid once: one amount, no subscription, and the receipt emailed to its payer</summary>
        private static Stripe.Checkout.SessionCreateOptions OnceOptions(NewBillCheckout checkout, Dictionary<string, string> metadata) => new()
        {
            Mode = "payment",
            // What the bill and its page say: by card, which Apple Pay and Google Pay are too. Left to itself Stripe
            // also offers bank payments, which take days to clear, and paying in instalments.
            AllowedPaymentMethodTypes = ["card"],
            LineItems =
            [
                new()
                {
                    Quantity = 1,
                    PriceData = new Stripe.Checkout.SessionLineItemPriceDataOptions
                    {
                        Currency = StripePaymentGateway.Currency,
                        UnitAmount = checkout.SetupCents,
                        ProductData = new Stripe.Checkout.SessionLineItemPriceDataProductDataOptions { Name = checkout.Description },
                    },
                },
            ],
            CustomerEmail = checkout.Email,
            ClientReferenceId = checkout.OrderId.ToString(),
            SuccessUrl = checkout.SuccessUrl,
            CancelUrl = checkout.CancelUrl,
            ExpiresAt = checkout.ExpiresAt.UtcDateTime,
            BillingAddressCollection = "required",
            ManagedPayments = new Stripe.Checkout.SessionManagedPaymentsOptions { Enabled = false },
            Metadata = metadata,
            PaymentIntentData = new Stripe.Checkout.SessionPaymentIntentDataOptions
            {
                Description = $"{checkout.Description} ({checkout.Identifier})",
                ReceiptEmail = checkout.Email,
                Metadata = metadata,
            },
        };

        public async Task<OncePaymentState?> GetOncePaymentAsync(string paymentId, CancellationToken cancellationToken = default)
        {
            try
            {
                var intent = await Client.V1.PaymentIntents.GetAsync(paymentId, new Stripe.PaymentIntentGetOptions { Expand = ["latest_charge"] },
                    cancellationToken: cancellationToken);
                return new OncePaymentState(Cents(intent.AmountReceived), Cents(intent.LatestCharge?.AmountRefunded), intent.LatestCharge?.Disputed == true);
            }
            catch (Stripe.StripeException ex) when (ex.HttpStatusCode == HttpStatusCode.NotFound)
            {
                return null;
            }
            catch (Stripe.StripeException ex)
            {
                throw Failed("read a payment", ex);
            }
        }

        /// <summary>How Stripe's references to a payment start. Anything else a refund is asked for by is an invoice.</summary>
        private const string PaymentPrefix = "pi_";

        public async Task<int> RefundInvoiceAsync(string invoiceId, int? amountCents, string reference, CancellationToken cancellationToken = default)
        {
            try
            {
                var paymentIntentId = invoiceId;
                if (!invoiceId.StartsWith(PaymentPrefix, StringComparison.Ordinal))
                {
                    var invoice = await Client.V1.Invoices.GetAsync(invoiceId, new Stripe.InvoiceGetOptions { Expand = ["payments"] }, cancellationToken: cancellationToken);
                    paymentIntentId = (invoice.Payments?.Data ?? []).Select(p => p.Payment?.PaymentIntentId).FirstOrDefault(id => !string.IsNullOrEmpty(id))
                        ?? throw new PaymentGatewayException("That invoice has no payment to give back.");
                }

                var refund = await Client.V1.Refunds.CreateAsync(new Stripe.RefundCreateOptions
                {
                    PaymentIntent = paymentIntentId,
                    Amount = amountCents,
                    Reason = "requested_by_customer",
                    Metadata = new Dictionary<string, string> { ["reference"] = reference },
                }, cancellationToken: cancellationToken);
                return Cents(refund.Amount);
            }
            catch (Stripe.StripeException ex)
            {
                throw Failed("give a payment back", ex);
            }
        }

        public async Task CancelSubscriptionAsync(string subscriptionId, bool atPeriodEnd, CancellationToken cancellationToken = default)
        {
            try
            {
                if (atPeriodEnd)
                {
                    await Client.V1.Subscriptions.UpdateAsync(subscriptionId, new Stripe.SubscriptionUpdateOptions { CancelAtPeriodEnd = true }, cancellationToken: cancellationToken);
                }
                else
                {
                    await Client.V1.Subscriptions.CancelAsync(subscriptionId, cancellationToken: cancellationToken);
                }
            }
            catch (Stripe.StripeException ex)
            {
                throw Failed("cancel a subscription", ex);
            }
        }

        public async Task ResumeSubscriptionAsync(string subscriptionId, CancellationToken cancellationToken = default)
        {
            try
            {
                await Client.V1.Subscriptions.UpdateAsync(subscriptionId, new Stripe.SubscriptionUpdateOptions { CancelAtPeriodEnd = false }, cancellationToken: cancellationToken);
            }
            catch (Stripe.StripeException ex)
            {
                throw Failed("take back a cancellation", ex);
            }
        }

        public async Task ChangeSubscriptionAsync(SubscriptionChange change, CancellationToken cancellationToken = default)
        {
            try
            {
                var subscription = await Client.V1.Subscriptions.GetAsync(change.SubscriptionId, cancellationToken: cancellationToken);
                var item = subscription.Items?.Data?.FirstOrDefault()
                    ?? throw new PaymentGatewayException("That subscription has nothing on it to change.");

                if (change.OnceCents > 0)
                {
                    // Waits on the customer for the next invoice, which the change below raises at once
                    await Client.V1.InvoiceItems.CreateAsync(new Stripe.InvoiceItemCreateOptions
                    {
                        Customer = subscription.CustomerId,
                        Subscription = subscription.Id,
                        Amount = change.OnceCents,
                        Currency = StripePaymentGateway.Currency,
                        Description = change.OnceLabel,
                    }, cancellationToken: cancellationToken);
                }

                var metadata = new Dictionary<string, string>(subscription.Metadata ?? []);
                if (!string.IsNullOrEmpty(change.Plan))
                {
                    metadata["plan"] = change.Plan;
                }

                await Client.V1.Subscriptions.UpdateAsync(subscription.Id, new Stripe.SubscriptionUpdateOptions
                {
                    Items = [new Stripe.SubscriptionItemOptions { Id = item.Id, Price = change.PriceId }],
                    // The difference for what is left of the period, and anything charged once, billed now
                    ProrationBehavior = "always_invoice",
                    Metadata = metadata,
                }, cancellationToken: cancellationToken);
            }
            catch (Stripe.StripeException ex)
            {
                throw Failed("change a subscription", ex);
            }
        }

        public async Task ExtendSubscriptionAsync(string subscriptionId, DateTimeOffset until, CancellationToken cancellationToken = default)
        {
            try
            {
                // A free period to that date: nothing is charged before it, and the usual price after
                await Client.V1.Subscriptions.UpdateAsync(subscriptionId, new Stripe.SubscriptionUpdateOptions
                {
                    TrialEnd = until.UtcDateTime,
                    ProrationBehavior = "none",
                }, cancellationToken: cancellationToken);
            }
            catch (Stripe.StripeException ex)
            {
                throw Failed("push a charge back", ex);
            }
        }

        public async Task<string> CreatePortalLinkAsync(string customerId, string returnUrl, PortalSwitching? switching = null, CancellationToken cancellationToken = default)
        {
            try
            {
                var configuration = switching == null ? null : await SwitchingPortalAsync(switching, cancellationToken);
                var options = new Stripe.BillingPortal.SessionCreateOptions { Customer = customerId, ReturnUrl = returnUrl };
                if (configuration != null)
                {
                    options.Configuration = configuration;
                }

                var session = await Client.V1.BillingPortal.Sessions.CreateAsync(options, cancellationToken: cancellationToken);
                return session.Url;
            }
            catch (Stripe.StripeException ex)
            {
                throw Failed("open the billing page", ex);
            }
        }

        /// <summary>
        /// The portal's settings for customers of one plan. Stripe's portal offers every price it is set up with
        /// to everyone, so a plan has settings of its own that list only its own two prices: with both plans in
        /// the dashboard's settings, a customer could take the plan above without its setup fee or its features.
        ///
        /// Everything else is copied from the dashboard's settings each time, so those stay the one place to
        /// change the portal. Stripe can't delete settings, only retire them, so a plan's are found and reused.
        /// </summary>
        /// <returns>Stripe's reference for the settings; null when the portal has never been set up in the dashboard</returns>
        private async Task<string?> SwitchingPortalAsync(PortalSwitching switching, CancellationToken cancellationToken)
        {
            var portals = Client.V1.BillingPortal.Configurations;
            Stripe.BillingPortal.Configuration? dashboard = null, existing = null;
            await foreach (var portal in portals.ListAutoPagingAsync(new Stripe.BillingPortal.ConfigurationListOptions { Active = true, Limit = 100 }, cancellationToken: cancellationToken))
            {
                if (portal.IsDefault)
                {
                    dashboard = portal;
                }
                else if (portal.Metadata?.GetValueOrDefault(PortalPlan) == switching.PlanKey)
                {
                    existing ??= portal;
                }
            }

            if (dashboard == null)
            {
                return null;
            }

            var features = PortalFeatures(dashboard.Features, switching);
            var profile = PortalProfile(dashboard.BusinessProfile);

            var settled = existing == null
                ? await portals.CreateAsync(new Stripe.BillingPortal.ConfigurationCreateOptions
                {
                    Name = $"{ProductName(switching.PlanName, BillingPriceKinds.Monthly)}: monthly or yearly",
                    BusinessProfile = profile,
                    Features = features,
                    Metadata = new Dictionary<string, string> { [PortalPlan] = switching.PlanKey },
                }, cancellationToken: cancellationToken)
                : await portals.UpdateAsync(existing.Id, new Stripe.BillingPortal.ConfigurationUpdateOptions
                {
                    BusinessProfile = profile,
                    Features = features,
                }, cancellationToken: cancellationToken);
            return settled.Id;
        }

        /// <summary>
        /// The words and links at the top of the portal. Stripe refuses to be sent a blank one, and its library
        /// sends a property that was set to null as a blank, so a blank one is never set at all. Kept separate so
        /// tests can check it without calling Stripe.
        /// </summary>
        public static Stripe.BillingPortal.ConfigurationBusinessProfileOptions PortalProfile(Stripe.BillingPortal.ConfigurationBusinessProfile? dashboard)
        {
            var profile = new Stripe.BillingPortal.ConfigurationBusinessProfileOptions();
            if (!string.IsNullOrWhiteSpace(dashboard?.Headline)) profile.Headline = dashboard.Headline;
            if (!string.IsNullOrWhiteSpace(dashboard?.PrivacyPolicyUrl)) profile.PrivacyPolicyUrl = dashboard.PrivacyPolicyUrl;
            if (!string.IsNullOrWhiteSpace(dashboard?.TermsOfServiceUrl)) profile.TermsOfServiceUrl = dashboard.TermsOfServiceUrl;
            return profile;
        }

        /// <summary>
        /// The dashboard's portal features, with switching between one plan's two prices. Kept separate so tests
        /// can check it without calling Stripe.
        /// </summary>
        public static Stripe.BillingPortal.ConfigurationFeaturesOptions PortalFeatures(Stripe.BillingPortal.ConfigurationFeatures? dashboard, PortalSwitching switching)
        {
            // Set only where the dashboard has a value, for the reason PortalProfile gives
            var customer = new Stripe.BillingPortal.ConfigurationFeaturesCustomerUpdateOptions { Enabled = dashboard?.CustomerUpdate?.Enabled ?? false };
            if (dashboard?.CustomerUpdate?.AllowedUpdates is { Count: > 0 } allowed) customer.AllowedUpdates = [.. allowed];

            var card = new Stripe.BillingPortal.ConfigurationFeaturesPaymentMethodUpdateOptions { Enabled = dashboard?.PaymentMethodUpdate?.Enabled ?? false };
            if (!string.IsNullOrEmpty(dashboard?.PaymentMethodUpdate?.PaymentMethodConfiguration)) card.PaymentMethodConfiguration = dashboard.PaymentMethodUpdate.PaymentMethodConfiguration;

            var cancel = new Stripe.BillingPortal.ConfigurationFeaturesSubscriptionCancelOptions { Enabled = dashboard?.SubscriptionCancel?.Enabled ?? false };
            if (!string.IsNullOrEmpty(dashboard?.SubscriptionCancel?.Mode)) cancel.Mode = dashboard.SubscriptionCancel.Mode;
            if (!string.IsNullOrEmpty(dashboard?.SubscriptionCancel?.ProrationBehavior)) cancel.ProrationBehavior = dashboard.SubscriptionCancel.ProrationBehavior;
            if (dashboard?.SubscriptionCancel?.CancellationReason is { Options.Count: > 0 } why) cancel.CancellationReason = new() { Enabled = why.Enabled, Options = [.. why.Options] };

            return new()
            {
                CustomerUpdate = customer,
                InvoiceHistory = new() { Enabled = dashboard?.InvoiceHistory?.Enabled ?? false },
                PaymentMethodUpdate = card,
                SubscriptionCancel = cancel,
                SubscriptionUpdate = new()
                {
                    Enabled = true,
                    // The price only: not how many of it, and not a promotion code
                    DefaultAllowedUpdates = ["price"],
                    Products =
                    [
                        new()
                        {
                            Product = ProductId(switching.PlanKey, BillingPriceKinds.Monthly),
                            Prices = [switching.MonthlyPriceId, switching.YearlyPriceId],
                        },
                    ],
                    // At once, as a change made in the back office is: what is left of the period counts towards
                    // the new price, and anything over stays as credit for later bills. Not put off to the end of
                    // the period, because Stripe then puts the subscription on a schedule, and a subscription on
                    // one can't be cancelled or changed from here until it is taken off it.
                    ProrationBehavior = "always_invoice",
                    // Free time that was given is kept
                    TrialUpdateBehavior = "continue_trial",
                },
            };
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
