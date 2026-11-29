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
    }
}
