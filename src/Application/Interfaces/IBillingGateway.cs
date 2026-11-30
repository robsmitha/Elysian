namespace Elysian.Application.Interfaces
{
    /// <summary>
    /// The platform's own billing at its payment provider: what a site costs, charged to the photographer who
    /// buys it. This is the platform's own account, not a tenant's: a tenant's account takes its clients'
    /// deposits (<see cref="IPaymentGateway"/>), and the two share a key and nothing else.
    /// </summary>
    public interface IBillingGateway
    {
        /// <summary>False when the platform has no key: amounts can be set, and nothing is made at the provider</summary>
        bool IsConfigured { get; }

        /// <summary>A live key. With a sandbox key nothing made here is real.</summary>
        bool IsLive { get; }

        /// <summary>
        /// Makes a price, and the product it belongs to if that isn't there yet. A price's amount can never be
        /// changed afterwards.
        /// </summary>
        /// <returns>The provider's reference for the price</returns>
        /// <exception cref="PaymentGatewayException">The provider refused, or couldn't be reached</exception>
        Task<string> CreatePriceAsync(NewBillingPrice price, CancellationToken cancellationToken = default);

        /// <summary>
        /// Retires a price, or brings a retired one back. A retired price can't be bought again; whoever is
        /// already paying it goes on paying it.
        /// </summary>
        /// <exception cref="PaymentGatewayException">The provider refused, or couldn't be reached</exception>
        Task SetPriceActiveAsync(string priceId, bool active, CancellationToken cancellationToken = default);

        /// <summary>
        /// Makes the provider's own page for buying a site: the plan's price each month or year, and its setup
        /// fee once, on the first bill.
        /// </summary>
        /// <exception cref="PaymentGatewayException">The provider refused, or couldn't be reached</exception>
        Task<CheckoutPage> CreateSiteCheckoutAsync(NewSiteCheckout checkout, CancellationToken cancellationToken = default);

        /// <summary>What became of a payment page, asked of the provider directly</summary>
        /// <exception cref="PaymentGatewayException">The provider refused, or couldn't be reached</exception>
        Task<SiteCheckoutState> GetSiteCheckoutAsync(string checkoutId, CancellationToken cancellationToken = default);

        /// <summary>
        /// Closes a payment page that hasn't been paid, so it can't be paid later. One that was already paid
        /// stays paid, and the answer says so.
        /// </summary>
        /// <exception cref="PaymentGatewayException">The provider refused, or couldn't be reached</exception>
        Task<SiteCheckoutState> ExpireSiteCheckoutAsync(string checkoutId, CancellationToken cancellationToken = default);

        /// <summary>
        /// Reads an event the provider posted about the platform's own account, once its signature checks
        /// out against the body exactly as it arrived. Null for anything that doesn't.
        /// </summary>
        BillingEvent? ReadEvent(string payload, string? signature);

        /// <summary>A subscription as the provider has it now; null when the provider has none by that reference</summary>
        /// <exception cref="PaymentGatewayException">The provider refused, or couldn't be reached</exception>
        Task<SubscriptionState?> GetSubscriptionAsync(string subscriptionId, CancellationToken cancellationToken = default);

        /// <summary>
        /// A subscription's bills, newest first. What was later refunded or disputed is looked up for the
        /// ones raised since <paramref name="chargesSince"/>; older ones are reported without it.
        /// </summary>
        /// <exception cref="PaymentGatewayException">The provider refused, or couldn't be reached</exception>
        Task<IReadOnlyList<InvoiceState>> ListInvoicesAsync(string subscriptionId, DateTimeOffset chargesSince, CancellationToken cancellationToken = default);
    }

    /// <param name="Kind">One of BillingPriceKinds: charged once, each month or each year</param>
    public record NewBillingPrice(string PlanKey, string PlanName, string Kind, int AmountCents);

    /// <param name="SetupPriceId">Null when the plan has no setup fee</param>
    /// <param name="Identifier">The name the site will have, recorded on the subscription so it can be found from the provider's side</param>
    public record NewSiteCheckout(Guid OrderId, string PlanKey, string Identifier, string RecurringPriceId, string? SetupPriceId,
        string Email, string SuccessUrl, string CancelUrl, DateTimeOffset ExpiresAt)
    {
        // The addresses carry the order's token, and the email is a buyer's
        public override string ToString() => $"{nameof(NewSiteCheckout)} {{ OrderId = {OrderId} }}";
    }

    public enum SiteCheckoutStatus
    {
        /// <summary>Still waiting to be paid</summary>
        Open,

        /// <summary>Paid: the subscription exists</summary>
        Paid,

        /// <summary>Ran out or was closed without being paid, and can't be paid now</summary>
        Closed,
    }

    /// <param name="CustomerId">The provider's reference for the buyer, once they have paid</param>
    /// <param name="SubscriptionId">The subscription the payment started</param>
    public record SiteCheckoutState(SiteCheckoutStatus Status, string? CustomerId = null, string? SubscriptionId = null);

    /// <param name="OwnAccount">About the platform's own account. One about a connected account is a tenant's business, not billing's.</param>
    /// <param name="CustomerId">The customer the event is about, when it names one</param>
    /// <param name="SubscriptionId">The subscription it is about, when it names one</param>
    public record BillingEvent(string Id, string Type, bool IsLive, bool OwnAccount, string? CustomerId = null, string? SubscriptionId = null);

    /// <param name="Status">The provider's own word: "active", "past_due", "unpaid", "canceled" and so on</param>
    /// <param name="CurrentPeriodEnd">The end of what has been paid for</param>
    /// <param name="AmountCents">What is charged each period</param>
    /// <param name="Interval">"monthly" or "yearly"; null for anything else</param>
    /// <param name="Site">The site it pays for, as recorded on it when it was bought</param>
    public record SubscriptionState(string Id, string? CustomerId, string Status, DateTimeOffset? CurrentPeriodEnd, bool CancelAtPeriodEnd,
        DateTimeOffset? CanceledAt, DateTimeOffset? StartedAt, int AmountCents, string? Interval, string? Site = null, string? Plan = null);

    /// <param name="Status">The provider's own word: "paid", "open", "void", "uncollectible" or "draft"</param>
    /// <param name="RefundedCents">What of it was given back; null when that wasn't looked up</param>
    /// <param name="Disputed">Whether its payer disputed it with their bank; null when that wasn't looked up</param>
    public record InvoiceState(string Id, string? Number, string Status, int AmountDueCents, int AmountPaidCents, DateTimeOffset CreatedAt,
        DateTimeOffset? PaidAt, string? Reason, string? Url, int? RefundedCents = null, bool? Disputed = null);
}
