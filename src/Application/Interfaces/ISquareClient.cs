namespace Elysian.Application.Interfaces
{
    /// <summary>
    /// Square's API as this platform uses it: signing a shop in, and reading what it sells. Nothing is ever written
    /// to a Square account. Every call may throw <see cref="Exceptions.SquareApiException"/>.
    /// </summary>
    public interface ISquareClient
    {
        /// <summary>The platform's Square app is set up</summary>
        bool CanAuthorize { get; }

        string AuthorizationUrl(string state);

        Task<SquareGrant> ExchangeCodeAsync(string code, CancellationToken cancellationToken = default);

        Task<SquareGrant> RefreshAsync(string refreshToken, CancellationToken cancellationToken = default);

        /// <summary>Ends everything this platform was allowed to do in the account</summary>
        Task RevokeAsync(string merchantId, CancellationToken cancellationToken = default);

        /// <summary>The places the account sells from that are open</summary>
        Task<IReadOnlyList<SquareLocation>> LocationsAsync(string accessToken, CancellationToken cancellationToken = default);

        /// <summary>Everything the account sells, and the categories, photos and choices it is made of</summary>
        /// <param name="most">More items than this and <see cref="SquareCatalog.TooMany"/> is set, without reading the rest</param>
        Task<SquareCatalog> CatalogAsync(string accessToken, int most, CancellationToken cancellationToken = default);

        /// <summary>The items whose name, SKU or barcode has these words in it: the first few</summary>
        Task<SquareCatalog> FindAsync(string accessToken, string text, CancellationToken cancellationToken = default);

        /// <summary>How many of each are in stock, as Square writes it: "12", or "1.5" of something sold by weight</summary>
        Task<IReadOnlyDictionary<(string VariationId, string LocationId), string>> CountsAsync(string accessToken, IReadOnlyList<string> variationIds, IReadOnlyList<string> locationIds,
            CancellationToken cancellationToken = default);
    }

    /// <param name="AccessToken">Secret: never log it or return it from an endpoint</param>
    /// <param name="RefreshToken">Secret, as well</param>
    public sealed record SquareGrant(string AccessToken, string RefreshToken, string MerchantId, DateTimeOffset? ExpiresAt)
    {
        // Keeps the tokens out of anything that logs or formats this record
        public override string ToString() => $"{nameof(SquareGrant)} {{ MerchantId = {MerchantId}, ExpiresAt = {ExpiresAt:O} }}";
    }

    public sealed record SquareLocation(string Id, string Name, string? BusinessName);

    /// <param name="Categories">Names by id; the same for the photos' addresses and the choices</param>
    public sealed record SquareCatalog(IReadOnlyList<SquareItem> Items, IReadOnlyDictionary<string, string> Categories, IReadOnlyDictionary<string, string> Images,
        IReadOnlyDictionary<string, SquareOption> Options, bool TooMany = false)
    {
        /// <summary>The variations a search was about, when it says</summary>
        public IReadOnlyList<string> Matched { get; init; } = [];
    }

    public sealed record SquareOption(string Name, IReadOnlyDictionary<string, string> Values);

    /// <param name="ProductType">"REGULAR", "FOOD_AND_BEV", or something that isn't a thing on a shelf</param>
    public sealed record SquareItem(string Id, string Name, string? Description, string? CategoryId, IReadOnlyList<string> ImageIds, bool? Taxable, string ProductType, bool Archived,
        IReadOnlyList<string> OptionIds, IReadOnlyList<SquareVariation> Variations);

    /// <param name="Amount">In the smallest unit of its currency; null when it is typed in at the till</param>
    /// <param name="Options">Which value of each option it is, by their ids</param>
    /// <param name="CountedAt">Where it says for itself whether it is counted; elsewhere <paramref name="Counted"/> does</param>
    public sealed record SquareVariation(string Id, string? Name, string? Sku, string? Upc, int Ordinal, long? Amount, string? Currency, bool Counted, IReadOnlyDictionary<string, bool> CountedAt,
        IReadOnlyCollection<string> SoldOutAt, IReadOnlyDictionary<string, string> Options, IReadOnlyList<string> ImageIds);
}
