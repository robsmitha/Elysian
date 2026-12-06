using Elysian.Application.Exceptions;
using Elysian.Application.Features.ClientGalleries;
using Elysian.Application.Features.ClientGalleries.Commands;
using Elysian.Application.Features.ClientGalleries.Models;
using Elysian.Domain.Constants;
using Elysian.Domain.Data;

namespace Elysian.Tests.ClientGalleries
{
    /// <summary>
    /// Presets and duplicate settings: what a preset keeps, the one default, what a new gallery takes from a
    /// preset or another gallery, copying settings onto a gallery that exists through the save's own path,
    /// cleaning what is no longer offered, and that no site can reach another's
    /// </summary>
    public sealed class ClientGalleryPresetTests : IDisposable
    {
        private static readonly ElysianTenantInfo Other = new() { Id = "tenant-2", Identifier = "other", Name = "Other Site" };

        private static readonly ClientGalleryDesign Styled = new("split", "dark", "jost", "rows", "large", "large", "menu");

        private readonly GalleryWorld world = new();
        private readonly TestHost host;
        private readonly GalleryKit kit;

        public ClientGalleryPresetTests()
        {
            host = new TestHost(clock: world.Clock);
            kit = GalleryKit.For(host, world);
        }

        public void Dispose() => host.Dispose();

        private ClientGallery Row(Guid id) => host.Context.ClientGalleries.Single(g => g.GalleryId == id);

        /// <summary>A gallery with every one of the six parts away from the standard settings</summary>
        private async Task<ClientGalleryDetailModel> Customised(GalleryKit? of = null, string title = "Styled")
        {
            of ??= kit;
            var gallery = await of.Create(title);
            await of.AddSet(gallery.Id, "Ceremony");
            await of.AddSet(gallery.Id, "Party");
            var current = await of.Current(gallery.Id);
            return await of.Update(current with
            {
                Design = Styled,
                Language = "fr",
                Privacy = new ClientGalleryPrivacy(true, false),
                Downloads = current.Downloads! with { RequirePin = false, ContactsOnly = true, Limit = 25, Gallery = new ClientGalleryDownloadKind { Enabled = false } },
                Favorites = new ClientGalleryFavorites { Enabled = true, Comments = true, MaxPerList = 40, MaxLists = 2 },
                Reminder = new ClientGalleryReminder { Enabled = false, DaysBefore = 3 },
            });
        }

        private static void SameParts(ClientGalleryDetailModel expected, ClientGalleryDetailModel actual)
        {
            Assert.Equal(expected.Design, actual.Design);
            Assert.Equal(expected.Language, actual.Language);
            Assert.Equal(expected.Privacy, actual.Privacy);
            Assert.Equal(expected.Favorites, actual.Favorites);
            Assert.Equal(expected.Reminder, actual.Reminder);
            Assert.Equal((expected.Downloads.Enabled, expected.Downloads.RequirePin, expected.Downloads.ContactsOnly, expected.Downloads.Limit),
                (actual.Downloads.Enabled, actual.Downloads.RequirePin, actual.Downloads.ContactsOnly, actual.Downloads.Limit));
            Assert.Equal((expected.Downloads.Photo.Enabled, expected.Downloads.Gallery.Enabled), (actual.Downloads.Photo.Enabled, actual.Downloads.Gallery.Enabled));
            Assert.Equal(expected.Downloads.Photo.Sizes, actual.Downloads.Photo.Sizes);
            Assert.Equal(expected.Downloads.Gallery.Sizes, actual.Downloads.Gallery.Sizes);
        }

        // ---- Making one

        [Fact]
        public async Task A_preset_keeps_a_gallerys_six_parts_and_what_is_sent_for_new_galleries_and_never_its_code_or_pin()
        {
            var gallery = await Customised();

            var preset = await kit.CreatePreset(" Weddings ", gallery.Id, expiryDays: 30, accessCode: false, setNames: [" Ceremony ", "Party"]);

            Assert.Equal(("Weddings", false, 30, false, false), (preset.Name, preset.IsDefault, preset.ExpiryDays, preset.AccessCode, preset.NeedsUpdating));
            Assert.Equal(["Ceremony", "Party"], preset.SetNames);
            Assert.Equal((Styled, "fr"), (preset.Design, preset.Language));
            Assert.Equal(new ClientGalleryPrivacy(true, false, false), preset.Privacy);
            Assert.Equal(gallery.Favorites, preset.Favorites);
            Assert.Equal(gallery.Reminder, preset.Reminder);
            Assert.Equal((true, false, true, 25, false), (preset.Downloads.Enabled, preset.Downloads.RequirePin, preset.Downloads.ContactsOnly, preset.Downloads.Limit, preset.Downloads.Gallery.Enabled));

            // Nothing that is the gallery's own
            var json = System.Text.Json.JsonSerializer.Serialize(preset);
            Assert.DoesNotContain(gallery.AccessCode!, json);
            Assert.DoesNotContain(Row(gallery.Id).DownloadPin!, json);

            var all = await kit.Presets();
            Assert.Equal(20, all.Max);
            Assert.Equal(json, System.Text.Json.JsonSerializer.Serialize(Assert.Single(all.Presets)));
        }

        [Fact]
        public async Task A_preset_made_from_nothing_holds_the_standard_settings()
        {
            var preset = await kit.CreatePreset("Plain");

            Assert.Equal(ClientGalleryDesign.Default, preset.Design);
            Assert.Equal(ClientGalleryPrivacy.ForNewGallery with { Watermark = false }, preset.Privacy);
            Assert.Equal(ClientGalleryFavorites.ForNewGallery, preset.Favorites);
            Assert.Equal(ClientGalleryReminder.ForNewGallery, preset.Reminder);
            Assert.Equal((true, true), (preset.Downloads.Enabled, preset.Downloads.RequirePin));
        }

        [Theory]
        [InlineData("", "Give the preset a name.")]
        [InlineData("   ", "Give the preset a name.")]
        [InlineData("aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", "A preset's name can be up to 60 characters.")]
        public void A_preset_needs_a_name_of_up_to_60(string name, string message)
        {
            var result = new CreateClientGalleryPresetCommandValidator().Validate(new CreateClientGalleryPresetCommand(name, null, 90, true, ["Highlights"]));

            Assert.Equal(message, Assert.Single(result.Errors).ErrorMessage);
            Assert.Equal(message, Assert.Single(new UpdateClientGalleryPresetCommandValidator().Validate(
                new UpdateClientGalleryPresetCommand(Guid.NewGuid(), name, 90, true, ["Highlights"])).Errors).ErrorMessage);
        }

        [Fact]
        public void A_preset_starts_a_gallery_with_1_to_20_named_sets_and_closes_after_1_to_3650_days_or_never()
        {
            string? Error(List<string>? sets = null, int? days = 90, bool keepSets = false) =>
                new CreateClientGalleryPresetCommandValidator().Validate(new CreateClientGalleryPresetCommand("Weddings", null, days, true, keepSets ? sets : sets ?? ["Highlights"]))
                    .Errors.SingleOrDefault()?.ErrorMessage;

            Assert.Null(Error());
            Assert.Null(Error(days: null));
            Assert.Null(Error(days: 1));
            Assert.Null(Error(days: 3650));
            Assert.Null(Error([.. Enumerable.Range(1, 20).Select(i => $"Set {i}")]));
            Assert.Equal("Choose from 1 to 3650 days, or never.", Error(days: 0));
            Assert.Equal("Choose from 1 to 3650 days, or never.", Error(days: 3651));
            Assert.Equal("A preset can start a gallery with 1 to 20 sets.", Error([]));
            Assert.Equal("A preset can start a gallery with 1 to 20 sets.", Error(null, keepSets: true));
            Assert.Equal("A preset can start a gallery with 1 to 20 sets.", Error([.. Enumerable.Range(1, 21).Select(i => $"Set {i}")]));
            Assert.Equal("Give each set a name of up to 120 characters.", Error(["Highlights", " "]));
            Assert.Equal("Give each set a name of up to 120 characters.", Error([new string('a', 121)]));
        }

        [Fact]
        public async Task A_site_keeps_at_most_its_maximum_of_presets()
        {
            world.Settings.MaxPresets = 2;
            var first = await kit.CreatePreset("One");
            await kit.CreatePreset("Two");

            var refused = await Assert.ThrowsAsync<ConflictException>(() => kit.CreatePreset("Three"));
            Assert.Equal("This site has 2 presets, the most it can keep. Delete one to make another.", refused.Message);

            // A deleted one makes room
            Assert.True(await kit.DeletePreset(first.Id));
            await kit.CreatePreset("Three");
            Assert.Equal(["Three", "Two"], (await kit.Presets()).Presets.Select(p => p.Name));
        }

        [Fact]
        public async Task A_preset_is_renamed_and_its_parts_replaced_from_a_gallery_without_touching_the_rest()
        {
            var preset = await kit.CreatePreset("Weddings", isDefault: true);
            var renamed = await kit.UpdatePreset(preset.Id, "Elopements", expiryDays: null, accessCode: false, setNames: ["One", "Two"]);

            Assert.Equal(("Elopements", null, false, true), (renamed.Name, renamed.ExpiryDays, renamed.AccessCode, renamed.IsDefault));
            Assert.Equal(["One", "Two"], renamed.SetNames);
            Assert.Equal(ClientGalleryDesign.Default, renamed.Design);

            var gallery = await Customised();
            var replaced = await kit.PresetFromGallery(preset.Id, gallery.Id);

            Assert.Equal((Styled, "fr", "Elopements", true), (replaced.Design, replaced.Language, replaced.Name, replaced.IsDefault));
            Assert.Equal(["One", "Two"], replaced.SetNames);
            Assert.Null(replaced.ExpiryDays);
        }

        // ---- The default

        [Fact]
        public async Task One_preset_at_most_is_the_default_and_deleting_it_leaves_none()
        {
            var first = await kit.CreatePreset("First", isDefault: true);
            var second = await kit.CreatePreset("Second", isDefault: true);

            var all = (await kit.Presets()).Presets;
            Assert.Equal([("Second", true), ("First", false)], all.Select(p => (p.Name, p.IsDefault)));

            Assert.True((await kit.PresetDefault(first.Id)).IsDefault);
            Assert.Equal([first.Id], (await kit.Presets()).Presets.Where(p => p.IsDefault).Select(p => p.Id));
            // Again is not an error
            Assert.True((await kit.PresetDefault(first.Id)).IsDefault);

            Assert.False((await kit.PresetDefault(first.Id, false)).IsDefault);
            Assert.DoesNotContain((await kit.Presets()).Presets, p => p.IsDefault);

            await kit.PresetDefault(second.Id);
            await kit.DeletePreset(second.Id);
            Assert.Equal(["First"], (await kit.Presets()).Presets.Select(p => p.Name));
            Assert.DoesNotContain((await kit.Presets()).Presets, p => p.IsDefault);
            await Assert.ThrowsAsync<NotFoundException>(() => kit.PresetDefault(second.Id));
            await Assert.ThrowsAsync<NotFoundException>(() => kit.DeletePreset(second.Id));
        }

        // ---- A new gallery

        [Fact]
        public async Task With_no_default_a_new_gallery_starts_exactly_as_today()
        {
            var gallery = await kit.Create();
            var row = Row(gallery.Id);

            Assert.Equal(world.Clock.Now.AddDays(90), gallery.ExpiresAt);
            Assert.Matches("^[A-Z0-9]{6,}$", gallery.AccessCode!);
            Assert.NotNull(row.DownloadPin);
            Assert.Equal(["Highlights"], gallery.Sets.Select(s => s.Name));
            Assert.Equal((ClientGalleryDesign.Default, "en"), (gallery.Design, gallery.Language));
            Assert.Equal(ClientGalleryDownloads.ForNewGallery.ToJson(), row.Downloads.ToJson());
            Assert.Equal(ClientGalleryFavorites.ForNewGallery, gallery.Favorites);
            Assert.Equal(ClientGalleryPrivacy.ForNewGallery, row.Privacy);
            Assert.Equal(ClientGalleryReminder.ForNewGallery, gallery.Reminder);
        }

        [Fact]
        public async Task The_default_preset_starts_each_new_gallery_with_its_own_code_and_pin()
        {
            var source = await Customised();
            await kit.CreatePreset("Weddings", source.Id, expiryDays: 30, setNames: ["Ceremony", "Party", "Portraits"], isDefault: true);

            var first = await kit.Create("First");
            var second = await kit.Create("Second");

            SameParts(source, first);
            Assert.Equal(["Ceremony", "Party", "Portraits"], first.Sets.Select(s => s.Name));
            Assert.Equal(world.Clock.Now.AddDays(30), first.ExpiresAt);
            Assert.NotNull(first.AccessCode);
            Assert.NotEqual(first.AccessCode, second.AccessCode);
            Assert.NotEqual(source.AccessCode, first.AccessCode);
            Assert.NotNull(Row(first.Id).DownloadPin);
            Assert.NotEqual(Row(first.Id).DownloadPin, Row(source.Id).DownloadPin);

            // "standard" asks for today's settings whatever the default is
            var standard = await kit.Create("Standard", preset: "Standard");
            Assert.Equal((ClientGalleryDesign.Default, 1, world.Clock.Now.AddDays(90)), (standard.Design, standard.Sets.Count, standard.ExpiresAt));
        }

        [Fact]
        public async Task A_preset_can_give_no_code_and_no_closing_date_and_is_named_by_its_id()
        {
            var open = await kit.CreatePreset("Open", expiryDays: null, accessCode: false);

            var gallery = await kit.Create(preset: open.Id.ToString());

            Assert.Null(gallery.AccessCode);
            Assert.Null(gallery.ExpiresAt);
            Assert.NotNull(Row(gallery.Id).DownloadPin);
        }

        [Fact]
        public async Task An_unknown_preset_or_gallery_is_not_found_and_both_at_once_is_refused()
        {
            var preset = await kit.CreatePreset("Weddings");
            await kit.DeletePreset(preset.Id);

            await Assert.ThrowsAsync<NotFoundException>(() => kit.Create(preset: preset.Id.ToString()));
            await Assert.ThrowsAsync<NotFoundException>(() => kit.Create(preset: Guid.NewGuid().ToString()));
            await Assert.ThrowsAsync<NotFoundException>(() => kit.Create(preset: "weddings"));
            await Assert.ThrowsAsync<NotFoundException>(() => kit.Create(copyFrom: Guid.NewGuid()));
            Assert.Empty(await kit.List());

            var both = new CreateClientGalleryCommandValidator().Validate(new CreateClientGalleryCommand("Smith", null, "standard", Guid.NewGuid()));
            Assert.Equal("Choose a preset or a gallery to copy from, not both.", Assert.Single(both.Errors).ErrorMessage);
            Assert.True(new CreateClientGalleryCommandValidator().Validate(new CreateClientGalleryCommand("Smith", null, null, Guid.NewGuid())).IsValid);
        }

        [Fact]
        public async Task Copying_a_gallery_gives_its_six_parts_and_set_names_a_code_of_its_own_and_the_default_closing_date()
        {
            var source = await Customised();
            await kit.AddReadyPhoto(source.Id, source.Sets[0].Id);

            var copy = await kit.Create("Copy", copyFrom: source.Id);

            SameParts(source, copy);
            Assert.Equal(["Highlights", "Ceremony", "Party"], copy.Sets.Select(s => s.Name));
            Assert.Equal(0, copy.Photos);
            Assert.NotNull(copy.AccessCode);
            Assert.NotEqual(source.AccessCode, copy.AccessCode);
            Assert.NotEqual(Row(source.Id).DownloadPin, Row(copy.Id).DownloadPin);
            Assert.Equal(world.Clock.Now.AddDays(90), copy.ExpiresAt);

            // A gallery with no code gives none; the closing date is the default preset's
            await kit.Update(await kit.Current(source.Id) with { AccessCode = null, ExpiresAt = null });
            await kit.CreatePreset("Short", expiryDays: 14, isDefault: true);
            var second = await kit.Create("Second copy", copyFrom: source.Id);
            Assert.Null(second.AccessCode);
            Assert.Equal(world.Clock.Now.AddDays(14), second.ExpiresAt);
            Assert.Equal(Styled, second.Design);
        }

        // ---- Copying settings onto a gallery

        [Fact]
        public async Task Copying_settings_onto_a_gallery_goes_through_its_save_and_leaves_its_own_things_alone()
        {
            var source = await Customised();
            var preset = await kit.CreatePreset("Weddings", source.Id, expiryDays: 5, accessCode: false, setNames: ["A", "B"]);
            var (gallery, _) = await kit.Published(title: "Target");
            var before = Row(gallery.Id);
            var (head, content, access, pin) = (before.HeadVersion, before.ContentVersion, before.AccessVersion, before.DownloadPin);
            var published = world.Edge.Values.Count;

            var applied = await kit.Apply(gallery.Id, presetId: preset.Id);

            SameParts(source, applied);
            Assert.Empty(applied.Replaced!);
            // Its own title, link, code, PIN, date, sets and cover stay
            Assert.Equal((gallery.Title, gallery.Slug, gallery.AccessCode, gallery.ExpiresAt, gallery.CoverMediaId), (applied.Title, applied.Slug, applied.AccessCode, applied.ExpiresAt, applied.CoverMediaId));
            Assert.Equal(gallery.Sets.Select(s => s.Name), applied.Sets.Select(s => s.Name));
            Assert.Equal(pin, Row(gallery.Id).DownloadPin);

            // Exactly one save, the one the Settings and Design tabs would send, with its version bumps
            var save = Assert.Single(kit.Applied);
            Assert.Equal((gallery.Id, gallery.Title, gallery.Slug, gallery.ExpiresAt, gallery.AccessCode), (save.GalleryId, save.Title, save.Slug, save.ExpiresAt, save.AccessCode));
            Assert.Null(save.Downloads!.SetsOff);
            Assert.Equal(pin, save.Downloads.Pin);
            var row = Row(gallery.Id);
            Assert.Equal((head + 1, content, access), (row.HeadVersion, row.ContentVersion, row.AccessVersion));
            Assert.True(world.Edge.Values.Count >= published);
            Assert.Equal("Styled", source.Title);
        }

        [Fact]
        public async Task Copying_only_some_parts_sends_the_others_as_left_alone()
        {
            var source = await Customised();
            var gallery = await kit.Create("Target");

            var applied = await kit.Apply(gallery.Id, fromGalleryId: source.Id, parts: ["design", "Language"]);

            var save = Assert.Single(kit.Applied);
            Assert.Equal((Styled, "fr"), (save.Design, save.Language));
            Assert.Null(save.Privacy);
            Assert.Null(save.Downloads);
            Assert.Null(save.Favorites);
            Assert.Null(save.Reminder);
            Assert.Equal((Styled, "fr"), (applied.Design, applied.Language));
            Assert.Equal(gallery.Favorites, applied.Favorites);
            Assert.Equal(gallery.Reminder, applied.Reminder);
        }

        [Fact]
        public async Task Downloads_that_ask_for_a_pin_give_a_gallery_without_one_its_first_which_signs_nobody_out()
        {
            var (gallery, _) = await kit.Published(d => d with { RequirePin = false, Pin = null });
            Assert.Null(Row(gallery.Id).DownloadPin);
            var access = Row(gallery.Id).AccessVersion;
            var preset = await kit.CreatePreset("Pinned");

            await kit.Apply(gallery.Id, presetId: preset.Id, parts: ["downloads"]);

            Assert.Matches("^[0-9]{4,8}$", Row(gallery.Id).DownloadPin!);
            Assert.True(Row(gallery.Id).Downloads.RequirePin);
            Assert.Equal(access, Row(gallery.Id).AccessVersion);
        }

        [Fact]
        public async Task Copying_needs_one_source_and_known_parts()
        {
            string[] Errors(ApplyClientGallerySettingsCommand command) =>
                [.. new ApplyClientGallerySettingsCommandValidator().Validate(command).Errors.Select(e => e.ErrorMessage)];
            var id = Guid.NewGuid();

            Assert.Empty(Errors(new(id, PresetId: Guid.NewGuid())));
            Assert.Empty(Errors(new(id, FromGalleryId: Guid.NewGuid(), Parts: ["design", "REMINDER", "privacy", "downloads", "favorites", "language"])));
            Assert.Equal(["Choose a preset or a gallery to copy from, not both."], Errors(new(id)));
            Assert.Equal(["Choose a preset or a gallery to copy from, not both."], Errors(new(id, Guid.NewGuid(), Guid.NewGuid())));
            Assert.Equal(["Choose what to copy from look, privacy, downloads, favorites, reminder and language."], Errors(new(id, Guid.NewGuid(), Parts: ["design", "title"])));
            Assert.Equal(["Choose what to copy from look, privacy, downloads, favorites, reminder and language."], Errors(new(id, Guid.NewGuid(), Parts: [])));

            var gallery = await kit.Create();
            await Assert.ThrowsAsync<NotFoundException>(() => kit.Apply(gallery.Id, presetId: Guid.NewGuid()));
            await Assert.ThrowsAsync<NotFoundException>(() => kit.Apply(gallery.Id, fromGalleryId: Guid.NewGuid()));
            await Assert.ThrowsAsync<NotFoundException>(() => kit.Apply(Guid.NewGuid(), fromGalleryId: gallery.Id));
            Assert.Empty(kit.Applied);
        }

        // ---- What is no longer offered

        [Fact]
        public void Clean_replaces_each_value_outside_todays_lists_and_ranges_with_its_default_and_says_which()
        {
            var stale = new ClientGallerySettingsParts(
                new ClientGalleryDesign("gone", "neon", "comic", "pile", "huge", "none", "drawer"),
                new ClientGalleryPrivacy(true),
                ClientGalleryDownloads.ForNewGallery with
                {
                    Photo = new ClientGalleryDownloadKind { Enabled = true, Sizes = ["original", "8k"] },
                    Gallery = new ClientGalleryDownloadKind { Enabled = true, Sizes = ["8k"] },
                    Limit = 0,
                },
                new ClientGalleryFavorites { Enabled = true, MaxPerList = 5000, MaxLists = 0 },
                new ClientGalleryReminder { Enabled = true, DaysBefore = 45 },
                "klingon");

            var (clean, replaced) = ClientGalleryPresets.Clean(stale);

            Assert.Equal(["design.cover", "design.palette", "design.font", "design.grid", "design.size", "design.spacing", "design.nav", "language",
                "downloads.photo", "downloads.gallery", "downloads.limit", "favorites.maxPerList", "favorites.maxLists", "reminder.daysBefore"], replaced);
            Assert.Equal(ClientGalleryDesign.Default, clean.Design);
            Assert.Equal("en", clean.Language);
            Assert.Equal(["original"], clean.Downloads.Photo.Sizes);
            Assert.Equal(ClientGalleryDownloadSizes.All, clean.Downloads.Gallery.Sizes);
            Assert.Null(clean.Downloads.Limit);
            Assert.Equal((null, 5, true), (clean.Favorites.MaxPerList, clean.Favorites.MaxLists, clean.Favorites.Enabled));
            Assert.Equal(new ClientGalleryReminder { Enabled = true, DaysBefore = 7 }, clean.Reminder);
            // Sharing is said outright
            Assert.Equal(new ClientGalleryPrivacy(true, false, false), clean.Privacy);

            // What is offered is kept as it is, and a lower ceiling is the host's
            var (kept, none) = ClientGalleryPresets.Clean(ClientGallerySettingsParts.Standard);
            Assert.Empty(none);
            Assert.Equal(ClientGallerySettingsParts.Standard.Design, kept.Design);
            Assert.Equal(["reminder.daysBefore"], ClientGalleryPresets.Clean(ClientGallerySettingsParts.Standard, reminderCeiling: 5).Replaced);
            Assert.Equal(5, ClientGalleryPresets.Clean(ClientGallerySettingsParts.Standard, reminderCeiling: 5).Parts.Reminder.DaysBefore);
            // A kind that is off may offer no size
            Assert.Empty(ClientGalleryPresets.Clean(ClientGallerySettingsParts.Standard with
            {
                Downloads = ClientGalleryDownloads.ForNewGallery with { Gallery = new ClientGalleryDownloadKind { Enabled = false, Sizes = [] } },
            }).Replaced);
        }

        [Fact]
        public async Task A_preset_naming_what_is_gone_is_marked_and_still_used_with_the_standard_choice()
        {
            var preset = await kit.CreatePreset("Old");
            var row = host.Context.ClientGalleryPresets.Single();
            row.Design = Styled with { Font = "retired-font" };
            row.Language = "xx";
            await host.Context.SaveChangesAsync();

            var listed = Assert.Single((await kit.Presets()).Presets);
            Assert.True(listed.NeedsUpdating);
            Assert.Equal(("sans", "en"), (listed.Design.Font, listed.Language));

            var gallery = await kit.Create("Target");
            var applied = await kit.Apply(gallery.Id, presetId: preset.Id, parts: ["design"]);
            Assert.Equal(["design.font"], applied.Replaced);
            Assert.Equal(Styled with { Font = "sans" }, applied.Design);

            var made = await kit.Create("New", preset: preset.Id.ToString());
            Assert.Equal((Styled with { Font = "sans" }, "en"), (made.Design, made.Language));

            // The answer to anything else leaves "replaced" out
            var json = System.Text.Json.JsonSerializer.Serialize(await kit.Get(gallery.Id));
            Assert.DoesNotContain("Replaced", json);
        }

        // ---- The site's export

        [Fact]
        public async Task The_export_holds_the_sites_presets_and_each_gallerys_star_and_reminder_and_no_replacement_on_its_way()
        {
            var source = await Customised();
            await kit.CreatePreset("Weddings", source.Id, expiryDays: 30, setNames: ["Ceremony", "Party"], isDefault: true);
            await kit.CreatePreset("Portraits", accessCode: false);
            await kit.Star(source.Id);
            var photo = await kit.AddReadyPhoto(source.Id, source.Sets[0].Id);
            await kit.Replace(source.Id, new ClientGalleryReplaceFile(photo.MediaId, "DSC_0042-edit.jpg", 100));
            var other = GalleryKit.For(host, world, Other);
            await other.CreatePreset("Not ours");

            var export = await new Elysian.Application.Features.Sites.ExportSiteQueryHandler(host.Context, host.TenantAccessor, world.Clock, null, world.Storage)
                .Handle(new Elysian.Application.Features.Sites.ExportSiteQuery(), default);

            Assert.Equal([("Weddings", true), ("Portraits", false)], export.ClientGalleryPresets!.Select(p => (p.Name, p.IsDefault)));
            var weddings = export.ClientGalleryPresets![0];
            Assert.Equal((Styled, "fr", 30, true), (weddings.Design, weddings.Language, weddings.ExpiryDays, weddings.AccessCode));
            Assert.Equal(["Ceremony", "Party"], weddings.SetNames);

            var gallery = Assert.Single(export.ClientGalleries!);
            Assert.True(gallery.Starred);
            Assert.Equal(new ClientGalleryReminder { Enabled = false, DaysBefore = 3 }, gallery.Reminder);
            Assert.Equal([photo.MediaId], gallery.Sets.SelectMany(s => s.Photos).Select(p => p.Id));
        }

        // ---- One site's presets

        [Fact]
        public async Task Another_site_can_neither_see_nor_use_nor_change_a_sites_presets_or_copy_its_galleries()
        {
            var source = await Customised();
            var preset = await kit.CreatePreset("Ours", source.Id, isDefault: true);
            var target = await kit.Create("Ours too");

            var other = GalleryKit.For(host, world, Other);
            var theirs = await other.Create("Theirs");
            Assert.Equal(ClientGalleryDesign.Default, theirs.Design);
            Assert.Empty((await other.Presets()).Presets);

            var targetVersion = Row(target.Id).HeadVersion;
            var refused = new Func<Task>[]
            {
                () => other.UpdatePreset(preset.Id, "Taken"),
                () => other.PresetFromGallery(preset.Id, theirs.Id),
                () => other.PresetDefault(preset.Id),
                () => other.PresetDefault(preset.Id, false),
                () => other.DeletePreset(preset.Id),
                () => other.CreatePreset("Copy", source.Id),
                () => other.Apply(target.Id, fromGalleryId: theirs.Id),
                () => other.Apply(theirs.Id, presetId: preset.Id),
                () => other.Apply(theirs.Id, fromGalleryId: source.Id),
                () => other.Create("Copy", preset: preset.Id.ToString()),
                () => other.Create("Copy", copyFrom: source.Id),
            };
            foreach (var request in refused)
            {
                await Assert.ThrowsAsync<NotFoundException>(request);
            }

            // Their own default takes nothing from ours
            var own = await other.CreatePreset("Theirs", isDefault: true);
            Assert.True((await other.PresetFromGallery(own.Id, theirs.Id)).IsDefault);
            var ours = Assert.Single((await kit.Presets()).Presets);
            Assert.Equal(("Ours", true, Styled), (ours.Name, ours.IsDefault, ours.Design));
            Assert.Equal(["Theirs"], (await other.Presets()).Presets.Select(p => p.Name));

            // Nothing of ours was changed or copied, and nothing was saved for them
            Assert.Equal(["Theirs"], (await other.List()).Select(g => g.Title));
            Assert.Equal((Styled, targetVersion), ((await kit.Get(target.Id)).Design, Row(target.Id).HeadVersion));
            Assert.Equal("Ours", ours.Name);
            Assert.Empty(other.Applied);
        }
    }
}
