using System.Text.Json;
using Elysian.Application.Features.ClientGalleries.Commands;
using Elysian.Application.Features.ClientGalleries.Models;
using Elysian.Domain.Constants;
using Elysian.Domain.Data;
using Finbuckle.MultiTenant;

namespace Elysian.Tests.ClientGalleries
{
    /// <summary>
    /// A gallery's look: the seven keys and their fixed lists, what a gallery made before three of them
    /// existed reads as, the Share button's switch, the languages, and what each puts in the head.
    /// </summary>
    public sealed class ClientGalleryDesignTests : IDisposable
    {
        private static readonly ElysianTenantInfo Other = new() { Id = "tenant-2", Identifier = "other", Name = "Other" };
        private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

        private readonly TestHost host = new();
        private readonly GalleryWorld world = new();
        private readonly GalleryKit kit;

        public ClientGalleryDesignTests() => kit = GalleryKit.For(host, world);

        public void Dispose() => host.Dispose();

        private static UpdateClientGalleryCommand With(ClientGalleryDesign? design, string language = "en") =>
            new(Guid.NewGuid(), "Smith", "smith", null, null, null, language, Design: design);

        private static IReadOnlyList<string> Errors(UpdateClientGalleryCommand command) =>
            [.. new UpdateClientGalleryCommandValidator().Validate(command).Errors.Select(e => e.ErrorMessage)];

        // ---- The lists

        [Fact]
        public void The_lists_are_the_agreed_ones_in_the_agreed_order_with_the_default_first()
        {
            // The gallery page and the admin app hold the same lists; a change here is a change in both
            Assert.Equal(["center", "left", "split", "frame", "banner", "journal"], ClientGalleryDesigns.Covers);
            Assert.Equal(["light", "cream", "blush", "slate", "dark", "black"], ClientGalleryDesigns.Palettes);
            Assert.Equal(["sans", "jost", "cormorant-jost", "playfair-inter", "fraunces-manrope", "lora-source-sans"], ClientGalleryDesigns.Fonts);
            Assert.Equal(["masonry", "rows"], ClientGalleryDesigns.Grids);
            Assert.Equal(["regular", "large"], ClientGalleryDesigns.Sizes);
            Assert.Equal(["regular", "large"], ClientGalleryDesigns.Spacings);
            Assert.Equal(["bar", "menu"], ClientGalleryDesigns.Navs);

            Assert.Equal(new ClientGalleryDesign(ClientGalleryDesigns.Covers[0], ClientGalleryDesigns.Palettes[0], ClientGalleryDesigns.Fonts[0],
                ClientGalleryDesigns.Grids[0], ClientGalleryDesigns.Sizes[0], ClientGalleryDesigns.Spacings[0], ClientGalleryDesigns.Navs[0]), ClientGalleryDesign.Default);
            Assert.Equal(new ClientGalleryDesign("center", "light", "sans", "masonry", "regular", "regular", "bar"), new ClientGalleryDesign());
        }

        public static TheoryData<string, string[], string> Lists => new()
        {
            { "cover", [.. ClientGalleryDesigns.Covers], "Choose a cover layout from the list." },
            { "palette", [.. ClientGalleryDesigns.Palettes], "Choose a color palette from the list." },
            { "font", [.. ClientGalleryDesigns.Fonts], "Choose a font pairing from the list." },
            { "grid", [.. ClientGalleryDesigns.Grids], "Choose a grid layout from the list." },
            { "size", [.. ClientGalleryDesigns.Sizes], "Choose a photo size from the list." },
            { "spacing", [.. ClientGalleryDesigns.Spacings], "Choose a spacing from the list." },
            { "nav", [.. ClientGalleryDesigns.Navs], "Choose a menu style from the list." },
        };

        private static ClientGalleryDesign Set(string key, string? value) => key switch
        {
            "cover" => new ClientGalleryDesign() with { Cover = value! },
            "palette" => new ClientGalleryDesign() with { Palette = value! },
            "font" => new ClientGalleryDesign() with { Font = value! },
            "grid" => new ClientGalleryDesign() with { Grid = value! },
            "size" => new ClientGalleryDesign() with { Size = value! },
            "spacing" => new ClientGalleryDesign() with { Spacing = value! },
            _ => new ClientGalleryDesign() with { Nav = value! },
        };

        [Theory]
        [MemberData(nameof(Lists))]
        public void Every_value_on_a_list_is_accepted_and_any_other_is_refused_with_that_lists_own_message(string key, string[] allowed, string message)
        {
            Assert.All(allowed, value => Assert.Empty(Errors(With(Set(key, value)))));

            // Another list's value, another case, a space, nothing, and something that is no key at all
            string?[] others = ["masonry-2", allowed[0].ToUpperInvariant(), $" {allowed[0]}", "", null, "<script>alert(1)</script>", "../x", new string('a', 33)];
            Assert.All(others, value => Assert.Equal([message], Errors(With(Set(key, value)))));
        }

        [Fact]
        public void Every_wrong_value_gets_its_own_message_and_a_look_left_out_is_not_looked_at()
        {
            Assert.Equal(
            [
                "Choose a cover layout from the list.", "Choose a color palette from the list.", "Choose a font pairing from the list.",
                "Choose a grid layout from the list.", "Choose a photo size from the list.", "Choose a spacing from the list.", "Choose a menu style from the list.",
            ], Errors(With(new ClientGalleryDesign("a", "b", "c", "d", "e", "f", "g"))));

            Assert.Empty(Errors(With(null)));
            Assert.Equal(7, ClientGalleryDesigns.Check("a", null, "c", "d", "e", "f", "g").Count);
            Assert.Empty(ClientGalleryDesigns.Check("split", "dark", "jost", "rows", "large", "large", "menu"));
        }

        [Fact]
        public void A_key_left_out_of_a_look_that_was_sent_takes_its_default()
        {
            // As the host reads a body
            var sent = JsonSerializer.Deserialize<ClientGalleryDesign>("""{"cover":"split","palette":"dark"}""", Web)!;

            Assert.Equal(new ClientGalleryDesign("split", "dark", "sans", "masonry", "regular", "regular", "bar"), sent);
            Assert.Empty(Errors(With(sent)));

            // A key written as null is not a key left out
            var nulled = JsonSerializer.Deserialize<ClientGalleryDesign>("""{"cover":"split","nav":null}""", Web)!;
            Assert.Equal(["Choose a menu style from the list."], Errors(With(nulled)));
        }

        [Fact]
        public void The_validator_is_given_nothing_to_ask_the_database_with()
        {
            Assert.Empty(typeof(UpdateClientGalleryCommandValidator).GetConstructors().Single().GetParameters());
        }

        // ---- What is stored, and what a row from before reads as

        [Fact]
        public void A_row_stored_with_only_the_four_old_keys_reads_as_todays_page()
        {
            var read = ClientGalleryDesign.FromJson("""{"cover":"center","palette":"light","font":"sans","grid":"masonry"}""");

            Assert.Equal(ClientGalleryDesign.Default, read);
            Assert.Equal(("regular", "regular", "bar"), (read.Size, read.Spacing, read.Nav));

            // And its head holds the four keys it always held, in the same bytes
            Assert.Equal("""{"cover":"center","palette":"light","font":"sans","grid":"masonry"}""",
                JsonSerializer.Serialize(ClientGalleryHeadDesignModel.From(read), Web));
            Assert.Equal(ClientGalleryDesign.Default, ClientGalleryHeadDesignModel.From(read).ToDesign());
        }

        [Fact]
        public void A_look_is_stored_with_all_seven_keys_and_the_head_writes_the_new_three_only_when_they_are_not_the_default()
        {
            var look = new ClientGalleryDesign("split", "dark", "jost", "rows", "large", "regular", "menu");

            Assert.Equal("""{"cover":"split","palette":"dark","font":"jost","grid":"rows","size":"large","spacing":"regular","nav":"menu"}""", look.ToJson());
            Assert.Equal(look, ClientGalleryDesign.FromJson(look.ToJson()));

            Assert.Equal("""{"cover":"split","palette":"dark","font":"jost","grid":"rows","size":"large","nav":"menu"}""",
                JsonSerializer.Serialize(ClientGalleryHeadDesignModel.From(look), Web));
            Assert.Equal(look, JsonSerializer.Deserialize<ClientGalleryHeadDesignModel>(
                """{"cover":"split","palette":"dark","font":"jost","grid":"rows","size":"large","nav":"menu"}""", Web)!.ToDesign());
        }

        // ---- Saving

        [Fact]
        public async Task A_save_that_sends_no_look_changes_nothing_of_it_and_does_not_tell_the_edge()
        {
            var (gallery, _) = await kit.Published();
            await kit.Update(await kit.Current(gallery.Id) with { Design = new ClientGalleryDesign("frame", "cream", "lora-source-sans", "rows", "large", "large", "menu") });
            var before = kit.Context.ClientGalleries.Single();
            var (head, content, access) = (before.HeadVersion, before.ContentVersion, before.AccessVersion);

            var saved = await kit.Update(await kit.Current(gallery.Id) with { Design = null });

            Assert.Equal(new ClientGalleryDesign("frame", "cream", "lora-source-sans", "rows", "large", "large", "menu"), saved.Design);
            var after = kit.Context.ClientGalleries.Single();
            Assert.Equal((head, content, access), (after.HeadVersion, after.ContentVersion, after.AccessVersion));
        }

        [Fact]
        public async Task Changing_the_look_raises_the_heads_version_and_nothing_else_and_the_edge_is_told()
        {
            var (gallery, _) = await kit.Published();
            var before = kit.Context.ClientGalleries.Single();
            var (head, content, access) = (before.HeadVersion, before.ContentVersion, before.AccessVersion);

            var saved = await kit.Update(await kit.Current(gallery.Id) with { Design = new ClientGalleryDesign(Grid: "rows", Size: "large", Nav: "menu") });

            Assert.Equal(new ClientGalleryDesign("center", "light", "sans", "rows", "large", "regular", "menu"), saved.Design);
            var after = kit.Context.ClientGalleries.Single();
            Assert.Equal((head + 1, content, access), (after.HeadVersion, after.ContentVersion, after.AccessVersion));

            using var edge = JsonDocument.Parse(world.Edge.Values[$"gallery:test:{gallery.Slug}"]);
            Assert.Equal("""{"cover":"center","palette":"light","font":"sans","grid":"rows","size":"large","nav":"menu"}""",
                edge.RootElement.GetProperty("design").GetRawText());
            Assert.Equal(head + 1, edge.RootElement.GetProperty("version").GetInt32());

            // The same look again is no change
            await kit.Update(await kit.Current(gallery.Id));
            Assert.Equal(head + 1, kit.Context.ClientGalleries.Single().HeadVersion);
        }

        [Fact]
        public async Task The_detail_always_has_the_seven_keys()
        {
            await ClientGalleryUnchangedTests.SeedAsync(kit);

            var detail = await kit.Get(ClientGalleryUnchangedTests.GalleryId);

            using var json = JsonDocument.Parse(JsonSerializer.Serialize(detail, Web));
            Assert.Equal(["cover", "palette", "font", "grid", "size", "spacing", "nav"], json.RootElement.GetProperty("design").EnumerateObject().Select(p => p.Name));
            Assert.Equal(["requireEmail", "sharing", "watermark"], json.RootElement.GetProperty("privacy").EnumerateObject().Select(p => p.Name));
            Assert.False(json.RootElement.GetProperty("privacy").GetProperty("sharing").GetBoolean());
            Assert.False(json.RootElement.GetProperty("privacy").GetProperty("watermark").GetBoolean());
            Assert.False(json.RootElement.GetProperty("downloads").GetProperty("watermark").GetBoolean());
            Assert.Equal("""{"state":"off","done":0,"total":3}""", json.RootElement.GetProperty("watermark").GetRawText());
        }

        // ---- Sharing

        [Fact]
        public void Sharing_is_off_for_every_gallery_that_exists_and_on_for_one_made_now()
        {
            Assert.False(ClientGalleryPrivacy.FromJson("{}").Shares);
            Assert.False(ClientGalleryPrivacy.FromJson("""{"requireEmail":true}""").Shares);
            Assert.False(ClientGalleryPrivacy.Default.Shares);
            Assert.True(ClientGalleryPrivacy.ForNewGallery.Shares);
            Assert.False(ClientGalleryPrivacy.ForNewGallery.RequireEmail);

            // What a row from before holds is written back as it was when nothing is said about sharing
            Assert.Equal("""{"requireEmail":false}""", ClientGalleryPrivacy.Default.ToJson());
            Assert.Equal("""{"requireEmail":false,"sharing":true}""", ClientGalleryPrivacy.ForNewGallery.ToJson());
        }

        [Fact]
        public async Task A_new_gallery_has_the_Share_button_and_its_head_says_so()
        {
            var created = await kit.Create();
            Assert.True(created.Privacy.Sharing);

            await kit.SetStatus(created.Id, "published");
            var head = await kit.Head(created.Slug);

            Assert.True(head.Sharing);
            Assert.EndsWith(""","requiresEmail":false,"sharing":true}""", JsonSerializer.Serialize(head, Web));
            Assert.EndsWith(""","requiresEmail":false,"sharing":true}""", world.Edge.Values[$"gallery:test:{created.Slug}"]);
        }

        [Fact]
        public async Task Switching_sharing_raises_the_heads_version_and_a_head_without_it_means_off()
        {
            var (gallery, _) = await kit.Published();
            var version = kit.Context.ClientGalleries.Single().HeadVersion;
            Assert.True((await kit.Head(gallery.Slug)).Sharing);

            var off = await kit.Update(await kit.Current(gallery.Id) with { Privacy = new ClientGalleryPrivacy(false, false) });

            Assert.False(off.Privacy.Sharing);
            Assert.Equal(version + 1, kit.Context.ClientGalleries.Single().HeadVersion);
            Assert.DoesNotContain("sharing", world.Edge.Values[$"gallery:test:{gallery.Slug}"]);
            Assert.False((await kit.Head(gallery.Slug)).Sharing);

            // Off again is no change; on is one
            await kit.Update(await kit.Current(gallery.Id) with { Privacy = new ClientGalleryPrivacy(false, false) });
            Assert.Equal(version + 1, kit.Context.ClientGalleries.Single().HeadVersion);
            await kit.Update(await kit.Current(gallery.Id) with { Privacy = new ClientGalleryPrivacy(false, true) });
            Assert.Equal(version + 2, kit.Context.ClientGalleries.Single().HeadVersion);
            Assert.Contains("\"sharing\":true", world.Edge.Values[$"gallery:test:{gallery.Slug}"]);
        }

        [Fact]
        public async Task A_save_from_an_admin_app_that_has_never_heard_of_sharing_leaves_it_as_it_is()
        {
            var (gallery, _) = await kit.Published();
            var version = kit.Context.ClientGalleries.Single().HeadVersion;

            // What that app sends: { "requireEmail": false } and no "sharing" at all
            var old = JsonSerializer.Deserialize<ClientGalleryPrivacy>("""{"requireEmail":false}""", Web)!;
            var saved = await kit.Update(await kit.Current(gallery.Id) with { Privacy = old });

            Assert.True(saved.Privacy.Sharing);
            Assert.Equal(version, kit.Context.ClientGalleries.Single().HeadVersion);

            // And a save that sends no privacy at all
            saved = await kit.Update(await kit.Current(gallery.Id) with { Privacy = null });
            Assert.True(saved.Privacy.Sharing);
        }

        // ---- Languages

        [Fact]
        public void A_gallerys_language_is_one_of_the_eight_and_nothing_else()
        {
            Assert.Equal(["en", "es", "fr", "de", "it", "pt", "nl", "sv"], ClientGalleryLanguages.All);
            Assert.All(ClientGalleryLanguages.All, language => Assert.Empty(Errors(With(null, language))));

            string?[] others = ["", " en", "EN", "en-GB", "da", "english", "<b>", null];
            Assert.All(others, language => Assert.Equal(["Choose a language from the list."], Errors(With(null, language!))));
        }

        [Fact]
        public async Task A_language_change_reaches_the_head()
        {
            var (gallery, _) = await kit.Published();
            var version = kit.Context.ClientGalleries.Single().HeadVersion;

            await kit.Update(await kit.Current(gallery.Id) with { Language = "sv" });

            Assert.Equal("sv", (await kit.Head(gallery.Slug)).Language);
            Assert.Equal(version + 1, kit.Context.ClientGalleries.Single().HeadVersion);
        }

        // ---- Another site

        [Fact]
        public async Task Another_site_cannot_restyle_or_read_the_look_of_this_sites_gallery()
        {
            var (gallery, _) = await kit.Published();
            var other = GalleryKit.For(host, world, Other);
            var version = kit.Context.ClientGalleries.Single().HeadVersion;

            var command = await kit.Current(gallery.Id) with { Design = new ClientGalleryDesign("split", "black"), Privacy = new ClientGalleryPrivacy(false, false) };
            await Assert.ThrowsAsync<Application.Exceptions.NotFoundException>(() => other.Update(command));
            await Assert.ThrowsAsync<Application.Exceptions.NotFoundException>(() => other.Get(gallery.Id));
            await Assert.ThrowsAsync<Application.Exceptions.NotFoundException>(() => other.Head(gallery.Slug));

            var mine = await kit.Get(gallery.Id);
            Assert.Equal(ClientGalleryDesign.Default, mine.Design);
            Assert.True(mine.Privacy.Sharing);
            Assert.Equal(version, kit.Context.ClientGalleries.Single().HeadVersion);
        }
    }
}
