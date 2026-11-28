using System.Net;
using Elysian.Application.Interfaces;
using Elysian.Infrastructure.Settings;
using Microsoft.Extensions.Options;

namespace Elysian.Infrastructure.Services
{
    /// <summary>
    /// Stripe Connect. Each tenant's account is a v2 Account with the merchant configuration, the full Stripe
    /// Dashboard, and Stripe collecting its own fees and carrying losses: the tenant is the seller, and
    /// refunds and disputes are between them and Stripe. Onboarding is Stripe's own hosted pages.
    ///
    /// Stripe's types share names with this library's (Account, Product), so they are written out in full here.
    /// </summary>
    public class StripePaymentGateway : IPaymentGateway
    {
        public const string Country = "us";
        public const string Currency = "usd";

        /// <summary>Card payments are switched on and working</summary>
        public const string ActiveCapability = "active";

        private readonly StripeSettings settings;
        private readonly Stripe.StripeClient? client;

        public StripePaymentGateway(IOptions<StripeSettings> options)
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

        public async Task<string> CreateAccountAsync(NewPaymentAccount account, CancellationToken cancellationToken = default)
        {
            try
            {
                var created = await Client.V2.Core.Accounts.CreateAsync(AccountOptions(account), cancellationToken: cancellationToken);
                return created.Id;
            }
            catch (Stripe.StripeException ex)
            {
                throw Failed("create an account", ex);
            }
        }

        /// <summary>What a tenant's account is made with, kept separate so tests can check it without calling Stripe</summary>
        public static Stripe.V2.Core.AccountCreateOptions AccountOptions(NewPaymentAccount account) => new()
        {
            ContactEmail = string.IsNullOrWhiteSpace(account.ContactEmail) ? null : account.ContactEmail,
            DisplayName = account.DisplayName,
            Dashboard = "full",
            Identity = new Stripe.V2.Core.AccountCreateIdentityOptions { Country = Country },
            Configuration = new Stripe.V2.Core.AccountCreateConfigurationOptions
            {
                Merchant = new Stripe.V2.Core.AccountCreateConfigurationMerchantOptions
                {
                    Capabilities = new Stripe.V2.Core.AccountCreateConfigurationMerchantCapabilitiesOptions
                    {
                        CardPayments = new Stripe.V2.Core.AccountCreateConfigurationMerchantCapabilitiesCardPaymentsOptions { Requested = true },
                    },
                },
            },
            Defaults = new Stripe.V2.Core.AccountCreateDefaultsOptions
            {
                Currency = Currency,
                Responsibilities = new Stripe.V2.Core.AccountCreateDefaultsResponsibilitiesOptions
                {
                    FeesCollector = "stripe",
                    LossesCollector = "stripe",
                },
            },
            Metadata = new Dictionary<string, string> { ["tenant"] = account.TenantIdentifier },
        };

        public async Task<string> CreateOnboardingLinkAsync(string accountId, string returnUrl, string refreshUrl,
            CancellationToken cancellationToken = default)
        {
            try
            {
                var link = await Client.V2.Core.AccountLinks.CreateAsync(new Stripe.V2.Core.AccountLinkCreateOptions
                {
                    Account = accountId,
                    UseCase = new Stripe.V2.Core.AccountLinkCreateUseCaseOptions
                    {
                        Type = "account_onboarding",
                        AccountOnboarding = new Stripe.V2.Core.AccountLinkCreateUseCaseAccountOnboardingOptions
                        {
                            // Everything Stripe will ever need, asked for once, so an account isn't
                            // switched off later for something nobody was asked to give
                            CollectionOptions = new Stripe.V2.Core.AccountLinkCreateUseCaseAccountOnboardingCollectionOptionsOptions
                            {
                                Fields = "eventually_due",
                            },
                            ReturnUrl = returnUrl,
                            RefreshUrl = refreshUrl,
                        },
                    },
                }, cancellationToken: cancellationToken);
                return link.Url;
            }
            catch (Stripe.StripeException ex)
            {
                throw Failed("start onboarding", ex);
            }
        }

        public async Task<PaymentAccountStatus?> GetAccountAsync(string accountId, CancellationToken cancellationToken = default)
        {
            try
            {
                var account = await Client.V2.Core.Accounts.GetAsync(accountId, new Stripe.V2.Core.AccountGetOptions
                {
                    Include = ["configuration.merchant", "requirements"],
                }, cancellationToken: cancellationToken);

                if (account.Closed == true)
                {
                    return null;
                }

                return Status(account.Configuration?.Merchant?.Capabilities?.CardPayments?.Status,
                    account.Requirements?.Summary?.MinimumDeadline?.Status);
            }
            catch (Stripe.StripeException ex) when (ex.HttpStatusCode == HttpStatusCode.NotFound)
            {
                return null;
            }
            catch (Stripe.StripeException ex) when (ex.HttpStatusCode == HttpStatusCode.Forbidden)
            {
                // Stripe answers "forbidden", not "not found", for an account that isn't this platform's: one
                // that never was, or one whose owner has cut it loose. A key that may not read accounts at all
                // gets the same answer, and that must never read as every site's account having gone
                if (await CanReadAccountsAsync(cancellationToken))
                {
                    return null;
                }
                throw Failed("read an account", ex);
            }
            catch (Stripe.StripeException ex)
            {
                throw Failed("read an account", ex);
            }
        }

        /// <summary>
        /// Whether the key can read the platform's accounts at all, which tells an account that isn't ours
        /// from a key that is wrong or too narrow
        /// </summary>
        private async Task<bool> CanReadAccountsAsync(CancellationToken cancellationToken)
        {
            try
            {
                await Client.V2.Core.Accounts.ListAsync(new Stripe.V2.Core.AccountListOptions { Limit = 1 }, cancellationToken: cancellationToken);
                return true;
            }
            catch (Stripe.StripeException)
            {
                return false;
            }
        }

        /// <param name="cardPayments">The card payments capability's status; null when the account doesn't have it</param>
        /// <param name="strictestDeadline">The most pressing of the account's requirements; null when it has none</param>
        public static PaymentAccountStatus Status(string? cardPayments, string? strictestDeadline) =>
            new(cardPayments == ActiveCapability, strictestDeadline is "currently_due" or "past_due");

        /// <summary>
        /// Stripe's message can name the account or echo what was sent, so it stays in the log's exception
        /// and what is thrown on says only what was being done
        /// </summary>
        private static PaymentGatewayException Failed(string doing, Stripe.StripeException ex) =>
            new($"Stripe couldn't {doing} ({(int)ex.HttpStatusCode} {ex.StripeError?.Code ?? ex.StripeError?.Type ?? "no code"}).", ex);
    }
}
