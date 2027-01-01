using Elysian.Application.Interfaces;

namespace Elysian.Tests.Payments
{
    /// <summary>
    /// Stripe, as far as the code under test can tell: accounts, onboarding links and checkouts kept in memory
    /// </summary>
    public sealed class FakePaymentGateway : IPaymentGateway
    {
        public bool IsConfigured { get; set; } = true;
        public bool IsLive { get; set; }

        /// <summary>What its checkouts' ids start with, so a test with two of these can tell whose a page is</summary>
        public string Prefix { get; init; } = "cs_test_";

        /// <summary>The platform's sandbox, as a test sees it: its pages are told apart from the site's own by their ids</summary>
        public static FakePaymentGateway Sandbox() => new() { Prefix = SandboxPrefix };

        public const string SandboxPrefix = "cs_sandbox_";

        /// <summary>The account every site's test payments go into</summary>
        public const string PracticeAccount = "acct_practice";

        /// <summary>What Stripe says about any account; null for "no such account"</summary>
        public PaymentAccountStatus? Status { get; set; } = new(false, true);

        public bool FailCreate { get; set; }
        public bool FailLinks { get; set; }
        public bool FailReads { get; set; }
        public bool FailCheckouts { get; set; }
        public bool FailCheckoutReads { get; set; }

        /// <summary>The client pays in the moment between being asked about and being closed</summary>
        public bool PayOnExpire { get; set; }

        public List<NewPaymentAccount> Created { get; } = [];
        public List<(string Account, string ReturnUrl, string RefreshUrl)> Links { get; } = [];

        /// <summary>Every checkout made, in order</summary>
        public List<NewCheckout> Checkouts { get; } = [];

        /// <summary>Where each checkout stands, by id. A test pays one by setting it to Paid.</summary>
        public System.Collections.Concurrent.ConcurrentDictionary<string, CheckoutStatus> CheckoutStates { get; } = [];

        /// <summary>The checkouts that were asked to be closed</summary>
        public List<string> Expired { get; } = [];

        /// <summary>What Stripe says was given back, by payment id</summary>
        public Dictionary<string, int> Refunds { get; } = [];

        public bool FailRefundReads { get; set; }

        /// <summary>What <see cref="ReadEvent"/> answers for a signature of "good"</summary>
        public PaymentEvent? Event { get; set; }

        public Task<string> CreateAccountAsync(NewPaymentAccount account, CancellationToken cancellationToken = default)
        {
            if (FailCreate) throw new PaymentGatewayException("secret detail from Stripe");
            Created.Add(account);
            return Task.FromResult($"acct_{Created.Count}");
        }

        public Task<string> CreateOnboardingLinkAsync(string accountId, string returnUrl, string refreshUrl, CancellationToken cancellationToken = default)
        {
            if (FailLinks) throw new PaymentGatewayException($"secret detail about {accountId}");
            Links.Add((accountId, returnUrl, refreshUrl));
            return Task.FromResult($"https://stripe.example/onboard/{accountId}");
        }

        public Task<PaymentAccountStatus?> GetAccountAsync(string accountId, CancellationToken cancellationToken = default) =>
            FailReads ? throw new PaymentGatewayException("secret detail from Stripe") : Task.FromResult(Status);

        /// <summary>Runs while Stripe is making a checkout: something else happening in that moment</summary>
        public Func<Task>? BeforeCreate { get; set; }

        public async Task<CheckoutPage> CreateCheckoutAsync(NewCheckout checkout, CancellationToken cancellationToken = default)
        {
            if (FailCheckouts) throw new PaymentGatewayException("secret detail from Stripe");
            if (BeforeCreate != null) await BeforeCreate();

            // As at Stripe: asking again for the same booking and attempt returns the page already made
            var key = Elysian.Infrastructure.Services.StripePaymentGateway.IdempotencyKey(checkout);
            // Several customers can be asking at the same moment
            lock (byKey)
            {
                if (byKey.TryGetValue(key, out var made))
                {
                    return new CheckoutPage(made, Url(made));
                }

                Checkouts.Add(checkout);
                var id = $"{Prefix}{Checkouts.Count}";
                byKey[key] = id;
                CheckoutStates[id] = CheckoutStatus.Open;
                return new CheckoutPage(id, Url(id));
            }
        }

        /// <summary>Runs while Stripe is being asked about a checkout: something else happening in that moment</summary>
        public Func<Task>? BeforeAnswer { get; set; }

        public async Task<CheckoutState> GetCheckoutAsync(string accountId, string checkoutId, CancellationToken cancellationToken = default)
        {
            if (FailCheckoutReads) throw new PaymentGatewayException("secret detail from Stripe");
            if (BeforeAnswer != null) await BeforeAnswer();
            return State(checkoutId);
        }

        public Task<CheckoutState> ExpireCheckoutAsync(string accountId, string checkoutId, CancellationToken cancellationToken = default)
        {
            if (FailCheckoutReads) throw new PaymentGatewayException("secret detail from Stripe");
            Expired.Add(checkoutId);
            if (PayOnExpire)
            {
                CheckoutStates[checkoutId] = CheckoutStatus.Paid;
            }
            // As at Stripe: a checkout that was paid stays paid
            if (CheckoutStates[checkoutId] == CheckoutStatus.Open)
            {
                CheckoutStates[checkoutId] = CheckoutStatus.Expired;
            }
            return Task.FromResult(State(checkoutId));
        }

        private readonly Dictionary<string, string> byKey = [];

        public Task<int> GetRefundedCentsAsync(string accountId, string paymentId, CancellationToken cancellationToken = default) =>
            FailRefundReads
                ? throw new PaymentGatewayException("secret detail from Stripe")
                : Task.FromResult(Refunds.GetValueOrDefault(paymentId));

        public bool FailRefunds { get; set; }

        /// <summary>The payments asked to be given back, in order, with the account each is on</summary>
        public List<(string Account, string PaymentId)> Refunded { get; } = [];

        public Task RefundAsync(string accountId, string paymentId, CancellationToken cancellationToken = default)
        {
            if (FailRefunds) throw new PaymentGatewayException("secret detail from Stripe");
            Refunded.Add((accountId, paymentId));
            return Task.CompletedTask;
        }

        /// <summary>Each part of a payment given back, once per key however often it was asked</summary>
        public List<(string PaymentId, long Cents, string Key)> PartRefunds { get; } = [];

        /// <summary>Stripe takes this many part refunds and then no more</summary>
        public int? FailRefundsAfter { get; set; }

        public Task RefundAmountAsync(string accountId, string paymentId, long amountCents, string idempotencyKey, CancellationToken cancellationToken = default)
        {
            if (FailRefunds || PartRefunds.Count >= FailRefundsAfter) throw new PaymentGatewayException("secret detail from Stripe");
            lock (PartRefunds)
            {
                if (PartRefunds.All(r => r.Key != idempotencyKey))
                {
                    PartRefunds.Add((paymentId, amountCents, idempotencyKey));
                    Refunded.Add((accountId, paymentId));
                    // As at Stripe: what was given back is what it says when asked
                    Refunds[paymentId] = Refunds.GetValueOrDefault(paymentId) + (int)amountCents;
                }
            }
            return Task.CompletedTask;
        }

        /// <summary>Each part of a shop order's payment given back, with whether the platform's share was asked to go back with it</summary>
        public List<(string PaymentId, long Cents, string Key, bool WithPlatformFee)> OrderRefunds { get; } = [];

        /// <summary>Stripe takes the money back and never answers: the caller sees a failure</summary>
        public bool RefundThenFail { get; set; }

        /// <summary>Runs once a part has gone back: Stripe changing its mind before the next</summary>
        public Action? AfterRefund { get; set; }

        public async Task RefundOrderAsync(string accountId, string paymentId, long amountCents, string idempotencyKey, bool withPlatformFee,
            CancellationToken cancellationToken = default)
        {
            var isNew = PartRefunds.All(r => r.Key != idempotencyKey);
            // As at Stripe: no more goes back than was charged, whoever asks and however often
            var charged = Enumerable.Range(1, Checkouts.Count).Where(i => $"pi_{Prefix}{i}" == paymentId).Select(i => (long?)Checkouts[i - 1].AmountCents).FirstOrDefault();
            if (isNew && charged is { } most && Refunds.GetValueOrDefault(paymentId) + amountCents > most)
            {
                throw new PaymentGatewayException("secret detail from Stripe");
            }
            await RefundAmountAsync(accountId, paymentId, amountCents, idempotencyKey, cancellationToken);
            if (isNew)
            {
                OrderRefunds.Add((paymentId, amountCents, idempotencyKey, withPlatformFee));
            }
            if (RefundThenFail) throw new PaymentGatewayException("secret detail from Stripe");
            AfterRefund?.Invoke();
        }

        /// <summary>How much of the platform's share went back in all, each time it was asked to</summary>
        public List<(string PaymentId, long Cents)> FeeReturns { get; } = [];
        public bool FailFeeReturns { get; set; }

        public Task ReturnFeeAsync(string accountId, string paymentId, long returnedInAllCents, CancellationToken cancellationToken = default)
        {
            if (FailFeeReturns) throw new PaymentGatewayException("secret detail from Stripe");
            FeeReturns.Add((paymentId, returnedInAllCents));
            return Task.CompletedTask;
        }

        /// <summary>What Stripe says is disputed on any account</summary>
        public List<PaymentDispute> Disputes { get; } = [];

        public Task<IReadOnlyList<PaymentDispute>> ListDisputesAsync(string accountId, DateTimeOffset since, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<PaymentDispute>>([.. Disputes.Where(d => d.OpenedAt >= since)]);

        public PaymentEvent? ReadEvent(string payload, string? signature) => signature == "good" ? Event : null;

        public static string Url(string checkoutId) => $"https://checkout.stripe.com/c/pay/{checkoutId}";

        private CheckoutState State(string id) => CheckoutStates[id] switch
        {
            CheckoutStatus.Paid => new CheckoutState(CheckoutStatus.Paid, $"pi_{id}"),
            CheckoutStatus.Expired => new CheckoutState(CheckoutStatus.Expired),
            _ => new CheckoutState(CheckoutStatus.Open, Url: Url(id)),
        };
    }
}

namespace Elysian.Tests.Payments
{
    /// <summary>The two doors to Stripe, as a test hands them over: the site's own, and the platform's sandbox when it has one</summary>
    public sealed class FakePaymentGateways(Elysian.Application.Interfaces.IPaymentGateway own, Elysian.Application.Interfaces.IPaymentGateway? sandbox)
        : Elysian.Application.Interfaces.IPaymentGateways
    {
        public Elysian.Application.Interfaces.IPaymentGateway Own => own;
        public Elysian.Application.Interfaces.IPaymentGateway? Sandbox => sandbox;
    }
}
