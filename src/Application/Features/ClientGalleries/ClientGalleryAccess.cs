using Elysian.Domain.Constants;
using Elysian.Domain.Data;

namespace Elysian.Application.Features.ClientGalleries
{
    /// <summary>
    /// What a visitor has proven. Only <see cref="Code"/> is given out so far; the others are named now so a
    /// token issued today still reads the same when they are.
    /// </summary>
    [Flags]
    public enum ClientGalleryGrants : byte
    {
        None = 0,
        Code = 1,
        Email = 2,
        Contact = 4,
        Pin = 8
    }

    /// <summary>
    /// What a visitor's token says, once its signature has been checked
    /// </summary>
    /// <param name="Tenant">The tenant the signature was checked for</param>
    public sealed record ClientGalleryVisitorClaims(string Tenant, Guid GalleryId, int AccessVersion, Guid VisitorId, ClientGalleryGrants Grants,
        DateTimeOffset ExpiresAt);

    public enum ClientGalleryAvailability
    {
        Open,

        /// <summary>No such gallery as far as a visitor may know: unknown, deleted, or still a draft</summary>
        NotFound,

        /// <summary>It was there and has been closed: expired or archived</summary>
        Gone
    }

    /// <param name="Requires">The gates still to pass before anything is shown, in order, e.g. ["code"]</param>
    /// <param name="Visitor">The visitor's token when it is good for this gallery as it is now, else null</param>
    public sealed record ClientGalleryDecision(ClientGalleryAvailability Availability, IReadOnlyList<string> Requires,
        ClientGalleryVisitorClaims? Visitor)
    {
        /// <summary>Whether this visitor may be shown the gallery's photos</summary>
        public bool CanView => Availability == ClientGalleryAvailability.Open && Requires.Count == 0;
    }

    /// <summary>
    /// The one place that decides what a visitor may see of a client gallery. Every public handler asks here,
    /// and nothing the page hides is relied on. No I/O: it takes the gallery, the visitor's token and the time.
    /// </summary>
    public static class ClientGalleryAccess
    {
        public const string CodeGate = "code";

        /// <param name="gallery">The gallery found by its slug inside the current tenant, or null when there is none</param>
        /// <param name="tenantIdentifier">The tenant the request was resolved to</param>
        /// <param name="claims">The visitor's token as read, or null when they have none</param>
        public static ClientGalleryDecision Evaluate(ClientGallery? gallery, string tenantIdentifier, ClientGalleryVisitorClaims? claims, DateTimeOffset now)
        {
            if (gallery == null || gallery.IsDeleted || gallery.Status == ClientGalleryStatus.Draft)
            {
                return new ClientGalleryDecision(ClientGalleryAvailability.NotFound, [], null);
            }

            if (gallery.Status == ClientGalleryStatus.Archived || IsExpired(gallery, now))
            {
                return new ClientGalleryDecision(ClientGalleryAvailability.Gone, [], null);
            }

            // A token counts only for the tenant and gallery it was issued for, at the access version the
            // gallery has now, and until it expires. Anything else is treated as no token at all.
            var visitor = claims != null
                && string.Equals(claims.Tenant, tenantIdentifier, StringComparison.Ordinal)
                && claims.GalleryId == gallery.GalleryId
                && claims.AccessVersion == gallery.AccessVersion
                && claims.ExpiresAt > now
                    ? claims
                    : null;

            var requires = new List<string>();
            if (RequiresCode(gallery) && (visitor == null || !visitor.Grants.HasFlag(ClientGalleryGrants.Code)))
            {
                requires.Add(CodeGate);
            }

            return new ClientGalleryDecision(ClientGalleryAvailability.Open, requires, visitor);
        }

        public static bool RequiresCode(ClientGallery gallery) => !string.IsNullOrWhiteSpace(gallery.AccessCode);

        public static bool IsExpired(ClientGallery gallery, DateTimeOffset now) => gallery.ExpiresAt != null && gallery.ExpiresAt <= now;
    }
}
