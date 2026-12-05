using System.Text.Json;
using Elysian.Application.Exceptions;
using Elysian.Application.Features.ClientGalleries.Models;
using Elysian.Domain.Constants;
using Elysian.Domain.Data;
using Elysian.Infrastructure.Context;
using Elysian.Infrastructure.Settings;
using Finbuckle.MultiTenant.Abstractions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Elysian.Application.Features.ClientGalleries
{
    /// <summary>
    /// One public favorites or comments request as every handler starts it: the gallery found by its slug
    /// inside the current tenant, the visitor's own row, and whether the gallery's gates, its switches, its
    /// contact list and an email address let them go on.
    /// </summary>
    /// <param name="Visitor">The row behind the token. Never null once <see cref="Gate"/> allows: an email address is only known while its row exists.</param>
    /// <param name="Decision">What the token proves, as far as the row backs it</param>
    /// <param name="IsContact">The visitor has proven an address that is on the gallery's contact list now</param>
    /// <param name="Gate">Reasons 1 to 4 of <see cref="ClientGalleryAccess.Proofing"/></param>
    /// <param name="Audience">
    /// Who this request is listed photos as. It comes from the request's own token, never from the row: a
    /// visitor row belongs to an address nobody checked, so someone who typed a client's address is on that
    /// client's row and is still a guest.
    /// </param>
    public sealed record ClientGalleryProofingVisit(ClientGalleryVisit Visit, ClientGalleryVisitor? Visitor, ClientGalleryDecision Decision, bool IsContact,
        ClientGalleryProofingDecision Gate, ClientGalleryAudience Audience = ClientGalleryAudience.Guest)
    {
        public ClientGallery Gallery => Visit.Gallery;
        public Guid GalleryId => Visit.Gallery.GalleryId;
        public DateTimeOffset Now => Visit.Now;

        /// <summary>Whose lists and comments this request may touch. Only read once <see cref="Gate"/> allows.</summary>
        public Guid VisitorId => Visitor!.VisitorId;

        /// <summary>The gates still to pass, or null when there are none: what the result of a refused request carries</summary>
        public IReadOnlyList<string>? Requires => Visit.Requires;
    }

    /// <summary>
    /// What the public favorites and comments handlers share. A list, a favorite and a comment are only ever
    /// found together with the gallery (by slug, inside the tenant the edge resolved) and the visitor they
    /// belong to: an id that is another visitor's, another gallery's or another site's is "not found", the
    /// same answer as an id that does not exist.
    /// </summary>
    public class ClientGalleryProofing(ElysianContext context, ClientGalleryVisitors visitors, IOptions<ClientGallerySettings> settings,
        IMultiTenantContextAccessor<ElysianTenantInfo> multiTenantContextAccessor)
    {
        public const string NoList = "There is no list at this address.";
        public const string NoPhoto = "There is no photo at this address.";
        public const string NoComment = "There is no comment at this address.";

        /// <summary>The longest a line for the photographer's feed may be; the column holds 400</summary>
        public const int MaxDetailLength = 400;

        /// <summary>How often a change is tried before the database's refusal is passed on</summary>
        public const int MaxAttempts = 8;

        private static readonly JsonSerializerOptions DetailJson = new(JsonSerializerDefaults.Web);

        public ClientGallerySettings Settings => settings.Value;

        public ClientGalleryProofingLimits Limits => LimitsFrom(settings.Value);

        public static ClientGalleryProofingLimits LimitsFrom(ClientGallerySettings settings) =>
            new(settings.MaxFavoritesPerList, settings.MaxListsPerVisitor, settings.CommentsPerVisitorPerHour, settings.MaxCommentsPerVisitor);

        /// <summary>
        /// Finds the gallery, reads the visitor's token, finds their row, and asks whether the action can go
        /// on at all. A gallery with the switch off answers without looking for anyone.
        /// </summary>
        /// <param name="action">One of <see cref="ClientGalleryProofingActions"/></param>
        /// <exception cref="NotFoundException">Unknown, or still a draft</exception>
        /// <exception cref="GoneException">Expired or archived</exception>
        public async Task<ClientGalleryProofingVisit> OpenAsync(string slug, string? token, string action, CancellationToken cancellationToken)
        {
            var visit = await visitors.OpenAsync(slug, token, tracked: false, cancellationToken);
            var gallery = visit.Gallery;

            var first = ClientGalleryAccess.ProofingGate(gallery, visit.Decision, isContactNow: false, action);
            if (first == ClientGalleryProofingDecision.MayNotView || first.Reason == ClientGalleryProofingReasons.Off)
            {
                return new ClientGalleryProofingVisit(visit, null, visit.Decision, false, first);
            }

            // The contact list is looked at only when the token has the grant, so a guest costs nothing here.
            // It decides two things: whether a gallery whose favorites are for contacts lets them in, and
            // which photos they are listed.
            var visitor = await visitors.FindAsync(visit, cancellationToken);
            var (decision, isContact, audience) = await visitors.AudienceAsync(visit, visitor, cancellationToken);

            return new ClientGalleryProofingVisit(visit, visitor, decision, isContact, ClientGalleryAccess.ProofingGate(gallery, decision, isContact, action),
                audience);
        }

        /// <summary>The photos this request is listed: the only ones it can favorite, write on or read about</summary>
        public IQueryable<ClientGalleryMedia> Listed(ClientGalleryProofingVisit visit) => context.ListedMedia(visit.GalleryId, visit.Audience);

        /// <summary>Reasons 5 to 9 of <see cref="ClientGalleryAccess.Proofing"/>, for a visit whose gate already allows</summary>
        public ClientGalleryProofingDecision May(ClientGalleryProofingVisit visit, string action, ClientGalleryFavoriteList? list = null, int photosAfter = 0, int lists = 0,
            int commentsThisHour = 0, int commentsEver = 0) =>
            ClientGalleryAccess.Proofing(visit.Gallery, visit.Decision, visit.IsContact, action, Limits, list, photosAfter, lists, commentsThisHour, commentsEver);

        public int MaxPerList(ClientGallery gallery) => ClientGalleryAccess.MaxPerList(gallery.Favorites, Limits);

        public int MaxLists(ClientGallery gallery) => ClientGalleryAccess.MaxLists(gallery.Favorites, Limits);

        /// <summary>This visitor's lists in this gallery, and nobody else's</summary>
        public IQueryable<ClientGalleryFavoriteList> Lists(ClientGalleryProofingVisit visit)
        {
            var (galleryId, visitorId) = (visit.GalleryId, visit.VisitorId);
            return context.ClientGalleryFavoriteLists.Where(l => l.GalleryId == galleryId && l.VisitorId == visitorId);
        }

        /// <exception cref="NotFoundException">Not a list of this visitor's in this gallery</exception>
        public async Task<ClientGalleryFavoriteList> RequireListAsync(ClientGalleryProofingVisit visit, Guid listId, CancellationToken cancellationToken) =>
            await Lists(visit).FirstOrDefaultAsync(l => l.ListId == listId, cancellationToken) ?? throw new NotFoundException(NoList);

        /// <summary>
        /// The favorites whose photos this request is listed now: the only ones any answer or count holds.
        /// Whoever's row the lists are on, a guest's request sees none of what only a contact is listed: not
        /// the photo's id, not its note, and not in the count.
        /// </summary>
        public IQueryable<ClientGalleryFavorite> ListedFavorites(ClientGalleryProofingVisit visit)
        {
            var galleryId = visit.GalleryId;
            var listed = Listed(visit);
            return context.ClientGalleryFavorites.Where(f => f.GalleryId == galleryId && listed.Any(m => m.MediaId == f.MediaId));
        }

        public Task<int> CountAsync(ClientGalleryProofingVisit visit, Guid listId, CancellationToken cancellationToken) =>
            ListedFavorites(visit).CountAsync(f => f.ListId == listId, cancellationToken);

        public static ClientGalleryFavoriteListModel ToModel(ClientGallery gallery, ClientGalleryFavoriteList list, int count,
            IReadOnlyList<Guid>? photos = null, IReadOnlyDictionary<Guid, string>? notes = null) =>
            new(list.ListId, list.Name, list.IsDefault, list.Version, list.SubmittedAt, ClientGalleryAccess.IsLocked(gallery, list), count, photos, notes);

        /// <summary>
        /// One line for the photographer's feed about a list or a comment. Tracked, not saved. The one piece
        /// of text in it (a list's name, a file's name) is cut until the line fits its column, because a
        /// name in another alphabet takes six characters a letter once it is written as JSON. Never pass a
        /// note, a message or a comment.
        /// </summary>
        /// <param name="detail">Makes the small object from the text as it will be kept</param>
        public void AddActivity(ClientGalleryProofingVisit visit, string kind, string text, Func<string, object> detail)
        {
            var kept = text;
            while (kept.Length > 0 && JsonSerializer.Serialize(detail(kept), DetailJson).Length > MaxDetailLength)
            {
                var cut = Math.Max(0, kept.Length - 8);
                kept = kept[..(cut > 0 && char.IsHighSurrogate(kept[cut - 1]) ? cut - 1 : cut)];
            }
            visitors.AddActivity(visit.GalleryId, kind, visit.VisitorId, visit.Visitor?.Email, detail(kept), visit.Now);
        }

        /// <summary>
        /// Runs a change to a list, and runs it again from the start when the database refuses the save
        /// because another request got there first: the same photo added twice at the same moment, a first
        /// list made twice, a list sent while it was being changed. Every such change is worked out afresh
        /// from what is there now, so sending a request twice gives the same answer as sending it once.
        /// </summary>
        public async Task<T> RetryAsync<T>(Func<Task<T>> change)
        {
            for (var attempt = 1; ; attempt++)
            {
                try
                {
                    return await change();
                }
                catch (DbUpdateException) when (attempt < MaxAttempts)
                {
                    // Nothing of the refused save is kept; what is in the database is read again, a moment
                    // later so that requests that collided don't all come back together
                    context.ChangeTracker.Clear();
                    await Task.Delay(Random.Shared.Next(5, 20 * attempt));
                }
            }
        }

        /// <summary>
        /// Comments a visitor wrote in a gallery, counted past the "deleted" mark so that writing and
        /// deleting is no way round the limit. Reading past that mark also reads past the filter that keeps
        /// a site to its own rows, so the statement names the tenant itself.
        /// </summary>
        public IQueryable<ClientGalleryComment> WrittenBy(ClientGalleryProofingVisit visit)
        {
            var tenantId = multiTenantContextAccessor.MultiTenantContext.TenantInfo!.Id!;
            var (galleryId, visitorId) = (visit.GalleryId, visit.VisitorId);
            return context.ClientGalleryComments.IgnoreQueryFilters()
                .Where(c => EF.Property<string>(c, "TenantId") == tenantId)
                .Where(c => c.GalleryId == galleryId && c.ThreadVisitorId == visitorId && !c.ByOwner);
        }

        public bool CanEdit(ClientGalleryComment comment, Guid visitorId, DateTimeOffset now) =>
            !comment.ByOwner && comment.ThreadVisitorId == visitorId && now - comment.CreatedAt < TimeSpan.FromMinutes(Math.Max(1, Settings.CommentEditMinutes));

        public ClientGalleryCommentModel ToModel(ClientGalleryComment comment, Guid visitorId, bool resolved, DateTimeOffset now) =>
            new(comment.CommentId, comment.MediaId, comment.ParentId, comment.ByOwner ? "site" : "you", comment.Text, comment.CreatedAt, comment.EditedAt,
                CanEdit(comment, visitorId, now), resolved);
    }
}
