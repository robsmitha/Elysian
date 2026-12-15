namespace Elysian.Application.Features.Financial.Sync
{
    /// <summary>What a connection syncs, from the products Plaid says its Item was made with (/item/get's products).</summary>
    public static class PlaidProducts
    {
        public const string Transactions = "transactions";
        public const string Investments = "investments";

        /// <summary>
        /// Transactions, unless Plaid listed the Item's products and Transactions isn't one. An Item whose products
        /// couldn't be read keeps working as every bank did before holdings existed.
        /// </summary>
        public static bool SyncsTransactions(IReadOnlyCollection<string>? products) =>
            products is not { Count: > 0 } || products.Contains(Transactions, StringComparer.OrdinalIgnoreCase);

        public static bool SyncsHoldings(IReadOnlyCollection<string>? products) =>
            products?.Contains(Investments, StringComparer.OrdinalIgnoreCase) == true;
    }
}
