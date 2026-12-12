using Elysian.Domain.Constants;
using Elysian.Domain.Data;

namespace Elysian.Application.Features.ClientGalleries
{
    /// <summary>
    /// What a visitor has proven, carried in their token.
    /// <see cref="Code"/>: typed the gallery's access code.
    /// <see cref="Email"/>: gave an email address. Not checked: anyone can type any address.
    /// <see cref="Contact"/>: read a code sent to an address on the gallery's contact list.
    /// <see cref="Pin"/>: typed the download PIN.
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

    /// <param name="Requires">The gates still to pass before anything is shown, in order: ["code"], ["email"] or ["code", "email"]</param>
    /// <param name="Visitor">The visitor's token when it is good for this gallery as it is now, else null</param>
    public sealed record ClientGalleryDecision(ClientGalleryAvailability Availability, IReadOnlyList<string> Requires,
        ClientGalleryVisitorClaims? Visitor)
    {
        /// <summary>Whether this visitor may be shown the gallery's photos</summary>
        public bool CanView => Availability == ClientGalleryAvailability.Open && Requires.Count == 0;
    }

    /// <summary>
    /// The answer to "may this visitor download this?"
    /// </summary>
    /// <param name="Reason">One of <see cref="ClientGalleryDownloadReasons"/> when refused; null when allowed, and when the visitor may not view the gallery at all</param>
    /// <param name="Left">Downloads this email address has left, before this one; null when the gallery has no limit</param>
    public sealed record ClientGalleryDownloadDecision(bool Allowed, string? Reason, int? Left)
    {
        /// <summary>Refused before downloads were even looked at: the gallery's own gates say no</summary>
        public static readonly ClientGalleryDownloadDecision MayNotView = new(false, null, null);
    }

    /// <summary>
    /// The answer to "may this visitor do this with favorites or comments?"
    /// </summary>
    /// <param name="Reason">One of <see cref="ClientGalleryProofingReasons"/> when refused; null when allowed, and when the visitor may not view the gallery at all</param>
    public sealed record ClientGalleryProofingDecision(bool Allowed, string? Reason)
    {
        public static readonly ClientGalleryProofingDecision Yes = new(true, null);

        /// <summary>Refused before favorites were even looked at: the gallery's own gates say no</summary>
        public static readonly ClientGalleryProofingDecision MayNotView = new(false, null);
    }

    /// <summary>
    /// The host's ceilings for favorites and comments, from its settings, so <see cref="ClientGalleryAccess.Proofing"/>
    /// reads nothing itself
    /// </summary>
    /// <param name="MaxFavoritesPerList">The most photos in one list, and the maximum when a gallery sets none</param>
    /// <param name="MaxListsPerVisitor">The most lists one person may have, whatever the gallery says</param>
    /// <param name="CommentsPerVisitorPerHour">Then the visitor waits</param>
    /// <param name="MaxCommentsPerVisitor">In one gallery, ever</param>
    public sealed record ClientGalleryProofingLimits(int MaxFavoritesPerList = 2000, int MaxListsPerVisitor = 10, int CommentsPerVisitorPerHour = 20,
        int MaxCommentsPerVisitor = 500);

    /// <summary>
    /// The one place that decides what a visitor may see of a client gallery. Every public handler asks here,
    /// and nothing the page hides is relied on. No I/O: it takes the gallery, the visitor's token and the time.
    /// </summary>
    public static class ClientGalleryAccess
    {
        public const string CodeGate = "code";
        public const string EmailGate = "email";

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

            // An address is asked for after the code, never before: the form for it is behind the code screen
            if (RequiresEmail(gallery) && (visitor == null || !visitor.Grants.HasFlag(ClientGalleryGrants.Email)))
            {
                requires.Add(EmailGate);
            }

            return new ClientGalleryDecision(ClientGalleryAvailability.Open, requires, visitor);
        }

        /// <summary>
        /// Who a request is answered as when deciding what it is listed. A contact needs all of: they may
        /// view the gallery; their token has the <see cref="ClientGalleryGrants.Contact"/> grant, which is
        /// proof made once, by reading a code emailed to them; and the address on their visitor row is on the
        /// gallery's contact list now. Anyone else who may view is a guest, and so is someone who only typed
        /// a contact's address. It comes from the request's own token, never from whose row the visitor is on.
        /// </summary>
        /// <param name="decision">What <see cref="Evaluate"/> said of this visitor, already passed through <c>ClientGalleryVisitors.Backed</c></param>
        /// <param name="isContactNow">Whether the visitor's row is there and its email address is on the gallery's contact list at this moment</param>
        public static ClientGalleryAudience Audience(ClientGalleryDecision decision, bool isContactNow) =>
            decision.CanView && decision.Visitor is { } visitor && visitor.Grants.HasFlag(ClientGalleryGrants.Contact) && isContactNow
                ? ClientGalleryAudience.Contact
                : ClientGalleryAudience.Guest;

        /// <summary>
        /// Whether a visitor may download something, or the first reason they may not. One answer per
        /// question, always in the same order, so the page can work through what is missing one step at a time:
        /// may not view the gallery, <c>off</c>, <c>set-off</c>, <c>contact</c>, <c>email</c>, <c>pin</c>, <c>limit</c>.
        /// </summary>
        /// <param name="sets">
        /// The photo's set, the set asked for, or for a gallery or list ZIP every set a visitor is listed. Those
        /// two leave out the sets that can't be downloaded, so they are refused only when none can.
        /// </param>
        /// <param name="decision">What <see cref="Evaluate"/> said of this visitor</param>
        /// <param name="isContactNow">Whether the visitor's email address is on the gallery's contact list at this moment</param>
        /// <param name="kind">One of <see cref="ClientGalleryDownloadKinds"/></param>
        /// <param name="size">One of <see cref="ClientGalleryDownloadSizes"/></param>
        /// <param name="used">Distinct photos this email address has downloaded one at a time</param>
        /// <param name="granted">Extra downloads this email address has been given</param>
        /// <param name="alreadyDownloaded">This photo was downloaded by this email address before, so it is free</param>
        /// <param name="photos">How many photos the download would hold</param>
        public static ClientGalleryDownloadDecision Download(ClientGallery gallery, IReadOnlyCollection<ClientGallerySet> sets, ClientGalleryDecision decision,
            bool isContactNow, string kind, string size, int used, int granted, bool alreadyDownloaded = false, int photos = 1)
        {
            if (!decision.CanView)
            {
                return ClientGalleryDownloadDecision.MayNotView;
            }

            var downloads = gallery.Downloads;
            var grants = decision.Visitor?.Grants ?? ClientGalleryGrants.None;
            var isZip = ClientGalleryDownloadKinds.IsZip(kind);
            var left = Left(downloads, used, granted);

            // A list's ZIP is put together like the gallery's: it leaves out the sets that can't be downloaded
            var acrossSets = kind is ClientGalleryDownloadKinds.Gallery or ClientGalleryDownloadKinds.List;

            // 2. Off: the master switch, the kind, the size; a ZIP while a limit is set; a gallery or list ZIP of nothing
            if (!downloads.Enabled || !ClientGalleryDownloadKinds.All.Contains(kind) || !downloads.For(kind).Offers(size)
                || (isZip && downloads.Limit != null)
                || (acrossSets && (photos <= 0 || !sets.Any(s => s.CanDownload))))
            {
                return Refused(ClientGalleryDownloadReasons.Off);
            }

            // 3. The photo's set, or the set asked for
            if (!acrossSets && sets.Any(s => !s.CanDownload))
            {
                return Refused(ClientGalleryDownloadReasons.SetOff);
            }

            // 4. The grant is proof made once; being on the list is checked now
            if (downloads.ContactsOnly && !(grants.HasFlag(ClientGalleryGrants.Contact) && isContactNow))
            {
                return Refused(ClientGalleryDownloadReasons.Contact);
            }

            // 5. A ZIP is emailed, and a limit is counted by address
            if (!grants.HasFlag(ClientGalleryGrants.Email) && (isZip || downloads.Limit != null))
            {
                return Refused(ClientGalleryDownloadReasons.Email);
            }

            if (downloads.RequirePin && !grants.HasFlag(ClientGalleryGrants.Pin))
            {
                return Refused(ClientGalleryDownloadReasons.Pin);
            }

            if (downloads.Limit != null && left == 0 && !alreadyDownloaded)
            {
                return Refused(ClientGalleryDownloadReasons.Limit);
            }

            return new ClientGalleryDownloadDecision(true, null, left);

            ClientGalleryDownloadDecision Refused(string reason) => new(false, reason, left);
        }

        /// <summary>
        /// What a visitor still has to do before any download can work, in the order the page asks for them:
        /// <c>contact</c>, <c>email</c>, <c>pin</c>. An email address is named only when a limit is set; a ZIP
        /// asks for one when it is requested. Empty when downloads are off: there is nothing to do about that.
        /// </summary>
        public static IReadOnlyList<string> Needs(ClientGallery gallery, ClientGalleryDecision decision, bool isContactNow)
        {
            var downloads = gallery.Downloads;
            var grants = decision.Visitor?.Grants ?? ClientGalleryGrants.None;
            var needs = new List<string>();
            if (!decision.CanView || !downloads.Enabled)
            {
                return needs;
            }

            if (downloads.ContactsOnly && !(grants.HasFlag(ClientGalleryGrants.Contact) && isContactNow))
            {
                needs.Add(ClientGalleryDownloadReasons.Contact);
            }
            if (downloads.Limit != null && !grants.HasFlag(ClientGalleryGrants.Email))
            {
                needs.Add(ClientGalleryDownloadReasons.Email);
            }
            if (downloads.RequirePin && !grants.HasFlag(ClientGalleryGrants.Pin))
            {
                needs.Add(ClientGalleryDownloadReasons.Pin);
            }
            return needs;
        }

        /// <summary>
        /// Whether a visitor may do something with favorites or comments, or the first reason they may not.
        /// One answer per question, always in the same order: may not view the gallery, <c>off</c>,
        /// <c>contact</c>, <c>email</c>, <c>locked</c>, <c>full</c>, <c>lists</c>, <c>empty</c>, <c>wait</c>.
        /// Reading (<c>read</c>, <c>comments-read</c>) can only be refused for the first four. The download
        /// PIN is never asked for: it guards files, not choices.
        /// </summary>
        /// <param name="decision">What <see cref="Evaluate"/> said of this visitor, already passed through <c>ClientGalleryVisitors.Backed</c></param>
        /// <param name="isContactNow">Whether the visitor's email address is on the gallery's contact list at this moment</param>
        /// <param name="action">One of <see cref="ClientGalleryProofingActions"/></param>
        /// <param name="limits">The host's ceilings</param>
        /// <param name="list">The list the action is about, or null when it is about none (or would make one)</param>
        /// <param name="photosAfter">
        /// For <c>add</c>: how many photos the list would hold afterwards, removes counted first.
        /// For <c>submit</c>: how many photos of the list this visitor is listed.
        /// </param>
        /// <param name="lists">For <c>list-create</c>: how many lists the visitor has</param>
        /// <param name="commentsThisHour">For <c>comment</c>: comments the visitor wrote in this gallery in the last hour</param>
        /// <param name="commentsEver">For <c>comment</c>: comments the visitor has written in this gallery in all</param>
        public static ClientGalleryProofingDecision Proofing(ClientGallery gallery, ClientGalleryDecision decision, bool isContactNow, string action,
            ClientGalleryProofingLimits limits, ClientGalleryFavoriteList? list = null, int photosAfter = 0, int lists = 0, int commentsThisHour = 0,
            int commentsEver = 0)
        {
            // 1 to 4: the gallery's own gates, the switches, the contact list, an email address
            var gate = ProofingGate(gallery, decision, isContactNow, action);
            if (!gate.Allowed)
            {
                return gate;
            }

            var favorites = gallery.Favorites;
            var locked = IsLocked(gallery, list);

            // Sending a list that is already sent and locked is allowed, and changes nothing
            if (action == ClientGalleryProofingActions.Submit && locked)
            {
                return ClientGalleryProofingDecision.Yes;
            }

            // 5. What changes a list that has been sent
            if (locked && action is ClientGalleryProofingActions.Add or ClientGalleryProofingActions.Remove or ClientGalleryProofingActions.Note
                or ClientGalleryProofingActions.ListChange)
            {
                return Refused(ClientGalleryProofingReasons.Locked);
            }

            return action switch
            {
                // 6.
                ClientGalleryProofingActions.Add when photosAfter > MaxPerList(favorites, limits) => Refused(ClientGalleryProofingReasons.Full),
                // 7.
                ClientGalleryProofingActions.ListCreate when lists >= MaxLists(favorites, limits) => Refused(ClientGalleryProofingReasons.Lists),
                // 8.
                ClientGalleryProofingActions.Submit when photosAfter <= 0 => Refused(ClientGalleryProofingReasons.Empty),
                // 9.
                ClientGalleryProofingActions.Comment when commentsThisHour >= Math.Max(1, limits.CommentsPerVisitorPerHour)
                    || commentsEver >= Math.Max(1, limits.MaxCommentsPerVisitor) => Refused(ClientGalleryProofingReasons.Wait),
                _ => ClientGalleryProofingDecision.Yes,
            };

            static ClientGalleryProofingDecision Refused(string reason) => new(false, reason);
        }

        /// <summary>
        /// The first four reasons of <see cref="Proofing"/>, which need nothing looked up but the visitor:
        /// may not view the gallery, <c>off</c>, <c>contact</c>, <c>email</c>. A handler asks this before it
        /// looks for a list or a comment, so a gallery with favorites off says so whatever id it is sent.
        /// </summary>
        public static ClientGalleryProofingDecision ProofingGate(ClientGallery gallery, ClientGalleryDecision decision, bool isContactNow, string action)
        {
            if (!decision.CanView)
            {
                return ClientGalleryProofingDecision.MayNotView;
            }

            var favorites = gallery.Favorites;
            var grants = decision.Visitor?.Grants ?? ClientGalleryGrants.None;

            // 2. The switch for the kind of action; a note also needs notes
            var on = ClientGalleryProofingActions.IsComments(action) ? favorites.Comments : favorites.Enabled;
            if (!ClientGalleryProofingActions.All.Contains(action) || !on || (action == ClientGalleryProofingActions.Note && !favorites.Notes))
            {
                return new(false, ClientGalleryProofingReasons.Off);
            }

            // 3. The grant is proof made once; being on the list is checked now
            if (favorites.ContactsOnly && !(grants.HasFlag(ClientGalleryGrants.Contact) && isContactNow))
            {
                return new(false, ClientGalleryProofingReasons.Contact);
            }

            // 4. A list and a conversation belong to an email address
            if (!grants.HasFlag(ClientGalleryGrants.Email))
            {
                return new(false, ClientGalleryProofingReasons.Email);
            }

            return ClientGalleryProofingDecision.Yes;
        }

        /// <summary>
        /// What a visitor still has to do before they can favorite or comment, in the order the page asks:
        /// <c>contact</c>, <c>email</c>. Empty when both are switched off: there is nothing to do about that.
        /// </summary>
        public static IReadOnlyList<string> ProofingNeeds(ClientGallery gallery, ClientGalleryDecision decision, bool isContactNow)
        {
            var favorites = gallery.Favorites;
            var grants = decision.Visitor?.Grants ?? ClientGalleryGrants.None;
            var needs = new List<string>();
            if (!decision.CanView || !(favorites.Enabled || favorites.Comments))
            {
                return needs;
            }

            if (favorites.ContactsOnly && !(grants.HasFlag(ClientGalleryGrants.Contact) && isContactNow))
            {
                needs.Add(ClientGalleryProofingReasons.Contact);
            }
            if (!grants.HasFlag(ClientGalleryGrants.Email))
            {
                needs.Add(ClientGalleryProofingReasons.Email);
            }
            return needs;
        }

        /// <summary>A list that has been sent, in a gallery where a sent list can no longer be changed by its visitor</summary>
        public static bool IsLocked(ClientGallery gallery, ClientGalleryFavoriteList? list) =>
            list?.SubmittedAt != null && gallery.Favorites.LockOnSubmit;

        /// <summary>The most photos one list may hold: the gallery's own maximum when it has one, never more than the host's</summary>
        public static int MaxPerList(ClientGalleryFavorites favorites, ClientGalleryProofingLimits limits)
        {
            var most = Math.Min(favorites.MaxPerList ?? limits.MaxFavoritesPerList, limits.MaxFavoritesPerList);
            // The number a session includes is the most a list holds, unless the gallery lets clients choose more
            if (favorites is { Included: int included, ExtrasAllowed: false })
            {
                most = Math.Min(most, included);
            }
            return Math.Max(1, most);
        }

        /// <summary>The most lists one person may have: the gallery's, never more than the host's</summary>
        public static int MaxLists(ClientGalleryFavorites favorites, ClientGalleryProofingLimits limits) =>
            Math.Max(1, Math.Min(favorites.MaxLists, limits.MaxListsPerVisitor));

        /// <summary>
        /// Downloads an email address has left: the limit, plus what it was given, less what it has used.
        /// Null when the gallery has no limit.
        /// </summary>
        public static int? Left(ClientGalleryDownloads downloads, int used, int granted) =>
            downloads.Limit is int limit ? (int)Math.Max(0L, (long)limit + granted - used) : null;

        public static bool RequiresCode(ClientGallery gallery) => !string.IsNullOrWhiteSpace(gallery.AccessCode);

        public static bool RequiresEmail(ClientGallery gallery) => gallery.Privacy.RequireEmail;

        /// <summary>Whether a visitor's token is needed to decide anything about viewing this gallery</summary>
        public static bool HasGate(ClientGallery gallery) => RequiresCode(gallery) || RequiresEmail(gallery);

        public static bool IsExpired(ClientGallery gallery, DateTimeOffset now) => gallery.ExpiresAt != null && gallery.ExpiresAt <= now;
    }
}
