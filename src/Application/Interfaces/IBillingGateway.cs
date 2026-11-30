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
    public record BillingEvent(string Id, string Type, bool IsLive, bool OwnAccount);
}
