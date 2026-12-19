using Elysian.Application.Features.Billing;
using Elysian.Application.Interfaces;
using Elysian.Domain.Data;
using Elysian.Infrastructure.Services;
using Elysian.Infrastructure.Settings;
using Elysian.Tests.Payments;
using Microsoft.Extensions.Options;

namespace Elysian.Tests.Billing
{
    /// <summary>
    /// A renewal that can't be collected, against Stripe itself, with a test clock standing in for the weeks it
    /// takes. Runs only on a machine that has a sandbox key (see <see cref="StripeSandboxTests"/>) and passes
    /// without doing anything everywhere else. Takes a little over a minute, so it has a class of its own and runs
    /// beside the other sandbox tests.
    ///
    /// What each answer does to a site is tested without Stripe in <see cref="SiteBillingTests"/>. This shows
    /// that Stripe gives those answers, which depends on a setting in its dashboard: Billing → Revenue recovery →
    /// Retries → if all retries fail, "mark the subscription as unpaid".
    /// </summary>
    public class StripeFailedRenewalSandboxTests
    {
        /// <summary>Deletes the clock at the end, and its customer and subscription with it. Leaves one retired price.</summary>
        [Fact]
        public async Task A_failed_renewal_is_past_due_then_unpaid_and_paying_the_bill_makes_it_active_again()
        {
            if (StripeSandboxTests.Key == null) return;

            var settings = new StripeSettings { SecretKey = StripeSandboxTests.Key, AdminAppUrl = "https://manage.example.com" };
            Assert.True(settings.IsTestMode, "Only a sandbox or test key may be used here.");
            var gateway = new StripeBillingGateway(Options.Create(settings));
            var stripe = new Stripe.StripeClient(StripeSandboxTests.Key).V1;

            var price = await gateway.CreatePriceAsync(new NewBillingPrice("elysian-test", "Elysian automated test", BillingPriceKinds.Monthly, 20_00));
            var start = DateTime.UtcNow;
            var clock = await stripe.TestHelpers.TestClocks.CreateAsync(new Stripe.TestHelpers.TestClockCreateOptions { FrozenTime = start, Name = "Elysian failed renewal" });
            try
            {
                var customer = await stripe.Customers.CreateAsync(new Stripe.CustomerCreateOptions { TestClock = clock.Id, Email = "payer@example.com", Name = "Elysian automated test" });
                await UseCardAsync(stripe, customer.Id, "pm_card_visa");
                var bought = await stripe.Subscriptions.CreateAsync(new Stripe.SubscriptionCreateOptions
                {
                    Customer = customer.Id,
                    Items = [new Stripe.SubscriptionItemOptions { Price = price }],
                    Metadata = new Dictionary<string, string> { ["site"] = "elysian-test-site", ["plan"] = "elysian-test" },
                });
                Assert.Equal(SubscriptionStatuses.Active, (await gateway.GetSubscriptionAsync(bought.Id))!.Status);

                // The card stops working before the next month is due. A bill is final an hour after it is raised.
                await UseCardAsync(stripe, customer.Id, "pm_card_chargeCustomerFail");
                await AdvanceAsync(stripe, clock.Id, start.AddMonths(1).AddHours(3));
                var late = (await gateway.GetSubscriptionAsync(bought.Id))!;
                Assert.Equal(SubscriptionStatuses.PastDue, late.Status);
                var owed = (await gateway.ListInvoicesAsync(bought.Id, start)).First();
                Assert.Equal(("open", 20_00, 0), (owed.Status, owed.AmountDueCents, owed.AmountPaidCents));
                Assert.StartsWith("https://", owed.Url);

                // Stripe tries again for two weeks, then gives up
                await AdvanceAsync(stripe, clock.Id, start.AddMonths(1).AddDays(20));
                var given = (await gateway.GetSubscriptionAsync(bought.Id))!;
                Assert.True(given.Status == SubscriptionStatuses.Unpaid,
                    $"The subscription is \"{given.Status}\". In this sandbox, set Billing > Revenue recovery > Retries > if all retries fail to \"mark the subscription as unpaid\".");

                // Paid from a card that works, as its owner does on Stripe's page for the bill
                await UseCardAsync(stripe, customer.Id, "pm_card_visa");
                await stripe.Invoices.PayAsync(owed.Id);
                Assert.Equal(SubscriptionStatuses.Active, (await gateway.GetSubscriptionAsync(bought.Id))!.Status);
                Assert.Equal("paid", (await gateway.ListInvoicesAsync(bought.Id, start)).Single(i => i.Id == owed.Id).Status);
            }
            finally
            {
                await stripe.TestHelpers.TestClocks.DeleteAsync(clock.Id);
                await gateway.SetPriceActiveAsync(price, false);
            }
        }

        private static async Task UseCardAsync(Stripe.V1Services stripe, string customerId, string card)
        {
            var attached = await stripe.PaymentMethods.AttachAsync(card, new Stripe.PaymentMethodAttachOptions { Customer = customerId });
            await stripe.Customers.UpdateAsync(customerId, new Stripe.CustomerUpdateOptions
            {
                InvoiceSettings = new Stripe.CustomerInvoiceSettingsOptions { DefaultPaymentMethod = attached.Id },
            });
        }

        private static async Task AdvanceAsync(Stripe.V1Services stripe, string clockId, DateTime to)
        {
            await stripe.TestHelpers.TestClocks.AdvanceAsync(clockId, new Stripe.TestHelpers.TestClockAdvanceOptions { FrozenTime = to });
            for (var waited = 0; waited < 90; waited += 2)
            {
                await Task.Delay(TimeSpan.FromSeconds(2));
                var status = (await stripe.TestHelpers.TestClocks.GetAsync(clockId)).Status;
                if (status == "ready") return;
                Assert.NotEqual("internal_failure", status);
            }

            Assert.Fail("Stripe took longer than a minute and a half to move the test clock on.");
        }
    }
}
