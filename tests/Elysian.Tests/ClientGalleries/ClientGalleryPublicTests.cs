using System.Text.Json;
using Elysian.Application.Exceptions;
using Elysian.Application.Features.ClientGalleries;
using Elysian.Application.Features.ClientGalleries.Commands;
using Elysian.Application.Features.ClientGalleries.Models;
using Elysian.Application.Features.ClientGalleries.Queries;
using Elysian.Domain.Constants;

namespace Elysian.Tests.ClientGalleries
{
    public sealed class ClientGalleryPublicTests : IDisposable
    {
        private static readonly JsonSerializerOptions HostJson = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

        private readonly TestHost host = new();
        private readonly GalleryWorld world = new();
        private readonly GalleryKit kit;

        public ClientGalleryPublicTests()
        {
            kit = GalleryKit.For(host, world);
        }

        public void Dispose() => host.Dispose();

        /// <summary>A published gallery with the code ABC234, one photo in Highlights</summary>
        private async Task<ClientGalleryDetailModel> Published(string? code = "ABC234")
        {
            var created = await kit.Create();
            await kit.AddReadyPhoto(created.Id, created.Sets[0].Id);
            await kit.Update(await kit.Current(created.Id) with { AccessCode = code });
            return await kit.SetStatus(created.Id, "published");
        }

        // ---- The head

        [Fact]
        public async Task A_draft_and_an_unknown_slug_have_no_head()
        {
            var draft = await kit.Create();

            await Assert.ThrowsAsync<NotFoundException>(() => kit.Head(draft.Slug));
            await Assert.ThrowsAsync<NotFoundException>(() => kit.Head("no-such-gallery"));
        }

        [Fact]
        public async Task An_archived_or_expired_gallery_still_has_a_head_for_the_edge_to_say_so_from()
        {
            var gallery = await Published();
            await kit.Update(await kit.Current(gallery.Id) with { ExpiresAt = world.Clock.Now.AddDays(-1) });

            var expired = await kit.Head(gallery.Slug);
            Assert.Equal(("published", world.Clock.Now.AddDays(-1).UtcDateTime), (expired.Status, expired.ExpiresAt!.Value));
            Assert.Equal(DateTimeKind.Utc, expired.ExpiresAt.Value.Kind);

            await kit.SetStatus(gallery.Id, "archived");
            Assert.Equal("archived", (await kit.Head(gallery.Slug)).Status);
        }

        [Fact]
        public async Task A_slug_is_found_however_it_is_typed()
        {
            var gallery = await Published();

            Assert.Equal(gallery.Id, (await kit.Head($" {gallery.Slug.ToUpperInvariant()} ")).GalleryId);
        }

        // ---- Getting in

        [Fact]
        public async Task The_right_code_gives_a_token_that_opens_the_photo_list()
        {
            var gallery = await Published();

            var locked = await kit.Media(gallery.Slug);
            Assert.Null(locked.List);
            Assert.Equal(["code"], locked.Requires);

            var entry = await kit.Enter(gallery.Slug, " abc234 ");
            Assert.True(entry.Granted);
            Assert.Equal(world.Clock.Now.AddDays(30), entry.ExpiresAt);

            var open = await kit.Media(gallery.Slug, entry.Token);
            Assert.Null(open.Requires);
            Assert.Single(open.List!.Media);
        }

        [Fact]
        public async Task A_wrong_code_is_refused_without_a_token_and_counted()
        {
            var gallery = await Published();

            var entry = await kit.Enter(gallery.Slug, "WRONG1");

            Assert.Equal((false, null, null), (entry.Granted, entry.Token, entry.ExpiresAt));
            var stored = host.Context.ClientGalleries.Single();
            Assert.Equal((1, world.Clock.Now), (stored.WrongCodeCount, stored.WrongCodeWindowStart!.Value));

            Assert.False((await kit.Enter(gallery.Slug, null)).Granted);
            Assert.False((await kit.Enter(gallery.Slug, "")).Granted);
            Assert.Equal(3, stored.WrongCodeCount);
        }

        [Fact]
        public async Task After_thirty_wrong_codes_in_an_hour_every_try_is_refused_even_the_right_one()
        {
            var gallery = await Published();
            for (var i = 0; i < 30; i++)
            {
                world.Clock.Now = world.Clock.Now.AddSeconds(10);
                Assert.False((await kit.Enter(gallery.Slug, $"GUESS{i}")).Granted);
            }
            var windowStart = host.Context.ClientGalleries.Single().WrongCodeWindowStart!.Value;

            var refused = await Assert.ThrowsAsync<TooManyRequestsException>(() => kit.Enter(gallery.Slug, "ABC234"));
            Assert.Equal(windowStart.AddHours(1), refused.RetryAt);
            Assert.Equal(30, host.Context.ClientGalleries.Single().WrongCodeCount);

            // Counted in the database: another instance of the host sees the same ceiling
            var (otherContext, otherAccessor) = host.AsTenant(TestHost.Tenant);
            await Assert.ThrowsAsync<TooManyRequestsException>(() => new GalleryKit(otherContext, otherAccessor, world).Enter(gallery.Slug, "ABC234"));

            // A visitor who is already in is not asked again, so is not locked out
            world.Clock.Now = windowStart.AddMinutes(59);
            await Assert.ThrowsAsync<TooManyRequestsException>(() => kit.Enter(gallery.Slug, "ABC234"));

            world.Clock.Now = windowStart.AddHours(1);
            Assert.True((await kit.Enter(gallery.Slug, "ABC234")).Granted);
        }

        [Fact]
        public async Task The_ceiling_is_the_configured_one()
        {
            world.Settings.WrongCodesPerHour = 2;
            var gallery = await Published();

            await kit.Enter(gallery.Slug, "NOPE11");
            await kit.Enter(gallery.Slug, "NOPE22");

            await Assert.ThrowsAsync<TooManyRequestsException>(() => kit.Enter(gallery.Slug, "NOPE33"));
        }

        [Fact]
        public async Task Changing_the_code_signs_the_visitor_out_and_clears_the_count()
        {
            var gallery = await Published();
            var entry = await kit.Enter(gallery.Slug, "ABC234");
            await kit.Enter(gallery.Slug, "WRONG1");

            await kit.Update(await kit.Current(gallery.Id) with { AccessCode = "NEW2345" });

            Assert.Equal(["code"], (await kit.Media(gallery.Slug, entry.Token)).Requires);
            Assert.False((await kit.Enter(gallery.Slug, "ABC234", entry.Token)).Granted);
            Assert.Equal(1, host.Context.ClientGalleries.Single().WrongCodeCount);
            Assert.True((await kit.Enter(gallery.Slug, "new2345")).Granted);
        }

        [Fact]
        public async Task A_visitor_who_comes_back_keeps_the_same_visitor_id()
        {
            var gallery = await Published();
            var first = await kit.Enter(gallery.Slug, "ABC234");
            var visitor = world.Tokens.Read("test", first.Token)!.VisitorId;

            world.Clock.Now = world.Clock.Now.AddDays(3);
            var again = await kit.Enter(gallery.Slug, null, first.Token);

            Assert.True(again.Granted);
            Assert.Equal(visitor, world.Tokens.Read("test", again.Token)!.VisitorId);
            Assert.Equal(world.Clock.Now.AddDays(30), again.ExpiresAt);

            // A stranger gets an id of their own
            var stranger = await kit.Enter(gallery.Slug, "ABC234");
            Assert.NotEqual(visitor, world.Tokens.Read("test", stranger.Token)!.VisitorId);
        }

        [Fact]
        public async Task A_token_for_one_gallery_does_not_open_another()
        {
            var first = await Published();
            var second = await Published("XYZ789");
            var entry = await kit.Enter(first.Slug, "ABC234");

            Assert.Equal(["code"], (await kit.Media(second.Slug, entry.Token)).Requires);
            Assert.False((await kit.Enter(second.Slug, null, entry.Token)).Granted);
        }

        [Fact]
        public async Task A_gallery_with_no_code_is_one_call_with_no_token()
        {
            var gallery = await Published(code: null);

            var result = await kit.Media(gallery.Slug);
            Assert.Single(result.List!.Media);

            // A stale or foreign token is simply ignored, and the visitor key isn't even needed
            world.Settings.VisitorTokenKey = null;
            Assert.NotNull((await kit.Media(gallery.Slug, "not.a-token")).List);
        }

        [Fact]
        public async Task Drafts_and_unknown_slugs_are_not_found_and_closed_galleries_are_gone()
        {
            var draft = await kit.Create();
            var expired = await Published();
            var archived = await Published();
            var entry = await kit.Enter(expired.Slug, "ABC234");
            await kit.Update(await kit.Current(expired.Id) with { ExpiresAt = world.Clock.Now });
            await kit.SetStatus(archived.Id, "archived");

            foreach (var slug in new[] { draft.Slug, "no-such-gallery" })
            {
                await Assert.ThrowsAsync<NotFoundException>(() => kit.Media(slug));
                await Assert.ThrowsAsync<NotFoundException>(() => kit.Enter(slug, draft.AccessCode));
            }
            foreach (var slug in new[] { expired.Slug, archived.Slug })
            {
                await Assert.ThrowsAsync<GoneException>(() => kit.Media(slug, entry.Token));
                var gone = await Assert.ThrowsAsync<GoneException>(() => kit.Enter(slug, "ABC234"));
                Assert.Equal("This gallery is no longer available.", gone.Message);
            }

            // A wrong code for a closed gallery is not counted: nothing is being guarded any more
            Assert.Equal(0, host.Context.ClientGalleries.Single(g => g.GalleryId == expired.Id).WrongCodeCount);
        }

        [Fact]
        public void Public_validators_refuse_what_cant_be_a_slug_or_a_token_without_asking_the_database()
        {
            Assert.All(new[] { typeof(GetClientGalleryHeadQueryValidator), typeof(EnterClientGalleryCommandValidator), typeof(GetClientGalleryMediaQueryValidator) },
                validator => Assert.Empty(validator.GetConstructors().Single().GetParameters()));

            Assert.False(new GetClientGalleryHeadQueryValidator().Validate(new GetClientGalleryHeadQuery("../etc")).IsValid);
            Assert.False(new GetClientGalleryMediaQueryValidator().Validate(new GetClientGalleryMediaQuery("a b")).IsValid);
            Assert.False(new GetClientGalleryMediaQueryValidator().Validate(new GetClientGalleryMediaQuery("smith", new string('a', 513))).IsValid);
            Assert.False(new EnterClientGalleryCommandValidator().Validate(new EnterClientGalleryCommand("smith", new string('A', 65))).IsValid);
            Assert.True(new EnterClientGalleryCommandValidator().Validate(new EnterClientGalleryCommand("k3n8vq2m7x", "abc234", null)).IsValid);
        }

        // ---- The photo list

        [Fact]
        public async Task The_photo_list_has_exactly_the_agreed_shape()
        {
            var created = await kit.Create();
            var highlights = created.Sets[0].Id;
            var ceremony = await kit.AddSet(created.Id, "Ceremony");
            await kit.UpdateSet(created.Id, ceremony.Id, "Ceremony", "At the lake");
            var first = await kit.AddReadyPhoto(created.Id, highlights, "DSC_0042.jpg");
            var second = await kit.AddReadyPhoto(created.Id, ceremony.Id, "DSC_0100.jpg", width: 1500, height: 1000);
            await kit.Update(await kit.Current(created.Id) with { AccessCode = null });
            await kit.SetStatus(created.Id, "published");

            var result = await kit.Media(created.Slug);
            var json = JsonSerializer.Serialize(result.List, HostJson);
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;

            Assert.Equal(["version", "base", "sign", "widths", "sets", "media"], root.EnumerateObject().Select(p => p.Name));
            Assert.Equal(host.Context.ClientGalleries.Single().ContentVersion, root.GetProperty("version").GetInt32());
            Assert.Equal($"https://images.example.com/galleries/test/{created.Id:D}", root.GetProperty("base").GetString());
            Assert.Matches("^e=[0-9]+&s=[A-Za-z0-9_-]{43}$", root.GetProperty("sign").GetString());
            Assert.Equal("[400,800,1280,2048]", root.GetProperty("widths").GetRawText());
            Assert.Equal(
                $$"""[{"id":"{{highlights:D}}","name":"Highlights","description":null},{"id":"{{ceremony.Id:D}}","name":"Ceremony","description":"At the lake"}]""",
                root.GetProperty("sets").GetRawText());

            // One array per photo: [id, index of its set, width, height, color, version, file name]
            Assert.Equal(
                $$"""[["{{first.MediaId:D}}",0,3000,2000,"#8a7f72",1,"DSC_0042.jpg"],["{{second.MediaId:D}}",1,1500,1000,"#8a7f72",1,"DSC_0100.jpg"]]""",
                root.GetProperty("media").GetRawText());

            // And it reads back, for a client written in C#
            var back = JsonSerializer.Deserialize<ClientGalleryMediaListModel>(json, HostJson)!;
            Assert.Equal(result.List!.Media, back.Media);
        }

        [Fact]
        public async Task Only_ready_photos_in_public_sets_are_listed_in_the_photographers_order()
        {
            var created = await kit.Create();
            var highlights = created.Sets[0].Id;
            var hidden = await kit.AddSet(created.Id, "Outtakes");
            var clientOnly = await kit.AddSet(created.Id, "Family");
            var ceremony = await kit.AddSet(created.Id, "Ceremony");
            await kit.UpdateSet(created.Id, hidden.Id, "Outtakes", visibility: "hidden");
            await kit.UpdateSet(created.Id, clientOnly.Id, "Family", visibility: "clientonly");

            var a = await kit.AddReadyPhoto(created.Id, highlights, "a.jpg");
            var b = await kit.AddReadyPhoto(created.Id, highlights, "b.jpg");
            var c = await kit.AddReadyPhoto(created.Id, ceremony.Id, "c.jpg");
            await kit.AddReadyPhoto(created.Id, hidden.Id, "outtake.jpg");
            await kit.AddReadyPhoto(created.Id, clientOnly.Id, "family.jpg");
            var hiddenPhoto = await kit.AddReadyPhoto(created.Id, highlights, "hidden.jpg");
            var privatePhoto = await kit.AddReadyPhoto(created.Id, highlights, "private.jpg");
            hiddenPhoto.IsHidden = true;
            privatePhoto.IsClientPrivate = true;
            await kit.Uploads(created.Id, highlights, new ClientGalleryUploadFile("uploading.jpg", 10));
            var failed = (await kit.Uploads(created.Id, highlights, new ClientGalleryUploadFile("failed.jpg", 10))).Uploads[0].MediaId;
            host.Context.ClientGalleryMedia.Single(m => m.MediaId == failed).Status = ClientGalleryMediaStatus.Failed;
            await host.Context.SaveChangesAsync();

            await kit.ReorderMedia(created.Id, highlights, b.MediaId, a.MediaId);
            await kit.ReorderSets(created.Id, ceremony.Id, highlights);
            await kit.Update(await kit.Current(created.Id) with { AccessCode = null });
            await kit.SetStatus(created.Id, "published");

            var list = (await kit.Media(created.Slug)).List!;

            Assert.Equal(["Ceremony", "Highlights"], list.Sets.Select(s => s.Name));
            Assert.Equal([(c.MediaId, 0), (b.MediaId, 1), (a.MediaId, 1)], list.Media.Select(m => (m.Id, m.Set)));
        }

        [Fact]
        public async Task The_list_is_named_by_an_etag_that_changes_with_the_content_and_with_the_days_signature()
        {
            var gallery = await Published(code: null);

            var first = await kit.Media(gallery.Slug);
            Assert.Matches("^\"[0-9a-f]{32}-[0-9]+-[0-9]+\"$", first.ETag);
            Assert.False(first.NotModified);

            var same = await kit.Media(gallery.Slug, ifNoneMatch: first.ETag);
            Assert.Equal((true, null, first.ETag), (same.NotModified, same.List, same.ETag));
            Assert.True((await kit.Media(gallery.Slug, ifNoneMatch: $"\"other\", {first.ETag}")).NotModified);

            // New content: a new list
            await kit.AddReadyPhoto(gallery.Id, gallery.Sets[0].Id);
            var changed = await kit.Media(gallery.Slug, ifNoneMatch: first.ETag);
            Assert.False(changed.NotModified);
            Assert.NotEqual(first.ETag, changed.ETag);
            Assert.Equal(2, changed.List!.Media.Count);

            // A new day: a new signature inside the list, so a new list
            world.Clock.Now = world.Clock.Now.AddDays(1);
            var tomorrow = await kit.Media(gallery.Slug, ifNoneMatch: changed.ETag);
            Assert.False(tomorrow.NotModified);
            Assert.NotEqual(changed.List.Sign, tomorrow.List!.Sign);
        }

        [Fact]
        public async Task A_visitor_who_isnt_in_learns_nothing_from_an_etag()
        {
            var gallery = await Published();
            var entry = await kit.Enter(gallery.Slug, "ABC234");
            var etag = (await kit.Media(gallery.Slug, entry.Token)).ETag;

            var locked = await kit.Media(gallery.Slug, null, etag);

            Assert.Equal((false, null, null), (locked.NotModified, locked.ETag, locked.List));
            Assert.Equal(["code"], locked.Requires);
        }

        [Fact]
        public void The_answers_the_host_turns_into_statuses_serialise_as_agreed()
        {
            Assert.Equal("""{"granted":true,"token":"t","expiresAt":"2027-01-01T00:00:00+00:00","requires":["email"]}""",
                JsonSerializer.Serialize(new ClientGalleryEntryResult(true, "t", new DateTimeOffset(2027, 1, 1, 0, 0, 0, TimeSpan.Zero), ["email"]), HostJson));
            Assert.Equal("email", ClientGalleryAccess.EmailGate);
            Assert.Equal("""["code"]""", JsonSerializer.Serialize(new ClientGalleryMediaResult(null, null, ["code"]).Requires, HostJson));
            Assert.Equal("code", ClientGalleryAccess.CodeGate);
        }
    }
}
