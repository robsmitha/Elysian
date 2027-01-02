using Elysian.Application.Interfaces;
using Elysian.Domain.Data;
using Elysian.Domain.Platforms;
using Finbuckle.MultiTenant.Abstractions;

namespace Elysian.Infrastructure.Services
{
    /// <summary>
    /// The door to Stripe everything is handed: the platform's own key for a real site, and the platform's
    /// sandbox for a site's sandbox. Chosen again for each call from the tenant the call is made in, so there is
    /// no way to hold on to the wrong one. A sandbox on a platform with no Stripe sandbox set up gets a gateway
    /// that refuses everything, never the real one.
    /// </summary>
    public class TenantPaymentGateway(IPaymentGateways gateways, IMultiTenantContextAccessor<ElysianTenantInfo>? tenants = null) : IPaymentGateway
    {
        private IPaymentGateway Door => SiteSandboxes.IsSandbox(tenants?.MultiTenantContext?.TenantInfo)
            ? SandboxOf(gateways)
            : gateways.Own;

        /// <summary>The platform's sandbox when it is one, and otherwise nothing that can take a payment</summary>
        public static IPaymentGateway SandboxOf(IPaymentGateways? gateways) =>
            gateways?.Sandbox is { IsConfigured: true, IsLive: false } sandbox ? sandbox : NoPaymentGateway.Instance;

        public bool IsConfigured => Door.IsConfigured;
        public bool IsLive => Door.IsLive;

        public Task<string> CreateAccountAsync(NewPaymentAccount account, CancellationToken cancellationToken = default) =>
            Door.CreateAccountAsync(account, cancellationToken);
        public Task<string> CreateOnboardingLinkAsync(string accountId, string returnUrl, string refreshUrl, CancellationToken cancellationToken = default) =>
            Door.CreateOnboardingLinkAsync(accountId, returnUrl, refreshUrl, cancellationToken);
        public Task<PaymentAccountStatus?> GetAccountAsync(string accountId, CancellationToken cancellationToken = default) =>
            Door.GetAccountAsync(accountId, cancellationToken);
        public Task<CheckoutPage> CreateCheckoutAsync(NewCheckout checkout, CancellationToken cancellationToken = default) =>
            Door.CreateCheckoutAsync(checkout, cancellationToken);
        public Task<CheckoutState> GetCheckoutAsync(string accountId, string checkoutId, CancellationToken cancellationToken = default) =>
            Door.GetCheckoutAsync(accountId, checkoutId, cancellationToken);
        public Task<CheckoutState> ExpireCheckoutAsync(string accountId, string checkoutId, CancellationToken cancellationToken = default) =>
            Door.ExpireCheckoutAsync(accountId, checkoutId, cancellationToken);
        public Task<int> GetRefundedCentsAsync(string accountId, string paymentId, CancellationToken cancellationToken = default) =>
            Door.GetRefundedCentsAsync(accountId, paymentId, cancellationToken);
        public Task RefundAsync(string accountId, string paymentId, CancellationToken cancellationToken = default) =>
            Door.RefundAsync(accountId, paymentId, cancellationToken);
        public Task RefundAmountAsync(string accountId, string paymentId, long amountCents, string idempotencyKey, CancellationToken cancellationToken = default) =>
            Door.RefundAmountAsync(accountId, paymentId, amountCents, idempotencyKey, cancellationToken);
        public Task RefundOrderAsync(string accountId, string paymentId, long amountCents, string idempotencyKey, bool withPlatformFee, CancellationToken cancellationToken = default) =>
            Door.RefundOrderAsync(accountId, paymentId, amountCents, idempotencyKey, withPlatformFee, cancellationToken);
        public Task ReturnFeeAsync(string accountId, string paymentId, long returnedInAllCents, CancellationToken cancellationToken = default) =>
            Door.ReturnFeeAsync(accountId, paymentId, returnedInAllCents, cancellationToken);
        public Task<IReadOnlyList<PaymentDispute>> ListDisputesAsync(string accountId, DateTimeOffset since, CancellationToken cancellationToken = default) =>
            Door.ListDisputesAsync(accountId, since, cancellationToken);
        public PaymentEvent? ReadEvent(string payload, string? signature) => Door.ReadEvent(payload, signature);
    }
}
