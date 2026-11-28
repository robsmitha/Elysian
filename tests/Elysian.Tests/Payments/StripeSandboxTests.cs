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
        private static readonly string? Key = ReadKey();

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

        [Fact]
        public async Task An_account_Stripe_does_not_have_reads_as_none()
        {
            if (Key == null) return;

            var gateway = new StripePaymentGateway(Options.Create(new StripeSettings { SecretKey = Key, AdminAppUrl = "https://manage.example.com" }));

            Assert.Null(await gateway.GetAccountAsync("acct_0000000000000000"));
        }
    }
}
