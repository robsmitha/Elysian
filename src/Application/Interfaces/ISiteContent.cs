namespace Elysian.Application.Interfaces
{
    /// <summary>
    /// Where published site content goes so public pages can be drawn without asking this backend: a store at
    /// the edge, read by the Worker that serves cloud sites.
    /// </summary>
    public interface ISiteContentEdge
    {
        /// <summary>
        /// Writes one published version where the edge can read it. A version is written once and never
        /// changed. Throws when it could not be written; nothing may point at a version until this returns.
        /// </summary>
        Task WriteVersionAsync(string tenantIdentifier, int version, string templateKey, int templateVersion, string json,
            CancellationToken cancellationToken);

        /// <summary>
        /// Makes <paramref name="version"/> the one visitors get, for every address the tenant answers at
        /// </summary>
        Task PointToVersionAsync(string tenantIdentifier, int version, CancellationToken cancellationToken);

        /// <summary>
        /// Writes the blog's published posts beside one version of the content, before anything points at
        /// that version. Like a version it is written once and never changed. An edge that holds no blog
        /// does nothing.
        /// </summary>
        Task WriteBlogAsync(string tenantIdentifier, int version, string json, CancellationToken cancellationToken) => Task.CompletedTask;

        /// <summary>
        /// Writes a stays site's listed properties beside one version of the content, before anything points
        /// at that version. Written once and never changed, as a version is. An edge that holds none does nothing.
        /// </summary>
        Task WriteStaysAsync(string tenantIdentifier, int version, string json, CancellationToken cancellationToken) => Task.CompletedTask;

        /// <summary>
        /// Writes a local business's shown locations (addresses, phone numbers, hours) beside one version of the
        /// content, before anything points at that version. Written once and never changed, as a version is.
        /// An edge that holds none does nothing.
        /// </summary>
        Task WriteBusinessAsync(string tenantIdentifier, int version, string json, CancellationToken cancellationToken) => Task.CompletedTask;

        /// <summary>
        /// Writes a shop's list of things for sale as it stands at one version of its content. Written before
        /// anything points at the version, and only for a version whose content says there are some.
        /// </summary>
        Task WriteCatalogAsync(string tenantIdentifier, int version, string json, CancellationToken cancellationToken) => Task.CompletedTask;

        /// <summary>
        /// Writes one item's own page, under a mark made from what it says: the same words are the same
        /// document, so it is never changed once written, and every version of the site that lists the item
        /// under that mark finds it.
        /// </summary>
        Task WriteShopItemAsync(string tenantIdentifier, Guid itemId, string rev, string json, CancellationToken cancellationToken) => Task.CompletedTask;

        /// <summary>
        /// The same for several items together. One change can touch every item a shop has (an import, or many marked sold
        /// out at once), and a request for each would keep the owner waiting for as many round trips.
        /// </summary>
        async Task WriteShopItemsAsync(string tenantIdentifier, IReadOnlyList<(Guid Id, string Rev, string Json)> items, CancellationToken cancellationToken)
        {
            foreach (var (id, rev, json) in items)
            {
                await WriteShopItemAsync(tenantIdentifier, id, rev, json, cancellationToken);
            }
        }

        /// <summary>
        /// For a site with its own code, which has no published content to carry them: writes its extras
        /// where its own Worker reads them. The posts are written first, under this version, and then the
        /// one document that names the version, so a reader never finds a document whose posts aren't there.
        /// Throws when either could not be written.
        /// </summary>
        /// <param name="headJson">Everything but the posts' words: see <c>EdgeKeys.Extras</c></param>
        /// <param name="blogJson">Every published post, or null when there are none</param>
        Task WriteExtrasAsync(string tenantIdentifier, int version, string headJson, string? blogJson, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("This edge can't hold a site's extras.");
    }

    /// <summary>
    /// Where what a site with samples shows before its first publish goes. Kept apart from the published
    /// versions: it has no number, and nothing is published by writing it.
    /// </summary>
    public interface ISampleContentEdge
    {
        /// <summary>Writes one, under a name made from what it says. An edge that isn't set up does nothing.</summary>
        Task WriteStarterAsync(string tenantIdentifier, string name, string templateKey, int templateVersion, string json, string? blogJson,
            CancellationToken cancellationToken);

        Task RemoveStarterAsync(string tenantIdentifier, string name, CancellationToken cancellationToken);
    }

    /// <summary>
    /// Short-lived tokens that let a site's unpublished content be read without signing in, so an owner can see
    /// their draft on the public site. A token is good for one tenant until it expires and grants nothing else.
    /// </summary>
    public interface ISitePreviewTokens
    {
        (string Token, DateTimeOffset ExpiresAt) Issue(string tenantIdentifier);

        /// <summary>
        /// False when the token is malformed, was issued for another tenant, has been altered, or has expired
        /// </summary>
        bool IsValid(string tenantIdentifier, string? token);
    }
}
