using Elysian.Application.Exceptions;
using Elysian.Application.Features.ClientGalleries.Models;
using Elysian.Application.Features.Photos;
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
    /// The site's presets, each as it can be used today, the default first, and how many the site may keep
    /// </summary>
    [Authorize(Policy = PolicyNames.DeliveryRead)]
    public record GetClientGalleryPresetsQuery : IRequest<ClientGalleryPresetsModel>;

    public class GetClientGalleryPresetsQueryHandler(ElysianContext context, IOptions<ClientGallerySettings> settings)
        : IRequestHandler<GetClientGalleryPresetsQuery, ClientGalleryPresetsModel>
    {
        public async Task<ClientGalleryPresetsModel> Handle(GetClientGalleryPresetsQuery request, CancellationToken cancellationToken)
        {
            var presets = await context.ClientGalleryPresets.AsNoTracking()
                .OrderByDescending(p => p.IsDefault).ThenBy(p => p.Name).ThenBy(p => p.CreatedAt)
                .ToListAsync(cancellationToken);
            var ceiling = ClientGalleryPresets.ReminderCeiling(settings.Value);
            return new ClientGalleryPresetsModel([.. presets.Select(p => p.ToModel(ceiling))], settings.Value.MaxPresets);
        }
    }

    /// <summary>
    /// Saves a gallery's settings as a preset: its six parts as they are now, plus what only a new gallery
    /// takes (how long it stays open, whether it gets an access code, the sets it starts with), which are sent.
    /// Never its code, PIN, cover, contacts or photos.
    /// </summary>
    /// <param name="FromGalleryId">The gallery whose settings it keeps, or null for the standard settings</param>
    /// <param name="ExpiryDays">1 to 3650, or null for galleries that never close</param>
    /// <param name="SetNames">1 to 20 names, in order</param>
    /// <param name="IsDefault">Use it for new galleries, in place of any other</param>
    [Authorize(Policy = PolicyNames.DeliveryWrite)]
    public record CreateClientGalleryPresetCommand(string Name, Guid? FromGalleryId, int? ExpiryDays, bool AccessCode, List<string>? SetNames,
        bool IsDefault = false) : IRequest<ClientGalleryPresetModel>;

    public class CreateClientGalleryPresetCommandValidator : AbstractValidator<CreateClientGalleryPresetCommand>
    {
        public CreateClientGalleryPresetCommandValidator()
        {
            RuleFor(v => v.Name).Must(n => ClientGalleryPresets.CheckName(n) == null).WithMessage(v => ClientGalleryPresets.CheckName(v.Name));
            RuleFor(v => v.SetNames).Must(n => ClientGalleryPresets.CheckSetNames(n!) == null).WithMessage(v => ClientGalleryPresets.CheckSetNames(v.SetNames!));
            RuleFor(v => v.ExpiryDays).Must(d => ClientGalleryPresets.CheckExpiryDays(d) == null).WithMessage(ClientGalleryPresets.ExpiryDays);
        }
    }

    public class CreateClientGalleryPresetCommandHandler(ElysianContext context, IOptions<ClientGallerySettings> settings)
        : IRequestHandler<CreateClientGalleryPresetCommand, ClientGalleryPresetModel>
    {
        public async Task<ClientGalleryPresetModel> Handle(CreateClientGalleryPresetCommand request, CancellationToken cancellationToken)
        {
            var ceiling = ClientGalleryPresets.ReminderCeiling(settings.Value);
            var parts = request.FromGalleryId is Guid galleryId
                ? ClientGallerySettingsParts.Of(await context.RequireGalleryAsync(galleryId, cancellationToken))
                : ClientGallerySettingsParts.Standard;

            if (await context.ClientGalleryPresets.CountAsync(cancellationToken) >= settings.Value.MaxPresets)
            {
                throw new ConflictException(ClientGalleryPresets.Full(settings.Value.MaxPresets));
            }

            var preset = new ClientGalleryPreset
            {
                PresetId = Guid.NewGuid(),
                Name = request.Name.Trim(),
                ExpiryDays = request.ExpiryDays,
                AccessCode = request.AccessCode,
                SetNames = ClientGalleryPresets.SetNames(request.SetNames!),
                IsDefault = request.IsDefault,
            };
            ClientGalleryPresets.Clean(parts, ceiling).Parts.CopyTo(preset);
            context.ClientGalleryPresets.Add(preset);

            if (request.IsDefault)
            {
                await context.SaveAsDefaultAsync(preset.PresetId, () => context.SaveChangesAsync(cancellationToken), cancellationToken);
            }
            else
            {
                await context.SaveChangesAsync(cancellationToken);
            }
            return preset.ToModel(ceiling);
        }
    }

    /// <summary>
    /// Renames a preset, and changes what only a new gallery takes from it. Its six parts are changed by
    /// <see cref="UpdateClientGalleryPresetFromGalleryCommand"/>.
    /// </summary>
    [Authorize(Policy = PolicyNames.DeliveryWrite)]
    public record UpdateClientGalleryPresetCommand(Guid PresetId, string Name, int? ExpiryDays, bool AccessCode, List<string>? SetNames)
        : IRequest<ClientGalleryPresetModel>;

    public class UpdateClientGalleryPresetCommandValidator : AbstractValidator<UpdateClientGalleryPresetCommand>
    {
        public UpdateClientGalleryPresetCommandValidator()
        {
            RuleFor(v => v.Name).Must(n => ClientGalleryPresets.CheckName(n) == null).WithMessage(v => ClientGalleryPresets.CheckName(v.Name));
            RuleFor(v => v.SetNames).Must(n => ClientGalleryPresets.CheckSetNames(n!) == null).WithMessage(v => ClientGalleryPresets.CheckSetNames(v.SetNames!));
            RuleFor(v => v.ExpiryDays).Must(d => ClientGalleryPresets.CheckExpiryDays(d) == null).WithMessage(ClientGalleryPresets.ExpiryDays);
        }
    }

    public class UpdateClientGalleryPresetCommandHandler(ElysianContext context, IOptions<ClientGallerySettings> settings)
        : IRequestHandler<UpdateClientGalleryPresetCommand, ClientGalleryPresetModel>
    {
        public async Task<ClientGalleryPresetModel> Handle(UpdateClientGalleryPresetCommand request, CancellationToken cancellationToken)
        {
            var preset = await context.RequirePresetAsync(request.PresetId, cancellationToken);
            preset.Name = request.Name.Trim();
            preset.ExpiryDays = request.ExpiryDays;
            preset.AccessCode = request.AccessCode;
            preset.SetNames = ClientGalleryPresets.SetNames(request.SetNames!);
            await context.SaveChangesAsync(cancellationToken);
            return preset.ToModel(ClientGalleryPresets.ReminderCeiling(settings.Value));
        }
    }

    /// <summary>
    /// Replaces a preset's six parts with a gallery's as they are now. Its name, default, expiry, access code
    /// and sets are kept.
    /// </summary>
    [Authorize(Policy = PolicyNames.DeliveryWrite)]
    public record UpdateClientGalleryPresetFromGalleryCommand(Guid PresetId, Guid GalleryId) : IRequest<ClientGalleryPresetModel>;

    public class UpdateClientGalleryPresetFromGalleryCommandHandler(ElysianContext context, IOptions<ClientGallerySettings> settings)
        : IRequestHandler<UpdateClientGalleryPresetFromGalleryCommand, ClientGalleryPresetModel>
    {
        public async Task<ClientGalleryPresetModel> Handle(UpdateClientGalleryPresetFromGalleryCommand request, CancellationToken cancellationToken)
        {
            var preset = await context.RequirePresetAsync(request.PresetId, cancellationToken);
            var gallery = await context.RequireGalleryAsync(request.GalleryId, cancellationToken);
            var ceiling = ClientGalleryPresets.ReminderCeiling(settings.Value);

            ClientGalleryPresets.Clean(ClientGallerySettingsParts.Of(gallery), ceiling).Parts.CopyTo(preset);
            await context.SaveChangesAsync(cancellationToken);
            return preset.ToModel(ceiling);
        }
    }

    /// <summary>
    /// Makes a preset the one new galleries start with, taking that from any other in the same save; or
    /// stops using it, which leaves none and new galleries start with the standard settings
    /// </summary>
    [Authorize(Policy = PolicyNames.DeliveryWrite)]
    public record SetClientGalleryPresetDefaultCommand(Guid PresetId, bool IsDefault) : IRequest<ClientGalleryPresetModel>;

    public class SetClientGalleryPresetDefaultCommandHandler(ElysianContext context, IOptions<ClientGallerySettings> settings)
        : IRequestHandler<SetClientGalleryPresetDefaultCommand, ClientGalleryPresetModel>
    {
        public async Task<ClientGalleryPresetModel> Handle(SetClientGalleryPresetDefaultCommand request, CancellationToken cancellationToken)
        {
            var preset = await context.RequirePresetAsync(request.PresetId, cancellationToken);
            if (preset.IsDefault != request.IsDefault)
            {
                preset.IsDefault = request.IsDefault;
                if (request.IsDefault)
                {
                    await context.SaveAsDefaultAsync(preset.PresetId, () => context.SaveChangesAsync(cancellationToken), cancellationToken);
                }
                else
                {
                    await context.SaveChangesAsync(cancellationToken);
                }
            }
            return preset.ToModel(ClientGalleryPresets.ReminderCeiling(settings.Value));
        }
    }

    /// <summary>
    /// Deletes a preset. Galleries made with it keep their settings. Deleting the default leaves none: new
    /// galleries start with the standard settings.
    /// </summary>
    [Authorize(Policy = PolicyNames.DeliveryDelete)]
    public record DeleteClientGalleryPresetCommand(Guid PresetId) : IRequest<bool>;

    public class DeleteClientGalleryPresetCommandHandler(ElysianContext context) : IRequestHandler<DeleteClientGalleryPresetCommand, bool>
    {
        public async Task<bool> Handle(DeleteClientGalleryPresetCommand request, CancellationToken cancellationToken)
        {
            var preset = await context.RequirePresetAsync(request.PresetId, cancellationToken);
            preset.IsDefault = false;
            preset.IsDeleted = true;
            await context.SaveChangesAsync(cancellationToken);
            return true;
        }
    }

    /// <summary>
    /// Copies settings onto a gallery that exists, from a preset or from another gallery of the site: the
    /// parts asked for, all six when none are named. It builds the save the gallery's Settings and Design tabs
    /// would send and sends it, so the rules, the version bumps and the publish are exactly a save's. The
    /// gallery's expiry, code, sets and cover are its own and never change. When downloads ask for a PIN and
    /// the gallery has none, one is made: a first PIN signs nobody out.
    ///
    /// What the source names that is no longer offered takes the standard choice, never refusing the copy;
    /// the answer says which in "replaced".
    /// </summary>
    /// <param name="Parts">From "design", "privacy", "downloads", "favorites", "reminder" and "language"; null for all six</param>
    [Authorize(Policy = PolicyNames.DeliveryWrite)]
    public record ApplyClientGallerySettingsCommand(Guid GalleryId, Guid? PresetId = null, Guid? FromGalleryId = null, IReadOnlyList<string>? Parts = null)
        : IRequest<ClientGalleryDetailModel>;

    public class ApplyClientGallerySettingsCommandValidator : AbstractValidator<ApplyClientGallerySettingsCommand>
    {
        public ApplyClientGallerySettingsCommandValidator()
        {
            RuleFor(v => v.PresetId).Must((v, presetId) => (presetId == null) != (v.FromGalleryId == null)).WithMessage(ClientGalleryPresets.OneSource);
            RuleFor(v => v.Parts)
                .Must(parts => parts == null || (parts.Count > 0 && parts.All(p => ClientGalleryPresets.Part(p) != null)))
                .WithMessage(ClientGalleryPresets.UnknownPart);
        }
    }

    public class ApplyClientGallerySettingsCommandHandler(ElysianContext context, ISender sender, IOptions<ClientGallerySettings> settings)
        : IRequestHandler<ApplyClientGallerySettingsCommand, ClientGalleryDetailModel>
    {
        public async Task<ClientGalleryDetailModel> Handle(ApplyClientGallerySettingsCommand request, CancellationToken cancellationToken)
        {
            var gallery = await context.ClientGalleries.AsNoTracking().FirstOrDefaultAsync(g => g.GalleryId == request.GalleryId, cancellationToken)
                ?? throw new NotFoundException(ClientGalleryLookups.NoGallery);
            var source = request.PresetId is Guid presetId
                ? ClientGallerySettingsParts.Of(await context.RequirePresetAsync(presetId, cancellationToken))
                : ClientGallerySettingsParts.Of(await context.ClientGalleries.AsNoTracking().FirstOrDefaultAsync(g => g.GalleryId == request.FromGalleryId, cancellationToken)
                    ?? throw new NotFoundException(ClientGalleryLookups.NoGallery));

            var (parts, replaced) = ClientGalleryPresets.Clean(source, ClientGalleryPresets.ReminderCeiling(settings.Value));
            var chosen = (request.Parts ?? ClientGalleryPresets.Parts).Select(p => ClientGalleryPresets.Part(p)!).ToHashSet();
            bool Copies(string part) => chosen.Contains(part);

            // The gallery as it is, with the chosen parts in place; a part not chosen is left out, which leaves it as it is
            var update = new UpdateClientGalleryCommand(gallery.GalleryId, gallery.Title, gallery.Slug, gallery.EventDate, gallery.ExpiresAt, gallery.AccessCode,
                Copies(ClientGalleryPresets.Language) ? parts.Language : gallery.Language,
                gallery.CoverMediaId, gallery.CoverFocusX, gallery.CoverFocusY,
                Design: Copies(ClientGalleryPresets.Design) ? parts.Design : null,
                Downloads: Copies(ClientGalleryPresets.Downloads) ? Downloads(parts.Downloads, gallery.DownloadPin) : null,
                Privacy: Copies(ClientGalleryPresets.Privacy) ? parts.Privacy : null,
                Favorites: Copies(ClientGalleryPresets.Favorites) ? parts.Favorites : null,
                Reminder: Copies(ClientGalleryPresets.Reminder) ? parts.Reminder : null);

            var saved = await sender.Send(update, cancellationToken);
            return saved with { Replaced = [.. replaced.Where(key => Copies(ClientGalleryPresets.PartOf(key)))] };
        }

        /// <summary>
        /// The downloads to save: the gallery keeps its own PIN, gets one when they ask for a PIN and it has
        /// none, and its per-set switches are left as they are
        /// </summary>
        private static ClientGalleryDownloadsModel Downloads(ClientGalleryDownloads downloads, string? pin) =>
            new(downloads.Enabled, downloads.Photo, downloads.Gallery, downloads.RequirePin,
                pin ?? (downloads.RequirePin ? ClientGalleryPins.Generate() : null), downloads.ContactsOnly, downloads.Limit, SetsOff: null,
                Watermark: downloads.Marks);
    }
}
