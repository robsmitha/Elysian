using Elysian.Application.Exceptions;
using Elysian.Application.Features.ClientGalleries.Models;
using Elysian.Application.Features.ClientGalleries.Queries;
using Elysian.Application.Features.Photos;
using Elysian.Application.Interfaces;
using Elysian.Application.Features.Studio;
using Elysian.Domain.Constants;
using Elysian.Domain.Data;
using Elysian.Domain.Platforms;
using Elysian.Domain.Security;
using Elysian.Infrastructure.Context;
using Elysian.Infrastructure.Settings;
using Finbuckle.MultiTenant.Abstractions;
using FluentValidation;
using FluentValidation.Results;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Elysian.Application.Features.ClientGalleries.Commands
{
    public static class ClientGalleryBulkActions
    {
        public const string Star = "star";
        public const string Folder = "folder";
        public const string Expiry = "expiry";
        public const string Archive = "archive";
        public const string Delete = "delete";

        /// <summary>What <see cref="BulkClientGalleriesCommand"/> does; "delete" is <see cref="DeleteClientGalleriesCommand"/>, which needs the delete policy</summary>
        public static readonly IReadOnlyList<string> Writes = [Star, Folder, Expiry, Archive];

        public const string Unknown = "Choose star, folder, expiry, archive or delete.";
        public const string NoGalleries = "Choose at least one gallery.";
        public const string StarredRequired = "Say whether to star the galleries or take their stars off.";

        public static string TooMany(int max) => $"Choose up to {max} galleries at a time.";

        /// <summary>
        /// Every id is one of the current site's galleries, or nothing is done: another site's id, or one that
        /// was deleted, refuses the whole request before anything changes
        /// </summary>
        /// <exception cref="CustomValidationException">More than the host allows</exception>
        /// <exception cref="NotFoundException">Any id the site does not have</exception>
        public static async Task<List<ClientGallery>> RequireAllAsync(this ElysianContext context, IReadOnlyCollection<Guid> ids, int max,
            CancellationToken cancellationToken)
        {
            var distinct = ids.Distinct().ToList();
            if (distinct.Count > max)
            {
                throw new CustomValidationException([new ValidationFailure("GalleryIds", TooMany(max))]);
            }
            var galleries = await context.ClientGalleries.Where(g => distinct.Contains(g.GalleryId)).ToListAsync(cancellationToken);
            if (galleries.Count != distinct.Count)
            {
                throw new NotFoundException(ClientGalleryLookups.NoGallery);
            }
            // In the order they were named, so a bulk that stops part way has done the first ones
            return [.. distinct.Select(id => galleries.Single(g => g.GalleryId == id))];
        }

        internal static void Ids<T>(IRuleBuilder<T, List<Guid>> rule) => rule
            .Must(ids => ids is { Count: > 0 } && ids.All(id => id != Guid.Empty)).WithMessage(NoGalleries);
    }

    /// <summary>
    /// One change to several galleries at once. Every id is checked first: one the site does not have refuses
    /// the whole request and nothing changes.
    ///
    /// "star", "folder" and "expiry" are one save. "archive" goes gallery by gallery, each exactly as one press
    /// of Archive; one that fails part way leaves the earlier ones done, and the answer says how many.
    /// "delete" is <see cref="DeleteClientGalleriesCommand"/>, which needs the delete policy.
    /// </summary>
    /// <param name="Action">"star", "folder", "expiry" or "archive"</param>
    /// <param name="Starred">For "star"</param>
    /// <param name="FolderId">For "folder": a folder of the site, or null for none</param>
    /// <param name="ExpiresAt">For "expiry": when the galleries close, or null for never</param>
    [Authorize(Policy = PolicyNames.DeliveryWrite)]
    public record BulkClientGalleriesCommand(List<Guid> GalleryIds, string Action, bool? Starred = null, Guid? FolderId = null, DateTimeOffset? ExpiresAt = null)
        : IRequest<ClientGalleryBulkResultModel>;

    public class BulkClientGalleriesCommandValidator : AbstractValidator<BulkClientGalleriesCommand>
    {
        public BulkClientGalleriesCommandValidator()
        {
            ClientGalleryBulkActions.Ids(RuleFor(v => v.GalleryIds));
            RuleFor(v => v.Action)
                .Must(action => ClientGalleryBulkActions.Writes.Contains(action?.Trim().ToLowerInvariant()))
                .WithMessage(ClientGalleryBulkActions.Unknown);
            RuleFor(v => v.Starred)
                .NotNull().When(v => v.Action?.Trim().ToLowerInvariant() == ClientGalleryBulkActions.Star)
                .WithMessage(ClientGalleryBulkActions.StarredRequired);
        }
    }

    public class BulkClientGalleriesCommandHandler(ElysianContext context, IOptions<ClientGallerySettings> settings, TimeProvider timeProvider,
        ClientGalleryHeads heads, ILogger<BulkClientGalleriesCommandHandler> logger, StorageQuota? quota = null, ClientGalleryMarks? marks = null)
        : IRequestHandler<BulkClientGalleriesCommand, ClientGalleryBulkResultModel>
    {
        public async Task<ClientGalleryBulkResultModel> Handle(BulkClientGalleriesCommand request, CancellationToken cancellationToken)
        {
            var galleries = await context.RequireAllAsync(request.GalleryIds, settings.Value.MaxBulkGalleries, cancellationToken);

            switch (request.Action.Trim().ToLowerInvariant())
            {
                case ClientGalleryBulkActions.Star:
                {
                    // Nothing a visitor sees: no version moves and nothing is published, as for one star
                    var changed = galleries.Where(g => g.IsStarred != request.Starred!.Value).ToList();
                    changed.ForEach(g => g.IsStarred = request.Starred!.Value);
                    await context.SaveChangesAsync(cancellationToken);
                    return new ClientGalleryBulkResultModel(changed.Count);
                }

                case ClientGalleryBulkActions.Folder:
                {
                    if (request.FolderId is Guid folderId)
                    {
                        await context.RequireFolderAsync(folderId, cancellationToken);
                    }
                    var changed = galleries.Where(g => g.FolderId != request.FolderId).ToList();
                    var touched = changed.Select(g => g.FolderId).Append(request.FolderId).ToList();
                    changed.ForEach(g => g.FolderId = request.FolderId);
                    await context.SaveChangesAsync(cancellationToken);

                    // The pages of the folders they left and the one they joined
                    if (changed.Count > 0)
                    {
                        await heads.QueueFoldersAsync(touched, cancellationToken);
                    }
                    return new ClientGalleryBulkResultModel(changed.Count);
                }

                case ClientGalleryBulkActions.Expiry:
                {
                    // As a save of each gallery's details that changes only its date: the head moves on and is
                    // published again, and the reminder follows the new date
                    var changed = galleries.Where(g => g.ExpiresAt != request.ExpiresAt).ToList();
                    var paused = marks == null ? [] : changed.Where(g => ClientGalleryMarks.IsPaused(g, marks.Now)).Select(g => g.GalleryId).ToHashSet();
                    foreach (var gallery in changed)
                    {
                        gallery.ExpiresAt = request.ExpiresAt;
                        gallery.HeadVersion++;
                    }
                    await context.SaveChangesAsync(cancellationToken);
                    foreach (var gallery in changed.Where(g => g.Status != ClientGalleryStatus.Draft))
                    {
                        await heads.SyncAsync(gallery, cancellationToken);
                    }
                    // Reopened: a watermark that changed while they were closed is drawn now
                    foreach (var gallery in changed.Where(g => paused.Contains(g.GalleryId) && !ClientGalleryMarks.IsPaused(g, marks!.Now)))
                    {
                        await marks!.QueueIfBehindAsync(gallery, cancellationToken);
                    }
                    return new ClientGalleryBulkResultModel(changed.Count);
                }

                default:
                {
                    var status = new SetClientGalleryStatusCommandHandler(context, timeProvider, heads, quota, marks);
                    return new ClientGalleryBulkResultModel(await ClientGalleryBulk.OneByOneAsync(galleries, logger, "archive",
                        gallery => status.ApplyAsync(gallery, ClientGalleryStatus.Archived, cancellationToken)));
                }
            }
        }
    }

    /// <summary>
    /// Deletes several galleries, each exactly as one press of Delete: its address stops answering, its rows
    /// go at once and its files in the background. Every id is checked first. One that fails part way leaves
    /// the earlier ones deleted, and the answer says how many; one deleted meanwhile is passed over.
    /// </summary>
    [Authorize(Policy = PolicyNames.DeliveryDelete)]
    public record DeleteClientGalleriesCommand(List<Guid> GalleryIds) : IRequest<ClientGalleryBulkResultModel>;

    public class DeleteClientGalleriesCommandValidator : AbstractValidator<DeleteClientGalleriesCommand>
    {
        public DeleteClientGalleriesCommandValidator() => ClientGalleryBulkActions.Ids(RuleFor(v => v.GalleryIds));
    }

    public class DeleteClientGalleriesCommandHandler(ElysianContext context, IOptions<ClientGallerySettings> settings, IClientGalleryQueue queue,
        IMultiTenantContextAccessor<ElysianTenantInfo> multiTenantContextAccessor, ClientGalleryHeads heads, ILogger<DeleteClientGalleriesCommandHandler> logger)
        : IRequestHandler<DeleteClientGalleriesCommand, ClientGalleryBulkResultModel>
    {
        public async Task<ClientGalleryBulkResultModel> Handle(DeleteClientGalleriesCommand request, CancellationToken cancellationToken)
        {
            var galleries = await context.RequireAllAsync(request.GalleryIds, settings.Value.MaxBulkGalleries, cancellationToken);
            var delete = new DeleteClientGalleryCommandHandler(context, queue, multiTenantContextAccessor, heads);

            return new ClientGalleryBulkResultModel(await ClientGalleryBulk.OneByOneAsync(galleries, logger, "delete", async gallery =>
            {
                try
                {
                    // Looked up again, so one deleted since the check (by another bulk delete, say) is passed over
                    return await delete.Handle(new DeleteClientGalleryCommand(gallery.GalleryId), cancellationToken);
                }
                catch (NotFoundException)
                {
                    return false;
                }
            }));
        }
    }

    internal static class ClientGalleryBulk
    {
        /// <summary>
        /// Runs one gallery after another. A failure on the first is the request's failure; a later one stops
        /// there, and the answer is how many were done, so pressing again does the rest.
        /// </summary>
        public static async Task<int> OneByOneAsync(IEnumerable<ClientGallery> galleries, ILogger logger, string what, Func<ClientGallery, Task<bool>> each)
        {
            var done = 0;
            foreach (var gallery in galleries)
            {
                try
                {
                    if (await each(gallery))
                    {
                        done++;
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException && done > 0)
                {
                    logger.LogError(ex, "A bulk {What} stopped at gallery {GalleryId} after {Done}", what, gallery.GalleryId, done);
                    break;
                }
            }
            return done;
        }
    }

    // ---- Bulk create

    /// <summary>One line of a bulk create</summary>
    /// <param name="ContactName">With <paramref name="ContactEmail"/>, the gallery's client; both or neither</param>
    public sealed record ClientGalleryBulkLine(string Title, DateOnly? EventDate = null, string? ContactName = null, string? ContactEmail = null);

    /// <summary>
    /// Several galleries at once, each made exactly as one "New gallery" makes it with <paramref name="Preset"/>:
    /// a draft with its own link, code and PIN, with its client when one is given, in the folder when one is
    /// given. Every line is checked first, and any problem names its line (galleries[3].contactEmail) with
    /// nothing made. One save. No invitation is sent.
    /// </summary>
    /// <param name="Preset">As <see cref="CreateClientGalleryCommand.Preset"/></param>
    [Authorize(Policy = PolicyNames.DeliveryWrite)]
    public record BulkCreateClientGalleriesCommand(List<ClientGalleryBulkLine> Galleries, string? Preset = null, Guid? FolderId = null)
        : IRequest<ClientGalleryBulkCreatedModel>
    {
        // Keeps the clients' names and addresses out of request logging
        public override string ToString() => $"{nameof(BulkCreateClientGalleriesCommand)} {{ Galleries = {Galleries?.Count ?? 0} }}";
    }

    public class BulkCreateClientGalleriesCommandValidator : AbstractValidator<BulkCreateClientGalleriesCommand>
    {
        public const string NoLines = "Add at least one gallery.";
        public const string TitleRequired = "Give the gallery a title.";
        public const string TitleTooLong = "The title can be up to 160 characters.";
        public const string NameWithoutEmail = "Give the client's email address as well as their name, or neither.";
        public const string EmailWithoutName = "Give the client's name as well as their email address, or neither.";
        public const string NameTooLong = "The contact's name can be up to 160 characters.";

        public BulkCreateClientGalleriesCommandValidator()
        {
            RuleFor(v => v.Galleries).Must(lines => lines is { Count: > 0 }).WithMessage(NoLines);

            // Named as the admin app names them, so it can put each problem beside its line
            RuleFor(v => v.Galleries).Custom((lines, context) =>
            {
                for (var i = 0; lines != null && i < lines.Count; i++)
                {
                    foreach (var (field, message) in Check(lines[i]))
                    {
                        context.AddFailure($"galleries[{i}].{field}", message);
                    }
                }
            });
        }

        /// <summary>What is wrong with one line, field by field; the admin app has the same rules and words</summary>
        public static IEnumerable<(string Field, string Message)> Check(ClientGalleryBulkLine? line)
        {
            if (line == null || string.IsNullOrWhiteSpace(line.Title))
            {
                yield return ("title", TitleRequired);
                yield break;
            }
            if (line.Title.Length > 160)
            {
                yield return ("title", TitleTooLong);
            }

            var hasName = !string.IsNullOrWhiteSpace(line.ContactName);
            var hasEmail = !string.IsNullOrWhiteSpace(line.ContactEmail);
            if (hasName && !hasEmail)
            {
                yield return ("contactEmail", NameWithoutEmail);
            }
            else if (hasEmail && !hasName)
            {
                yield return ("contactName", EmailWithoutName);
            }
            if (hasName && line.ContactName!.Trim().Length > 160)
            {
                yield return ("contactName", NameTooLong);
            }
            if (hasEmail && !ClientGalleryEmailAddresses.IsValid(ClientGalleryEmailAddresses.Normalize(line.ContactEmail)))
            {
                yield return ("contactEmail", ClientGalleryEmailAddresses.Invalid);
            }
        }
    }

    public class BulkCreateClientGalleriesCommandHandler(ElysianContext context, IOptions<ClientGallerySettings> settings, TimeProvider timeProvider,
        ClientGalleryHeads heads, StorageQuota? quota = null, ClientGalleryMarks? marks = null,
        ILogger<BulkCreateClientGalleriesCommandHandler>? logger = null) : IRequestHandler<BulkCreateClientGalleriesCommand, ClientGalleryBulkCreatedModel>
    {
        public static string TooMany(int max) => $"Make up to {max} galleries at a time.";

        public async Task<ClientGalleryBulkCreatedModel> Handle(BulkCreateClientGalleriesCommand request, CancellationToken cancellationToken)
        {
            var max = settings.Value.MaxBulkCreate;
            if (request.Galleries.Count > max)
            {
                throw new CustomValidationException([new ValidationFailure("galleries", TooMany(max))]);
            }
            if (request.FolderId is Guid folderId)
            {
                await context.RequireFolderAsync(folderId, cancellationToken);
            }

            var create = new CreateClientGalleryCommandHandler(context, settings, timeProvider, heads, quota, marks);
            var start = await create.StartAsync(request.Preset, null, cancellationToken);

            var slugs = new HashSet<string>(StringComparer.Ordinal);
            var made = new List<ClientGallery>();
            foreach (var line in request.Galleries)
            {
                var gallery = create.Add(line.Title, line.EventDate, start, await create.NewSlugAsync(slugs, cancellationToken));
                gallery.FolderId = request.FolderId;
                if (!string.IsNullOrWhiteSpace(line.ContactEmail))
                {
                    context.ClientGalleryContacts.Add(new ClientGalleryContact
                    {
                        ContactId = Guid.NewGuid(),
                        GalleryId = gallery.GalleryId,
                        Name = line.ContactName!.Trim(),
                        Email = ClientGalleryEmailAddresses.Normalize(line.ContactEmail),
                        Role = ClientGalleryContactRoles.Client,
                    });
                }
                made.Add(gallery);
            }
            await context.SaveChangesAsync(cancellationToken);

            // Each person named with a gallery is someone the photographer deals with. Never fails making the galleries.
            foreach (var line in request.Galleries.Where(l => !string.IsNullOrWhiteSpace(l.ContactEmail)))
            {
                await context.TrySeeContactAsync(new Studio.SeenContact(line.ContactName!.Trim(), line.ContactEmail!, null,
                    StudioContactSources.Gallery, IsClient: true, timeProvider.GetUtcNow()),
                    logger ?? (ILogger)Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance, cancellationToken);
            }

            // Drafts: on no folder's page until they are published
            return new ClientGalleryBulkCreatedModel([.. made.Select(g => new ClientGalleryBulkCreatedItemModel(g.GalleryId, g.Title, g.Slug))]);
        }
    }
}
