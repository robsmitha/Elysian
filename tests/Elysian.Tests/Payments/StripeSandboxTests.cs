using Elysian.Application.Interfaces;
using Elysian.Infrastructure.Services;
using Elysian.Infrastructure.Settings;
using Microsoft.Extensions.Options;

namespace Elysian.Tests.Payments
{
    /// <summary>
    /// The gateway against Stripe itself, in a sandbox. These run only on a machine that has a sandbox key, and
    /// pass without doing anything everywhere else. The key is read from the file named by ELYSIAN_TEST_STRIPE_KEY_FILE,
    /// or from ".elysian/stripe-test-key.txt" in the user's home folder: one line, the key and nothing else.
    /// Keep that file out of every repository.
    ///
    /// Each run leaves one unfinished test account in the sandbox's Connected accounts list. A live key is refused.
    /// </summary>
    public class StripeSandboxTests
    {
        internal static readonly string? Key = ReadKey();

        private static string? ReadKey()
        {
            var path = Environment.GetEnvironmentVariable("ELYSIAN_TEST_STRIPE_KEY_FILE");
            if (string.IsNullOrWhiteSpace(path))
            {
                path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".elysian", "stripe-test-key.txt");
            }

            try
            {
                var key = File.Exists(path) ? File.ReadAllText(path).Trim() : null;
                return string.IsNullOrEmpty(key) ? null : key;
            }
            catch (IOException)
            {
                return null;
            }
        }

        [Fact]
        public async Task A_sites_account_can_be_made_sent_to_onboarding_and_read_back()
        {
            if (Key == null) return;

            var settings = new StripeSettings { SecretKey = Key, AdminAppUrl = "https://manage.example.com" };
            Assert.True(settings.IsTestMode, "Only a sandbox or test key may be used here.");
            var gateway = new StripePaymentGateway(Options.Create(settings));
            Assert.False(gateway.IsLive);

            var accountId = await gateway.CreateAccountAsync(new NewPaymentAccount("elysian-test", "Elysian automated test", null));
            Assert.StartsWith("acct_", accountId);

            var link = await gateway.CreateOnboardingLinkAsync(accountId,
                "https://manage.example.com/s/elysian-test/integrations?open=payments&stripe=return",
                "https://manage.example.com/s/elysian-test/integrations?open=payments&stripe=refresh");
            var address = new Uri(link);
            Assert.Equal(Uri.UriSchemeHttps, address.Scheme);
            Assert.True(address.Host == "stripe.com" || address.Host.EndsWith(".stripe.com", StringComparison.Ordinal),
                $"Onboarding is expected on a stripe.com host, not {address.Host}: the admin app would refuse to go there.");

            // Nobody has been through onboarding, so it can't take payments and Stripe is waiting on its owner
            var status = await gateway.GetAccountAsync(accountId);
            Assert.NotNull(status);
            Assert.False(status.CanTakePayments);
            Assert.True(status.NeedsInformation);
        }

        /// <summary>
        /// Needs one account in the sandbox that has finished onboarding; passes without doing anything when
        /// there is none. Leaves one expired checkout on that account.
        /// </summary>
        [Fact]
        public async Task A_deposit_checkout_can_be_made_read_and_closed_on_a_ready_account()
        {
            if (Key == null || await ReadyAccountAsync(new Stripe.StripeClient(Key)) is not { } ready) return;

            var gateway = new StripePaymentGateway(Options.Create(new StripeSettings { SecretKey = Key, AdminAppUrl = "https://manage.example.com" }));
            var booking = Guid.NewGuid();
            var checkout = new NewCheckout(ready, booking, "elysian-test", 100, "Deposit: Elysian automated test", "Not a real booking",
                "client@example.com", "https://example.com/booking/test?paid=token", "https://example.com/booking/test?cancelled=token",
                DateTimeOffset.UtcNow.AddMinutes(31));

            var page = await gateway.CreateCheckoutAsync(checkout);
            Assert.StartsWith("cs_test_", page.Id);
            Assert.StartsWith("https://checkout.stripe.com/", page.Url);

            // The same booking asked for twice is the same page
            Assert.Equal(page.Id, (await gateway.CreateCheckoutAsync(checkout)).Id);

            var open = await gateway.GetCheckoutAsync(ready, page.Id);
            Assert.Equal(CheckoutStatus.Open, open.Status);
            Assert.Equal(page.Url, open.Url);

            Assert.Equal(CheckoutStatus.Expired, (await gateway.ExpireCheckoutAsync(ready, page.Id)).Status);
            // Closing it again is refused by Stripe, and read back as what it is
            Assert.Equal(CheckoutStatus.Expired, (await gateway.ExpireCheckoutAsync(ready, page.Id)).Status);
            Assert.Equal(CheckoutStatus.Expired, (await gateway.GetCheckoutAsync(ready, page.Id)).Status);
        }

        /// <summary>
        /// Needs the same finished account. Pays $1 there with Stripe's test card and gives it back: the platform's
        /// key refunding a payment that is on a site's own account.
        /// </summary>
        [Fact]
        public async Task A_payment_on_a_sites_account_can_be_given_back_and_asking_again_changes_nothing()
        {
            if (Key == null) return;
            var client = new Stripe.StripeClient(Key);
            if (await ReadyAccountAsync(client) is not { } ready) return;

            var gateway = new StripePaymentGateway(Options.Create(new StripeSettings { SecretKey = Key, AdminAppUrl = "https://manage.example.com" }));
            Assert.False(gateway.IsLive);
            var payment = await client.V1.PaymentIntents.CreateAsync(new Stripe.PaymentIntentCreateOptions
            {
                Amount = 100,
                Currency = StripePaymentGateway.Currency,
                PaymentMethod = "pm_card_visa",
                AllowedPaymentMethodTypes = ["card"],
                Confirm = true,
                Description = "Elysian automated test",
            }, new Stripe.RequestOptions { StripeAccount = ready });
            Assert.Equal("succeeded", payment.Status);

            // Part of it given back in the owner's own dashboard first: what is left is what goes back
            await client.V1.Refunds.CreateAsync(new Stripe.RefundCreateOptions { PaymentIntent = payment.Id, Amount = 40 },
                new Stripe.RequestOptions { StripeAccount = ready });
            Assert.Equal(40, await gateway.GetRefundedCentsAsync(ready, payment.Id));

            await gateway.RefundAsync(ready, payment.Id);
            Assert.Equal(100, await gateway.GetRefundedCentsAsync(ready, payment.Id));

            await gateway.RefundAsync(ready, payment.Id);
            Assert.Equal(100, await gateway.GetRefundedCentsAsync(ready, payment.Id));

            await Assert.ThrowsAsync<PaymentGatewayException>(() => gateway.RefundAsync(ready, "pi_0000000000000000"));
        }

        /// <summary>An account in the sandbox that can take card payments, or null when there is none</summary>
        private static async Task<string?> ReadyAccountAsync(Stripe.StripeClient client)
        {
            foreach (var account in (await client.V2.Core.Accounts.ListAsync(new Stripe.V2.Core.AccountListOptions { Limit = 20 })).Data)
            {
                var full = await client.V2.Core.Accounts.GetAsync(account.Id, new Stripe.V2.Core.AccountGetOptions { Include = ["configuration.merchant"] });
                if (full.Configuration?.Merchant?.Capabilities?.CardPayments?.Status == StripePaymentGateway.ActiveCapability)
                {
                    return account.Id;
                }
            }
            return null;
        }

        [Fact]
        public async Task An_account_Stripe_does_not_have_reads_as_none()
        {
            if (Key == null) return;

            var gateway = new StripePaymentGateway(Options.Create(new StripeSettings { SecretKey = Key, AdminAppUrl = "https://manage.example.com" }));

            Assert.Null(await gateway.GetAccountAsync("acct_0000000000000000"));
        }
    }
}
