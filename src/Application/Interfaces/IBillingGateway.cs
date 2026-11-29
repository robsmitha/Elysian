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
    }

    /// <param name="Kind">One of BillingPriceKinds: charged once, each month or each year</param>
    public record NewBillingPrice(string PlanKey, string PlanName, string Kind, int AmountCents);
}
