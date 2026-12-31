using Elysian.Application.Features.Shop;

namespace Elysian.Application.Interfaces
{
    /// <summary>Queues the next piece of a shop's import (a Storage queue the Function App drains)</summary>
    public interface IShopImportQueue
    {
        Task EnqueueAsync(ShopImportMessage message, TimeSpan? delay = null, CancellationToken cancellationToken = default);
    }

    /// <param name="Content">The file, or null with <paramref name="Problem"/> saying why there is none</param>
    /// <param name="Again">Whether it may work if it is tried again: the other site was busy, not wrong</param>
    public sealed record ShopPhotoFetch(byte[]? Content, string? Problem = null, bool Again = false);

    /// <summary>Fetches a photo from an address in a file: only ever from the public internet, within a size and a time</summary>
    public interface IShopPhotoFetcher
    {
        Task<ShopPhotoFetch> FetchAsync(string url, CancellationToken cancellationToken = default);
    }
}
