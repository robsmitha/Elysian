using Elysian.Application.Interfaces;
using Elysian.Domain.Data;
using Elysian.Infrastructure.Services;
using Elysian.Infrastructure.Settings;
using Elysian.Tests.Payments;
using Microsoft.Extensions.Options;

namespace Elysian.Tests.Billing
{
    /// <summary>
    /// The billing gateway against Stripe itself, in a sandbox. Runs only on a machine that has a sandbox key
    /// (see <see cref="StripeSandboxTests"/>) and passes without doing anything everywhere else.
    ///
    /// The first run leaves two products in the sandbox, "Elysian automated test site" and its setup; every
    /// run leaves two retired prices on them. A live key is refused.
    /// </summary>
    public class StripeBillingSandboxTests
    {
        [Fact]
        public async Task A_plans_prices_can_be_made_retired_and_brought_back()
        {
            if (StripeSandboxTests.Key == null) return;

            var settings = new StripeSettings { SecretKey = StripeSandboxTests.Key, AdminAppUrl = "https://manage.example.com" };
            Assert.True(settings.IsTestMode, "Only a sandbox or test key may be used here.");
            var gateway = new StripeBillingGateway(Options.Create(settings));
            Assert.True(gateway.IsConfigured);
            Assert.False(gateway.IsLive);

            // The product is made by the first of these and found again by every one after it
            var monthly = await gateway.CreatePriceAsync(new NewBillingPrice("elysian-test", "Elysian automated test", BillingPriceKinds.Monthly, 20_00));
            var yearly = await gateway.CreatePriceAsync(new NewBillingPrice("elysian-test", "Elysian automated test", BillingPriceKinds.Yearly, 200_00));
            var setup = await gateway.CreatePriceAsync(new NewBillingPrice("elysian-test", "Elysian automated test", BillingPriceKinds.Setup, 400_00));

            Assert.All(new[] { monthly, yearly, setup }, id => Assert.StartsWith("price_", id));
            Assert.Equal(3, new[] { monthly, yearly, setup }.Distinct().Count());

            await gateway.SetPriceActiveAsync(monthly, false);
            await gateway.SetPriceActiveAsync(monthly, true);

            foreach (var id in new[] { monthly, yearly, setup })
            {
                await gateway.SetPriceActiveAsync(id, false);
            }

            var ex = await Assert.ThrowsAsync<PaymentGatewayException>(() => gateway.SetPriceActiveAsync("price_that_does_not_exist", false));
            Assert.Contains("retire a price", ex.Message);
        }

        /// <summary>Leaves one expired checkout and two retired prices in the sandbox. Nobody is charged: the page is never paid.</summary>
        [Fact]
        public async Task A_sites_payment_page_can_be_made_read_and_closed()
        {
            if (StripeSandboxTests.Key == null) return;

            var settings = new StripeSettings { SecretKey = StripeSandboxTests.Key, AdminAppUrl = "https://manage.example.com" };
            Assert.True(settings.IsTestMode, "Only a sandbox or test key may be used here.");
            var gateway = new StripeBillingGateway(Options.Create(settings));

            var monthly = await gateway.CreatePriceAsync(new NewBillingPrice("elysian-test", "Elysian automated test", BillingPriceKinds.Monthly, 20_00));
            var setup = await gateway.CreatePriceAsync(new NewBillingPrice("elysian-test", "Elysian automated test", BillingPriceKinds.Setup, 400_00));
            try
            {
                var page = await gateway.CreateSiteCheckoutAsync(new NewSiteCheckout(Guid.NewGuid(), "elysian-test", "elysian-test-site", monthly, setup,
                    "buyer@example.com", "https://example.com/start/done/?order=test", "https://example.com/start/?cancelled=test",
                    DateTimeOffset.UtcNow.AddMinutes(45)));

                Assert.StartsWith("cs_test_", page.Id);
                var address = new Uri(page.Url);
                Assert.True(address.Host == "stripe.com" || address.Host.EndsWith(".stripe.com", StringComparison.Ordinal),
                    $"The payment page is expected on a stripe.com host, not {address.Host}.");

                var open = await gateway.GetSiteCheckoutAsync(page.Id);
                Assert.Equal(SiteCheckoutStatus.Open, open.Status);
                Assert.Null(open.SubscriptionId);

                Assert.Equal(SiteCheckoutStatus.Closed, (await gateway.ExpireSiteCheckoutAsync(page.Id)).Status);
                // Closing one that is already closed asks Stripe what became of it
                Assert.Equal(SiteCheckoutStatus.Closed, (await gateway.ExpireSiteCheckoutAsync(page.Id)).Status);
                Assert.Equal(SiteCheckoutStatus.Closed, (await gateway.GetSiteCheckoutAsync(page.Id)).Status);
            }
            finally
            {
                await gateway.SetPriceActiveAsync(monthly, false);
                await gateway.SetPriceActiveAsync(setup, false);
            }

            await Assert.ThrowsAsync<PaymentGatewayException>(() => gateway.GetSiteCheckoutAsync("cs_test_that_does_not_exist"));
        }

        /// <summary>Leaves one expired checkout and two "Elysian automated test" products in the sandbox. Nobody is charged.</summary>
        [Fact]
        public async Task A_bills_payment_page_can_be_made_for_any_amount_and_closed()
        {
            if (StripeSandboxTests.Key == null) return;

            var settings = new StripeSettings { SecretKey = StripeSandboxTests.Key, AdminAppUrl = "https://manage.example.com" };
            Assert.True(settings.IsTestMode, "Only a sandbox or test key may be used here.");
            var gateway = new StripeBillingGateway(Options.Create(settings));

            var page = await gateway.CreateBillCheckoutAsync(new NewBillCheckout(Guid.NewGuid(), 1, "elysian-test", "Elysian automated test", "elysian-test-site",
                BillingIntervals.Yearly, 612_34, 150_00, "payer@example.com", "https://example.com/start/done/?order=test", "https://example.com/start/pay/?bill=test",
                DateTimeOffset.UtcNow.AddMinutes(45)));

            Assert.StartsWith("cs_test_", page.Id);
            Assert.EndsWith("stripe.com", new Uri(page.Url).Host);
            Assert.Equal(SiteCheckoutStatus.Open, (await gateway.GetSiteCheckoutAsync(page.Id)).Status);
            Assert.Equal(SiteCheckoutStatus.Closed, (await gateway.ExpireSiteCheckoutAsync(page.Id)).Status);
        }

        /// <summary>A bill paid once, as Stripe takes it: a page made and closed, then a payment made, read and partly given back</summary>
        [Fact]
        public async Task A_bill_paid_once_has_a_page_and_its_payment_can_be_read_and_given_back()
        {
            if (StripeSandboxTests.Key == null) return;

            var settings = new StripeSettings { SecretKey = StripeSandboxTests.Key, AdminAppUrl = "https://manage.example.com" };
            Assert.True(settings.IsTestMode, "Only a sandbox or test key may be used here.");
            var gateway = new StripeBillingGateway(Options.Create(settings));

            var page = await gateway.CreateBillCheckoutAsync(new NewBillCheckout(Guid.NewGuid(), 1, "elysian-test", "Elysian automated test", "elysian-test-site",
                BillingIntervals.Once, 0, 50_00, "payer@example.com", "https://example.com/start/done/?order=test", "https://example.com/start/pay/?bill=test",
                DateTimeOffset.UtcNow.AddMinutes(45), "Domain setup"));
            Assert.StartsWith("cs_test_", page.Id);
            Assert.Equal(SiteCheckoutStatus.Open, (await gateway.GetSiteCheckoutAsync(page.Id)).Status);
            Assert.Equal(SiteCheckoutStatus.Closed, (await gateway.ExpireSiteCheckoutAsync(page.Id)).Status);

            var intent = await new Stripe.StripeClient(StripeSandboxTests.Key).V1.PaymentIntents.CreateAsync(new Stripe.PaymentIntentCreateOptions
            {
                Amount = 50_00, Currency = "usd", PaymentMethod = "pm_card_visa", Confirm = true, Description = "Elysian automated test",
                AutomaticPaymentMethods = new Stripe.PaymentIntentAutomaticPaymentMethodsOptions { Enabled = true, AllowRedirects = "never" },
            });
            Assert.Equal(new OncePaymentState(50_00, 0, false), await gateway.GetOncePaymentAsync(intent.Id));
            Assert.Equal(20_00, await gateway.RefundInvoiceAsync(intent.Id, 20_00, $"elysian-test-{Guid.NewGuid():N}"));
            Assert.Equal(new OncePaymentState(50_00, 20_00, false), await gateway.GetOncePaymentAsync(intent.Id));
        }

        /// <summary>
        /// Needs one subscription in the sandbox that somebody bought, and the customer portal switched on
        /// there; passes without doing anything when there is no such subscription. Makes a link and nothing else.
        /// </summary>
        [Fact]
        public async Task A_customers_billing_page_can_be_opened()
        {
            if (StripeSandboxTests.Key == null) return;

            var settings = new StripeSettings { SecretKey = StripeSandboxTests.Key, AdminAppUrl = "https://manage.example.com" };
            Assert.True(settings.IsTestMode, "Only a sandbox or test key may be used here.");
            var gateway = new StripeBillingGateway(Options.Create(settings));

            var bought = (await new Stripe.StripeClient(StripeSandboxTests.Key).V1.Subscriptions.ListAsync(new Stripe.SubscriptionListOptions { Status = "all", Limit = 20 }))
                .Data.FirstOrDefault(s => s.Metadata != null && s.Metadata.ContainsKey("site"));
            if (bought == null) return;

            var url = await gateway.CreatePortalLinkAsync(bought.CustomerId, "https://manage.example.com/s/elysian-test/plan");

            var address = new Uri(url);
            Assert.Equal(Uri.UriSchemeHttps, address.Scheme);
            Assert.EndsWith("stripe.com", address.Host);
        }

        /// <summary>
        /// Needs what the test above needs. Leaves one set of portal settings for the "elysian-test" plan, which
        /// each run finds and reuses, and three retired prices.
        /// </summary>
        [Fact]
        public async Task A_customers_billing_page_can_switch_between_one_plans_two_prices()
        {
            if (StripeSandboxTests.Key == null) return;

            var settings = new StripeSettings { SecretKey = StripeSandboxTests.Key, AdminAppUrl = "https://manage.example.com" };
            Assert.True(settings.IsTestMode, "Only a sandbox or test key may be used here.");
            var gateway = new StripeBillingGateway(Options.Create(settings));
            var stripe = new Stripe.StripeClient(StripeSandboxTests.Key).V1;

            var bought = (await stripe.Subscriptions.ListAsync(new Stripe.SubscriptionListOptions { Status = "all", Limit = 20 }))
                .Data.FirstOrDefault(s => s.Metadata != null && s.Metadata.ContainsKey("site"));
            if (bought == null) return;

            var monthly = await gateway.CreatePriceAsync(new NewBillingPrice("elysian-test", "Elysian automated test", BillingPriceKinds.Monthly, 20_00));
            var yearly = await gateway.CreatePriceAsync(new NewBillingPrice("elysian-test", "Elysian automated test", BillingPriceKinds.Yearly, 200_00));
            var dearer = await gateway.CreatePriceAsync(new NewBillingPrice("elysian-test", "Elysian automated test", BillingPriceKinds.Monthly, 25_00));
            try
            {
                async Task<Stripe.BillingPortal.Configuration> OpenAsync(string month)
                {
                    var url = await gateway.CreatePortalLinkAsync(bought.CustomerId, "https://manage.example.com/s/elysian-test/plan",
                        new PortalSwitching("elysian-test", "Elysian automated test", month, yearly));
                    Assert.EndsWith("stripe.com", new Uri(url).Host);

                    return Assert.Single((await stripe.BillingPortal.Configurations.ListAsync(new Stripe.BillingPortal.ConfigurationListOptions
                    {
                        Active = true, Limit = 100, Expand = ["data.features.subscription_update.products"],
                    })).Data, c => c.Metadata != null && c.Metadata.GetValueOrDefault(StripeBillingGateway.PortalPlan) == "elysian-test");
                }

                var first = await OpenAsync(monthly);
                Assert.False(first.IsDefault);
                Assert.Equal(["price"], first.Features.SubscriptionUpdate.DefaultAllowedUpdates);
                Assert.Equal(new[] { monthly, yearly }.Order(), Assert.Single(first.Features.SubscriptionUpdate.Products).Prices.Order());

                // The plan's price changed: the same settings now offer the new one, and not the old one as well
                var second = await OpenAsync(dearer);
                Assert.Equal(first.Id, second.Id);
                Assert.Equal(new[] { dearer, yearly }.Order(), Assert.Single(second.Features.SubscriptionUpdate.Products).Prices.Order());

                // The dashboard's own settings are read, never written
                var dashboard = Assert.Single((await stripe.BillingPortal.Configurations.ListAsync(new Stripe.BillingPortal.ConfigurationListOptions { IsDefault = true })).Data);
                Assert.Equal(dashboard.Features.SubscriptionCancel.Enabled, second.Features.SubscriptionCancel.Enabled);
                Assert.Equal(dashboard.Features.InvoiceHistory.Enabled, second.Features.InvoiceHistory.Enabled);
            }
            finally
            {
                foreach (var id in new[] { monthly, yearly, dearer })
                {
                    await gateway.SetPriceActiveAsync(id, false);
                }
            }
        }

        /// <summary>
        /// Needs one subscription in the sandbox that somebody bought through the sign-up page; passes
        /// without doing anything when there is none. Reads only, and changes nothing.
        /// </summary>
        [Fact]
        public async Task A_bought_subscription_and_its_bills_can_be_read()
        {
            if (StripeSandboxTests.Key == null) return;

            var settings = new StripeSettings { SecretKey = StripeSandboxTests.Key, AdminAppUrl = "https://manage.example.com" };
            Assert.True(settings.IsTestMode, "Only a sandbox or test key may be used here.");
            var gateway = new StripeBillingGateway(Options.Create(settings));

            Assert.Null(await gateway.GetSubscriptionAsync("sub_that_does_not_exist"));

            var bought = (await new Stripe.StripeClient(StripeSandboxTests.Key).V1.Subscriptions.ListAsync(new Stripe.SubscriptionListOptions { Status = "all", Limit = 20 }))
                .Data.FirstOrDefault(s => s.Metadata != null && s.Metadata.ContainsKey("site"));
            if (bought == null) return;

            var subscription = await gateway.GetSubscriptionAsync(bought.Id);
            Assert.NotNull(subscription);
            Assert.Equal(bought.Id, subscription.Id);
            Assert.False(string.IsNullOrEmpty(subscription.Status));
            Assert.False(string.IsNullOrEmpty(subscription.CustomerId));
            Assert.False(string.IsNullOrEmpty(subscription.Site));
            Assert.False(string.IsNullOrEmpty(subscription.Plan));
            Assert.Contains(subscription.Interval, new[] { BillingIntervals.Monthly, BillingIntervals.Yearly });
            Assert.True(subscription.AmountCents > 0);
            Assert.NotNull(subscription.StartedAt);
            if (subscription.Status != "canceled")
            {
                Assert.NotNull(subscription.CurrentPeriodEnd);
                Assert.True(subscription.CurrentPeriodEnd > subscription.StartedAt);
            }

            var invoices = await gateway.ListInvoicesAsync(bought.Id, DateTimeOffset.UtcNow.AddDays(-120));
            var first = invoices.Last();
            Assert.StartsWith("in_", first.Id);
            Assert.Equal("subscription_create", first.Reason);
            Assert.True(first.CreatedAt > DateTimeOffset.UtcNow.AddYears(-1));
            if (first.Status == "paid")
            {
                Assert.True(first.AmountPaidCents > 0);
                Assert.NotNull(first.PaidAt);
                Assert.StartsWith("https://", first.Url);
                // Followed through to its charge, which is where a refund or a dispute shows
                Assert.NotNull(first.RefundedCents);
                Assert.NotNull(first.Disputed);
                Assert.InRange(first.RefundedCents.Value, 0, first.AmountPaidCents);
            }

            // Too old to follow to its charge: reported without, never as "not refunded"
            var unfollowed = await gateway.ListInvoicesAsync(bought.Id, DateTimeOffset.UtcNow.AddDays(1));
            Assert.All(unfollowed, i => Assert.Null(i.RefundedCents));
        }
    }
}
