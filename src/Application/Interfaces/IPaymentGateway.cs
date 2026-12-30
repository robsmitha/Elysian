namespace Elysian.Application.Interfaces
{
    /// <summary>
    /// The payment provider, as the platform uses it: one platform account, and under it an account for each
    /// tenant that takes payments. Calls fail with <see cref="PaymentGatewayException"/>.
    /// </summary>
    public interface IPaymentGateway
    {
        /// <summary>
        /// False when the platform has no key: nothing below may be called
        /// </summary>
        bool IsConfigured { get; }

        /// <summary>
        /// False when the platform is running with a sandbox or test key
        /// </summary>
        bool IsLive { get; }

        /// <summary>
        /// Makes the tenant's account and returns its id. The account can do nothing until its owner has been
        /// through onboarding. Each call makes a new account: the caller keeps the id and never asks twice.
        /// </summary>
        Task<string> CreateAccountAsync(NewPaymentAccount account, CancellationToken cancellationToken = default);

        /// <summary>
        /// A single-use address at the provider where the account's owner gives what is still needed. It
        /// works once and for a few minutes: make a new one each time.
        /// </summary>
        /// <param name="returnUrl">Where they are sent when they finish or leave. It says nothing about whether they finished.</param>
        /// <param name="refreshUrl">Where they are sent when the address has expired or was already used</param>
        Task<string> CreateOnboardingLinkAsync(string accountId, string returnUrl, string refreshUrl,
            CancellationToken cancellationToken = default);

        /// <summary>
        /// What the account can do right now. Null when the provider has no such account under this platform.
        /// </summary>
        Task<PaymentAccountStatus?> GetAccountAsync(string accountId, CancellationToken cancellationToken = default);

        /// <summary>
        /// Makes a page at the provider where a client pays one amount by card, into the tenant's own
        /// account. Asking twice for the same booking returns the same page.
        /// </summary>
        Task<CheckoutPage> CreateCheckoutAsync(NewCheckout checkout, CancellationToken cancellationToken = default);

        /// <summary>
        /// Where a checkout stands right now, from the provider. This is the only word on whether money was taken.
        /// </summary>
        Task<CheckoutState> GetCheckoutAsync(string accountId, string checkoutId, CancellationToken cancellationToken = default);

        /// <summary>
        /// Closes an unpaid checkout so it can never be paid, and returns where it stands afterwards. One
        /// that was paid in the meantime stays paid and comes back as <see cref="CheckoutStatus.Paid"/>:
        /// a checkout is only ever one or the other.
        /// </summary>
        Task<CheckoutState> ExpireCheckoutAsync(string accountId, string checkoutId, CancellationToken cancellationToken = default);

        /// <summary>
        /// How much of a payment has been given back, in cents; 0 when none of it has. Asked of the provider
        /// each time: a refund can be made in the tenant's own dashboard, and nothing here is told its amount.
        /// </summary>
        /// <param name="paymentId">The payment's id, as <see cref="CheckoutState.PaymentId"/> gave it</param>
        Task<int> GetRefundedCentsAsync(string accountId, string paymentId, CancellationToken cancellationToken = default);

        /// <summary>
        /// Gives back everything that is left of a payment, to the card it was paid with. Safe to ask twice:
        /// a payment with nothing left to give back is left as it is, and that isn't a failure.
        /// </summary>
        /// <param name="paymentId">The payment's id, as <see cref="CheckoutState.PaymentId"/> gave it</param>
        Task RefundAsync(string accountId, string paymentId, CancellationToken cancellationToken = default);

        /// <summary>
        /// Gives back part of a payment, to the card it was paid with. Asked again with the same key (a retry
        /// after a timeout, a job run twice), it is the same refund and nothing more goes back. Throws when the
        /// provider won't: more than is left of the payment, for one.
        /// </summary>
        /// <param name="paymentId">The payment's id, as <see cref="CheckoutState.PaymentId"/> gave it</param>
        /// <param name="idempotencyKey">Names this one refund. Never reused for another.</param>
        Task RefundAmountAsync(string accountId, string paymentId, long amountCents, string idempotencyKey, CancellationToken cancellationToken = default);

        /// <summary>
        /// Gives back part of a shop order's payment, as <see cref="RefundAmountAsync"/> does, and with it the
        /// same part of whatever the platform took of that payment: a customer refunded in full leaves the
        /// platform with nothing of the order.
        /// </summary>
        /// <param name="withPlatformFee">The payment was made with a share for the platform, which goes back in proportion</param>
        Task RefundOrderAsync(string accountId, string paymentId, long amountCents, string idempotencyKey, bool withPlatformFee,
            CancellationToken cancellationToken = default) =>
            RefundAmountAsync(accountId, paymentId, amountCents, idempotencyKey, cancellationToken);

        /// <summary>
        /// Gives back the platform's share of a payment whose owner refunded some of it in their own dashboard,
        /// so that this much of the share has gone back in all. Asked twice, the second changes nothing.
        /// </summary>
        Task ReturnFeeAsync(string accountId, string paymentId, long returnedInAllCents, CancellationToken cancellationToken = default) => Task.CompletedTask;

        /// <summary>
        /// The disputes opened on an account's payments since a moment: a customer's bank questioning a charge.
        /// Asked of the provider each time; nothing here is told what a dispute says.
        /// </summary>
        Task<IReadOnlyList<PaymentDispute>> ListDisputesAsync(string accountId, DateTimeOffset since, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<PaymentDispute>>([]);

        /// <summary>
        /// Reads an event the provider posted, after checking it was signed by the provider. Null when the
        /// signature doesn't check out, the event is too old, or no signing secret is set up: nothing in
        /// such a body may be believed.
        /// </summary>
        /// <param name="payload">The request body exactly as it arrived</param>
        /// <param name="signature">The provider's signature header</param>
        PaymentEvent? ReadEvent(string payload, string? signature);
    }

    /// <param name="AccountId">The tenant's account the money goes to</param>
    /// <param name="BookingId">Kept on the checkout and the payment, so they can be traced back from the provider's dashboard</param>
    /// <param name="Title">What the client is paying for, as their receipt names it</param>
    /// <param name="SuccessUrl">Where the client is sent after paying. It says nothing about whether they paid.</param>
    /// <param name="CancelUrl">Where the client is sent if they go back without paying</param>
    /// <param name="ExpiresAt">When the page stops taking payment. The provider allows 30 minutes to 24 hours from now.</param>
    /// <param name="Attempt">
    /// 0 for a booking's first page to pay on, 1 for the one made after that ran out, and so on. Asking twice
    /// with the same booking and attempt returns the same page; a new attempt makes a new one.
    /// </param>
    /// <param name="Purpose">
    /// Null for a booking's deposit. <see cref="InvoicePurpose"/> for one payment of an invoice: <c>BookingId</c>
    /// is then that payment's id, and the checkout is named and found by it.
    /// </param>
    /// <param name="Test">A test payment, in the sandbox: the page the payer sees says so, in what it is for</param>
    /// <param name="ApplicationFeeCents">
    /// The platform's share, which the provider takes out of the payment as it is made. 0, which is what every
    /// deposit, stay and photographer's invoice is made with, takes nothing: the whole amount is the tenant's.
    /// </param>
    public record NewCheckout(string AccountId, Guid BookingId, string TenantIdentifier, int AmountCents, string Title, string Description,
        string? CustomerEmail, string SuccessUrl, string CancelUrl, DateTimeOffset ExpiresAt, int Attempt = 0, string? Purpose = null, bool Test = false,
        long ApplicationFeeCents = 0)
    {
        /// <summary>Put before what a test payment is for, on the page at the provider and in its dashboard</summary>
        public const string TestPrefix = "TEST: ";

        /// <summary>Said under it, in place of nothing</summary>
        public const string TestNote = "A test payment. No money is taken.";

        /// <summary>What the payer reads they are paying for</summary>
        public string ShownTitle => Test ? TestPrefix + Title : Title;

        public string ShownDescription => Test ? string.IsNullOrWhiteSpace(Description) ? TestNote : $"{TestNote} {Description}" : Description;

        public const string InvoicePurpose = "invoice";

        /// <summary>A guest paying for a stay: <c>BookingId</c> is the stay's id, and the checkout is named and found by it</summary>
        public const string StayPurpose = "stay";

        /// <summary>A customer paying for a shop's order: <c>BookingId</c> is the order's id, and the checkout is named and found by it</summary>
        public const string OrderPurpose = "order";

        // The addresses carry the booking's token, and the email is a client's
        public override string ToString() => $"{nameof(NewCheckout)} {{ BookingId = {BookingId}, AmountCents = {AmountCents} }}";
    }

    /// <param name="Url">Where the client pays. Good until the checkout is paid or expires.</param>
    public record CheckoutPage(string Id, string Url);

    public enum CheckoutStatus
    {
        /// <summary>Not paid yet, and still can be</summary>
        Open,
        Paid,
        /// <summary>Never paid, and can't be any more</summary>
        Expired,
    }

    /// <param name="PaymentId">The payment's id at the provider, once paid</param>
    /// <param name="Url">Where the client pays, while it is open</param>
    public record CheckoutState(CheckoutStatus Status, string? PaymentId = null, string? Url = null);

    /// <param name="AccountId">The tenant's account the event is about; null for one about the platform itself</param>
    /// <param name="IsLive">False for an event from a sandbox</param>
    /// <param name="Tenant">
    /// For an event about a checkout: the site this platform wrote on the checkout when making it. Null for
    /// every other event. Only believed for the platform's own practice account, which every site's test
    /// payments share; a site's own account is found from the account's id, never from this.
    /// </param>
    public record PaymentEvent(string Id, string Type, string? AccountId, bool IsLive, string? Tenant = null);

    /// <param name="PaymentId">The payment it questions, as <see cref="CheckoutState.PaymentId"/> gave it</param>
    /// <param name="Reason">The provider's word for why: "fraudulent", "product_not_received"</param>
    /// <param name="Status">The provider's word for where it stands: "needs_response", "under_review", "won", "lost"</param>
    /// <param name="RespondBy">When the account's owner must have answered by, where an answer is still wanted</param>
    public record PaymentDispute(string Id, string? PaymentId, long AmountCents, string? Reason, string Status, DateTimeOffset? RespondBy, DateTimeOffset OpenedAt);

    /// <param name="TenantIdentifier">Stored on the account, so it can be traced back from the provider's dashboard</param>
    /// <param name="DisplayName">The business's name, as the platform knows it. The owner can change it during onboarding.</param>
    public record NewPaymentAccount(string TenantIdentifier, string DisplayName, string? ContactEmail);

    /// <param name="CanTakePayments">Card payments are active</param>
    /// <param name="NeedsInformation">
    /// The owner has something to do at the provider. False on an account that can't take payments means the
    /// provider is checking what it was given, and there is nothing to do but wait.
    /// </param>
    public record PaymentAccountStatus(bool CanTakePayments, bool NeedsInformation);

    /// <summary>
    /// The provider refused a call or couldn't be reached. The message is for logs, never for a visitor.
    /// </summary>
    public class PaymentGatewayException(string message, Exception? innerException = null) : Exception(message, innerException);
}
