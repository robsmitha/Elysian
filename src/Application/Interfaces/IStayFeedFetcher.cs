namespace Elysian.Application.Interfaces
{
    /// <param name="Text">What the address returned; null when it couldn't be read</param>
    /// <param name="Error">Why not, in words for the site's owner. Never a server's or an exception's own words.</param>
    public sealed record StayFeedFetch(string? Text, string? Error);

    /// <summary>
    /// Reads another site's calendar from an address an owner typed. The only thing that ever fetches such
    /// an address: it refuses anything but https to a public host, checks the address it actually connects
    /// to, checks each redirect the same way, and gives up on anything slow or large. Never throws for
    /// what the other end does.
    /// </summary>
    public interface IStayFeedFetcher
    {
        Task<StayFeedFetch> FetchAsync(string url, CancellationToken cancellationToken = default);
    }
}
