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
        private const string PendingCapability = "pending";
        private const string AwaitingStripe = "stripe";
        private const string AlreadyRefunded = "charge_already_refunded";

        private readonly StripeSettings settings;
        private readonly Stripe.StripeClient? client;

        public StripePaymentGateway(IOptions<StripeSettings> options) : this(options.Value)
        {
        }

        /// <summary>
        /// The platform's sandbox, beside its own key: the same platform, with the sandbox's key and the
        /// signing secret of the sandbox's own endpoint. The caller has checked the key is a sandbox key.
        /// </summary>
        public static StripePaymentGateway ForSandbox(StripeSettings platform) => new(new StripeSettings
        {
            SecretKey = platform.SandboxSecretKey.Trim(),
            WebhookSecret = platform.SandboxWebhookSecret,
            AdminAppUrl = platform.AdminAppUrl,
        });

        private StripePaymentGateway(StripeSettings settings)
        {
            this.settings = settings;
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
                    account.Requirements?.Entries?.Select(e => new AccountRequirement(e.AwaitingActionFrom, e.MinimumDeadline?.Status)) ?? []);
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

        public async Task<CheckoutPage> CreateCheckoutAsync(NewCheckout checkout, CancellationToken cancellationToken = default)
        {
            try
            {
                var session = await Client.V1.Checkout.Sessions.CreateAsync(CheckoutOptions(checkout), new Stripe.RequestOptions
                {
                    StripeAccount = checkout.AccountId,
                    // A request sent twice (a retry after a timeout) gets the first one's page, not a second
                    IdempotencyKey = IdempotencyKey(checkout),
                }, cancellationToken);
                return new CheckoutPage(session.Id, session.Url);
            }
            catch (Stripe.StripeException ex)
            {
                throw Failed("start a checkout", ex);
            }
        }

        /// <summary>
        /// One page per booking and attempt. The first attempt's key is the one every checkout had before
        /// attempts were counted.
        /// </summary>
        public static string IdempotencyKey(NewCheckout checkout) =>
            checkout.Purpose == NewCheckout.InvoicePurpose ? $"invoice-{checkout.BookingId:N}-{checkout.Attempt}"
            : checkout.Purpose == NewCheckout.OrderPurpose ? $"order-{checkout.BookingId:N}-{checkout.Attempt}"
            : checkout.Purpose == NewCheckout.StayPurpose ? $"stay-{checkout.BookingId:N}-{checkout.Attempt}"
            : checkout.Attempt <= 0 ? $"deposit-{checkout.BookingId:N}" : $"deposit-{checkout.BookingId:N}-{checkout.Attempt}";

        /// <summary>What a deposit's checkout is made with, kept separate so tests can check it without calling Stripe</summary>
        public static Stripe.Checkout.SessionCreateOptions CheckoutOptions(NewCheckout checkout)
        {
            var metadata = new Dictionary<string, string>
            {
                ["tenant"] = checkout.TenantIdentifier,
                [checkout.Purpose == NewCheckout.InvoicePurpose ? "invoicePayment" : checkout.Purpose == NewCheckout.StayPurpose ? "stay"
                    : checkout.Purpose == NewCheckout.OrderPurpose ? "order" : "booking"] = checkout.BookingId.ToString(),
            };
            if (checkout.Test)
            {
                metadata["test"] = "true";
            }

            return new Stripe.Checkout.SessionCreateOptions
            {
                Mode = "payment",
                // Cards answer at once (Apple Pay and Google Pay are cards). A bank payment can take days,
                // and a held time can't wait that long.
                AllowedPaymentMethodTypes = ["card"],
                LineItems =
                [
                    new Stripe.Checkout.SessionLineItemOptions
                    {
                        Quantity = 1,
                        PriceData = new Stripe.Checkout.SessionLineItemPriceDataOptions
                        {
                            Currency = Currency,
                            UnitAmount = checkout.AmountCents,
                            ProductData = new Stripe.Checkout.SessionLineItemPriceDataProductDataOptions
                            {
                                Name = checkout.ShownTitle,
                                Description = checkout.ShownDescription,
                            },
                        },
                    },
                ],
                CustomerEmail = string.IsNullOrWhiteSpace(checkout.CustomerEmail) ? null : checkout.CustomerEmail,
                ClientReferenceId = checkout.BookingId.ToString(),
                SuccessUrl = checkout.SuccessUrl,
                CancelUrl = checkout.CancelUrl,
                ExpiresAt = checkout.ExpiresAt.UtcDateTime,
                Metadata = metadata,
                // No application fee unless the checkout names one (a shop's order or invoice may; nothing else does):
                // the whole amount is then the tenant's
                PaymentIntentData = new Stripe.Checkout.SessionPaymentIntentDataOptions
                {
                    Description = checkout.ShownTitle,
                    Metadata = metadata,
                    ApplicationFeeAmount = checkout.ApplicationFeeCents > 0 ? checkout.ApplicationFeeCents : null,
                },
            };
        }

        public async Task<CheckoutState> GetCheckoutAsync(string accountId, string checkoutId, CancellationToken cancellationToken = default)
        {
            try
            {
                var session = await Client.V1.Checkout.Sessions.GetAsync(checkoutId, null,
                    new Stripe.RequestOptions { StripeAccount = accountId }, cancellationToken);
                return State(session.Status, session.PaymentStatus, session.PaymentIntentId, session.Url);
            }
            catch (Stripe.StripeException ex)
            {
                throw Failed("read a checkout", ex);
            }
        }

        public async Task<CheckoutState> ExpireCheckoutAsync(string accountId, string checkoutId, CancellationToken cancellationToken = default)
        {
            try
            {
                var session = await Client.V1.Checkout.Sessions.ExpireAsync(checkoutId, null,
                    new Stripe.RequestOptions { StripeAccount = accountId }, cancellationToken);
                return State(session.Status, session.PaymentStatus, session.PaymentIntentId, session.Url);
            }
            catch (Stripe.StripeException ex) when (ex.HttpStatusCode == HttpStatusCode.BadRequest)
            {
                // Stripe refuses to expire a checkout that is no longer open: it was paid, or had already
                // expired. Which of the two is for Stripe to say, so it is asked.
                return await GetCheckoutAsync(accountId, checkoutId, cancellationToken);
            }
            catch (Stripe.StripeException ex)
            {
                throw Failed("close a checkout", ex);
            }
        }

        public async Task<int> GetRefundedCentsAsync(string accountId, string paymentId, CancellationToken cancellationToken = default)
        {
            try
            {
                var intent = await Client.V1.PaymentIntents.GetAsync(paymentId,
                    new Stripe.PaymentIntentGetOptions { Expand = ["latest_charge"] },
                    new Stripe.RequestOptions { StripeAccount = accountId }, cancellationToken);
                return Refunded(intent.LatestCharge?.AmountRefunded);
            }
            catch (Stripe.StripeException ex)
            {
                throw Failed("read a payment", ex);
            }
        }

        public async Task RefundAsync(string accountId, string paymentId, CancellationToken cancellationToken = default)
        {
            try
            {
                // No amount: whatever is left of it. Asked twice, the second finds nothing left, so it can't be
                // given back twice and needs no key of its own (one would replay an earlier failure for a day).
                var refund = await Client.V1.Refunds.CreateAsync(new Stripe.RefundCreateOptions
                {
                    PaymentIntent = paymentId,
                    Reason = "requested_by_customer",
                }, new Stripe.RequestOptions { StripeAccount = accountId }, cancellationToken);

                if (refund.Status is "failed" or "canceled")
                {
                    throw new PaymentGatewayException($"Stripe couldn't give a payment back ({refund.Status}, {refund.FailureReason ?? "no reason"}).");
                }
            }
            catch (Stripe.StripeException ex) when (ex.StripeError?.Code == AlreadyRefunded)
            {
                // Given back earlier, here or in the owner's dashboard
            }
            catch (Stripe.StripeException ex)
            {
                throw Failed("give a payment back", ex);
            }
        }

        public async Task RefundAmountAsync(string accountId, string paymentId, long amountCents, string idempotencyKey, CancellationToken cancellationToken = default)
        {
            try
            {
                var refund = await Client.V1.Refunds.CreateAsync(new Stripe.RefundCreateOptions
                {
                    PaymentIntent = paymentId,
                    Amount = amountCents,
                    Reason = "requested_by_customer",
                }, new Stripe.RequestOptions { StripeAccount = accountId, IdempotencyKey = idempotencyKey }, cancellationToken);

                // "pending" is Stripe waiting for the account's balance to cover it: taken, and not yet sent
                if (refund.Status is "failed" or "canceled")
                {
                    throw new PaymentGatewayException($"Stripe couldn't give part of a payment back ({refund.Status}, {refund.FailureReason ?? "no reason"}).");
                }
            }
            catch (Stripe.StripeException ex)
            {
                throw Failed("give part of a payment back", ex);
            }
        }

        public async Task RefundOrderAsync(string accountId, string paymentId, long amountCents, string idempotencyKey, bool withPlatformFee,
            CancellationToken cancellationToken = default)
        {
            try
            {
                var refund = await Client.V1.Refunds.CreateAsync(new Stripe.RefundCreateOptions
                {
                    PaymentIntent = paymentId,
                    Amount = amountCents,
                    Reason = "requested_by_customer",
                    // The platform's share of what goes back, in the same proportion. Only named where there
                    // was one: Stripe refuses it on a payment that had no fee.
                    RefundApplicationFee = withPlatformFee ? true : null,
                }, new Stripe.RequestOptions { StripeAccount = accountId, IdempotencyKey = idempotencyKey }, cancellationToken);

                if (refund.Status is "failed" or "canceled")
                {
                    throw new PaymentGatewayException($"Stripe couldn't give part of an order's payment back ({refund.Status}, {refund.FailureReason ?? "no reason"}).");
                }
            }
            catch (Stripe.StripeException ex)
            {
                throw Failed("give part of an order's payment back", ex);
            }
        }

        public async Task ReturnFeeAsync(string accountId, string paymentId, long returnedInAllCents, CancellationToken cancellationToken = default)
        {
            try
            {
                var intent = await Client.V1.PaymentIntents.GetAsync(paymentId, new Stripe.PaymentIntentGetOptions { Expand = ["latest_charge"] },
                    new Stripe.RequestOptions { StripeAccount = accountId }, cancellationToken);
                if (intent.LatestCharge?.ApplicationFeeId is not { } feeId)
                {
                    return;
                }
                // The fee is the platform's own, so it is asked about and given back without naming the account
                var fee = await Client.V1.ApplicationFees.GetAsync(feeId, null, null, cancellationToken);
                var more = Math.Min(returnedInAllCents, fee.Amount) - fee.AmountRefunded;
                if (more > 0)
                {
                    await Client.V1.ApplicationFees.Refunds.CreateAsync(feeId, new Stripe.ApplicationFeeRefundCreateOptions { Amount = more },
                        new Stripe.RequestOptions { IdempotencyKey = $"fee-return-{feeId}-{fee.AmountRefunded + more}" }, cancellationToken);
                }
            }
            catch (Stripe.StripeException ex)
            {
                throw Failed("give the platform's share of a payment back", ex);
            }
        }

        public async Task<IReadOnlyList<PaymentDispute>> ListDisputesAsync(string accountId, DateTimeOffset since, CancellationToken cancellationToken = default)
        {
            try
            {
                var disputes = await Client.V1.Disputes.ListAsync(new Stripe.DisputeListOptions
                {
                    Created = new Stripe.DateRangeOptions { GreaterThanOrEqual = since.UtcDateTime },
                    Limit = 100,
                }, new Stripe.RequestOptions { StripeAccount = accountId }, cancellationToken);
                return [.. disputes.Data.Select(d => new PaymentDispute(d.Id, d.PaymentIntentId, d.Amount, d.Reason, d.Status ?? "unknown",
                    d.EvidenceDetails?.DueBy is { } due ? new DateTimeOffset(DateTime.SpecifyKind(due, DateTimeKind.Utc)) : null,
                    new DateTimeOffset(DateTime.SpecifyKind(d.Created, DateTimeKind.Utc))))];
            }
            catch (Stripe.StripeException ex)
            {
                throw Failed("read an account's disputes", ex);
            }
        }

        /// <param name="amountRefunded">A charge's refunded amount, in cents; null when the payment has no charge</param>
        public static int Refunded(long? amountRefunded) => amountRefunded is > 0 and <= int.MaxValue ? (int)amountRefunded.Value : 0;

        /// <param name="status">"open", "complete" or "expired"</param>
        /// <param name="paymentStatus">"paid", "unpaid" or "no_payment_required"</param>
        public static CheckoutState State(string? status, string? paymentStatus, string? paymentId, string? url) => status switch
        {
            "complete" when paymentStatus is "paid" or "no_payment_required" => new CheckoutState(CheckoutStatus.Paid, paymentId),
            "expired" => new CheckoutState(CheckoutStatus.Expired),
            // "complete" and unpaid is a payment still on its way, which cards never are. It is left open:
            // nothing is confirmed that Stripe hasn't said was paid.
            _ => new CheckoutState(CheckoutStatus.Open, Url: status == "open" ? url : null),
        };

        public const string SigningSecretPrefix = "whsec_";

        public PaymentEvent? ReadEvent(string payload, string? signature)
        {
            // Stripe's signing secrets all start "whsec_". Anything else in the setting is no secret: a Key
            // Vault reference to a secret nobody has made yet arrives as its own text, which anyone who
            // knows the vault's name could sign with.
            if (settings.WebhookSecret?.Trim().StartsWith(SigningSecretPrefix, StringComparison.Ordinal) != true
                || string.IsNullOrWhiteSpace(signature) || string.IsNullOrEmpty(payload))
            {
                return null;
            }

            try
            {
                // Checks the signature and that the event is recent. The library's own version of the API
                // may be newer or older than the endpoint's; only a few plain fields are read, so that is fine.
                var stripeEvent = Stripe.EventUtility.ConstructEvent(payload, signature, settings.WebhookSecret.Trim(), throwOnApiVersionMismatch: false);
                return new PaymentEvent(stripeEvent.Id, stripeEvent.Type, stripeEvent.Account, stripeEvent.Livemode, CheckoutTenant(stripeEvent.Type, payload));
            }
            catch (Exception ex) when (ex is Stripe.StripeException or Newtonsoft.Json.JsonException or System.Text.Json.JsonException or ArgumentException or FormatException)
            {
                return null;
            }
        }

        /// <summary>
        /// The site a checkout was made for, as this platform wrote it on the checkout when making it
        /// (<see cref="CheckoutOptions"/>). Only for events about a checkout; null for anything else. Read
        /// from the body as it arrived, which the caller has already checked was signed by Stripe.
        /// </summary>
        public static string? CheckoutTenant(string? type, string payload)
        {
            if (type == null || !type.StartsWith("checkout.session.", StringComparison.Ordinal))
            {
                return null;
            }

            try
            {
                using var document = System.Text.Json.JsonDocument.Parse(payload);
                return document.RootElement.TryGetProperty("data", out var data) && data.ValueKind == System.Text.Json.JsonValueKind.Object
                    && data.TryGetProperty("object", out var item) && item.ValueKind == System.Text.Json.JsonValueKind.Object
                    && item.TryGetProperty("metadata", out var metadata) && metadata.ValueKind == System.Text.Json.JsonValueKind.Object
                    && metadata.TryGetProperty("tenant", out var tenant) && tenant.ValueKind == System.Text.Json.JsonValueKind.String
                    ? tenant.GetString()
                    : null;
            }
            catch (System.Text.Json.JsonException)
            {
                return null;
            }
        }

        /// <summary>
        /// A requirement stays listed while Stripe looks at what was given for it, so a deadline alone doesn't
        /// say whose turn it is. An account that can't take payments is only "waiting on Stripe" when Stripe
        /// says so; anything else (a rejected account too, which lists nothing) is for its owner to see at Stripe.
        /// </summary>
        /// <param name="cardPayments">"active", "pending", "restricted" or "unsupported"</param>
        public static PaymentAccountStatus Status(string? cardPayments, IEnumerable<AccountRequirement> requirements)
        {
            var listed = requirements.ToList();
            var due = listed.Any(r => r.AwaitingActionFrom != AwaitingStripe && (r.Deadline is "currently_due" or "past_due"));
            if (cardPayments == ActiveCapability)
            {
                return new PaymentAccountStatus(true, due);
            }

            var inReview = !due && (cardPayments == PendingCapability || listed.Any(r => r.AwaitingActionFrom == AwaitingStripe));
            return new PaymentAccountStatus(false, !inReview);
        }

        /// <param name="AwaitingActionFrom">"user" or "stripe"</param>
        /// <param name="Deadline">"currently_due", "past_due" or "eventually_due"</param>
        public record AccountRequirement(string? AwaitingActionFrom, string? Deadline);

        /// <summary>
        /// Stripe's message can name the account or echo what was sent, so it stays in the log's exception
        /// and what is thrown on says only what was being done
        /// </summary>
        private static PaymentGatewayException Failed(string doing, Stripe.StripeException ex) =>
            new($"Stripe couldn't {doing} ({(int)ex.HttpStatusCode} {ex.StripeError?.Code ?? ex.StripeError?.Type ?? "no code"}).", ex);
    }
}
