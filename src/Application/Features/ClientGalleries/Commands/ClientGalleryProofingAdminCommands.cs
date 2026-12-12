using Elysian.Application.Features.ClientGalleries.Models;
using Elysian.Application.Features.ClientGalleries.Queries;
using Elysian.Domain.Data;
using Elysian.Domain.Security;
using Elysian.Infrastructure.Context;
using FluentValidation;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace Elysian.Application.Features.ClientGalleries.Commands
{
    // What the photographer does with lists and comments in the admin app. Each finds its gallery inside the
    // current site, and the list or comment together with that gallery: another site's, or another gallery's,
    // is not found.

    /// <summary>
    /// The rules for a gallery's favorites settings, each with the message the photographer reads. The admin
    /// app checks the same rules with the same words before it saves.
    /// </summary>
    public static class ClientGalleryFavoriteRules
    {
        public const string MaxPerList = "The most photos in a list must be between 1 and 2,000, or no maximum.";
        public const string MaxLists = "Lists for each person must be between 1 and 10.";
        public const string Included = "The number of photos included must be between 1 and 2,000, or empty.";
        public const string ExtraPrice = "The price of an extra photo must be between $0.01 and $1,000, or empty.";

        /// <summary>The first thing wrong with what was sent, or null when it can be saved</summary>
        public static string? Check(ClientGalleryFavorites favorites)
        {
            if (favorites.MaxPerList is < 1 or > ClientGalleryFavorites.MaxPerListCeiling)
            {
                return MaxPerList;
            }
            if (favorites.Included is < 1 or > ClientGalleryFavorites.MaxPerListCeiling)
            {
                return Included;
            }
            if (favorites.ExtraPriceCents is < 1 or > ClientGalleryFavorites.MaxExtraPriceCents)
            {
                return ExtraPrice;
            }
            return favorites.MaxLists is < 1 or > ClientGalleryFavorites.MaxListsCeiling ? MaxLists : null;
        }
    }

    /// <summary>
    /// Lets a visitor change a list they had sent: it is no longer sent, and so no longer locked. Their
    /// message is kept. A list that was not sent is left as it is.
    /// </summary>
    [Authorize(Policy = PolicyNames.DeliveryWrite)]
    public record ReopenClientGalleryFavoriteListCommand(Guid GalleryId, Guid ListId) : IRequest<ClientGalleryAdminListModel>;

    public class ReopenClientGalleryFavoriteListCommandHandler(ElysianContext context, ClientGalleryProofing proofing)
        : IRequestHandler<ReopenClientGalleryFavoriteListCommand, ClientGalleryAdminListModel>
    {
        public Task<ClientGalleryAdminListModel> Handle(ReopenClientGalleryFavoriteListCommand request, CancellationToken cancellationToken) =>
            proofing.RetryAsync(async () =>
            {
                var gallery = await context.RequireGalleryAsync(request.GalleryId, cancellationToken);
                var list = await context.RequireListAsync(gallery.GalleryId, request.ListId, cancellationToken);
                if (list.SubmittedAt != null)
                {
                    list.SubmittedAt = null;
                    await context.SaveChangesAsync(cancellationToken);
                }
                return (await context.ToListModelsAsync(gallery, [list], cancellationToken))[0];
            });
    }

    /// <summary>
    /// Deletes a visitor's list, sent or not, and the favorites and notes in it
    /// </summary>
    [Authorize(Policy = PolicyNames.DeliveryDelete)]
    public record DeleteClientGalleryFavoriteListCommand(Guid GalleryId, Guid ListId) : IRequest<bool>;

    public class DeleteClientGalleryFavoriteListCommandHandler(ElysianContext context, ClientGalleryProofing proofing)
        : IRequestHandler<DeleteClientGalleryFavoriteListCommand, bool>
    {
        public Task<bool> Handle(DeleteClientGalleryFavoriteListCommand request, CancellationToken cancellationToken) =>
            proofing.RetryAsync(async () =>
            {
                var gallery = await context.RequireGalleryAsync(request.GalleryId, cancellationToken);
                var list = await context.RequireListAsync(gallery.GalleryId, request.ListId, cancellationToken);
                await context.RemoveListAsync(list, cancellationToken);
                return true;
            });
    }

    /// <summary>
    /// The photographer answers a visitor's thread. Only a reply: a comment the photographer started would
    /// have nobody to read it, since a thread is one visitor's. A reply does not mark the thread as done or
    /// open it again.
    /// </summary>
    /// <param name="CommentId">The first comment of the thread</param>
    [Authorize(Policy = PolicyNames.DeliveryWrite)]
    public record ReplyToClientGalleryCommentCommand(Guid GalleryId, Guid CommentId, string Text) : IRequest<ClientGalleryCommentThreadModel>
    {
        // Keeps what was written out of request logging
        public override string ToString() => $"{nameof(ReplyToClientGalleryCommentCommand)} {{ GalleryId = {GalleryId}, CommentId = {CommentId} }}";
    }

    public class ReplyToClientGalleryCommentCommandValidator : AbstractValidator<ReplyToClientGalleryCommentCommand>
    {
        public const string Text = "Write a reply of up to 1,000 characters.";

        public ReplyToClientGalleryCommentCommandValidator()
        {
            RuleFor(v => v.Text).Must(text => text?.Trim() is { Length: >= 1 and <= ClientGalleryComment.MaxTextLength }).WithMessage(Text);
        }
    }

    public class ReplyToClientGalleryCommentCommandHandler(ElysianContext context)
        : IRequestHandler<ReplyToClientGalleryCommentCommand, ClientGalleryCommentThreadModel>
    {
        public async Task<ClientGalleryCommentThreadModel> Handle(ReplyToClientGalleryCommentCommand request, CancellationToken cancellationToken)
        {
            var gallery = await context.RequireGalleryAsync(request.GalleryId, cancellationToken);
            var first = await context.RequireThreadAsync(gallery.GalleryId, request.CommentId, cancellationToken);

            context.ClientGalleryComments.Add(new ClientGalleryComment
            {
                CommentId = Guid.NewGuid(),
                GalleryId = gallery.GalleryId,
                MediaId = first.MediaId,
                ThreadVisitorId = first.ThreadVisitorId,
                ParentId = first.CommentId,
                ByOwner = true,
                Text = request.Text.Trim(),
            });
            await context.SaveChangesAsync(cancellationToken);

            return await context.ToThreadModelAsync(first, cancellationToken);
        }
    }

    /// <summary>
    /// Marks a thread as done, or opens it again
    /// </summary>
    /// <param name="CommentId">The first comment of the thread</param>
    [Authorize(Policy = PolicyNames.DeliveryWrite)]
    public record ResolveClientGalleryCommentCommand(Guid GalleryId, Guid CommentId, bool Resolved) : IRequest<ClientGalleryCommentThreadModel>;

    public class ResolveClientGalleryCommentCommandHandler(ElysianContext context, TimeProvider timeProvider)
        : IRequestHandler<ResolveClientGalleryCommentCommand, ClientGalleryCommentThreadModel>
    {
        public async Task<ClientGalleryCommentThreadModel> Handle(ResolveClientGalleryCommentCommand request, CancellationToken cancellationToken)
        {
            var gallery = await context.RequireGalleryAsync(request.GalleryId, cancellationToken);
            var first = await context.RequireThreadAsync(gallery.GalleryId, request.CommentId, cancellationToken);

            if (request.Resolved != (first.ResolvedAt != null))
            {
                first.ResolvedAt = request.Resolved ? timeProvider.GetUtcNow() : null;
                await context.SaveChangesAsync(cancellationToken);
            }
            return await context.ToThreadModelAsync(first, cancellationToken);
        }
    }

    /// <summary>
    /// Deletes a comment, the visitor's or the photographer's own reply. Deleting the first comment of a
    /// thread deletes the thread.
    /// </summary>
    [Authorize(Policy = PolicyNames.DeliveryDelete)]
    public record DeleteClientGalleryCommentCommand(Guid GalleryId, Guid CommentId) : IRequest<bool>;

    public class DeleteClientGalleryCommentCommandHandler(ElysianContext context) : IRequestHandler<DeleteClientGalleryCommentCommand, bool>
    {
        public async Task<bool> Handle(DeleteClientGalleryCommentCommand request, CancellationToken cancellationToken)
        {
            var gallery = await context.RequireGalleryAsync(request.GalleryId, cancellationToken);
            var galleryId = gallery.GalleryId;
            var comment = await context.ClientGalleryComments.FirstOrDefaultAsync(c => c.CommentId == request.CommentId && c.GalleryId == galleryId, cancellationToken)
                ?? throw new Exceptions.NotFoundException(ClientGalleryProofingAdmin.NoComment);

            comment.IsDeleted = true;
            if (comment.ParentId == null)
            {
                var replies = await context.ClientGalleryComments.Where(c => c.ParentId == comment.CommentId && c.GalleryId == galleryId).ToListAsync(cancellationToken);
                replies.ForEach(reply => reply.IsDeleted = true);
            }
            await context.SaveChangesAsync(cancellationToken);
            return true;
        }
    }
}
