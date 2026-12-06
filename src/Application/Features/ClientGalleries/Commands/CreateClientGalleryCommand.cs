using Elysian.Application.Exceptions;
using Elysian.Application.Features.ClientGalleries.Models;
using Elysian.Application.Features.ClientGalleries.Queries;
using Elysian.Application.Features.Photos;
using Elysian.Domain.Constants;
using Elysian.Domain.Data;
using Elysian.Domain.Security;
using Elysian.Infrastructure.Context;
using Elysian.Infrastructure.Settings;
using FluentValidation;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Elysian.Application.Features.ClientGalleries.Commands
{
    /// <summary>
    /// A new gallery, as a draft nobody else can see yet. It starts safe without the photographer choosing
    /// anything: an address that can't be guessed, an access code, one set to upload into, an expiry, downloads
    /// switched on behind a PIN, favorites on with comments off, a Share button, and a reminder a week before
    /// it closes. Those are the standard settings; the site's default preset, when it has one, replaces them.
    ///
    /// Each gallery is given its own PIN, and its own access code unless its preset says to give none: a code
    /// or PIN is never copied from anywhere.
    /// </summary>
    /// <param name="Preset">
    /// Null for the site's default preset, or the standard settings when it has none (an admin app from before
    /// presets sends none); "standard" for the standard settings; or a preset's id
    /// </param>
    /// <param name="CopyFrom">
    /// Instead of a preset, a gallery of the site whose settings to start with: its six parts, its sets'
    /// names (no photos), and a code when it has one. It closes as the default preset says, else as standard.
    /// </param>
    [Authorize(Policy = PolicyNames.DeliveryWrite)]
    public record CreateClientGalleryCommand(string Title, DateOnly? EventDate = null, string? Preset = null, Guid? CopyFrom = null)
        : IRequest<ClientGalleryDetailModel>;

    public class CreateClientGalleryCommandValidator : AbstractValidator<CreateClientGalleryCommand>
    {
        public CreateClientGalleryCommandValidator()
        {
            RuleFor(v => v.Title)
                .Must(t => !string.IsNullOrWhiteSpace(t)).WithMessage("Give the gallery a title.")
                .MaximumLength(160).WithMessage("The title can be up to 160 characters.");

            RuleFor(v => v.Preset)
                .Must((v, preset) => string.IsNullOrWhiteSpace(preset) || v.CopyFrom == null)
                .WithMessage(ClientGalleryPresets.OneSource);
        }
    }

    public class CreateClientGalleryCommandHandler(ElysianContext context, IOptions<ClientGallerySettings> settings, TimeProvider timeProvider,
        ClientGalleryHeads heads, StorageQuota? quota = null, ClientGalleryMarks? marks = null) : IRequestHandler<CreateClientGalleryCommand, ClientGalleryDetailModel>
    {
        public const string FirstSetName = "Highlights";

        public async Task<ClientGalleryDetailModel> Handle(CreateClientGalleryCommand request, CancellationToken cancellationToken)
        {
            var start = await StartAsync(request.Preset, request.CopyFrom, cancellationToken);
            var gallery = Add(request.Title, request.EventDate, start, await NewSlugAsync([], cancellationToken));
            await context.SaveChangesAsync(cancellationToken);

            return await context.ToDetailAsync(gallery, heads, quota, cancellationToken, marks);
        }

        /// <summary>
        /// A slug no gallery of the site has, nor any in <paramref name="taken"/> (galleries being made in the
        /// same save). Ten random characters won't collide in practice; looking costs one small query and
        /// makes it certain.
        /// </summary>
        internal async Task<string> NewSlugAsync(ICollection<string> taken, CancellationToken cancellationToken)
        {
            string slug;
            do
            {
                slug = ClientGallerySlugs.Generate();
            }
            while (taken.Contains(slug) || await context.ClientGalleries.AnyAsync(g => g.Slug == slug, cancellationToken));
            taken.Add(slug);
            return slug;
        }

        /// <summary>A new draft and its sets, added to the context for the caller to save</summary>
        internal ClientGallery Add(string title, DateOnly? eventDate, Start start, string slug)
        {
            var gallery = new ClientGallery
            {
                GalleryId = Guid.NewGuid(),
                Title = title.Trim(),
                Slug = slug,
                EventDate = eventDate,
                Status = ClientGalleryStatus.Draft,
                AccessCode = start.AccessCode ? ClientGalleryCodes.Generate() : null,
                // A PIN of its own whatever downloads ask for, so switching the PIN on later needs no new one
                DownloadPin = ClientGalleryPins.Generate(),
                ExpiresAt = start.ExpiryDays is int days ? timeProvider.GetUtcNow().AddDays(days) : null,
                HeadVersion = 1,
                AccessVersion = 1,
            };
            // The standard parts: downloads on behind the PIN, so a client can download as soon as they are
            // told it; favorites on and comments off, which ask for replies; a Share button that passes on the
            // link and never the code; and a reminder a week before it closes
            start.Parts.CopyTo(gallery);
            // With "Show my watermark" on it shows the site's watermark from the start: it has no photo to draw
            gallery.MarkVersion = gallery.Privacy.Marks ? start.Mark : null;
            context.ClientGalleries.Add(gallery);
            for (var i = 0; i < start.SetNames.Count; i++)
            {
                context.ClientGallerySets.Add(new ClientGallerySet
                {
                    SetId = Guid.NewGuid(),
                    GalleryId = gallery.GalleryId,
                    Name = start.SetNames[i],
                    SortOrder = i,
                    Visibility = ClientGallerySetVisibility.Public,
                });
            }
            return gallery;
        }

        /// <param name="Mark">The site's watermark version, for a gallery that starts with the switch on</param>
        internal sealed record Start(ClientGallerySettingsParts Parts, int? ExpiryDays, bool AccessCode, IReadOnlyList<string> SetNames, int? Mark = null);

        /// <summary>What the new gallery starts with: a gallery's, a preset's, or the standard settings</summary>
        internal async Task<Start> StartAsync(string? presetKey, Guid? copyFrom, CancellationToken cancellationToken)
        {
            var start = await PartsAsync(presetKey, copyFrom, cancellationToken);
            return marks == null ? start : start with { Mark = ClientGalleryMarks.TargetOf(true, await marks.CurrentAsync(cancellationToken)) };
        }

        private async Task<Start> PartsAsync(string? presetKey, Guid? copyFrom, CancellationToken cancellationToken)
        {
            var ceiling = ClientGalleryPresets.ReminderCeiling(settings.Value);
            var standardDays = settings.Value.DefaultExpiryDays > 0 ? settings.Value.DefaultExpiryDays : (int?)null;

            if (copyFrom is Guid sourceId)
            {
                var source = await context.ClientGalleries.AsNoTracking().FirstOrDefaultAsync(g => g.GalleryId == sourceId, cancellationToken)
                    ?? throw new NotFoundException(ClientGalleryLookups.NoGallery);
                var names = await context.ClientGallerySets.AsNoTracking()
                    .Where(s => s.GalleryId == sourceId)
                    .OrderBy(s => s.SortOrder).ThenBy(s => s.CreatedAt)
                    .Select(s => s.Name)
                    .ToListAsync(cancellationToken);
                // A gallery's date is its own: the new one closes as galleries made now do
                var standing = await context.ClientGalleryPresets.AsNoTracking().FirstOrDefaultAsync(p => p.IsDefault, cancellationToken);
                return new Start(ClientGalleryPresets.Clean(ClientGallerySettingsParts.Of(source), ceiling).Parts,
                    standing != null ? standing.ExpiryDays : standardDays, source.AccessCode != null, names.Count > 0 ? names : [FirstSetName]);
            }

            ClientGalleryPreset? preset;
            if (string.IsNullOrWhiteSpace(presetKey))
            {
                preset = await context.ClientGalleryPresets.AsNoTracking().FirstOrDefaultAsync(p => p.IsDefault, cancellationToken);
            }
            else if (string.Equals(presetKey.Trim(), ClientGalleryPresets.StandardKey, StringComparison.OrdinalIgnoreCase))
            {
                preset = null;
            }
            else
            {
                preset = Guid.TryParse(presetKey.Trim(), out var presetId)
                    ? await context.ClientGalleryPresets.AsNoTracking().FirstOrDefaultAsync(p => p.PresetId == presetId, cancellationToken)
                    : null;
                if (preset == null)
                {
                    throw new NotFoundException(ClientGalleryPresets.NoPreset);
                }
            }

            return preset == null
                ? new Start(ClientGallerySettingsParts.Standard, standardDays, true, [FirstSetName])
                : new Start(ClientGalleryPresets.Clean(ClientGallerySettingsParts.Of(preset), ceiling).Parts, preset.ExpiryDays, preset.AccessCode,
                    preset.SetNames.Count > 0 ? preset.SetNames : [FirstSetName]);
        }
    }
}
