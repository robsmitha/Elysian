using Elysian.Application.Exceptions;
using Elysian.Application.Features.ClientGalleries.Models;
using Elysian.Application.Features.ClientGalleries.Queries;
using Elysian.Domain.Constants;
using Elysian.Domain.Data;
using Elysian.Infrastructure.Context;
using FluentValidation;
using FluentValidation.Results;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace Elysian.Application.Features.ClientGalleries.Commands
{
    // The public requests behind favorites and comments. Like every other public gallery request, each finds
    // its gallery by slug inside the tenant the edge resolved and takes no gallery id; each asks
    // ClientGalleryAccess; and its validator checks shape and length only, never the database.
    //
    // A list, a favorite and a comment are found together with the gallery and the visitor they belong to,
    // so one visitor can never read or change another's, whatever id they send.
    //
    // None of them prints itself: a list's name, a note, a message, a comment and the visitor's token stay
    // out of request logging. None of them issues a token.

    /// <summary>
    /// The wording and the shape rules the favorites and comments requests share
    /// </summary>
    internal static class ClientGalleryProofingRules
    {
        public const string ListName = "Give the list a name of up to 60 characters.";
        public const string Note = "A note can be up to 500 characters.";
        public const string Message = "Your message can be up to 1,000 characters.";
        public const string CommentText = "Write a comment of up to 1,000 characters.";
        public const string NoIds = "Choose at least one photo.";
        public const string Both = "A photo can't be added and removed at the same time.";
        public const string TooMany = "That is too many photos at once. Please try again with fewer.";
        public const string NoSuchList = "That is not a list.";
        public const string NoSuchPhoto = "That is not a photo.";
        public const string NoSuchComment = "That is not a comment.";

        /// <summary>
        /// The most ids any host accepts in one change, whatever its setting; the handler holds a request
        /// to the setting itself
        /// </summary>
        public const int MostIds = 1000;

        public static void Name<T>(IRuleBuilder<T, string?> rule) => rule
            .Must(name => name?.Trim() is { Length: >= 1 and <= ClientGalleryFavoriteList.MaxNameLength }).WithMessage(ListName);

        public static void Text<T>(IRuleBuilder<T, string?> rule) => rule
            .Must(text => text?.Trim() is { Length: >= 1 and <= ClientGalleryComment.MaxTextLength }).WithMessage(CommentText);

        public static void Id<T>(IRuleBuilder<T, Guid> rule, string message) => rule.NotEmpty().WithMessage(message);

        /// <summary>What was typed, trimmed, or null when nothing was</summary>
        public static string? Typed(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    }

    /// <summary>
    /// A visitor adds photos to one of their lists and takes photos out of it, in one call: the one call a
    /// heart makes. With no list named it is their first list, which is made on the first photo.
    ///
    /// Sent twice it gives the same list: adding a photo that is there, or removing one that is not, changes
    /// nothing. It is all or nothing: when what is added does not fit under the list's maximum (removes
    /// counted first), nothing is changed. An id that is not a photo this visitor is listed is not added and
    /// comes back as skipped, whatever it is, so the answer tells nobody what exists.
    /// </summary>
    /// <param name="ListId">One of the visitor's lists, or null for their first</param>
    public record ChangeClientGalleryFavoritesCommand(string Slug, Guid? ListId = null, IReadOnlyList<Guid>? Add = null, IReadOnlyList<Guid>? Remove = null,
        string? Token = null) : IRequest<ClientGalleryFavoriteChangeResult>
    {
        public override string ToString() => nameof(ChangeClientGalleryFavoritesCommand);
    }

    public class ChangeClientGalleryFavoritesCommandValidator : AbstractValidator<ChangeClientGalleryFavoritesCommand>
    {
        public ChangeClientGalleryFavoritesCommandValidator()
        {
            ClientGalleryPublic.Slug(RuleFor(v => v.Slug));
            ClientGalleryPublic.Token(RuleFor(v => v.Token));
            RuleFor(v => v.ListId).Must(id => id != Guid.Empty).WithMessage(ClientGalleryProofingRules.NoSuchList);
            RuleFor(v => v)
                .Must(v => Count(v) > 0).WithMessage(ClientGalleryProofingRules.NoIds)
                .Must(v => Count(v) <= ClientGalleryProofingRules.MostIds).WithMessage(ClientGalleryProofingRules.TooMany)
                .Must(v => (v.Add ?? []).Concat(v.Remove ?? []).All(id => id != Guid.Empty)).WithMessage(ClientGalleryProofingRules.NoSuchPhoto)
                .Must(v => Count(v) > ClientGalleryProofingRules.MostIds || !(v.Add ?? []).Intersect(v.Remove ?? []).Any()).WithMessage(ClientGalleryProofingRules.Both)
                .OverridePropertyName("Photos");
        }

        private static int Count(ChangeClientGalleryFavoritesCommand request) => (request.Add?.Count ?? 0) + (request.Remove?.Count ?? 0);
    }

    public class ChangeClientGalleryFavoritesCommandHandler(ElysianContext context, ClientGalleryProofing proofing)
        : IRequestHandler<ChangeClientGalleryFavoritesCommand, ClientGalleryFavoriteChangeResult>
    {
        public Task<ClientGalleryFavoriteChangeResult> Handle(ChangeClientGalleryFavoritesCommand request, CancellationToken cancellationToken)
        {
            var add = (request.Add ?? []).Distinct().ToList();
            var remove = (request.Remove ?? []).Distinct().ToList();
            if (add.Count + remove.Count > Math.Max(1, proofing.Settings.MaxFavoriteBatch))
            {
                throw new CustomValidationException([new ValidationFailure("Photos", ClientGalleryProofingRules.TooMany)]);
            }

            return proofing.RetryAsync(() => ChangeAsync(request, add, remove, cancellationToken));
        }

        private async Task<ClientGalleryFavoriteChangeResult> ChangeAsync(ChangeClientGalleryFavoritesCommand request, List<Guid> add, List<Guid> remove,
            CancellationToken cancellationToken)
        {
            var action = add.Count > 0 ? ClientGalleryProofingActions.Add : ClientGalleryProofingActions.Remove;
            var visit = await proofing.OpenAsync(request.Slug, request.Token, action, cancellationToken);
            if (!visit.Gate.Allowed)
            {
                return new ClientGalleryFavoriteChangeResult(null, Reason: visit.Gate.Reason, Requires: visit.Requires);
            }
            var gallery = visit.Gallery;
            var galleryId = gallery.GalleryId;

            // The list named, which must be this visitor's; or their first list, made now if a photo is added
            var made = false;
            var list = request.ListId is Guid listId
                ? await proofing.RequireListAsync(visit, listId, cancellationToken)
                : await proofing.Lists(visit).FirstOrDefaultAsync(l => l.IsDefault, cancellationToken);
            if (list == null)
            {
                if (add.Count == 0)
                {
                    // Nothing to take anything out of
                    return new ClientGalleryFavoriteChangeResult(null, []);
                }

                var have = await proofing.Lists(visit).CountAsync(cancellationToken);
                var mayMake = proofing.May(visit, ClientGalleryProofingActions.ListCreate, lists: have);
                if (!mayMake.Allowed)
                {
                    return new ClientGalleryFavoriteChangeResult(null, Reason: mayMake.Reason);
                }

                list = new ClientGalleryFavoriteList
                {
                    ListId = Guid.NewGuid(),
                    GalleryId = galleryId,
                    VisitorId = visit.VisitorId,
                    Name = ClientGalleryFavoriteList.DefaultName,
                    IsDefault = true,
                };
                // Handed to the context only when it is saved: a refusal below leaves nothing behind
                made = true;
            }

            var mayChange = proofing.May(visit, action, list);
            if (!mayChange.Allowed)
            {
                return new ClientGalleryFavoriteChangeResult(null, Reason: mayChange.Reason);
            }

            // Which of the ids to add are photos this visitor is listed; the list's rows for every id named
            // that this request is listed; and how many other photos it holds. Never the list's photos
            // themselves. A favorite of a photo this request is not listed can't be taken out either: to a
            // guest on a contact's row it is not there at all.
            var theList = list.ListId;
            var named = add.Concat(remove).ToList();
            var listed = add.Count == 0
                ? []
                : await proofing.Listed(visit).Where(m => add.Contains(m.MediaId)).Select(m => m.MediaId).ToListAsync(cancellationToken);
            var rows = made
                ? []
                : await proofing.ListedFavorites(visit).Where(f => f.ListId == theList && named.Contains(f.MediaId)).ToListAsync(cancellationToken);
            var others = made
                ? 0
                : await proofing.ListedFavorites(visit).CountAsync(f => f.ListId == theList && !named.Contains(f.MediaId), cancellationToken);

            var held = rows.Select(r => r.MediaId).ToHashSet();
            var isListed = listed.ToHashSet();
            var adding = add.Where(id => isListed.Contains(id) && !held.Contains(id)).ToList();
            var removing = rows.Where(r => remove.Contains(r.MediaId)).ToList();
            var after = others + listed.Count;
            var skipped = add.Where(id => !isListed.Contains(id)).ToList();
            if (made && adding.Count == 0)
            {
                // Nothing that could be added: no list is made out of nothing
                return new ClientGalleryFavoriteChangeResult(null, skipped);
            }

            // All or nothing: removes are already counted, and what is already there is not added again
            if (adding.Count > 0)
            {
                var fits = proofing.May(visit, ClientGalleryProofingActions.Add, list, photosAfter: after);
                if (!fits.Allowed)
                {
                    return new ClientGalleryFavoriteChangeResult(null, Reason: fits.Reason, Max: proofing.MaxPerList(gallery));
                }

                // A set with a limit of its own: what the list would hold of it, with what is being taken out already gone
                var addingSets = await context.ClientGalleryMedia.AsNoTracking().Where(m => adding.Contains(m.MediaId))
                    .Select(m => new { m.MediaId, m.SetId }).ToListAsync(cancellationToken);
                var setIds = addingSets.Select(m => m.SetId).Distinct().ToList();
                var limited = await context.ClientGallerySets.AsNoTracking().Where(s => setIds.Contains(s.SetId) && s.FavoriteLimit != null)
                    .Select(s => new { s.SetId, s.FavoriteLimit }).ToListAsync(cancellationToken);
                var leaving = removing.Select(r => r.MediaId).ToList();
                foreach (var set in limited)
                {
                    var holds = made
                        ? 0
                        : await (from favorite in proofing.ListedFavorites(visit)
                                 join media in context.ClientGalleryMedia on favorite.MediaId equals media.MediaId
                                 where favorite.ListId == theList && media.SetId == set.SetId && !leaving.Contains(favorite.MediaId)
                                 select favorite.MediaId).CountAsync(cancellationToken);
                    if (holds + addingSets.Count(m => m.SetId == set.SetId) > set.FavoriteLimit)
                    {
                        return new ClientGalleryFavoriteChangeResult(null, Reason: ClientGalleryProofingReasons.SetFull, Max: set.FavoriteLimit, Set: set.SetId);
                    }
                }
            }

            if (made)
            {
                context.ClientGalleryFavoriteLists.Add(list);
            }
            if (adding.Count > 0 || removing.Count > 0)
            {
                foreach (var mediaId in adding)
                {
                    context.ClientGalleryFavorites.Add(new ClientGalleryFavorite { GalleryId = galleryId, ListId = theList, MediaId = mediaId });
                }
                // A note goes with its favorite
                context.ClientGalleryFavorites.RemoveRange(removing);

                // The first photo a list ever gets: its version has never moved
                if (list.Version == 0 && adding.Count > 0)
                {
                    proofing.AddActivity(visit, ClientGalleryActivityKinds.Favorited, list.Name, name => new { list = name });
                }
                list.Version++;
            }
            if (adding.Count > 0 || removing.Count > 0)
            {
                await context.SaveChangesAsync(cancellationToken);
            }

            return new ClientGalleryFavoriteChangeResult(ClientGalleryProofing.ToModel(gallery, list, after), skipped);
        }
    }

    /// <summary>
    /// A visitor writes, changes or clears the note on one of their favorites. Null or empty clears it.
    /// The list's version does not move: its photos are the same.
    /// </summary>
    public record SetClientGalleryFavoriteNoteCommand(string Slug, Guid ListId, Guid MediaId, string? Note, string? Token = null)
        : IRequest<ClientGalleryFavoriteNoteResult>
    {
        public override string ToString() => nameof(SetClientGalleryFavoriteNoteCommand);
    }

    public class SetClientGalleryFavoriteNoteCommandValidator : AbstractValidator<SetClientGalleryFavoriteNoteCommand>
    {
        public SetClientGalleryFavoriteNoteCommandValidator()
        {
            ClientGalleryPublic.Slug(RuleFor(v => v.Slug));
            ClientGalleryPublic.Token(RuleFor(v => v.Token));
            ClientGalleryProofingRules.Id(RuleFor(v => v.ListId), ClientGalleryProofingRules.NoSuchList);
            ClientGalleryProofingRules.Id(RuleFor(v => v.MediaId), ClientGalleryProofingRules.NoSuchPhoto);
            RuleFor(v => v.Note).Must(note => (note?.Trim().Length ?? 0) <= ClientGalleryFavorite.MaxNoteLength).WithMessage(ClientGalleryProofingRules.Note);
        }
    }

    public class SetClientGalleryFavoriteNoteCommandHandler(ElysianContext context, ClientGalleryProofing proofing)
        : IRequestHandler<SetClientGalleryFavoriteNoteCommand, ClientGalleryFavoriteNoteResult>
    {
        public async Task<ClientGalleryFavoriteNoteResult> Handle(SetClientGalleryFavoriteNoteCommand request, CancellationToken cancellationToken)
        {
            var visit = await proofing.OpenAsync(request.Slug, request.Token, ClientGalleryProofingActions.Note, cancellationToken);
            if (!visit.Gate.Allowed)
            {
                return new ClientGalleryFavoriteNoteResult(false, Reason: visit.Gate.Reason, Requires: visit.Requires);
            }

            var list = await proofing.RequireListAsync(visit, request.ListId, cancellationToken);
            var may = proofing.May(visit, ClientGalleryProofingActions.Note, list);
            if (!may.Allowed)
            {
                return new ClientGalleryFavoriteNoteResult(false, Reason: may.Reason);
            }

            // A favorite whose photo the visitor is no longer listed is not there to write on
            var favorite = await proofing.ListedFavorites(visit)
                .FirstOrDefaultAsync(f => f.ListId == list.ListId && f.MediaId == request.MediaId, cancellationToken)
                ?? throw new NotFoundException(ClientGalleryProofing.NoPhoto);

            favorite.Note = ClientGalleryProofingRules.Typed(request.Note);
            await context.SaveChangesAsync(cancellationToken);
            return new ClientGalleryFavoriteNoteResult(true, favorite.Note);
        }
    }

    /// <summary>
    /// A visitor starts another list, such as "Album" beside "Prints". Their first list is the one a heart
    /// goes to when the page names none.
    /// </summary>
    public record CreateClientGalleryFavoriteListCommand(string Slug, string? Name, string? Token = null) : IRequest<ClientGalleryFavoriteListResult>
    {
        public override string ToString() => nameof(CreateClientGalleryFavoriteListCommand);
    }

    public class CreateClientGalleryFavoriteListCommandValidator : AbstractValidator<CreateClientGalleryFavoriteListCommand>
    {
        public CreateClientGalleryFavoriteListCommandValidator()
        {
            ClientGalleryPublic.Slug(RuleFor(v => v.Slug));
            ClientGalleryPublic.Token(RuleFor(v => v.Token));
            ClientGalleryProofingRules.Name(RuleFor(v => v.Name));
        }
    }

    public class CreateClientGalleryFavoriteListCommandHandler(ElysianContext context, ClientGalleryProofing proofing)
        : IRequestHandler<CreateClientGalleryFavoriteListCommand, ClientGalleryFavoriteListResult>
    {
        public Task<ClientGalleryFavoriteListResult> Handle(CreateClientGalleryFavoriteListCommand request, CancellationToken cancellationToken) =>
            proofing.RetryAsync(async () =>
            {
                var visit = await proofing.OpenAsync(request.Slug, request.Token, ClientGalleryProofingActions.ListCreate, cancellationToken);
                if (!visit.Gate.Allowed)
                {
                    return new ClientGalleryFavoriteListResult(null, visit.Gate.Reason, visit.Requires);
                }

                var have = await proofing.Lists(visit).CountAsync(cancellationToken);
                var may = proofing.May(visit, ClientGalleryProofingActions.ListCreate, lists: have);
                if (!may.Allowed)
                {
                    return new ClientGalleryFavoriteListResult(null, may.Reason);
                }

                var list = new ClientGalleryFavoriteList
                {
                    ListId = Guid.NewGuid(),
                    GalleryId = visit.GalleryId,
                    VisitorId = visit.VisitorId,
                    Name = request.Name!.Trim(),
                    // If two firsts are made at the same moment the database refuses one, which is then a second
                    IsDefault = have == 0,
                };
                context.ClientGalleryFavoriteLists.Add(list);
                await context.SaveChangesAsync(cancellationToken);
                return new ClientGalleryFavoriteListResult(ClientGalleryProofing.ToModel(visit.Gallery, list, 0));
            });
    }

    /// <summary>
    /// A visitor gives one of their lists a new name
    /// </summary>
    public record RenameClientGalleryFavoriteListCommand(string Slug, Guid ListId, string? Name, string? Token = null) : IRequest<ClientGalleryFavoriteListResult>
    {
        public override string ToString() => nameof(RenameClientGalleryFavoriteListCommand);
    }

    public class RenameClientGalleryFavoriteListCommandValidator : AbstractValidator<RenameClientGalleryFavoriteListCommand>
    {
        public RenameClientGalleryFavoriteListCommandValidator()
        {
            ClientGalleryPublic.Slug(RuleFor(v => v.Slug));
            ClientGalleryPublic.Token(RuleFor(v => v.Token));
            ClientGalleryProofingRules.Id(RuleFor(v => v.ListId), ClientGalleryProofingRules.NoSuchList);
            ClientGalleryProofingRules.Name(RuleFor(v => v.Name));
        }
    }

    public class RenameClientGalleryFavoriteListCommandHandler(ElysianContext context, ClientGalleryProofing proofing)
        : IRequestHandler<RenameClientGalleryFavoriteListCommand, ClientGalleryFavoriteListResult>
    {
        public Task<ClientGalleryFavoriteListResult> Handle(RenameClientGalleryFavoriteListCommand request, CancellationToken cancellationToken) =>
            proofing.RetryAsync(async () =>
            {
                var visit = await proofing.OpenAsync(request.Slug, request.Token, ClientGalleryProofingActions.ListChange, cancellationToken);
                if (!visit.Gate.Allowed)
                {
                    return new ClientGalleryFavoriteListResult(null, visit.Gate.Reason, visit.Requires);
                }

                var list = await proofing.RequireListAsync(visit, request.ListId, cancellationToken);
                var may = proofing.May(visit, ClientGalleryProofingActions.ListChange, list);
                if (!may.Allowed)
                {
                    return new ClientGalleryFavoriteListResult(null, may.Reason);
                }

                list.Name = request.Name!.Trim();
                await context.SaveChangesAsync(cancellationToken);
                return new ClientGalleryFavoriteListResult(
                    ClientGalleryProofing.ToModel(visit.Gallery, list, await proofing.CountAsync(visit, list.ListId, cancellationToken)));
            });
    }

    /// <summary>
    /// A visitor deletes one of their lists, and the favorites and notes in it with it. A list that has been
    /// sent and locked can't be deleted by its visitor.
    /// </summary>
    public record RemoveClientGalleryFavoriteListCommand(string Slug, Guid ListId, string? Token = null) : IRequest<ClientGalleryProofingDoneResult>
    {
        public override string ToString() => nameof(RemoveClientGalleryFavoriteListCommand);
    }

    public class RemoveClientGalleryFavoriteListCommandValidator : AbstractValidator<RemoveClientGalleryFavoriteListCommand>
    {
        public RemoveClientGalleryFavoriteListCommandValidator()
        {
            ClientGalleryPublic.Slug(RuleFor(v => v.Slug));
            ClientGalleryPublic.Token(RuleFor(v => v.Token));
            ClientGalleryProofingRules.Id(RuleFor(v => v.ListId), ClientGalleryProofingRules.NoSuchList);
        }
    }

    public class RemoveClientGalleryFavoriteListCommandHandler(ElysianContext context, ClientGalleryProofing proofing)
        : IRequestHandler<RemoveClientGalleryFavoriteListCommand, ClientGalleryProofingDoneResult>
    {
        public Task<ClientGalleryProofingDoneResult> Handle(RemoveClientGalleryFavoriteListCommand request, CancellationToken cancellationToken) =>
            proofing.RetryAsync(async () =>
            {
                var visit = await proofing.OpenAsync(request.Slug, request.Token, ClientGalleryProofingActions.ListChange, cancellationToken);
                if (!visit.Gate.Allowed)
                {
                    return new ClientGalleryProofingDoneResult(false, visit.Gate.Reason, visit.Requires);
                }

                var list = await proofing.RequireListAsync(visit, request.ListId, cancellationToken);
                var may = proofing.May(visit, ClientGalleryProofingActions.ListChange, list);
                if (!may.Allowed)
                {
                    return new ClientGalleryProofingDoneResult(false, may.Reason);
                }

                await context.RemoveListAsync(list, cancellationToken);
                return new ClientGalleryProofingDoneResult(true);
            });
    }

    /// <summary>
    /// A visitor sends one of their lists to the photographer, with a message if they like. In a gallery
    /// where a sent list is locked, the list can no longer be changed by them, and sending it again changes
    /// nothing: the first message is kept and the photographer is told once. Where it is not locked, sending
    /// again moves the time, replaces the message and tells the photographer again.
    /// </summary>
    public record SubmitClientGalleryFavoriteListCommand(string Slug, Guid ListId, string? Message = null, string? Token = null)
        : IRequest<ClientGalleryFavoriteListResult>
    {
        public override string ToString() => nameof(SubmitClientGalleryFavoriteListCommand);
    }

    public class SubmitClientGalleryFavoriteListCommandValidator : AbstractValidator<SubmitClientGalleryFavoriteListCommand>
    {
        public SubmitClientGalleryFavoriteListCommandValidator()
        {
            ClientGalleryPublic.Slug(RuleFor(v => v.Slug));
            ClientGalleryPublic.Token(RuleFor(v => v.Token));
            ClientGalleryProofingRules.Id(RuleFor(v => v.ListId), ClientGalleryProofingRules.NoSuchList);
            RuleFor(v => v.Message).Must(message => (message?.Trim().Length ?? 0) <= ClientGalleryFavoriteList.MaxMessageLength)
                .WithMessage(ClientGalleryProofingRules.Message);
        }
    }

    public class SubmitClientGalleryFavoriteListCommandHandler(ElysianContext context, ClientGalleryProofing proofing)
        : IRequestHandler<SubmitClientGalleryFavoriteListCommand, ClientGalleryFavoriteListResult>
    {
        public Task<ClientGalleryFavoriteListResult> Handle(SubmitClientGalleryFavoriteListCommand request, CancellationToken cancellationToken) =>
            proofing.RetryAsync(async () =>
            {
                var visit = await proofing.OpenAsync(request.Slug, request.Token, ClientGalleryProofingActions.Submit, cancellationToken);
                if (!visit.Gate.Allowed)
                {
                    return new ClientGalleryFavoriteListResult(null, visit.Gate.Reason, visit.Requires);
                }
                var gallery = visit.Gallery;

                var list = await proofing.RequireListAsync(visit, request.ListId, cancellationToken);
                var photos = await proofing.CountAsync(visit, list.ListId, cancellationToken);
                var may = proofing.May(visit, ClientGalleryProofingActions.Submit, list, photosAfter: photos);
                if (!may.Allowed)
                {
                    return new ClientGalleryFavoriteListResult(null, may.Reason);
                }

                // Already sent and locked: the list as it is. No second line for the photographer.
                if (!ClientGalleryAccess.IsLocked(gallery, list))
                {
                    list.SubmittedAt = visit.Now;
                    list.SubmitMessage = ClientGalleryProofingRules.Typed(request.Message);
                    var listId = list.ListId;
                    proofing.AddActivity(visit, ClientGalleryActivityKinds.Submitted, list.Name, name => new { listId, list = name, photos });

                    // The save names the list as it was read. Sent by another request in between, it is
                    // refused and this starts again, finding the list sent.
                    await context.SaveChangesAsync(cancellationToken);
                }
                return new ClientGalleryFavoriteListResult(ClientGalleryProofing.ToModel(gallery, list, photos));
            });
    }

    /// <summary>
    /// A visitor writes to the photographer about a photo, or answers in a conversation they started. Only
    /// the two of them ever read it. A reply names the first comment of the visitor's own thread on that
    /// photo, never a reply; answering a thread that was marked as done opens it again.
    /// </summary>
    /// <param name="ParentId">The first comment of the visitor's thread on this photo, or null to start one</param>
    public record AddClientGalleryCommentCommand(string Slug, Guid MediaId, string? Text, Guid? ParentId = null, string? Token = null)
        : IRequest<ClientGalleryCommentResult>
    {
        public override string ToString() => nameof(AddClientGalleryCommentCommand);
    }

    public class AddClientGalleryCommentCommandValidator : AbstractValidator<AddClientGalleryCommentCommand>
    {
        public AddClientGalleryCommentCommandValidator()
        {
            ClientGalleryPublic.Slug(RuleFor(v => v.Slug));
            ClientGalleryPublic.Token(RuleFor(v => v.Token));
            ClientGalleryProofingRules.Id(RuleFor(v => v.MediaId), ClientGalleryProofingRules.NoSuchPhoto);
            ClientGalleryProofingRules.Text(RuleFor(v => v.Text));
            RuleFor(v => v.ParentId).Must(id => id != Guid.Empty).WithMessage(ClientGalleryProofingRules.NoSuchComment);
        }
    }

    public class AddClientGalleryCommentCommandHandler(ElysianContext context, ClientGalleryProofing proofing)
        : IRequestHandler<AddClientGalleryCommentCommand, ClientGalleryCommentResult>
    {
        public static readonly TimeSpan Window = TimeSpan.FromHours(1);

        public async Task<ClientGalleryCommentResult> Handle(AddClientGalleryCommentCommand request, CancellationToken cancellationToken)
        {
            var visit = await proofing.OpenAsync(request.Slug, request.Token, ClientGalleryProofingActions.Comment, cancellationToken);
            if (!visit.Gate.Allowed)
            {
                return new ClientGalleryCommentResult(null, visit.Gate.Reason, Requires: visit.Requires);
            }
            var (galleryId, visitorId, now) = (visit.GalleryId, visit.VisitorId, visit.Now);

            // Only a photo this visitor is listed can be written about
            var photo = await proofing.Listed(visit).Where(m => m.MediaId == request.MediaId)
                .Select(m => new { m.MediaId, m.OriginalFileName })
                .FirstOrDefaultAsync(cancellationToken)
                ?? throw new NotFoundException(ClientGalleryProofing.NoPhoto);

            // A reply goes under the first comment of this visitor's own thread on this photo, and nowhere else
            ClientGalleryComment? first = null;
            if (request.ParentId is Guid parentId)
            {
                first = await context.ClientGalleryComments.FirstOrDefaultAsync(c => c.CommentId == parentId && c.GalleryId == galleryId
                    && c.MediaId == photo.MediaId && c.ThreadVisitorId == visitorId && c.ParentId == null, cancellationToken)
                    ?? throw new NotFoundException(ClientGalleryProofing.NoComment);
            }

            var since = now - Window;
            var recent = await proofing.WrittenBy(visit).Where(c => c.CreatedAt > since).Select(c => c.CreatedAt).ToListAsync(cancellationToken);
            var ever = await proofing.WrittenBy(visit).CountAsync(cancellationToken);
            var may = proofing.May(visit, ClientGalleryProofingActions.Comment, commentsThisHour: recent.Count, commentsEver: ever);
            if (!may.Allowed)
            {
                // When the oldest of the hour's comments is an hour old there is room for one more
                var retryAt = recent.Count >= Math.Max(1, proofing.Settings.CommentsPerVisitorPerHour) ? recent.Min() + Window : now + Window;
                return new ClientGalleryCommentResult(null, may.Reason, retryAt);
            }

            var comment = new ClientGalleryComment
            {
                CommentId = Guid.NewGuid(),
                GalleryId = galleryId,
                MediaId = photo.MediaId,
                ThreadVisitorId = visitorId,
                ParentId = first?.CommentId,
                AuthorName = visit.Visitor!.Name,
                Email = visit.Visitor.Email,
                Text = request.Text!.Trim(),
            };
            context.ClientGalleryComments.Add(comment);
            if (first != null)
            {
                first.ResolvedAt = null;
            }

            // Which photo, never what was written
            var mediaId = photo.MediaId;
            proofing.AddActivity(visit, ClientGalleryActivityKinds.Commented, photo.OriginalFileName, file => new { mediaId, file });
            await context.SaveChangesAsync(cancellationToken);

            return new ClientGalleryCommentResult(proofing.ToModel(comment, visitorId, resolved: false, now));
        }
    }

    /// <summary>
    /// A visitor changes the words of a comment they wrote, for a few minutes after writing it
    /// </summary>
    public record EditClientGalleryCommentCommand(string Slug, Guid CommentId, string? Text, string? Token = null) : IRequest<ClientGalleryCommentResult>
    {
        public override string ToString() => nameof(EditClientGalleryCommentCommand);
    }

    public class EditClientGalleryCommentCommandValidator : AbstractValidator<EditClientGalleryCommentCommand>
    {
        public EditClientGalleryCommentCommandValidator()
        {
            ClientGalleryPublic.Slug(RuleFor(v => v.Slug));
            ClientGalleryPublic.Token(RuleFor(v => v.Token));
            ClientGalleryProofingRules.Id(RuleFor(v => v.CommentId), ClientGalleryProofingRules.NoSuchComment);
            ClientGalleryProofingRules.Text(RuleFor(v => v.Text));
        }
    }

    public class EditClientGalleryCommentCommandHandler(ElysianContext context, ClientGalleryProofing proofing)
        : IRequestHandler<EditClientGalleryCommentCommand, ClientGalleryCommentResult>
    {
        public async Task<ClientGalleryCommentResult> Handle(EditClientGalleryCommentCommand request, CancellationToken cancellationToken)
        {
            var visit = await proofing.OpenAsync(request.Slug, request.Token, ClientGalleryProofingActions.CommentChange, cancellationToken);
            if (!visit.Gate.Allowed)
            {
                return new ClientGalleryCommentResult(null, visit.Gate.Reason, Requires: visit.Requires);
            }

            var comment = await context.RequireOwnCommentAsync(visit, request.CommentId, cancellationToken);
            if (!proofing.CanEdit(comment, visit.VisitorId, visit.Now))
            {
                return new ClientGalleryCommentResult(null, ClientGalleryProofingReasons.Late);
            }

            comment.Text = request.Text!.Trim();
            comment.EditedAt = visit.Now;
            await context.SaveChangesAsync(cancellationToken);

            var firstId = comment.ParentId ?? comment.CommentId;
            var resolved = comment.ParentId == null
                ? comment.ResolvedAt != null
                : await context.ClientGalleryComments.AnyAsync(c => c.CommentId == firstId && c.GalleryId == visit.GalleryId && c.ResolvedAt != null, cancellationToken);
            return new ClientGalleryCommentResult(proofing.ToModel(comment, visit.VisitorId, resolved, visit.Now));
        }
    }

    /// <summary>
    /// A visitor deletes a comment they wrote, for a few minutes after writing it, and only while nobody
    /// has answered it
    /// </summary>
    public record RemoveClientGalleryCommentCommand(string Slug, Guid CommentId, string? Token = null) : IRequest<ClientGalleryProofingDoneResult>
    {
        public override string ToString() => nameof(RemoveClientGalleryCommentCommand);
    }

    public class RemoveClientGalleryCommentCommandValidator : AbstractValidator<RemoveClientGalleryCommentCommand>
    {
        public RemoveClientGalleryCommentCommandValidator()
        {
            ClientGalleryPublic.Slug(RuleFor(v => v.Slug));
            ClientGalleryPublic.Token(RuleFor(v => v.Token));
            ClientGalleryProofingRules.Id(RuleFor(v => v.CommentId), ClientGalleryProofingRules.NoSuchComment);
        }
    }

    public class RemoveClientGalleryCommentCommandHandler(ElysianContext context, ClientGalleryProofing proofing)
        : IRequestHandler<RemoveClientGalleryCommentCommand, ClientGalleryProofingDoneResult>
    {
        public async Task<ClientGalleryProofingDoneResult> Handle(RemoveClientGalleryCommentCommand request, CancellationToken cancellationToken)
        {
            var visit = await proofing.OpenAsync(request.Slug, request.Token, ClientGalleryProofingActions.CommentChange, cancellationToken);
            if (!visit.Gate.Allowed)
            {
                return new ClientGalleryProofingDoneResult(false, visit.Gate.Reason, visit.Requires);
            }

            var comment = await context.RequireOwnCommentAsync(visit, request.CommentId, cancellationToken);
            if (!proofing.CanEdit(comment, visit.VisitorId, visit.Now))
            {
                return new ClientGalleryProofingDoneResult(false, ClientGalleryProofingReasons.Late);
            }
            if (await context.ClientGalleryComments.AnyAsync(c => c.ParentId == comment.CommentId && c.GalleryId == visit.GalleryId, cancellationToken))
            {
                return new ClientGalleryProofingDoneResult(false, ClientGalleryProofingReasons.Replied);
            }

            comment.IsDeleted = true;
            await context.SaveChangesAsync(cancellationToken);
            return new ClientGalleryProofingDoneResult(true);
        }
    }

    internal static class ClientGalleryProofingRows
    {
        /// <summary>
        /// A comment this visitor wrote themselves, in this gallery, on a photo this request is listed.
        /// Another visitor's comment, the photographer's reply, a comment on a photo only a contact is listed
        /// (to a guest on that contact's row) and an id from anywhere else are all simply not found.
        /// </summary>
        /// <exception cref="NotFoundException">Not this visitor's own comment</exception>
        public static async Task<ClientGalleryComment> RequireOwnCommentAsync(this ElysianContext context, ClientGalleryProofingVisit visit, Guid commentId,
            CancellationToken cancellationToken)
        {
            var (galleryId, visitorId) = (visit.GalleryId, visit.VisitorId);
            var listed = context.ListedMedia(galleryId, visit.Audience);
            return await context.ClientGalleryComments.FirstOrDefaultAsync(c => c.CommentId == commentId && c.GalleryId == galleryId
                && c.ThreadVisitorId == visitorId && !c.ByOwner && listed.Any(m => m.MediaId == c.MediaId), cancellationToken)
                ?? throw new NotFoundException(ClientGalleryProofing.NoComment);
        }

        /// <summary>
        /// Deletes a list: its favorites are removed for good and the list is marked deleted, in one save
        /// </summary>
        public static async Task RemoveListAsync(this ElysianContext context, ClientGalleryFavoriteList list, CancellationToken cancellationToken)
        {
            var favorites = await context.ClientGalleryFavorites.Where(f => f.ListId == list.ListId && f.GalleryId == list.GalleryId).ToListAsync(cancellationToken);
            context.ClientGalleryFavorites.RemoveRange(favorites);
            list.IsDeleted = true;
            await context.SaveChangesAsync(cancellationToken);
        }
    }
}
