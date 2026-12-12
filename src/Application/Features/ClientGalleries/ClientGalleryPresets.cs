using Elysian.Application.Exceptions;
using Elysian.Application.Features.ClientGalleries.Commands;
using Elysian.Application.Features.ClientGalleries.Models;
using Elysian.Domain.Constants;
using Elysian.Domain.Data;
using Elysian.Infrastructure.Context;
using Elysian.Infrastructure.Settings;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace Elysian.Application.Features.ClientGalleries
{
    /// <summary>
    /// The six parts of a gallery's settings that a preset holds and that can be copied onto a gallery that
    /// exists: its look, privacy and sharing, downloads (without a PIN or per-set switches), favorites and
    /// comments, reminder, and language
    /// </summary>
    public sealed record ClientGallerySettingsParts(ClientGalleryDesign Design, ClientGalleryPrivacy Privacy, ClientGalleryDownloads Downloads,
        ClientGalleryFavorites Favorites, ClientGalleryReminder Reminder, string Language)
    {
        /// <summary>What a gallery holds of them. Sharing and the two watermark switches are said outright, so copying them never leaves them "not said".</summary>
        public static ClientGallerySettingsParts Of(ClientGallery gallery) =>
            new(gallery.Design, gallery.Privacy with { Sharing = gallery.Privacy.Shares, Watermark = gallery.Privacy.Marks },
                gallery.Downloads with { Watermark = gallery.Downloads.Marks }, gallery.Favorites, gallery.Reminder, gallery.Language);

        public static ClientGallerySettingsParts Of(ClientGalleryPreset preset) =>
            new(preset.Design, preset.Privacy with { Sharing = preset.Privacy.Shares, Watermark = preset.Privacy.Marks },
                preset.Downloads with { Watermark = preset.Downloads.Marks }, preset.Favorites, preset.Reminder, preset.Language);

        /// <summary>What a gallery made with no preset starts with</summary>
        public static readonly ClientGallerySettingsParts Standard = new(ClientGalleryDesign.Default, ClientGalleryPrivacy.ForNewGallery,
            ClientGalleryDownloads.ForNewGallery, ClientGalleryFavorites.ForNewGallery, ClientGalleryReminder.ForNewGallery, ClientGalleryLanguages.Default);

        public void CopyTo(ClientGalleryPreset preset)
        {
            preset.Design = Design;
            preset.Privacy = Privacy;
            preset.Downloads = Downloads;
            // A date belongs to one gallery's client, never to every gallery made from the preset
            preset.Favorites = Favorites with { ChooseBy = null };
            preset.Reminder = Reminder;
            preset.Language = Language;
        }

        public void CopyTo(ClientGallery gallery)
        {
            gallery.Design = Design;
            gallery.Privacy = Privacy;
            gallery.Downloads = Downloads;
            gallery.Favorites = Favorites;
            gallery.Reminder = Reminder;
            gallery.Language = Language;
        }
    }

    /// <summary>
    /// Presets: their rules and messages, reading one as it can be used today, and keeping one default a site
    /// </summary>
    public static class ClientGalleryPresets
    {
        public const string Design = "design";
        public const string Privacy = "privacy";
        public const string Downloads = "downloads";
        public const string Favorites = "favorites";
        public const string Reminder = "reminder";
        public const string Language = "language";

        /// <summary>The parts that can be copied onto a gallery that exists, in the order the admin app lists them</summary>
        public static readonly IReadOnlyList<string> Parts = [Design, Privacy, Downloads, Favorites, Reminder, Language];

        /// <summary>The value of "preset" that asks for the standard settings, whatever the default is</summary>
        public const string StandardKey = "standard";

        public const string NoPreset = "No matching preset found. It may have been deleted.";
        public const string NoName = "Give the preset a name.";
        public const string LongName = "A preset's name can be up to 60 characters.";
        public const string SetCount = "A preset can start a gallery with 1 to 20 sets.";
        public const string SetName = "Give each set a name of up to 120 characters.";
        public const string ExpiryDays = "Choose from 1 to 3650 days, or never.";
        public const string OneSource = "Choose a preset or a gallery to copy from, not both.";
        public const string UnknownPart = "Choose what to copy from look, privacy, downloads, favorites, reminder and language.";
        public const string Collided = "Another change to the presets was saved at the same moment. Try again.";

        public static string Full(int max) => $"This site has {max} presets, the most it can keep. Delete one to make another.";

        private const int MaxSetNameLength = 120;
        private const int MaxAttempts = 3;

        /// <summary>A part's name as sent, or null when it is not one</summary>
        public static string? Part(string? part) => Parts.FirstOrDefault(p => string.Equals(p, part?.Trim(), StringComparison.OrdinalIgnoreCase));

        public static string? CheckName(string? name) =>
            string.IsNullOrWhiteSpace(name) ? NoName : name.Trim().Length > ClientGalleryPreset.MaxName ? LongName : null;

        public static string? CheckSetNames(IReadOnlyList<string?>? names) =>
            names is not { Count: >= 1 and <= ClientGalleryPreset.MaxSetNames } ? SetCount
            : names.Any(n => string.IsNullOrWhiteSpace(n) || n.Trim().Length > MaxSetNameLength) ? SetName
            : null;

        public static string? CheckExpiryDays(int? days) => days is < 1 or > ClientGalleryPreset.MaxExpiryDays ? ExpiryDays : null;

        public static List<string> SetNames(IEnumerable<string?> names) => [.. names.Select(n => n!.Trim())];

        /// <summary>
        /// The parts as they can be used today. A preset is kept for months, and what it names may no longer be
        /// offered: a design value, a download size, a language, or a number out of today's range. Each is
        /// replaced with its default, never refused, because the photographer could not fix it short of
        /// replacing the preset. Also returns what was replaced, as "design.font" and the like.
        /// </summary>
        /// <param name="reminderCeiling">The most days before closing the host allows a reminder</param>
        public static (ClientGallerySettingsParts Parts, IReadOnlyList<string> Replaced) Clean(ClientGallerySettingsParts parts,
            int reminderCeiling = ClientGalleryReminder.MaxDaysBefore)
        {
            var replaced = new List<string>();
            string Pick(string key, IReadOnlyList<string> allowed, string? value, string standard)
            {
                if (value != null && allowed.Contains(value, StringComparer.Ordinal))
                {
                    return value;
                }
                replaced.Add(key);
                return standard;
            }

            var d = parts.Design;
            var design = new ClientGalleryDesign(
                Pick("design.cover", ClientGalleryDesigns.Covers, d.Cover, ClientGalleryDesigns.Cover),
                Pick("design.palette", ClientGalleryDesigns.Palettes, d.Palette, ClientGalleryDesigns.Palette),
                Pick("design.font", ClientGalleryDesigns.Fonts, d.Font, ClientGalleryDesigns.Font),
                Pick("design.grid", ClientGalleryDesigns.Grids, d.Grid, ClientGalleryDesigns.Grid),
                Pick("design.size", ClientGalleryDesigns.Sizes, d.Size, ClientGalleryDesigns.Size),
                Pick("design.spacing", ClientGalleryDesigns.Spacings, d.Spacing, ClientGalleryDesigns.Spacing),
                Pick("design.nav", ClientGalleryDesigns.Navs, d.Nav, ClientGalleryDesigns.Nav));

            var language = Pick("language", ClientGalleryLanguages.All, parts.Language, ClientGalleryLanguages.Default);

            ClientGalleryDownloadKind Kind(string key, ClientGalleryDownloadKind? kind)
            {
                var sizes = (kind?.Sizes ?? []).ToList();
                var offered = ClientGalleryDownloadSizes.All.Where(sizes.Contains).ToList();
                if (offered.Count != sizes.Count || (kind?.Enabled != false && offered.Count == 0))
                {
                    replaced.Add(key);
                    if (offered.Count == 0)
                    {
                        offered = [.. ClientGalleryDownloadSizes.All];
                    }
                }
                return new ClientGalleryDownloadKind { Enabled = kind?.Enabled ?? true, Sizes = offered };
            }
            var downloads = parts.Downloads with
            {
                Photo = Kind("downloads.photo", parts.Downloads.Photo),
                Gallery = Kind("downloads.gallery", parts.Downloads.Gallery),
                // Null is written as false, as for sharing
                Watermark = parts.Downloads.Marks,
            };
            if (downloads.Limit is < 1 or > ClientGalleryDownloads.MaxLimit)
            {
                replaced.Add("downloads.limit");
                downloads = downloads with { Limit = null };
            }

            var favorites = parts.Favorites;
            if (favorites.MaxPerList is < 1 or > ClientGalleryFavorites.MaxPerListCeiling)
            {
                replaced.Add("favorites.maxPerList");
                favorites = favorites with { MaxPerList = null };
            }
            if (favorites.Included is < 1 or > ClientGalleryFavorites.MaxPerListCeiling)
            {
                replaced.Add("favorites.included");
                favorites = favorites with { Included = null };
            }
            if (favorites.ExtraPriceCents is < 1 or > ClientGalleryFavorites.MaxExtraPriceCents)
            {
                replaced.Add("favorites.extraPriceCents");
                favorites = favorites with { ExtraPriceCents = null };
            }
            if (favorites.MaxLists is < 1 or > ClientGalleryFavorites.MaxListsCeiling)
            {
                replaced.Add("favorites.maxLists");
                favorites = favorites with { MaxLists = ClientGalleryFavorites.Off.MaxLists };
            }

            var reminder = parts.Reminder;
            if (ClientGalleryReminderRules.Check(reminder, reminderCeiling) != null)
            {
                replaced.Add("reminder.daysBefore");
                reminder = reminder with { DaysBefore = Math.Min(ClientGalleryReminder.Off.DaysBefore, reminderCeiling) };
            }

            return (new ClientGallerySettingsParts(design, parts.Privacy with { Sharing = parts.Privacy.Shares, Watermark = parts.Privacy.Marks }, downloads, favorites, reminder, language), replaced);
        }

        /// <summary>The part a replaced key belongs to: "design.font" is part of "design"</summary>
        public static string PartOf(string key) => key.Split('.')[0];

        public static ClientGalleryPresetModel ToModel(this ClientGalleryPreset preset, int reminderCeiling)
        {
            var (parts, replaced) = Clean(ClientGallerySettingsParts.Of(preset), reminderCeiling);
            return new ClientGalleryPresetModel(preset.PresetId, preset.Name, preset.IsDefault, parts.Design, parts.Privacy, parts.Downloads,
                parts.Favorites, parts.Reminder, parts.Language, preset.ExpiryDays, preset.AccessCode, preset.SetNames, replaced.Count > 0);
        }

        public static async Task<ClientGalleryPreset> RequirePresetAsync(this ElysianContext context, Guid presetId, CancellationToken cancellationToken) =>
            await context.ClientGalleryPresets.FirstOrDefaultAsync(p => p.PresetId == presetId, cancellationToken)
                ?? throw new NotFoundException(NoPreset);

        public static int ReminderCeiling(ClientGallerySettings settings) => ClientGalleryReminderRules.Ceiling(settings);

        /// <summary>
        /// Saves a preset as the site's default, taking the default off every other in the same transaction.
        /// A filtered unique index allows one default a site, so two made default at the same moment can't
        /// both be: the one that collides is tried again, and after a few tries the photographer is asked to.
        /// </summary>
        /// <param name="save">Saves the preset, tracked with IsDefault set</param>
        public static async Task SaveAsDefaultAsync(this ElysianContext context, Guid presetId, Func<Task> save, CancellationToken cancellationToken)
        {
            for (var attempt = 1; ; attempt++)
            {
                try
                {
                    if (!context.Database.IsRelational())
                    {
                        // The in-memory database tests run on has no transactions; nothing is concurrent there
                        foreach (var other in await context.ClientGalleryPresets.Where(p => p.IsDefault && p.PresetId != presetId).ToListAsync(cancellationToken))
                        {
                            other.IsDefault = false;
                        }
                        await save();
                        return;
                    }

                    await using var transaction = await context.Database.BeginTransactionAsync(cancellationToken);
                    await context.ClientGalleryPresets
                        .Where(p => p.IsDefault && p.PresetId != presetId)
                        .ExecuteUpdateAsync(set => set.SetProperty(p => p.IsDefault, false), cancellationToken);
                    await save();
                    await transaction.CommitAsync(cancellationToken);
                    return;
                }
                catch (Exception ex) when (IsCollision(ex))
                {
                    if (attempt >= MaxAttempts)
                    {
                        throw new ConflictException(Collided);
                    }
                    // A moment later, so that requests that collided don't all come back together
                    await Task.Delay(Random.Shared.Next(5, 20 * attempt), cancellationToken);
                }
            }
        }

        /// <summary>A row a unique index already holds, or a deadlock with the request that holds it</summary>
        private static bool IsCollision(Exception ex) =>
            (ex as SqlException ?? ex.InnerException as SqlException) is { Number: 2601 or 2627 or 1205 };
    }
}
