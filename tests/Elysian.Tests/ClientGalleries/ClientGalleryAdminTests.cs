using System.Text.Json;
using Elysian.Application.Exceptions;
using Elysian.Application.Features.ClientGalleries;
using Elysian.Application.Features.ClientGalleries.Commands;
using Elysian.Domain.Constants;
using Elysian.Domain.Data;
using Elysian.Domain.Platforms;
using Elysian.Domain.Security;

namespace Elysian.Tests.ClientGalleries
{
    public sealed class ClientGalleryAdminTests : IDisposable
    {
        private readonly TestHost host = new();
        private readonly GalleryWorld world = new();
        private readonly GalleryKit kit;

        public ClientGalleryAdminTests()
        {
            kit = GalleryKit.For(host, world);
        }

        public void Dispose() => host.Dispose();

        private static string HeadKey(string slug) => $"gallery:test:{slug}";

        // ---- Who may

        [Fact]
        public void Editors_and_owners_manage_client_galleries_and_nobody_else_does()
        {
            string[] delivery = [PolicyNames.DeliveryRead, PolicyNames.DeliveryWrite, PolicyNames.DeliveryDelete];

            Assert.Equal(("delivery.read", "delivery.write", "delivery.delete"), (delivery[0], delivery[1], delivery[2]));
            Assert.Subset(PolicyNames.GetDefaultPolicies([RoleNames.Editor]).ToHashSet(), delivery.ToHashSet());
            Assert.Subset(PolicyNames.GetDefaultPolicies([RoleNames.Owner]).ToHashSet(), delivery.ToHashSet());
            Assert.Empty(PolicyNames.GetDefaultPolicies([RoleNames.Authenticated]).Intersect(delivery));
        }

        [Fact]
        public void Every_admin_request_names_the_policy_its_route_needs_and_every_public_one_names_none()
        {
            var requests = typeof(CreateClientGalleryCommand).Assembly.GetTypes()
                .Where(t => t.Namespace?.StartsWith("Elysian.Application.Features.ClientGalleries") == true && typeof(MediatR.IBaseRequest).IsAssignableFrom(t))
                .ToDictionary(t => t.Name, t => t.GetCustomAttributes(typeof(AuthorizeAttribute), false).Cast<AuthorizeAttribute>().Select(a => a.Policy)
                    .Order().Aggregate((string?)null, (all, p) => all == null ? p : $"{all}+{p}"));

            // Copying to the portfolio reads the gallery and writes the website's photos: both are required
            Assert.Equal($"{PolicyNames.DeliveryRead}+{PolicyNames.PhotoWrite}", requests["CopyClientGalleryMediaToPortfolioCommand"]);
            requests.Remove("CopyClientGalleryMediaToPortfolioCommand");
            Assert.DoesNotContain(requests.Values, p => p?.Contains('+') == true);

            var open = requests.Where(r => r.Value == null).Select(r => r.Key).Order().ToList();
            Assert.Equal(
            [
                "AddClientGalleryCommentCommand", "ChangeClientGalleryFavoritesCommand", "CreateClientGalleryFavoriteListCommand", "EditClientGalleryCommentCommand",
                "EnterClientGalleryCommand", "EnterClientGalleryPinCommand", "GetClientGalleryArchiveQuery", "GetClientGalleryCommentsQuery",
                "GetClientGalleryFavoritesQuery",
                // The Worker's read of a shared folder's page when the edge has no copy
                "GetClientGalleryFolderQuery",
                "GetClientGalleryHeadQuery", "GetClientGalleryMediaQuery",
                // Sent by the Worker alone, with the token from a preview's address; not in PUBLIC_API, so a browser gets 404
                "GetClientGalleryPreviewQuery",
                // Sent by the host's queue and timer, never from a route
                "ProcessClientGalleryCopyCommand", "ProcessClientGalleryMediaCommand", "QueueClientGalleryRemindersCommand",
                "RegisterClientGalleryVisitorCommand", "RemoveClientGalleryCommentCommand", "RemoveClientGalleryFavoriteListCommand",
                "RenameClientGalleryFavoriteListCommand", "RequestClientGalleryArchiveCommand", "RequestClientGalleryArchiveLinksCommand",
                "RequestClientGalleryContactCodeCommand", "RequestClientGalleryDownloadCommand",
                "RunClientGalleryJobCommand", "RunClientGalleryNightlyCommand", "SendClientGalleryDigestCommand", "SendDueClientGalleryEmailsCommand",
                "SetClientGalleryFavoriteNoteCommand",
                "SubmitClientGalleryFavoriteListCommand", "SweepClientGalleryUploadsCommand",
                "VerifyClientGalleryContactCommand", "VisitClientGalleryCommand",
            ], open);

            Assert.All(requests.Where(r => r.Key.StartsWith("Get") && r.Value != null), r => Assert.Equal(PolicyNames.DeliveryRead, r.Value));
            Assert.All(requests.Where(r => r.Key.StartsWith("Delete")), r => Assert.Equal(PolicyNames.DeliveryDelete, r.Value));
            Assert.All(requests.Where(r => !r.Key.StartsWith("Get") && !r.Key.StartsWith("Delete") && r.Value != null), r => Assert.Equal(PolicyNames.DeliveryWrite, r.Value));
        }

        [Fact]
        public void The_module_is_known_and_comes_with_the_Pro_plan_alone()
        {
            Assert.Contains(ModuleNames.Delivery, ModuleNames.All);
            Assert.Equal("delivery", ModuleNames.Delivery);
            Assert.Equal(ModuleNames.Delivery, Application.Behaviors.RequestModules.For(typeof(CreateClientGalleryCommand)));
            Assert.Equal(ModuleNames.Delivery, Application.Behaviors.RequestModules.For(typeof(Application.Features.ClientGalleries.Queries.GetClientGalleryMediaQuery)));

            Assert.DoesNotContain(ModuleNames.Delivery, PlatformCatalog.Photography.IncludedModules);
            // The platform owner can still give it to a photography site on another plan
            Assert.True(PlatformCatalog.Photography.Offers(ModuleNames.Delivery));
            Assert.Equal(SitePlanCatalog.Pro, Assert.Single(SitePlanCatalog.All, plan => plan.Modules.Contains(ModuleNames.Delivery)));
        }

        // ---- Creating

        [Fact]
        public async Task A_new_gallery_starts_safe_without_the_photographer_choosing_anything()
        {
            var created = await kit.Create("  Smith Wedding ", new DateOnly(2026, 10, 3));

            Assert.Equal(("Smith Wedding", "draft", new DateOnly(2026, 10, 3)), (created.Title, created.Status, created.EventDate!.Value));
            Assert.True(ClientGallerySlugs.IsValid(created.Slug));
            Assert.Equal(10, created.Slug.Length);
            Assert.Equal(6, created.AccessCode!.Length);
            Assert.Equal(world.Clock.Now.AddDays(90), created.ExpiresAt);
            Assert.Equal("en", created.Language);
            Assert.Equal(new ClientGalleryDesign("center", "light", "sans", "masonry"), created.Design);
            Assert.Null(created.Cover);

            var set = Assert.Single(created.Sets);
            Assert.Equal(("Highlights", "public", true, 0), (set.Name, set.Visibility, set.CanDownload, set.Photos));

            // Nothing is told to the edge about a draft
            Assert.Empty(world.Edge.Values);
            Assert.Empty(world.Queue.Sent);
        }

        [Fact]
        public async Task A_gallery_made_with_no_default_expiry_never_expires()
        {
            world.Settings.DefaultExpiryDays = 0;

            Assert.Null((await kit.Create()).ExpiresAt);
        }

        [Fact]
        public async Task The_public_link_is_on_the_sites_primary_address()
        {
            var created = await kit.Create();
            Assert.Null(created.PublicUrl);

            host.Context.TenantDomains.Add(new TenantDomain { Host = "a-first.framenice.com", Kind = TenantDomainKinds.Subdomain, Status = TenantDomainStatuses.Active });
            host.Context.TenantDomains.Add(new TenantDomain { Host = "www.smithphoto.com", Kind = TenantDomainKinds.Custom, Status = TenantDomainStatuses.Active, IsPrimary = true });
            await host.Context.SaveChangesAsync();

            Assert.Equal($"https://www.smithphoto.com/g/{created.Slug}", (await kit.Get(created.Id)).PublicUrl);
        }

        [Theory]
        [InlineData("")]
        [InlineData("   ")]
        public void A_gallery_needs_a_title(string title)
        {
            var result = new CreateClientGalleryCommandValidator().Validate(new CreateClientGalleryCommand(title));

            Assert.Equal("Give the gallery a title.", Assert.Single(result.Errors).ErrorMessage);
            Assert.False(new CreateClientGalleryCommandValidator().Validate(new CreateClientGalleryCommand(new string('a', 161))).IsValid);
        }

        // ---- Changing

        [Fact]
        public async Task Publishing_writes_the_head_to_the_edge_and_unpublishing_removes_it()
        {
            var created = await kit.Create();

            var published = await kit.SetStatus(created.Id, "published");
            Assert.Equal("published", published.Status);
            Assert.Equal(world.Clock.Now, published.PublishedAt);
            Assert.Contains(HeadKey(created.Slug), world.Edge.Values.Keys);

            var archived = await kit.SetStatus(created.Id, "Archived");
            Assert.Equal("archived", archived.Status);
            Assert.Contains("\"status\":\"archived\"", world.Edge.Values[HeadKey(created.Slug)]);

            await kit.SetStatus(created.Id, "draft");
            Assert.Empty(world.Edge.Values);

            // First published stays the first time
            world.Clock.Now = world.Clock.Now.AddDays(1);
            Assert.Equal(published.PublishedAt, (await kit.SetStatus(created.Id, "published")).PublishedAt);
        }

        [Fact]
        public void A_status_is_one_of_three()
        {
            var validator = new SetClientGalleryStatusCommandValidator();

            Assert.All(new[] { "draft", "published", "archived", "Published" }, s => Assert.True(validator.Validate(new SetClientGalleryStatusCommand(Guid.NewGuid(), s)).IsValid));
            Assert.All(new[] { "", "live", "1", null }, s => Assert.False(validator.Validate(new SetClientGalleryStatusCommand(Guid.NewGuid(), s!)).IsValid));
        }

        [Fact]
        public async Task The_head_at_the_edge_has_exactly_the_agreed_shape()
        {
            var created = await kit.Create("Smith Wedding", new DateOnly(2026, 10, 3));
            var photo = await kit.AddReadyPhoto(created.Id, created.Sets[0].Id);
            await kit.Update(await kit.Current(created.Id) with
            {
                Slug = "k3n8vq2m7x", ExpiresAt = new DateTimeOffset(2027, 1, 1, 0, 0, 0, TimeSpan.Zero), AccessCode = "ABC234",
                CoverMediaId = photo.MediaId, CoverFocusX = 0.5, CoverFocusY = 0.4,
            });
            await kit.SetStatus(created.Id, "published");

            var json = world.Edge.Values["gallery:test:k3n8vq2m7x"];
            using var head = JsonDocument.Parse(json);
            var root = head.RootElement;

            Assert.Equal(
                // "sharing" is there because a gallery made now has the Share button; one made before has no such key
                ["tenant", "slug", "galleryId", "version", "status", "title", "eventDate", "expiresAt", "language", "requiresCode", "cover", "design", "requiresEmail", "sharing"],
                root.EnumerateObject().Select(p => p.Name));
            Assert.Equal("test", root.GetProperty("tenant").GetString());
            Assert.Equal(created.Id.ToString("D"), root.GetProperty("galleryId").GetString());
            Assert.Equal("published", root.GetProperty("status").GetString());
            Assert.Equal("Smith Wedding", root.GetProperty("title").GetString());
            Assert.Equal("2026-10-03", root.GetProperty("eventDate").GetString());
            Assert.Equal("2027-01-01T00:00:00Z", root.GetProperty("expiresAt").GetString());
            Assert.Equal("en", root.GetProperty("language").GetString());
            Assert.True(root.GetProperty("requiresCode").GetBoolean());
            Assert.True(root.GetProperty("version").GetInt32() > 1);

            var cover = root.GetProperty("cover");
            Assert.Equal(["base", "widths", "width", "height", "focusX", "focusY", "color"], cover.EnumerateObject().Select(p => p.Name));
            Assert.Equal($"https://images.example.com/galleries/test/{created.Id:D}/cover-v1", cover.GetProperty("base").GetString());
            Assert.Equal([800, 1280, 2048], cover.GetProperty("widths").EnumerateArray().Select(w => w.GetInt32()));
            Assert.Equal((3000, 2000, 0.5, 0.4, "#8a7f72"), (cover.GetProperty("width").GetInt32(), cover.GetProperty("height").GetInt32(),
                cover.GetProperty("focusX").GetDouble(), cover.GetProperty("focusY").GetDouble(), cover.GetProperty("color").GetString()));

            Assert.Equal("""{"cover":"center","palette":"light","font":"sans","grid":"masonry"}""", root.GetProperty("design").GetRawText());

            // The code itself never leaves the backend
            Assert.DoesNotContain("ABC234", json);

            // The backend answers the same document when the edge has none
            Assert.Equal(json, JsonSerializer.Serialize(await kit.Head("k3n8vq2m7x"), new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        }

        [Fact]
        public async Task A_gallery_with_no_cover_and_no_dates_says_so_with_nulls()
        {
            var created = await kit.Create();
            await kit.Update(await kit.Current(created.Id) with { ExpiresAt = null, AccessCode = null });
            await kit.SetStatus(created.Id, "published");

            using var head = JsonDocument.Parse(world.Edge.Values[HeadKey(created.Slug)]);
            Assert.Equal(JsonValueKind.Null, head.RootElement.GetProperty("cover").ValueKind);
            Assert.Equal(JsonValueKind.Null, head.RootElement.GetProperty("eventDate").ValueKind);
            Assert.Equal(JsonValueKind.Null, head.RootElement.GetProperty("expiresAt").ValueKind);
            Assert.False(head.RootElement.GetProperty("requiresCode").GetBoolean());
        }

        [Fact]
        public async Task Changing_what_the_cover_screen_shows_raises_the_head_version_and_republishes()
        {
            var created = await kit.Create();
            await kit.SetStatus(created.Id, "published");
            int Version() => JsonDocument.Parse(world.Edge.Values[HeadKey(created.Slug)]).RootElement.GetProperty("version").GetInt32();
            var before = Version();

            await kit.Update(await kit.Current(created.Id) with { Title = "Smith & Jones" });
            Assert.Equal(before + 1, Version());

            await kit.Update(await kit.Current(created.Id) with { EventDate = new DateOnly(2026, 10, 3) });
            await kit.Update(await kit.Current(created.Id) with { ExpiresAt = world.Clock.Now.AddDays(10) });
            await kit.Update(await kit.Current(created.Id) with { Design = new ClientGalleryDesign(Palette: "dark") });
            Assert.Equal(before + 4, Version());
            Assert.Contains("\"palette\":\"dark\"", world.Edge.Values[HeadKey(created.Slug)]);

            // Saving with nothing changed changes nothing
            await kit.Update(await kit.Current(created.Id));
            Assert.Equal(before + 4, Version());
        }

        [Fact]
        public async Task Changing_the_code_signs_visitors_out_and_only_its_presence_reaches_the_edge()
        {
            var created = await kit.Create();
            await kit.SetStatus(created.Id, "published");
            var gallery = host.Context.ClientGalleries.Single();
            var (access, head) = (gallery.AccessVersion, gallery.HeadVersion);

            var updated = await kit.Update(await kit.Current(created.Id) with { AccessCode = " smith-2026 " });
            Assert.Equal("SMITH-2026", updated.AccessCode);
            Assert.Equal((access + 1, head), (gallery.AccessVersion, gallery.HeadVersion));

            // Taking the code away changes what the cover screen asks for
            await kit.Update(await kit.Current(created.Id) with { AccessCode = "" });
            Assert.Null(gallery.AccessCode);
            Assert.Equal((access + 2, head + 1), (gallery.AccessVersion, gallery.HeadVersion));
            Assert.Contains("\"requiresCode\":false", world.Edge.Values[HeadKey(created.Slug)]);
        }

        [Fact]
        public async Task Changing_the_slug_moves_the_gallery_and_the_old_address_stops_answering()
        {
            var created = await kit.Create();
            await kit.SetStatus(created.Id, "published");

            var updated = await kit.Update(await kit.Current(created.Id) with { Slug = " Smith-Wedding " });

            Assert.Equal("smith-wedding", updated.Slug);
            Assert.Equal([HeadKey("smith-wedding")], world.Edge.Values.Keys);
            await Assert.ThrowsAsync<NotFoundException>(() => kit.Head(created.Slug));
        }

        [Fact]
        public async Task A_slug_another_gallery_has_is_refused_but_a_deleted_gallerys_is_free_again()
        {
            var first = await kit.Create("First");
            var second = await kit.Create("Second");

            var taken = await Assert.ThrowsAsync<ConflictException>(async () => await kit.Update(await kit.Current(second.Id) with { Slug = first.Slug }));
            Assert.Equal("Another gallery already uses that link. Choose a different one.", taken.Message);

            await kit.Delete(first.Id);
            Assert.Equal(first.Slug, (await kit.Update(await kit.Current(second.Id) with { Slug = first.Slug })).Slug);
        }

        [Fact]
        public async Task If_the_edge_cant_be_told_an_address_is_gone_nothing_changes()
        {
            var created = await kit.Create();
            await kit.SetStatus(created.Id, "published");
            world.Edge.Broken = true;

            await Assert.ThrowsAsync<InvalidOperationException>(async () => await kit.Update(await kit.Current(created.Id) with { Slug = "new-address" }));
            await Assert.ThrowsAsync<InvalidOperationException>(() => kit.SetStatus(created.Id, "draft"));
            await Assert.ThrowsAsync<InvalidOperationException>(() => kit.Delete(created.Id));

            using var fresh = host.OtherContext();
            var stored = fresh.ClientGalleries.Single();
            Assert.Equal((created.Slug, ClientGalleryStatus.Published), (stored.Slug, stored.Status));
            Assert.Empty(world.Queue.Sent);
        }

        [Fact]
        public async Task A_save_succeeds_when_the_edge_cant_be_written_and_the_write_is_queued_again()
        {
            var created = await kit.Create();
            await kit.SetStatus(created.Id, "published");
            var before = world.Edge.Values[HeadKey(created.Slug)];
            world.Edge.Broken = true;

            var updated = await kit.Update(await kit.Current(created.Id) with { Title = "A new title" });

            Assert.Equal("A new title", updated.Title);
            Assert.Equal(before, world.Edge.Values[HeadKey(created.Slug)]);
            var (message, delay) = Assert.Single(world.Queue.Sent);
            Assert.Equal(("test", "publish-head", created.Id, ClientGalleryHeads.RetryAfter), (message.Tenant, message.Job, message.GalleryId, delay!.Value));

            // The queued job writes the head as it is by then
            world.Edge.Broken = false;
            Assert.Equal("Published", await kit.Run(message));
            Assert.Contains("A new title", world.Edge.Values[HeadKey(created.Slug)]);
        }

        [Fact]
        public async Task A_host_with_no_edge_store_publishes_nothing_and_fails_nothing()
        {
            world.Edge.IsConfigured = false;
            var created = await kit.Create();

            Assert.Equal("published", (await kit.SetStatus(created.Id, "published")).Status);
            await kit.Update(await kit.Current(created.Id) with { Slug = "moved" });
            await kit.Delete(created.Id);

            Assert.Empty(world.Edge.Values);
            Assert.DoesNotContain(world.Queue.Sent, s => s.Message.Job == "publish-head");
        }

        [Theory]
        [InlineData("Smith", "ab", "ABC234", "en", 0.5, "link")]
        [InlineData("Smith", "smith", "AB", "en", 0.5, "access code")]
        [InlineData("Smith", "smith", "ABC234", "english", 0.5, "language")]
        [InlineData("Smith", "smith", "ABC234", "en", 1.5, "focal point")]
        [InlineData(" ", "smith", "ABC234", "en", 0.5, "title")]
        public void What_is_wrong_with_a_gallerys_details_is_said_in_plain_words(string title, string slug, string code, string language, double focus, string expected)
        {
            var command = new UpdateClientGalleryCommand(Guid.NewGuid(), title, slug, null, null, code, language, null, focus, 0.5);

            var result = new UpdateClientGalleryCommandValidator().Validate(command);

            Assert.Contains(expected, Assert.Single(result.Errors).ErrorMessage);
        }

        [Fact]
        public void A_looks_values_are_keys_from_the_fixed_lists_and_nothing_else()
        {
            var command = new UpdateClientGalleryCommand(Guid.NewGuid(), "Smith", "smith", null, null, null, Design: new ClientGalleryDesign(Cover: "<script>"));

            Assert.Equal("Choose a cover layout from the list.", Assert.Single(new UpdateClientGalleryCommandValidator().Validate(command).Errors).ErrorMessage);
            // A well-formed key that is not on a list is refused too: it used to be saved and drawn as the default
            Assert.False(new UpdateClientGalleryCommandValidator().Validate(command with { Design = new ClientGalleryDesign("none", "dark", "serif", "grid") }).IsValid);
            Assert.True(new UpdateClientGalleryCommandValidator().Validate(command with { Design = new ClientGalleryDesign("split", "dark", "jost", "rows") }).IsValid);
        }

        // ---- The cover

        [Fact]
        public async Task Choosing_a_cover_copies_that_photos_display_sizes_to_a_new_cover_address()
        {
            var created = await kit.Create();
            var set = created.Sets[0].Id;
            var wide = await kit.AddReadyPhoto(created.Id, set);
            var narrow = await kit.AddReadyPhoto(created.Id, set, "narrow.jpg", width: 1500, height: 1000);
            string Cover(int version, int width) => ClientGalleryPaths.Cover("test", created.Id, version, width);

            var first = await kit.Update(await kit.Current(created.Id) with { CoverMediaId = wide.MediaId });
            Assert.Equal([800, 1280, 2048], first.Cover!.Widths);
            Assert.All(new[] { 800, 1280, 2048 }, w => Assert.Equal(w, world.Storage.Media[Cover(1, w)].Content.Length));

            // A narrower photo: its cover is never wider than it is
            var second = await kit.Update(await kit.Current(created.Id) with { CoverMediaId = narrow.MediaId, CoverFocusY = 0.2 });
            Assert.Equal([800, 1280, 1500], second.Cover!.Widths);
            Assert.EndsWith("/cover-v2", second.Cover.Base);
            Assert.Equal((1500, 1000, 0.2), (second.Cover.Width, second.Cover.Height, second.Cover.FocusY));
            Assert.Contains(Cover(2, 1500), world.Storage.Media.Keys);

            // Moving the focal point keeps the same files
            var third = await kit.Update(await kit.Current(created.Id) with { CoverFocusX = 0.1 });
            Assert.EndsWith("/cover-v2", third.Cover!.Base);

            // The old cover's files go later, once nothing points at them
            var cleanups = world.Queue.Sent.Where(s => s.Message.Job == "delete-covers").ToList();
            Assert.Equal(2, cleanups.Count);
            Assert.All(cleanups, c => Assert.Equal(ClientGalleryHeads.CoverCleanupAfter, c.Delay));
            Assert.Contains(Cover(1, 800), world.Storage.Media.Keys);
        }

        [Fact]
        public async Task A_cover_must_be_a_finished_photo_of_the_same_gallery()
        {
            var created = await kit.Create();
            var other = await kit.Create("Another");
            var elsewhere = await kit.AddReadyPhoto(other.Id, other.Sets[0].Id);
            var uploading = (await kit.Uploads(created.Id, created.Sets[0].Id, new ClientGalleryUploadFile("a.jpg", 10))).Uploads[0].MediaId;

            foreach (var id in new[] { elsewhere.MediaId, uploading, Guid.NewGuid() })
            {
                await Assert.ThrowsAsync<ConflictException>(async () => await kit.Update(await kit.Current(created.Id) with { CoverMediaId = id }));
            }
            Assert.DoesNotContain(world.Storage.Media.Keys, k => k.Contains("/cover-"));
        }

        // ---- Sets

        [Fact]
        public async Task Sets_are_added_at_the_end_renamed_and_put_in_order()
        {
            var created = await kit.Create();
            var highlights = created.Sets[0].Id;
            var ceremony = await kit.AddSet(created.Id, " Ceremony ");
            var party = await kit.AddSet(created.Id, "Party");
            Assert.Equal(("Ceremony", 1, 2), (ceremony.Name, ceremony.SortOrder, party.SortOrder));

            var renamed = await kit.UpdateSet(created.Id, party.Id, "Reception", " After dark ", "hidden");
            Assert.Equal(("Reception", "After dark", "hidden"), (renamed.Name, renamed.Description, renamed.Visibility));

            // A set left out keeps its place after the ones named
            await kit.ReorderSets(created.Id, party.Id, highlights);
            Assert.Equal(["Reception", "Highlights", "Ceremony"], (await kit.Get(created.Id)).Sets.Select(s => s.Name));
        }

        [Fact]
        public async Task Deleting_a_set_deletes_its_photos_and_a_gallery_keeps_its_last_set()
        {
            var created = await kit.Create();
            var highlights = created.Sets[0].Id;
            var ceremony = await kit.AddSet(created.Id, "Ceremony");
            var kept = await kit.AddReadyPhoto(created.Id, highlights);
            var gone = await kit.AddReadyPhoto(created.Id, ceremony.Id);
            var stored = host.Context.ClientGalleries.Single().StoredBytes;

            Assert.True(await kit.DeleteSet(created.Id, ceremony.Id));

            var after = await kit.Get(created.Id);
            Assert.Equal(["Highlights"], after.Sets.Select(s => s.Name));
            Assert.Equal(1, after.Photos);
            Assert.Equal(stored - gone.OriginalSize - gone.DerivedSize, after.StoredBytes);
            Assert.Equal([gone.MediaId], world.Queue.Of("delete-media").Select(m => m.MediaId!.Value));
            Assert.Equal([kept.MediaId], (await kit.AdminMedia(created.Id)).Media.Select(m => m.Id));

            var last = await Assert.ThrowsAsync<ConflictException>(() => kit.DeleteSet(created.Id, highlights));
            Assert.Contains("at least one set", last.Message);
        }

        // ---- Uploads

        [Fact]
        public async Task A_batch_of_uploads_gets_a_row_and_a_write_only_link_each_at_the_end_of_the_set()
        {
            var created = await kit.Create();
            var set = created.Sets[0].Id;
            await kit.AddReadyPhoto(created.Id, set);

            var batch = await kit.Uploads(created.Id, set, new ClientGalleryUploadFile("DSC_0001.JPG", 4_000_000), new ClientGalleryUploadFile("still.gif", 1000));

            Assert.Equal(2, batch.Uploads.Count);
            var rows = host.Context.ClientGalleryMedia.Where(m => m.Status == ClientGalleryMediaStatus.Uploading).OrderBy(m => m.SortOrder).ToList();
            Assert.Equal(batch.Uploads.Select(u => u.MediaId), rows.Select(r => r.MediaId));
            Assert.Equal([1, 2], rows.Select(r => r.SortOrder));
            Assert.Equal((4_000_000L, 0L, "Photo"), (rows[0].DeclaredSize, rows[0].OriginalSize, rows[0].MediaType));
            Assert.Equal($"test/{created.Id:D}/{rows[0].MediaId:D}/original.jpg", rows[0].OriginalBlobName);
            Assert.EndsWith("/original.gif", rows[1].OriginalBlobName);
            Assert.All(batch.Uploads.Zip(rows), pair => Assert.Equal($"https://storage.example.com/gallery-originals/{pair.Second.OriginalBlobName}?sig=write-only", pair.First.UploadUrl));

            // Shown to the photographer as on their way, at the size the browser gave
            var listed = (await kit.AdminMedia(created.Id)).Media.Last();
            Assert.Equal(("still.gif", 1000L, "uploading"), (listed.FileName, listed.Size, listed.Status));
        }

        [Fact]
        public void A_batch_is_one_to_fifty_photos_of_a_kind_and_size_that_can_be_uploaded()
        {
            var validator = new CreateClientGalleryUploadsCommandValidator(world.Options);
            CreateClientGalleryUploadsCommand Batch(params ClientGalleryUploadFile[] files) => new(Guid.NewGuid(), Guid.NewGuid(), [.. files]);
            string Error(CreateClientGalleryUploadsCommand command) => Assert.Single(validator.Validate(command).Errors).ErrorMessage;

            Assert.True(validator.Validate(Batch([.. Enumerable.Range(0, 50).Select(i => new ClientGalleryUploadFile($"{i}.jpg", 100L * 1024 * 1024))])).IsValid);
            Assert.Equal("Up to 50 photos can be started at a time.", Error(Batch([.. Enumerable.Range(0, 51).Select(i => new ClientGalleryUploadFile($"{i}.jpg", 1))])));
            Assert.Equal("Choose at least one photo to upload.", Error(Batch()));
            Assert.Equal("clip.mp4 can't be uploaded. Photos must be .jpg, .jpeg, .png, .tif, .tiff, .webp, .gif files.", Error(Batch(new ClientGalleryUploadFile("clip.mp4", 1))));
            Assert.Equal("IMG_1.heic can't be uploaded. Photos must be .jpg, .jpeg, .png, .tif, .tiff, .webp, .gif files.", Error(Batch(new ClientGalleryUploadFile("IMG_1.heic", 1))));
            Assert.Equal("big.jpg is larger than 100 MB.", Error(Batch(new ClientGalleryUploadFile("big.jpg", 100L * 1024 * 1024 + 1))));
            Assert.Equal("empty.jpg is empty.", Error(Batch(new ClientGalleryUploadFile("empty.jpg", 0))));
        }

        [Fact]
        public async Task A_batch_that_doesnt_fit_in_the_allowance_is_refused_whole()
        {
            var limited = kit.With(TestHost.Tenant with { Runtime = RuntimeNames.Cloud, DeliveryQuotaGb = 1 });
            var created = await limited.Create();
            var set = created.Sets[0].Id;
            const long half = 512L * 1024 * 1024;
            const long file = 300L * 1024 * 1024;
            host.Context.ClientGalleries.Single().StoredBytes = half;
            await host.Context.SaveChangesAsync();

            // Two files of 300 MB each would go over: neither gets a row or a link
            var refused = await Assert.ThrowsAsync<ConflictException>(() => limited.Uploads(created.Id, set,
                new ClientGalleryUploadFile("a.jpg", file), new ClientGalleryUploadFile("b.jpg", file)));
            Assert.Equal("Your client galleries have used 512 MB of their 1 GB, so this upload doesn't fit. Delete galleries you no longer need, or ask for more space.", refused.Message);
            Assert.Empty(host.Context.ClientGalleryMedia);
            Assert.Empty(world.Storage.UploadLinks);

            // What is still on its way holds its room
            await limited.Uploads(created.Id, set, new ClientGalleryUploadFile("a.jpg", file));
            await Assert.ThrowsAsync<ConflictException>(() => limited.Uploads(created.Id, set, new ClientGalleryUploadFile("b.jpg", file)));

            var storage = await limited.Storage();
            Assert.Equal((half + file, 1024L * 1024 * 1024, 1), (storage.UsedBytes, storage.LimitBytes!.Value, storage.Galleries));
        }

        [Fact]
        public async Task The_allowance_is_the_platforms_100_gb_unless_the_site_has_its_own_and_a_custom_site_has_none()
        {
            var cloud = TestHost.Tenant with { Runtime = RuntimeNames.Cloud };

            Assert.Equal(100L * 1024 * 1024 * 1024, kit.With(cloud).Quota.DeliveryLimitBytes());
            Assert.Equal(500L * 1024 * 1024 * 1024, kit.With(cloud with { DeliveryQuotaGb = 500 }).Quota.DeliveryLimitBytes());
            Assert.Null(kit.With(TestHost.Tenant with { Runtime = RuntimeNames.Custom, DeliveryQuotaGb = 5 }).Quota.DeliveryLimitBytes());

            // Apart from the site's own photos: neither counts against the other
            Assert.Equal(25L * 1024 * 1024 * 1024, kit.With(cloud with { DeliveryQuotaGb = 500 }).Quota.LimitBytes());
            host.Context.Photos.Add(new Photo { PhotoId = Guid.NewGuid(), Category = "weddings", OriginalFileName = "a.jpg", OriginalBlobName = "test/a/original.jpg", OriginalFileSize = 999 });
            await host.Context.SaveChangesAsync();
            Assert.Equal(0, (await kit.With(cloud).Storage()).UsedBytes);
            Assert.Equal(999, (await kit.With(cloud).Quota.UsageAsync(default)).UsedBytes);
        }

        [Fact]
        public async Task Finished_uploads_are_queued_once_each_and_only_if_they_are_waiting_in_this_gallery()
        {
            var created = await kit.Create();
            var other = await kit.Create("Another");
            var set = created.Sets[0].Id;
            var ready = await kit.AddReadyPhoto(created.Id, set);
            var waiting = (await kit.Uploads(created.Id, set, new ClientGalleryUploadFile("a.jpg", 10), new ClientGalleryUploadFile("b.jpg", 10))).Uploads;
            var elsewhere = (await kit.Uploads(other.Id, other.Sets[0].Id, new ClientGalleryUploadFile("c.jpg", 10))).Uploads[0].MediaId;
            host.Context.ClientGalleryMedia.Single(m => m.MediaId == waiting[1].MediaId).Status = ClientGalleryMediaStatus.Failed;
            await host.Context.SaveChangesAsync();

            var queued = await kit.Finished(created.Id, waiting[0].MediaId, waiting[1].MediaId, ready.MediaId, elsewhere, Guid.NewGuid());

            Assert.Equal(2, queued);
            var messages = world.Queue.Of("process");
            Assert.Equal(waiting.Select(w => w.MediaId).Order(), messages.Select(m => m.MediaId!.Value).Order());
            Assert.All(messages, m => Assert.Equal(("test", created.Id), (m.Tenant, m.GalleryId)));
        }

        // ---- Photos

        [Fact]
        public async Task Photos_are_put_in_order_and_can_move_to_another_set_of_the_same_gallery()
        {
            var created = await kit.Create();
            var other = await kit.Create("Another");
            var highlights = created.Sets[0].Id;
            var ceremony = (await kit.AddSet(created.Id, "Ceremony")).Id;
            var a = await kit.AddReadyPhoto(created.Id, highlights, "a.jpg");
            await kit.AddReadyPhoto(created.Id, highlights, "b.jpg");
            var c = await kit.AddReadyPhoto(created.Id, highlights, "c.jpg");
            var d = await kit.AddReadyPhoto(created.Id, ceremony, "d.jpg");
            var foreign = await kit.AddReadyPhoto(other.Id, other.Sets[0].Id, "x.jpg");
            var version = host.Context.ClientGalleries.Single(g => g.GalleryId == created.Id).ContentVersion;

            await kit.ReorderMedia(created.Id, highlights, c.MediaId, d.MediaId, foreign.MediaId, a.MediaId);

            var media = (await kit.AdminMedia(created.Id)).Media;
            Assert.Equal(["c.jpg", "d.jpg", "a.jpg", "b.jpg"], media.Select(m => m.FileName));
            Assert.All(media, m => Assert.Equal(highlights, m.SetId));
            Assert.Equal(version + 1, host.Context.ClientGalleries.Single(g => g.GalleryId == created.Id).ContentVersion);

            // A photo of another gallery named in the list stays where it was
            Assert.Equal(other.Sets[0].Id, host.Context.ClientGalleryMedia.Single(m => m.MediaId == foreign.MediaId).SetId);
        }

        [Fact]
        public async Task Deleting_photos_takes_their_bytes_off_the_gallery_and_queues_their_files_for_removal()
        {
            var created = await kit.Create();
            await kit.SetStatus(created.Id, "published");
            var set = created.Sets[0].Id;
            var cover = await kit.AddReadyPhoto(created.Id, set, "cover.jpg");
            var kept = await kit.AddReadyPhoto(created.Id, set, "kept.jpg");
            await kit.Update(await kit.Current(created.Id) with { CoverMediaId = cover.MediaId });
            world.Queue.Sent.Clear();
            var gallery = host.Context.ClientGalleries.Single();
            var (stored, content, head) = (gallery.StoredBytes, gallery.ContentVersion, gallery.HeadVersion);

            var deleted = await kit.DeleteMedia(created.Id, cover.MediaId, Guid.NewGuid());

            Assert.Equal(1, deleted);
            Assert.Equal(stored - cover.OriginalSize - cover.DerivedSize, gallery.StoredBytes);
            Assert.Equal(kept.OriginalSize + kept.DerivedSize, gallery.StoredBytes);
            Assert.Equal(content + 1, gallery.ContentVersion);
            Assert.Equal(["kept.jpg"], (await kit.AdminMedia(created.Id)).Media.Select(m => m.FileName));

            var (message, delay) = Assert.Single(world.Queue.Sent, s => s.Message.Job == "delete-media");
            Assert.Equal(("test", created.Id, cover.MediaId, DeleteClientGalleryCommandHandler.RemovalDelay), (message.Tenant, message.GalleryId, message.MediaId!.Value, delay!.Value));

            // It was the cover: the gallery is left without one, and the edge is told
            Assert.Null(gallery.CoverMediaId);
            Assert.Equal(head + 1, gallery.HeadVersion);
            Assert.Contains("\"cover\":null", world.Edge.Values[HeadKey(created.Slug)]);
            Assert.Contains(world.Queue.Sent, s => s.Message.Job == "delete-covers");

            // The files themselves are still there until the job runs
            Assert.Contains(cover.OriginalBlobName, world.Storage.Originals.Keys);
        }

        [Fact]
        public async Task If_the_removal_cant_be_queued_nothing_is_deleted()
        {
            var created = await kit.Create();
            var photo = await kit.AddReadyPhoto(created.Id, created.Sets[0].Id);
            world.Queue.Broken = true;

            await Assert.ThrowsAsync<IOException>(() => kit.DeleteMedia(created.Id, photo.MediaId));
            await Assert.ThrowsAsync<IOException>(() => kit.Delete(created.Id));

            using var fresh = host.OtherContext();
            Assert.Single(fresh.ClientGalleries);
            Assert.Single(fresh.ClientGalleryMedia);
        }

        [Fact]
        public async Task Deleting_a_gallery_takes_it_off_the_site_at_once_and_queues_its_files()
        {
            var created = await kit.Create();
            var kept = await kit.Create("Kept");
            await kit.AddReadyPhoto(created.Id, created.Sets[0].Id);
            await kit.SetStatus(created.Id, "published");

            Assert.True(await kit.Delete(created.Id));

            Assert.Empty(world.Edge.Values);
            Assert.Equal([kept.Id], (await kit.List()).Select(g => g.Id));
            await Assert.ThrowsAsync<NotFoundException>(() => kit.Get(created.Id));
            await Assert.ThrowsAsync<NotFoundException>(() => kit.Head(created.Slug));
            Assert.Empty(host.Context.ClientGalleryMedia);
            Assert.Single(host.Context.ClientGallerySets);

            var (message, delay) = Assert.Single(world.Queue.Sent, s => s.Message.Job == "delete-gallery");
            Assert.Equal(("test", created.Id, null, DeleteClientGalleryCommandHandler.RemovalDelay), (message.Tenant, message.GalleryId, message.MediaId, delay!.Value));

            // Its bytes no longer count against the allowance
            var storage = await kit.Storage();
            Assert.Equal((0L, 1), (storage.UsedBytes, storage.Galleries));
        }

        [Fact]
        public async Task Retrying_takes_failed_and_stuck_photos_and_leaves_the_rest()
        {
            var created = await kit.Create();
            var set = created.Sets[0].Id;
            var ready = await kit.AddReadyPhoto(created.Id, set);
            var uploads = (await kit.Uploads(created.Id, set, new ClientGalleryUploadFile("failed.jpg", 10), new ClientGalleryUploadFile("stuck.jpg", 10),
                new ClientGalleryUploadFile("uploading.jpg", 10))).Uploads;
            var failed = host.Context.ClientGalleryMedia.Single(m => m.MediaId == uploads[0].MediaId);
            failed.Status = ClientGalleryMediaStatus.Failed;
            failed.ProcessingError = "Processing failed unexpectedly.";
            host.Context.ClientGalleryMedia.Single(m => m.MediaId == uploads[1].MediaId).Status = ClientGalleryMediaStatus.Processing;
            await host.Context.SaveChangesAsync();

            var queued = await kit.Reprocess(created.Id, [.. uploads.Select(u => u.MediaId), ready.MediaId]);

            Assert.Equal(2, queued);
            Assert.Equal(new[] { uploads[0].MediaId, uploads[1].MediaId }.Order(), world.Queue.Of("process").Select(m => m.MediaId!.Value).Order());
            Assert.Equal((ClientGalleryMediaStatus.Processing, null), (failed.Status, failed.ProcessingError));
            Assert.Equal(ClientGalleryMediaStatus.Ready, ready.Status);
        }

        [Fact]
        public async Task The_list_shows_each_gallery_with_its_cover_and_counts_newest_first()
        {
            var first = await kit.Create("First");
            var photo = await kit.AddReadyPhoto(first.Id, first.Sets[0].Id);
            await kit.AddReadyPhoto(first.Id, first.Sets[0].Id);
            await kit.Update(await kit.Current(first.Id) with { CoverMediaId = photo.MediaId });
            await Task.Delay(20);
            await kit.Create("Second");

            var list = await kit.List();

            Assert.Equal(["Second", "First"], list.Select(g => g.Title));
            Assert.Equal((2, "draft", first.Slug), (list[1].Photos, list[1].Status, list[1].Slug));
            Assert.True(list[1].StoredBytes > 0);
            Assert.EndsWith("/cover-v1", list[1].Cover!.Base);
            Assert.Equal(0, list[0].Photos);
            Assert.Null(list[0].Cover);

            // camelCase, as the admin app reads it
            var json = JsonSerializer.Serialize(list[1], new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
            Assert.Equal(["id", "title", "slug", "status", "eventDate", "expiresAt", "cover", "photos", "storedBytes", "createdAt", "starred", "folderId"],
                JsonDocument.Parse(json).RootElement.EnumerateObject().Select(p => p.Name));
        }

        [Fact]
        public async Task The_admin_photo_list_carries_the_base_and_signature_once()
        {
            var created = await kit.Create();
            var photo = await kit.AddReadyPhoto(created.Id, created.Sets[0].Id);

            var media = await kit.AdminMedia(created.Id);

            Assert.Equal($"https://images.example.com/galleries/test/{created.Id:D}", media.Base);
            Assert.Equal(world.Urls.Sign("test", created.Id, world.Clock.Now), media.Sign);
            Assert.Equal([400, 800, 1280, 2048], media.Widths);

            var json = JsonSerializer.Serialize(media, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
            using var document = JsonDocument.Parse(json);
            Assert.Equal(["base", "sign", "widths", "media"], document.RootElement.EnumerateObject().Select(p => p.Name));
            Assert.Equal(["id", "setId", "fileName", "size", "width", "height", "color", "version", "status", "error", "capturedAt", "visibility", "replacing"],
                document.RootElement.GetProperty("media")[0].EnumerateObject().Select(p => p.Name));
            Assert.Equal((photo.MediaId, 5000L, "ready", 1), (media.Media[0].Id, media.Media[0].Size, media.Media[0].Status, media.Media[0].Version));
        }

        [Fact]
        public async Task A_request_for_a_gallery_or_set_that_isnt_there_is_not_found()
        {
            var created = await kit.Create();
            var missing = Guid.NewGuid();

            await Assert.ThrowsAsync<NotFoundException>(() => kit.Get(missing));
            await Assert.ThrowsAsync<NotFoundException>(() => kit.AdminMedia(missing));
            await Assert.ThrowsAsync<NotFoundException>(() => kit.Uploads(created.Id, missing, new ClientGalleryUploadFile("a.jpg", 1)));
            await Assert.ThrowsAsync<NotFoundException>(() => kit.UpdateSet(created.Id, missing, "Name"));
            await Assert.ThrowsAsync<NotFoundException>(() => kit.ReorderMedia(created.Id, missing, Guid.NewGuid()));
            await Assert.ThrowsAsync<NotFoundException>(() => kit.DeleteSet(created.Id, missing));
        }
    }
}
