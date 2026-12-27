namespace Elysian.Application.Interfaces
{
    /// <summary>
    /// The platform's two doors to the payment provider. Money is only ever taken through the one a
    /// payment was started on: a test payment is asked about, closed and refunded in the sandbox, and a
    /// real one never is.
    /// </summary>
    public interface IPaymentGateways
    {
        /// <summary>The platform's own key. Every site's own account is under it, and every real payment goes through it.</summary>
        IPaymentGateway Own { get; }

        /// <summary>
        /// The platform's sandbox, where test payments are made on its one practice account and no money
        /// moves. Null when it isn't set up, or its key isn't plainly a sandbox key: nothing is then tested,
        /// and nothing else changes.
        /// </summary>
        IPaymentGateway? Sandbox { get; }
    }

    /// <summary>
    /// Stands in where there is no way to reach the provider: says so, and refuses everything
    /// </summary>
    public sealed class NoPaymentGateway : IPaymentGateway
    {
        public static readonly NoPaymentGateway Instance = new();

        private const string Message = "Payments aren't set up for this.";

        public bool IsConfigured => false;
        public bool IsLive => false;

        public Task<string> CreateAccountAsync(NewPaymentAccount account, CancellationToken cancellationToken = default) => throw new PaymentGatewayException(Message);
        public Task<string> CreateOnboardingLinkAsync(string accountId, string returnUrl, string refreshUrl, CancellationToken cancellationToken = default) => throw new PaymentGatewayException(Message);
        public Task<PaymentAccountStatus?> GetAccountAsync(string accountId, CancellationToken cancellationToken = default) => throw new PaymentGatewayException(Message);
        public Task<CheckoutPage> CreateCheckoutAsync(NewCheckout checkout, CancellationToken cancellationToken = default) => throw new PaymentGatewayException(Message);
        public Task<CheckoutState> GetCheckoutAsync(string accountId, string checkoutId, CancellationToken cancellationToken = default) => throw new PaymentGatewayException(Message);
        public Task<CheckoutState> ExpireCheckoutAsync(string accountId, string checkoutId, CancellationToken cancellationToken = default) => throw new PaymentGatewayException(Message);
        public Task<int> GetRefundedCentsAsync(string accountId, string paymentId, CancellationToken cancellationToken = default) => throw new PaymentGatewayException(Message);
        public Task RefundAsync(string accountId, string paymentId, CancellationToken cancellationToken = default) => throw new PaymentGatewayException(Message);
        public Task RefundAmountAsync(string accountId, string paymentId, long amountCents, string idempotencyKey, CancellationToken cancellationToken = default) => throw new PaymentGatewayException(Message);
        public PaymentEvent? ReadEvent(string payload, string? signature) => null;
    }
}
