using Elysian.Application.Exceptions;
using Elysian.Application.Features.ClientGalleries.Models;
using Elysian.Application.Features.ClientGalleries.Queries;
using Elysian.Application.Features.Photos;
using Elysian.Application.Interfaces;
using Elysian.Domain.Constants;
using Elysian.Domain.Data;
using Elysian.Domain.Security;
using Elysian.Infrastructure.Context;
using Elysian.Infrastructure.Settings;
using Finbuckle.MultiTenant.Abstractions;
using FluentValidation;
using FluentValidation.Results;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Elysian.Application.Features.ClientGalleries.Commands
{
    /// <summary>
    /// Saves a gallery's details. Every value is the value to keep: an empty event date, expiry, access code
    /// or cover means the gallery has none. The four settings groups (<paramref name="Design"/>,
    /// <paramref name="Downloads"/>, <paramref name="Privacy"/>, <paramref name="Favorites"/>) are different: each is left as it is when it
    /// is not sent, so a save that only moves the cover changes nothing else, and when sent is sent whole.
    ///
    /// Changing the access code or the download PIN signs every visitor out. Changing the slug moves the
    /// gallery to a new address and the old one stops answering. Choosing a cover copies that photo's display
    /// sizes to a new cover address. Asking for an email address, or no longer asking, applies to visitors
    /// who are already in without signing anyone out.
    /// </summary>
    /// <param name="AccessCode">What visitors must type, or null (or empty) for a gallery the link alone opens</param>
    /// <param name="ExpiresAt">When the gallery closes, or null for never</param>
    /// <param name="CoverMediaId">A ready photo of this gallery, or null for no cover</param>
    /// <param name="Design">The page's look, each value from <see cref="ClientGalleryDesigns"/>, or null to leave it as it is</param>
    /// <param name="Downloads">What may be downloaded, with the PIN and the sets that are switched off, or null to leave all of it as it is</param>
    /// <param name="Privacy">Whether visitors are asked for an email address and offered a Share button, or null to leave both as they are</param>
    /// <param name="Favorites">Favorites and comments, or null to leave them as they are: an admin app from before they existed changes nothing</param>
    /// <param name="Reminder">
    /// The email to the contacts before the gallery closes, or null to leave it as it is. Nothing a visitor sees:
    /// no version moves and nothing is published.
    /// </param>
    [Authorize(Policy = PolicyNames.DeliveryWrite)]
    public record UpdateClientGalleryCommand(Guid GalleryId, string Title, string Slug, DateOnly? EventDate, DateTimeOffset? ExpiresAt,
        string? AccessCode, string Language = "en", Guid? CoverMediaId = null, double CoverFocusX = 0.5, double CoverFocusY = 0.5,
        ClientGalleryDesign? Design = null, ClientGalleryDownloadsModel? Downloads = null, ClientGalleryPrivacy? Privacy = null,
        ClientGalleryFavorites? Favorites = null, ClientGalleryReminder? Reminder = null)
        : IRequest<ClientGalleryDetailModel>
    {
        // Keeps the access code and the PIN out of request logging
        public override string ToString() => $"{nameof(UpdateClientGalleryCommand)} {{ GalleryId = {GalleryId} }}";
    }

    /// <summary>
    /// The rules for a gallery's download settings, each with the message the photographer reads. The admin
    /// app checks the same rules with the same words before it saves.
    /// </summary>
    public static class ClientGalleryDownloadRules
    {
        public const string Whole = "Send the download settings whole.";
        public const string PinFormat = "The download PIN must be 4 to 8 digits.";
        public const string PinRequired = "Choose a download PIN, or switch the PIN off.";
        public const string PhotoSizes = "Choose at least one size for single photos.";
        public const string GallerySizes = "Choose at least one size for the whole gallery and sets.";
        public const string UnknownSize = "A download size is the original file or the web size.";
        public const string Limit = "The download limit must be between 1 and 10,000, or switched off.";
        public const string UnknownSet = "One of those sets is not in this gallery.";

        /// <summary>The first thing wrong with what was sent, or null when it can be saved</summary>
        public static string? Check(ClientGalleryDownloadsModel downloads)
        {
            if (downloads.Photo == null || downloads.Gallery == null || downloads.Photo.Sizes == null || downloads.Gallery.Sizes == null)
            {
                return Whole;
            }
            if (downloads.Photo.Sizes.Concat(downloads.Gallery.Sizes).Any(size => !ClientGalleryDownloadSizes.All.Contains(size)))
            {
                return UnknownSize;
            }
            if (downloads.Photo.Enabled && downloads.Photo.Sizes.Count == 0)
            {
                return PhotoSizes;
            }
            if (downloads.Gallery.Enabled && downloads.Gallery.Sizes.Count == 0)
            {
                return GallerySizes;
            }

            var pin = ClientGalleryPins.Normalize(downloads.Pin);
            if (pin.Length > 0 && !ClientGalleryPins.IsValid(pin))
            {
                return PinFormat;
            }
            if (downloads.RequirePin && pin.Length == 0)
            {
                return PinRequired;
            }
            return downloads.Limit is < 1 or > ClientGalleryDownloads.MaxLimit ? Limit : null;
        }
    }

    /// <summary>
    /// The rule for a gallery's reminder, with the message the photographer reads. The admin app checks the
    /// same rule with the same words before it saves.
    /// </summary>
    public static class ClientGalleryReminderRules
    {
        public static string DaysBefore(int max) => $"Choose from {ClientGalleryReminder.MinDaysBefore} to {max} days before the gallery closes.";

        /// <summary>The ceiling the host allows: its setting, never above the standard one</summary>
        public static int Ceiling(ClientGallerySettings settings) =>
            Math.Clamp(settings.ReminderDaysMax, ClientGalleryReminder.MinDaysBefore, ClientGalleryReminder.MaxDaysBefore);

        /// <summary>What is wrong with a reminder, or null when it can be saved</summary>
        public static string? Check(ClientGalleryReminder reminder, int max = ClientGalleryReminder.MaxDaysBefore) =>
            reminder.DaysBefore < ClientGalleryReminder.MinDaysBefore || reminder.DaysBefore > max ? DaysBefore(max) : null;
    }

    public class UpdateClientGalleryCommandValidator : AbstractValidator<UpdateClientGalleryCommand>
    {
        public UpdateClientGalleryCommandValidator()
        {
            RuleFor(v => v.Title)
                .Must(t => !string.IsNullOrWhiteSpace(t)).WithMessage("Give the gallery a title.")
                .MaximumLength(160).WithMessage("The title can be up to 160 characters.");

            RuleFor(v => v.Slug)
                .Must(s => ClientGallerySlugs.IsValid(ClientGallerySlugs.Normalize(s)))
                .WithMessage($"That can't be used as the gallery's link. {ClientGallerySlugs.Rule}");

            RuleFor(v => v.AccessCode)
                .Must(c => ClientGalleryCodes.IsValid(ClientGalleryCodes.Normalize(c)))
                .When(v => !string.IsNullOrWhiteSpace(v.AccessCode))
                .WithMessage($"That can't be used as the access code. {ClientGalleryCodes.Rule}");

            // The eight the gallery page has a table for; the page itself draws an untranslated one in English
            RuleFor(v => v.Language).Must(ClientGalleryLanguages.IsKnown).WithMessage(ClientGalleryLanguages.Unknown);

            RuleFor(v => v.CoverFocusX).InclusiveBetween(0, 1).WithMessage("The cover's focal point must be inside the photo.");
            RuleFor(v => v.CoverFocusY).InclusiveBetween(0, 1).WithMessage("The cover's focal point must be inside the photo.");

            // Each value is one of a fixed list, or the save is refused: the page never draws a key it does not know.
            // A key left out of what was sent has already taken its default.
            When(v => v.Design != null, () =>
            {
                RuleFor(v => v.Design!.Cover).Must(value => In(ClientGalleryDesigns.Covers, value)).WithMessage(ClientGalleryDesigns.UnknownCover);
                RuleFor(v => v.Design!.Palette).Must(value => In(ClientGalleryDesigns.Palettes, value)).WithMessage(ClientGalleryDesigns.UnknownPalette);
                RuleFor(v => v.Design!.Font).Must(value => In(ClientGalleryDesigns.Fonts, value)).WithMessage(ClientGalleryDesigns.UnknownFont);
                RuleFor(v => v.Design!.Grid).Must(value => In(ClientGalleryDesigns.Grids, value)).WithMessage(ClientGalleryDesigns.UnknownGrid);
                RuleFor(v => v.Design!.Size).Must(value => In(ClientGalleryDesigns.Sizes, value)).WithMessage(ClientGalleryDesigns.UnknownSize);
                RuleFor(v => v.Design!.Spacing).Must(value => In(ClientGalleryDesigns.Spacings, value)).WithMessage(ClientGalleryDesigns.UnknownSpacing);
                RuleFor(v => v.Design!.Nav).Must(value => In(ClientGalleryDesigns.Navs, value)).WithMessage(ClientGalleryDesigns.UnknownNav);
            });

            RuleFor(v => v.Downloads!)
                .Must(downloads => ClientGalleryDownloadRules.Check(downloads) == null)
                .When(v => v.Downloads != null)
                .WithMessage(v => ClientGalleryDownloadRules.Check(v.Downloads!));

            RuleFor(v => v.Favorites!)
                .Must(favorites => ClientGalleryFavoriteRules.Check(favorites) == null)
                .When(v => v.Favorites != null)
                .WithMessage(v => ClientGalleryFavoriteRules.Check(v.Favorites!));

            // The standard ceiling here; the host's own, which can only be lower, is checked when it is saved
            RuleFor(v => v.Reminder!)
                .Must(reminder => ClientGalleryReminderRules.Check(reminder) == null)
                .When(v => v.Reminder != null)
                .WithMessage(v => ClientGalleryReminderRules.Check(v.Reminder!));
        }

        private static bool In(IReadOnlyList<string> allowed, string? value) => value != null && allowed.Contains(value, StringComparer.Ordinal);
    }

    public class UpdateClientGalleryCommandHandler(ElysianContext context, IClientGalleryStorage storage, IOptions<ClientGallerySettings> settings,
        IMultiTenantContextAccessor<ElysianTenantInfo> multiTenantContextAccessor, ClientGalleryHeads heads, StorageQuota? quota = null,
        ClientGalleryMarks? marks = null)
        : IRequestHandler<UpdateClientGalleryCommand, ClientGalleryDetailModel>
    {
        public async Task<ClientGalleryDetailModel> Handle(UpdateClientGalleryCommand request, CancellationToken cancellationToken)
        {
            var gallery = await context.RequireGalleryAsync(request.GalleryId, cancellationToken);
            var tenant = multiTenantContextAccessor.MultiTenantContext.TenantInfo!.Identifier!;

            // "Show my watermark": left as it is when not said. Switched on, there must be room for the set,
            // checked before anything is copied or changed.
            var wasMarked = gallery.Privacy.Marks;
            var marked = request.Privacy?.Watermark ?? gallery.Privacy.Watermark ?? false;
            var wasPaused = marks != null && ClientGalleryMarks.IsPaused(gallery, marks.Now);
            if (marked && !wasMarked && marks != null)
            {
                await marks.EnsureRoomAsync(gallery, quota, cancellationToken);
            }

            // The host's own ceiling, before anything is copied or changed
            if (request.Reminder is { } sentReminder
                && ClientGalleryReminderRules.Check(sentReminder, ClientGalleryReminderRules.Ceiling(settings.Value)) is { } wrongReminder)
            {
                throw new CustomValidationException([new ValidationFailure(nameof(request.Reminder), wrongReminder)]);
            }

            var slug = ClientGallerySlugs.Normalize(request.Slug);
            var code = string.IsNullOrWhiteSpace(request.AccessCode) ? null : ClientGalleryCodes.Normalize(request.AccessCode);
            var title = request.Title.Trim();
            var design = request.Design ?? gallery.Design;

            var oldSlug = gallery.Slug;
            var slugChanged = !string.Equals(slug, oldSlug, StringComparison.Ordinal);
            if (slugChanged && await context.ClientGalleries.AnyAsync(g => g.Slug == slug && g.GalleryId != gallery.GalleryId, cancellationToken))
            {
                throw new ConflictException("Another gallery already uses that link. Choose a different one.");
            }

            // The new cover's files are in place before anything says to use them
            var coverChanged = request.CoverMediaId != gallery.CoverMediaId;
            if (coverChanged && request.CoverMediaId is Guid coverId)
            {
                var photo = await context.ClientGalleryMedia.AsNoTracking()
                    .FirstOrDefaultAsync(m => m.MediaId == coverId && m.GalleryId == gallery.GalleryId, cancellationToken);
                if (photo is not { Status: ClientGalleryMediaStatus.Ready, Width: > 0 })
                {
                    throw new ConflictException("Choose a photo from this gallery that has finished processing as the cover.");
                }

                var version = gallery.CoverVersion + 1;
                foreach (var width in ClientGalleryHeads.CoverWidths(settings.Value, photo.Width.Value))
                {
                    await storage.CopyMediaAsync(
                        ClientGalleryPaths.Variant(tenant, gallery.GalleryId, photo.MediaId, photo.Version, width),
                        ClientGalleryPaths.Cover(tenant, gallery.GalleryId, version, width), cancellationToken);
                }
                gallery.CoverVersion = version;
            }

            var codeChanged = !string.Equals(code, gallery.AccessCode, StringComparison.Ordinal);
            var headChanged = slugChanged || coverChanged
                || title != gallery.Title || request.EventDate != gallery.EventDate || request.ExpiresAt != gallery.ExpiresAt
                || request.Language != gallery.Language || design != gallery.Design
                || request.CoverFocusX != gallery.CoverFocusX || request.CoverFocusY != gallery.CoverFocusY
                || (code == null) != (gallery.AccessCode == null);

            // The download settings and the email gate: only when sent
            var accessChanged = codeChanged;
            var setsChanged = false;
            if (request.Downloads is { } sent)
            {
                if (sent.SetsOff is { } setsOff)
                {
                    var sets = await context.ClientGallerySets.Where(s => s.GalleryId == gallery.GalleryId).ToListAsync(cancellationToken);
                    if (setsOff.Any(id => sets.All(s => s.SetId != id)))
                    {
                        throw new CustomValidationException([new ValidationFailure(nameof(request.Downloads), ClientGalleryDownloadRules.UnknownSet)]);
                    }
                    foreach (var set in sets.Where(s => s.CanDownload == setsOff.Contains(s.SetId)))
                    {
                        set.CanDownload = !set.CanDownload;
                        setsChanged = true;
                    }
                }

                var pin = ClientGalleryPins.Normalize(sent.Pin) is { Length: > 0 } typed ? typed : null;
                if (!string.Equals(pin, gallery.DownloadPin, StringComparison.Ordinal))
                {
                    // What visitors proved of the old PIN must die with it. A gallery that had no PIN has
                    // nobody who proved one, so giving it its first signs nobody out.
                    accessChanged |= gallery.DownloadPin != null;
                    gallery.DownloadPin = pin;
                    gallery.WrongPinCount = 0;
                    gallery.WrongPinWindowStart = null;
                }

                var downloads = new ClientGalleryDownloads
                {
                    Enabled = sent.Enabled,
                    Photo = Kind(sent.Photo),
                    Gallery = Kind(sent.Gallery),
                    RequirePin = sent.RequirePin,
                    ContactsOnly = sent.ContactsOnly,
                    Limit = sent.Limit,
                    // Left out, left as it is
                    Watermark = sent.Watermark ?? gallery.Downloads.Watermark,
                };
                // Which web-size file a download hands out: a ZIP made before must not be handed out again
                setsChanged |= downloads.Marks != gallery.Downloads.Marks;
                gallery.Downloads = downloads;
            }
            if (request.Privacy is { } privacy)
            {
                // Checked on every call, so nobody needs signing out; the edge draws the form, so it is told
                // Sharing and the watermark left out of what was sent are left as they are: an admin app from
                // before they existed changes nothing
                var kept = privacy with
                {
                    Sharing = privacy.Sharing ?? gallery.Privacy.Sharing,
                    Watermark = privacy.Watermark ?? gallery.Privacy.Watermark,
                };
                headChanged |= kept.RequireEmail != gallery.Privacy.RequireEmail || kept.Shares != gallery.Privacy.Shares;
                gallery.Privacy = kept;
            }
            // Switched off: the clean set at once, and the marked sets go a day later
            var shownClean = !gallery.Privacy.Marks && ClientGalleryMarks.ShowClean(gallery);
            if (request.Favorites is { } favorites)
            {
                // Checked on every call, and nothing the edge draws: nobody is signed out, no version moves
                gallery.Favorites = favorites;
            }
            if (request.Reminder is { } reminder)
            {
                // Read by the reminder job alone: nothing the edge draws, no version moves
                gallery.Reminder = new ClientGalleryReminder { Enabled = reminder.Enabled, DaysBefore = reminder.DaysBefore };
            }

            gallery.Title = title;
            gallery.Slug = slug;
            gallery.EventDate = request.EventDate;
            gallery.ExpiresAt = request.ExpiresAt;
            gallery.Language = request.Language;
            gallery.Design = design;
            gallery.CoverMediaId = request.CoverMediaId;
            gallery.CoverFocusX = request.CoverFocusX;
            gallery.CoverFocusY = request.CoverFocusY;
            if (codeChanged)
            {
                gallery.AccessCode = code;
                gallery.WrongCodeCount = 0;
                gallery.WrongCodeWindowStart = null;
            }
            if (accessChanged)
            {
                // Tokens name the version they were issued for, so this signs every visitor out
                gallery.AccessVersion++;
            }
            if (setsChanged)
            {
                // A ZIP made before a set was switched off or on must not be handed out again
                gallery.ContentVersion++;
            }
            if (headChanged)
            {
                gallery.HeadVersion++;
            }

            var isPublic = gallery.Status != ClientGalleryStatus.Draft;
            if (slugChanged && isPublic)
            {
                await heads.RemoveAsync(oldSlug, cancellationToken);
            }

            await context.SaveChangesAsync(cancellationToken);

            if (headChanged && isPublic)
            {
                await heads.SyncAsync(gallery, cancellationToken);
            }
            if (coverChanged)
            {
                await heads.QueueCoverCleanupAsync(gallery.GalleryId, cancellationToken);
            }
            if (marks != null)
            {
                if (shownClean)
                {
                    await marks.QueueCleanupAsync(gallery.GalleryId, cancellationToken);
                }
                // Switched on, or reopened by a closing date moved on: drawn, unless it is up to date
                if ((gallery.Privacy.Marks && !wasMarked) || (wasPaused && !ClientGalleryMarks.IsPaused(gallery, marks.Now)))
                {
                    await marks.QueueIfBehindAsync(gallery, cancellationToken);
                }
            }

            return await context.ToDetailAsync(gallery, heads, quota, cancellationToken, marks);
        }

        /// <summary>A kind as it is kept: each size once, in the order the page offers them</summary>
        private static ClientGalleryDownloadKind Kind(ClientGalleryDownloadKind sent) =>
            new() { Enabled = sent.Enabled, Sizes = [.. ClientGalleryDownloadSizes.All.Where(sent.Sizes.Contains)] };
    }

    /// <summary>
    /// Publishes a gallery, takes it back to a draft, or archives it. A draft answers nowhere; an archived
    /// gallery tells visitors it is no longer available.
    /// </summary>
    /// <param name="Status">"draft", "published" or "archived"</param>
    [Authorize(Policy = PolicyNames.DeliveryWrite)]
    public record SetClientGalleryStatusCommand(Guid GalleryId, string Status) : IRequest<ClientGalleryDetailModel>;

    public class SetClientGalleryStatusCommandValidator : AbstractValidator<SetClientGalleryStatusCommand>
    {
        public SetClientGalleryStatusCommandValidator()
        {
            RuleFor(v => v.Status)
                .Must(s => SetClientGalleryStatusCommandHandler.Parse(s) != null)
                .WithMessage("Choose draft, published or archived.");
        }
    }

    public class SetClientGalleryStatusCommandHandler(ElysianContext context, TimeProvider timeProvider, ClientGalleryHeads heads, StorageQuota? quota = null,
        ClientGalleryMarks? marks = null)
        : IRequestHandler<SetClientGalleryStatusCommand, ClientGalleryDetailModel>
    {
        public static ClientGalleryStatus? Parse(string? status) =>
            Enum.GetValues<ClientGalleryStatus>().Cast<ClientGalleryStatus?>()
                .FirstOrDefault(s => string.Equals(s.ToString(), status?.Trim(), StringComparison.OrdinalIgnoreCase));

        public async Task<ClientGalleryDetailModel> Handle(SetClientGalleryStatusCommand request, CancellationToken cancellationToken)
        {
            var gallery = await context.RequireGalleryAsync(request.GalleryId, cancellationToken);
            await ApplyAsync(gallery, Parse(request.Status)!.Value, cancellationToken);
            return await context.ToDetailAsync(gallery, heads, quota, cancellationToken, marks);
        }

        /// <summary>One press of the status buttons, for this request and for a bulk archive. False when it was already so.</summary>
        internal async Task<bool> ApplyAsync(ClientGallery gallery, ClientGalleryStatus status, CancellationToken cancellationToken)
        {
            if (status != gallery.Status)
            {
                var wasPaused = marks != null && ClientGalleryMarks.IsPaused(gallery, marks.Now);

                // Off the public site first: if the edge can't be told, nothing changes
                if (status == ClientGalleryStatus.Draft)
                {
                    await heads.RemoveAsync(gallery.Slug, cancellationToken);
                }

                gallery.Status = status;
                gallery.HeadVersion++;
                if (status == ClientGalleryStatus.Published)
                {
                    gallery.PublishedAt ??= timeProvider.GetUtcNow();
                }
                await context.SaveChangesAsync(cancellationToken);

                if (status != ClientGalleryStatus.Draft)
                {
                    await heads.SyncAsync(gallery, cancellationToken);
                }
                else
                {
                    // Off its folder's page too
                    await heads.QueueFolderAsync(gallery.FolderId, cancellationToken);
                }

                // Reopened: a watermark that changed while it was archived is drawn now
                if (marks != null && wasPaused && !ClientGalleryMarks.IsPaused(gallery, marks.Now))
                {
                    await marks.QueueIfBehindAsync(gallery, cancellationToken);
                }
                return true;
            }
            return false;
        }
    }

    /// <summary>
    /// Deletes a gallery with its sets and photos. Its address stops answering at once; its files are removed
    /// in the background, because a large gallery takes longer than a request may.
    /// </summary>
    [Authorize(Policy = PolicyNames.DeliveryDelete)]
    public record DeleteClientGalleryCommand(Guid GalleryId) : IRequest<bool>;

    public class DeleteClientGalleryCommandHandler(ElysianContext context, IClientGalleryQueue queue,
        IMultiTenantContextAccessor<ElysianTenantInfo> multiTenantContextAccessor, ClientGalleryHeads heads)
        : IRequestHandler<DeleteClientGalleryCommand, bool>
    {
        /// <summary>
        /// A removal is queued before the delete is saved, hidden for this long. Queued first, a failure to
        /// queue leaves nothing deleted, where the other order could leave files nobody will ever remove.
        /// The job refuses anything the database still has, so a save that then fails costs nothing.
        /// </summary>
        public static readonly TimeSpan RemovalDelay = TimeSpan.FromSeconds(30);

        public async Task<bool> Handle(DeleteClientGalleryCommand request, CancellationToken cancellationToken)
        {
            var gallery = await context.RequireGalleryAsync(request.GalleryId, cancellationToken);
            var tenant = multiTenantContextAccessor.MultiTenantContext.TenantInfo!.Identifier!;

            if (gallery.Status != ClientGalleryStatus.Draft)
            {
                await heads.RemoveAsync(gallery.Slug, cancellationToken);
            }
            await queue.EnqueueAsync(new ClientGalleryJobMessage(tenant, ClientGalleryJobNames.DeleteGallery, gallery.GalleryId), RemovalDelay, cancellationToken);

            var media = await context.ClientGalleryMedia.Where(m => m.GalleryId == gallery.GalleryId).ToListAsync(cancellationToken);
            var sets = await context.ClientGallerySets.Where(s => s.GalleryId == gallery.GalleryId).ToListAsync(cancellationToken);
            media.ForEach(m => m.IsDeleted = true);
            sets.ForEach(s => s.IsDeleted = true);
            gallery.IsDeleted = true;
            await context.SaveChangesAsync(cancellationToken);

            // Off its folder's page too
            await heads.QueueFolderAsync(gallery.FolderId, cancellationToken);
            return true;
        }
    }
}
