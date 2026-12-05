using System.Globalization;
using System.Text;
using Elysian.Application.Exceptions;
using Elysian.Application.Features.ClientGalleries.Models;
using Elysian.Domain.Constants;
using Elysian.Domain.Data;
using Elysian.Domain.Security;
using Elysian.Infrastructure.Context;
using FluentValidation;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace Elysian.Application.Features.ClientGalleries.Queries
{
    // ---- Public: what a visitor reads of their own

    /// <summary>
    /// A visitor's own lists of favorites, each with its photos and notes. Asked once per page load, after
    /// the photos are on screen, and only when there can be any. It holds only photos this visitor is listed
    /// now, and never anything of another visitor's.
    /// </summary>
    public record GetClientGalleryFavoritesQuery(string Slug, string? Token = null) : IRequest<ClientGalleryFavoritesResult>
    {
        public override string ToString() => nameof(GetClientGalleryFavoritesQuery);
    }

    public class GetClientGalleryFavoritesQueryValidator : AbstractValidator<GetClientGalleryFavoritesQuery>
    {
        public GetClientGalleryFavoritesQueryValidator()
        {
            ClientGalleryPublic.Slug(RuleFor(v => v.Slug));
            ClientGalleryPublic.Token(RuleFor(v => v.Token));
        }
    }

    public class GetClientGalleryFavoritesQueryHandler(ClientGalleryProofing proofing) : IRequestHandler<GetClientGalleryFavoritesQuery, ClientGalleryFavoritesResult>
    {
        public async Task<ClientGalleryFavoritesResult> Handle(GetClientGalleryFavoritesQuery request, CancellationToken cancellationToken)
        {
            var visit = await proofing.OpenAsync(request.Slug, request.Token, ClientGalleryProofingActions.Read, cancellationToken);
            if (!visit.Gate.Allowed)
            {
                return new ClientGalleryFavoritesResult(null, visit.Gate.Reason, visit.Requires);
            }
            var gallery = visit.Gallery;

            var lists = await proofing.Lists(visit).AsNoTracking().OrderBy(l => l.CreatedAt).ThenByDescending(l => l.IsDefault).ToListAsync(cancellationToken);
            var listIds = lists.Select(l => l.ListId).ToList();
            var favorites = lists.Count == 0
                ? []
                : await proofing.ListedFavorites(gallery.GalleryId).AsNoTracking()
                    .Where(f => listIds.Contains(f.ListId))
                    .OrderBy(f => f.FavoriteId)
                    .Select(f => new { f.ListId, f.MediaId, f.Note })
                    .ToListAsync(cancellationToken);
            var byList = favorites.ToLookup(f => f.ListId);

            var favoritesOf = gallery.Favorites;
            return new ClientGalleryFavoritesResult(new ClientGalleryFavoritesModel(
                [.. lists.Select(list =>
                {
                    var photos = byList[list.ListId].ToList();
                    return ClientGalleryProofing.ToModel(gallery, list, photos.Count, [.. photos.Select(p => p.MediaId)],
                        photos.Where(p => !string.IsNullOrEmpty(p.Note)).ToDictionary(p => p.MediaId, p => p.Note!));
                })],
                proofing.MaxPerList(gallery), proofing.MaxLists(gallery), favoritesOf.Notes, favoritesOf.LockOnSubmit));
        }
    }

    /// <summary>
    /// Every comment a visitor may read in a gallery: the threads they started and the photographer's replies
    /// in them, oldest first. Nothing of any other visitor's: not their comments, not how many there are.
    /// </summary>
    public record GetClientGalleryCommentsQuery(string Slug, string? Token = null) : IRequest<ClientGalleryCommentsResult>
    {
        public override string ToString() => nameof(GetClientGalleryCommentsQuery);
    }

    public class GetClientGalleryCommentsQueryValidator : AbstractValidator<GetClientGalleryCommentsQuery>
    {
        public GetClientGalleryCommentsQueryValidator()
        {
            ClientGalleryPublic.Slug(RuleFor(v => v.Slug));
            ClientGalleryPublic.Token(RuleFor(v => v.Token));
        }
    }

    public class GetClientGalleryCommentsQueryHandler(ElysianContext context, ClientGalleryProofing proofing)
        : IRequestHandler<GetClientGalleryCommentsQuery, ClientGalleryCommentsResult>
    {
        public async Task<ClientGalleryCommentsResult> Handle(GetClientGalleryCommentsQuery request, CancellationToken cancellationToken)
        {
            var visit = await proofing.OpenAsync(request.Slug, request.Token, ClientGalleryProofingActions.CommentsRead, cancellationToken);
            if (!visit.Gate.Allowed)
            {
                return new ClientGalleryCommentsResult(null, visit.Gate.Reason, visit.Requires);
            }
            var (galleryId, visitorId, now) = (visit.GalleryId, visit.VisitorId, visit.Now);

            // The one condition: the thread is theirs. And only about photos they are listed now.
            var listed = context.ListedMedia(galleryId);
            var comments = await context.ClientGalleryComments.AsNoTracking()
                .Where(c => c.GalleryId == galleryId && c.ThreadVisitorId == visitorId && listed.Any(m => m.MediaId == c.MediaId))
                // Oldest first; written in the same instant, a first comment comes before its answer
                .OrderBy(c => c.CreatedAt).ThenBy(c => c.ParentId != null).ThenBy(c => c.CommentId)
                .ToListAsync(cancellationToken);

            // A reply whose first comment has gone is left out with it
            var firsts = comments.Where(c => c.ParentId == null).ToDictionary(c => c.CommentId);
            return new ClientGalleryCommentsResult([.. comments
                .Where(c => c.ParentId == null || firsts.ContainsKey(c.ParentId.Value))
                .Select(c => proofing.ToModel(c, visitorId, firsts[c.ParentId ?? c.CommentId].ResolvedAt != null, now))]);
        }
    }

    // ---- Admin: what the photographer reads

    /// <summary>
    /// Finding and showing lists and comments for the admin requests. Every lookup names the gallery as well
    /// as the row, through the tenant's own context: another site's list or comment is not found, and neither
    /// is one of this site's other galleries.
    /// </summary>
    public static class ClientGalleryProofingAdmin
    {
        public const string NoList = "No matching list found in this gallery. The ID may be incorrect, or the list has been deleted.";
        public const string NoComment = "No matching comment found in this gallery. The ID may be incorrect, or the comment has been deleted.";

        public const string Open = "open";
        public const string Resolved = "resolved";
        public const string All = "all";

        public static readonly IReadOnlyList<string> States = [Open, Resolved, All];

        /// <exception cref="NotFoundException">The gallery has no such list</exception>
        public static async Task<ClientGalleryFavoriteList> RequireListAsync(this ElysianContext context, Guid galleryId, Guid listId, CancellationToken cancellationToken) =>
            await context.ClientGalleryFavoriteLists.FirstOrDefaultAsync(l => l.ListId == listId && l.GalleryId == galleryId, cancellationToken)
                ?? throw new NotFoundException(NoList);

        /// <summary>The first comment of a thread in this gallery</summary>
        /// <exception cref="NotFoundException">The gallery has no such thread</exception>
        public static async Task<ClientGalleryComment> RequireThreadAsync(this ElysianContext context, Guid galleryId, Guid commentId, CancellationToken cancellationToken) =>
            await context.ClientGalleryComments.FirstOrDefaultAsync(c => c.CommentId == commentId && c.GalleryId == galleryId && c.ParentId == null, cancellationToken)
                ?? throw new NotFoundException(NoComment);

        /// <summary>The favorites of a gallery whose photos still exist, whether or not visitors can see them now</summary>
        public static IQueryable<ClientGalleryFavorite> ExistingFavorites(this ElysianContext context, Guid galleryId)
        {
            var media = context.ClientGalleryMedia.Where(m => m.GalleryId == galleryId);
            return context.ClientGalleryFavorites.Where(f => f.GalleryId == galleryId && media.Any(m => m.MediaId == f.MediaId));
        }

        /// <summary>
        /// Lists as the photographer sees them, each with whose it is and how many photos and notes it holds.
        /// Three grouped reads for all of them, not three per list.
        /// </summary>
        public static async Task<IReadOnlyList<ClientGalleryAdminListModel>> ToListModelsAsync(this ElysianContext context, ClientGallery gallery,
            IReadOnlyCollection<ClientGalleryFavoriteList> lists, CancellationToken cancellationToken)
        {
            if (lists.Count == 0)
            {
                return [];
            }
            var galleryId = gallery.GalleryId;
            var listIds = lists.Select(l => l.ListId).ToList();
            var visitorIds = lists.Select(l => l.VisitorId).Distinct().ToList();

            var counts = (await context.ExistingFavorites(galleryId)
                    .Where(f => listIds.Contains(f.ListId))
                    .GroupBy(f => f.ListId)
                    .Select(g => new { ListId = g.Key, Photos = g.Count(), Notes = g.Count(f => f.Note != null) })
                    .ToListAsync(cancellationToken))
                .ToDictionary(c => c.ListId);
            var visitors = await context.ClientGalleryVisitors.AsNoTracking()
                .Where(v => v.GalleryId == galleryId && visitorIds.Contains(v.VisitorId))
                .ToDictionaryAsync(v => v.VisitorId, cancellationToken);
            var contacts = (await context.ClientGalleryContacts.AsNoTracking().Where(c => c.GalleryId == galleryId).Select(c => c.Email)
                .ToListAsync(cancellationToken)).ToHashSet();

            return [.. lists.Select(list =>
            {
                var visitor = visitors.GetValueOrDefault(list.VisitorId);
                var count = counts.GetValueOrDefault(list.ListId);
                return new ClientGalleryAdminListModel(list.ListId, list.Name,
                    new ClientGalleryListVisitorModel(list.VisitorId, visitor?.Email, visitor?.Name,
                        visitor is { IsContact: true, Email: not null } && contacts.Contains(visitor.Email)),
                    count?.Photos ?? 0, count?.Notes ?? 0, list.SubmittedAt, list.SubmitMessage, ClientGalleryAccess.IsLocked(gallery, list), list.ModifiedAt);
            })];
        }

        /// <summary>A list's photos that still exist, in the gallery's display order, with the note on each</summary>
        public static async Task<IReadOnlyList<ClientGalleryAdminListPhotoModel>> ToListPhotosAsync(this ElysianContext context, Guid galleryId, Guid listId,
            CancellationToken cancellationToken)
        {
            var favorites = await context.ClientGalleryFavorites.AsNoTracking()
                .Where(f => f.ListId == listId && f.GalleryId == galleryId)
                .Select(f => new { f.MediaId, f.Note, f.CreatedAt })
                .ToListAsync(cancellationToken);
            if (favorites.Count == 0)
            {
                return [];
            }

            var sets = await context.ClientGallerySets.AsNoTracking().Where(s => s.GalleryId == galleryId).ToDictionaryAsync(s => s.SetId, cancellationToken);
            var favorited = context.ClientGalleryFavorites.Where(f => f.ListId == listId && f.GalleryId == galleryId);
            var media = await context.ClientGalleryMedia.AsNoTracking()
                .Where(m => m.GalleryId == galleryId && favorited.Any(f => f.MediaId == m.MediaId))
                .Select(m => new { m.MediaId, m.SetId, m.SortOrder, m.CreatedAt, m.OriginalFileName, m.Status, m.IsHidden, m.IsClientPrivate })
                .ToListAsync(cancellationToken);
            var byPhoto = favorites.ToDictionary(f => f.MediaId);

            return [.. media
                .OrderBy(m => sets.GetValueOrDefault(m.SetId)?.SortOrder ?? int.MaxValue).ThenBy(m => sets.GetValueOrDefault(m.SetId)?.CreatedAt)
                .ThenBy(m => m.SetId).ThenBy(m => m.SortOrder).ThenBy(m => m.CreatedAt)
                .Select(m =>
                {
                    var set = sets.GetValueOrDefault(m.SetId);
                    var listed = m.Status == ClientGalleryMediaStatus.Ready && !m.IsHidden && !m.IsClientPrivate && set?.Visibility == ClientGallerySetVisibility.Public;
                    return new ClientGalleryAdminListPhotoModel(m.MediaId, m.OriginalFileName, m.SetId, set?.Name, byPhoto[m.MediaId].Note, byPhoto[m.MediaId].CreatedAt, listed);
                })];
        }

        /// <summary>
        /// Threads as the photographer sees them, each with its comments in order and the photo's file name.
        /// Two reads for all of them.
        /// </summary>
        public static async Task<IReadOnlyList<ClientGalleryCommentThreadModel>> ToThreadModelsAsync(this ElysianContext context, Guid galleryId,
            IReadOnlyList<ClientGalleryComment> firsts, CancellationToken cancellationToken)
        {
            if (firsts.Count == 0)
            {
                return [];
            }
            var threadIds = firsts.Select(c => c.CommentId).ToList();
            var mediaIds = firsts.Select(c => c.MediaId).Distinct().ToList();

            var replies = (await context.ClientGalleryComments.AsNoTracking()
                    .Where(c => c.GalleryId == galleryId && c.ParentId != null && threadIds.Contains(c.ParentId.Value))
                    .OrderBy(c => c.CreatedAt).ThenBy(c => c.CommentId)
                    .ToListAsync(cancellationToken))
                .ToLookup(c => c.ParentId!.Value);
            var files = await context.ClientGalleryMedia.AsNoTracking()
                .Where(m => m.GalleryId == galleryId && mediaIds.Contains(m.MediaId))
                .ToDictionaryAsync(m => m.MediaId, m => m.OriginalFileName, cancellationToken);

            return [.. firsts.Select(first => new ClientGalleryCommentThreadModel(first.CommentId, first.MediaId, files.GetValueOrDefault(first.MediaId),
                new ClientGalleryThreadVisitorModel(first.ThreadVisitorId, first.Email, first.AuthorName),
                first.ResolvedAt != null, first.ResolvedAt, first.CreatedAt,
                [.. new[] { first }.Concat(replies[first.CommentId]).Select(c =>
                    new ClientGalleryThreadCommentModel(c.CommentId, c.ByOwner ? "owner" : "visitor", c.Text, c.CreatedAt, c.EditedAt))]))];
        }

        public static async Task<ClientGalleryCommentThreadModel> ToThreadModelAsync(this ElysianContext context, ClientGalleryComment first, CancellationToken cancellationToken) =>
            (await context.ToThreadModelsAsync(first.GalleryId, [first], cancellationToken))[0];
    }

    /// <summary>
    /// How much there is to look at in a gallery: its lists, how many were sent, by how many people, the
    /// threads still open, and for each photo how many lists hold it and how many open threads are on it.
    /// For the tab's label and the marks on the photo grid. No list and no comment's words are loaded.
    /// </summary>
    [Authorize(Policy = PolicyNames.DeliveryRead)]
    public record GetClientGalleryProofingQuery(Guid GalleryId) : IRequest<ClientGalleryProofingCountsModel>;

    public class GetClientGalleryProofingQueryHandler(ElysianContext context) : IRequestHandler<GetClientGalleryProofingQuery, ClientGalleryProofingCountsModel>
    {
        public async Task<ClientGalleryProofingCountsModel> Handle(GetClientGalleryProofingQuery request, CancellationToken cancellationToken)
        {
            var gallery = await context.RequireGalleryAsync(request.GalleryId, cancellationToken);
            var galleryId = gallery.GalleryId;

            var lists = await context.ClientGalleryFavoriteLists.AsNoTracking()
                .Where(l => l.GalleryId == galleryId)
                .Select(l => new { l.VisitorId, Sent = l.SubmittedAt != null })
                .ToListAsync(cancellationToken);

            // Two grouped reads, each only of photos that still exist
            var held = await context.ExistingFavorites(galleryId)
                .GroupBy(f => f.MediaId)
                .Select(g => new { MediaId = g.Key, Count = g.Count() })
                .ToDictionaryAsync(g => g.MediaId, g => g.Count, cancellationToken);
            var media = context.ClientGalleryMedia.Where(m => m.GalleryId == galleryId);
            var open = await context.ClientGalleryComments
                .Where(c => c.GalleryId == galleryId && c.ParentId == null && c.ResolvedAt == null && media.Any(m => m.MediaId == c.MediaId))
                .GroupBy(c => c.MediaId)
                .Select(g => new { MediaId = g.Key, Count = g.Count() })
                .ToDictionaryAsync(g => g.MediaId, g => g.Count, cancellationToken);

            return new ClientGalleryProofingCountsModel(lists.Count, lists.Count(l => l.Sent), lists.Select(l => l.VisitorId).Distinct().Count(), open.Values.Sum(),
                [.. held.Keys.Union(open.Keys).Order().Select(id => new ClientGalleryProofingMediaEntry(id, held.GetValueOrDefault(id), open.GetValueOrDefault(id)))]);
        }
    }

    /// <summary>
    /// Every list of favorites in a gallery, without its photos: lists that were sent first, newest first,
    /// then the rest by when they last changed. The newest five hundred.
    /// </summary>
    [Authorize(Policy = PolicyNames.DeliveryRead)]
    public record GetClientGalleryFavoriteListsQuery(Guid GalleryId) : IRequest<ClientGalleryAdminListsModel>;

    public class GetClientGalleryFavoriteListsQueryHandler(ElysianContext context) : IRequestHandler<GetClientGalleryFavoriteListsQuery, ClientGalleryAdminListsModel>
    {
        public const int Most = 500;

        public async Task<ClientGalleryAdminListsModel> Handle(GetClientGalleryFavoriteListsQuery request, CancellationToken cancellationToken)
        {
            var gallery = await context.RequireGalleryAsync(request.GalleryId, cancellationToken);
            var lists = await context.ClientGalleryFavoriteLists.AsNoTracking()
                .Where(l => l.GalleryId == gallery.GalleryId)
                .OrderByDescending(l => l.SubmittedAt != null).ThenByDescending(l => l.SubmittedAt).ThenByDescending(l => l.ModifiedAt)
                .Take(Most)
                .ToListAsync(cancellationToken);
            return new ClientGalleryAdminListsModel(await context.ToListModelsAsync(gallery, lists, cancellationToken));
        }
    }

    /// <summary>
    /// One list with its photos, their file names and notes, in the gallery's display order. Every favorite
    /// whose photo still exists is there, marked when visitors cannot see it now. The admin app builds the
    /// file-name text for Lightroom and Capture One from this.
    /// </summary>
    [Authorize(Policy = PolicyNames.DeliveryRead)]
    public record GetClientGalleryFavoriteListQuery(Guid GalleryId, Guid ListId) : IRequest<ClientGalleryAdminListDetailModel>;

    public class GetClientGalleryFavoriteListQueryHandler(ElysianContext context) : IRequestHandler<GetClientGalleryFavoriteListQuery, ClientGalleryAdminListDetailModel>
    {
        public async Task<ClientGalleryAdminListDetailModel> Handle(GetClientGalleryFavoriteListQuery request, CancellationToken cancellationToken)
        {
            var gallery = await context.RequireGalleryAsync(request.GalleryId, cancellationToken);
            var list = await context.RequireListAsync(gallery.GalleryId, request.ListId, cancellationToken);
            return new ClientGalleryAdminListDetailModel(
                (await context.ToListModelsAsync(gallery, [list], cancellationToken))[0],
                await context.ToListPhotosAsync(gallery.GalleryId, list.ListId, cancellationToken));
        }
    }

    /// <summary>
    /// One list as a CSV file a spreadsheet opens: each photo's file name, its set, the visitor's note and
    /// when it was added, in the gallery's display order. The host writes it out as it is.
    /// </summary>
    [Authorize(Policy = PolicyNames.DeliveryRead)]
    public record GetClientGalleryFavoriteListExportQuery(Guid GalleryId, Guid ListId) : IRequest<ClientGalleryFileModel>;

    public class GetClientGalleryFavoriteListExportQueryHandler(ElysianContext context) : IRequestHandler<GetClientGalleryFavoriteListExportQuery, ClientGalleryFileModel>
    {
        public static readonly string[] Columns = ["File name", "Set", "Note", "Added"];

        public async Task<ClientGalleryFileModel> Handle(GetClientGalleryFavoriteListExportQuery request, CancellationToken cancellationToken)
        {
            var gallery = await context.RequireGalleryAsync(request.GalleryId, cancellationToken);
            var list = await context.RequireListAsync(gallery.GalleryId, request.ListId, cancellationToken);
            var photos = await context.ToListPhotosAsync(gallery.GalleryId, list.ListId, cancellationToken);

            // A visitor typed the note and a photographer's client named the file: every cell is guarded
            var csv = new StringBuilder();
            csv.Append(GetClientGalleryVisitorsExportQueryHandler.Line(Columns));
            foreach (var photo in photos)
            {
                csv.Append(GetClientGalleryVisitorsExportQueryHandler.Line([photo.FileName, photo.SetName, photo.Note,
                    photo.AddedAt.UtcDateTime.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)]));
            }

            var bytes = Encoding.UTF8.GetPreamble().Concat(Encoding.UTF8.GetBytes(csv.ToString())).ToArray();
            return new ClientGalleryFileModel(FileName(gallery.Slug, list.Name), GetClientGalleryVisitorsExportQueryHandler.ContentType, bytes);
        }

        /// <summary>
        /// "{slug}-{list name}.csv", the name a visitor typed cut down to letters, digits, spaces, hyphens
        /// and underscores, so it can't hold a path, a quote or a line break
        /// </summary>
        public static string FileName(string slug, string listName)
        {
            var safe = new string(listName.Where(c => char.IsLetterOrDigit(c) || c is ' ' or '-' or '_').ToArray()).Trim();
            return $"{slug}-{(safe.Length == 0 ? "list" : safe)}.csv";
        }
    }

    /// <summary>
    /// A gallery's comment threads, newest first, a page at a time: those still open, those marked as done,
    /// or all; of the whole gallery or of one photo
    /// </summary>
    /// <param name="State">"open", "resolved" or "all"; "open" when not given</param>
    /// <param name="MediaId">Only the threads on this photo</param>
    /// <param name="Before">The "next" of the page before, or null for the newest</param>
    /// <param name="Take">1 to 200; 50 when not given</param>
    [Authorize(Policy = PolicyNames.DeliveryRead)]
    public record GetClientGalleryCommentThreadsQuery(Guid GalleryId, string? State = null, Guid? MediaId = null, string? Before = null, int? Take = null)
        : IRequest<ClientGalleryCommentThreadsModel>;

    public class GetClientGalleryCommentThreadsQueryValidator : AbstractValidator<GetClientGalleryCommentThreadsQuery>
    {
        public GetClientGalleryCommentThreadsQueryValidator()
        {
            ClientGalleryPeople.Paging(RuleFor(v => v.Before), RuleFor(v => v.Take));
            RuleFor(v => v.State).Must(state => string.IsNullOrEmpty(state) || ClientGalleryProofingAdmin.States.Contains(state))
                .WithMessage("Choose open, resolved or all.");
        }
    }

    public class GetClientGalleryCommentThreadsQueryHandler(ElysianContext context)
        : IRequestHandler<GetClientGalleryCommentThreadsQuery, ClientGalleryCommentThreadsModel>
    {
        public async Task<ClientGalleryCommentThreadsModel> Handle(GetClientGalleryCommentThreadsQuery request, CancellationToken cancellationToken)
        {
            var gallery = await context.RequireGalleryAsync(request.GalleryId, cancellationToken);
            var galleryId = gallery.GalleryId;
            var take = ClientGalleryPeople.PageSize(request.Take);
            var state = string.IsNullOrEmpty(request.State) ? ClientGalleryProofingAdmin.Open : request.State;

            // The cursor is how many threads the pages before held
            var skip = (int)Math.Min(ClientGalleryPeople.Cursor(request.Before) ?? 0, int.MaxValue);

            // Only threads about photos that still exist
            var media = context.ClientGalleryMedia.Where(m => m.GalleryId == galleryId);
            var firsts = context.ClientGalleryComments.AsNoTracking()
                .Where(c => c.GalleryId == galleryId && c.ParentId == null && media.Any(m => m.MediaId == c.MediaId));
            if (request.MediaId is Guid mediaId)
            {
                firsts = firsts.Where(c => c.MediaId == mediaId);
            }
            firsts = state switch
            {
                ClientGalleryProofingAdmin.Open => firsts.Where(c => c.ResolvedAt == null),
                ClientGalleryProofingAdmin.Resolved => firsts.Where(c => c.ResolvedAt != null),
                _ => firsts,
            };

            // One more than asked for says whether there is another page
            var rows = await firsts.OrderByDescending(c => c.CreatedAt).ThenBy(c => c.CommentId).Skip(skip).Take(take + 1).ToListAsync(cancellationToken);
            var page = rows.Take(take).ToList();

            return new ClientGalleryCommentThreadsModel(await context.ToThreadModelsAsync(galleryId, page, cancellationToken),
                rows.Count > take ? ClientGalleryPeople.Id(skip + take) : null);
        }
    }
}
