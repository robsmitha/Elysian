using System.Reflection;
using System.Text.Json;
using Elysian.Application.Behaviors;
using Elysian.Application.Exceptions;
using Elysian.Application.Features.Contact;
using Elysian.Application.Features.Photos.Commands;
using Elysian.Application.Features.SiteContent;
using Elysian.Application.Features.Stays;
using Elysian.Application.Features.Testimonials;
using Elysian.Application.Interfaces;
using Elysian.Domain.Constants;
using Elysian.Domain.Data;
using Elysian.Domain.Platforms;
using Elysian.Domain.Security;
using Elysian.Infrastructure.Context;
using Finbuckle.MultiTenant.Abstractions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace Elysian.Tests.Stays
{
    /// <summary>
    /// A stays site's properties: written as drafts, put on the site with their photos, and published to the
    /// edge beside the content with nothing private in them
    /// </summary>
    public partial class StayPropertyTests : IDisposable
    {
        private static readonly DateTimeOffset Now = new(2026, 12, 24, 15, 0, 0, TimeSpan.Zero);
        private static readonly ElysianTenantInfo Site = TestHost.Tenant with { Platform = PlatformNames.Stays, Runtime = RuntimeNames.Cloud, TemplateKey = "haven", TemplateVersion = 1 };
        private const string LiveContent = """{"theme":{"palette":"paper","accent":null,"font":"sans"},"text":{"home.heading":"Hello"},"links":{},"categories":[]}""";

        private readonly TestHost host = new();
        private readonly PlatformContext platform;
        private readonly Edge edge = new();
        private readonly Guid photoId = Guid.NewGuid();
        private readonly Guid secondPhotoId = Guid.NewGuid();
        private readonly Guid unreadyPhotoId = Guid.NewGuid();

        public StayPropertyTests()
        {
            platform = new PlatformContext(new DbContextOptionsBuilder<PlatformContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
            platform.Tenants.Add(Site with { });
            platform.SaveChanges();
            host.Context.SiteContentVersions.Add(new SiteContentVersion { Version = 1, Json = LiveContent, TemplateKey = "haven", TemplateVersion = 1 });
            host.Context.Photos.AddRange(
                ReadyPhoto(photoId, "The cabin from the lake"),
                ReadyPhoto(secondPhotoId, "The kitchen"),
                new Photo { PhotoId = unreadyPhotoId, Category = StayProperties.PhotoCategory, Status = PhotoStatus.Processing, OriginalBlobName = "o", OriginalFileName = "c.jpg" });
            host.Context.SaveChanges();
        }

        private static Photo ReadyPhoto(Guid id, string alt) => new()
        {
            PhotoId = id, Category = StayProperties.PhotoCategory, Status = PhotoStatus.Ready, Version = 2, Width = 2400, Height = 1600, VariantWidths = [1600, 480, 960],
            AltText = alt, OriginalBlobName = "o", OriginalFileName = "a.jpg",
        };

        public void Dispose()
        {
            host.Dispose();
            platform.Dispose();
        }

        [Fact]
        public void Every_request_needs_the_stays_module_and_a_policy()
        {
            Assert.Equal(ModuleNames.Stays, RequestModules.For(typeof(GetStayPropertiesQuery)));

            var requests = typeof(GetStayPropertiesQuery).Assembly.GetTypes()
                .Where(t => t.Namespace == "Elysian.Application.Features.Stays"
                    && t.GetInterfaces().Any(i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(MediatR.IRequest<>)))
                .ToDictionary(t => t.Name, t => t.GetCustomAttribute<AuthorizeAttribute>()?.Policy);

            Assert.NotEmpty(requests);
            Assert.All(requests, r => Assert.Equal(ModuleNames.Stays, RequestModules.For(typeof(GetStayPropertiesQuery).Assembly.GetType("Elysian.Application.Features.Stays." + r.Key)!)));
            // What a visitor's own page asks: which nights are free and what a stay would cost; booking one, and
            // their own booking by its key, which also lets them pay what it owes or call it off. The
            // calendar file other sites read, found by the secret in its address. What a guest does with their
            // stay by the same key: writing to the host, saying when they arrive, asking for a change, leaving
            // a review. What a cleaner does by the key in their email. And the five jobs only the queue runs.
            // Nothing else is open.
            string[] open = [nameof(GetStayAvailabilityQuery), nameof(GetStayQuoteQuery), nameof(CreateStayBookingCommand), nameof(GetStayBookingStatusQuery),
                nameof(ReleaseStayBookingCommand), nameof(StartStayPaymentCommand), nameof(CancelOwnStayBookingCommand), nameof(SettleStayPaymentsCommand), nameof(CheckStayRefundsCommand),
                nameof(RefreshStaySiteCommand), nameof(RunStaySweepCommand), nameof(ReadStayFeedsCommand), nameof(GetStayCalendarFileQuery),
                nameof(WriteToStayHostCommand), nameof(SetStayArrivingCommand), nameof(AskStayChangeCommand), nameof(LeaveStayReviewCommand),
                nameof(GetStayCleanPageQuery), nameof(UpdateStayCleanCommand), nameof(AddStayCleanPhotoCommand)];
            // When guests are charged, and how much, is the owner's alone to set
            string[] owners = [nameof(SaveStaySettingsCommand)];
            Assert.All(owners, name => Assert.Equal(PolicyNames.MemberWrite, requests[name]));
            Assert.All(open, name => Assert.Null(requests[name]));
            Assert.Equal(open.Length, requests.Count(r => r.Value == null));
            Assert.All(requests.Where(r => r.Key.EndsWith("Query") && !open.Contains(r.Key)), r => Assert.Equal(PolicyNames.ProductRead, r.Value));
            Assert.Equal(PolicyNames.ProductDelete, requests[nameof(DeleteStayPropertyCommand)]);
            Assert.All(requests.Where(r => !r.Key.EndsWith("Query") && r.Key != nameof(DeleteStayPropertyCommand) && !open.Contains(r.Key) && !owners.Contains(r.Key)),
                r => Assert.Equal(PolicyNames.ProductWrite, r.Value));
        }

        [Fact]
        public async Task A_site_with_no_properties_publishes_what_it_always_did()
        {
            Assert.Same(LiveContent, PublishedStayProperties.WithStays(LiveContent, PublishedStays.None));
            Assert.Same(LiveContent, await host.Context.WithExtrasAsync(LiveContent, CancellationToken.None));

            // A draft is not a property a visitor can see
            await CreateAsync("The Lake Cabin");
            Assert.Same(LiveContent, await host.Context.WithExtrasAsync(LiveContent, CancellationToken.None));
            Assert.Empty(edge.Calls);
        }

        [Fact]
        public async Task A_new_property_is_a_draft_with_an_address_of_its_own_and_what_most_places_have()
        {
            var first = await CreateAsync("  The Lake   Cabin ");
            var second = await CreateAsync("The Lake Cabin");

            Assert.Equal(("The Lake Cabin", "the-lake-cabin", StayPropertyStatuses.Draft, false), (first.Name, first.Slug, first.Status, first.SlugLocked));
            Assert.Equal("the-lake-cabin-2", second.Slug);
            Assert.Equal((2, 1, 1, 1m, "15:00", "11:00", "America/New_York"),
                (first.MaxGuests, first.Bedrooms, first.Beds, first.Bathrooms, first.CheckInTime, first.CheckOutTime, first.TimeZone));
            Assert.Empty(first.Photos);
            Assert.Same(StayProperties.Options, first.Options);

            var list = await ListAsync();
            Assert.Equal(["The Lake Cabin", "The Lake Cabin"], list.Items.Select(i => i.Name));
            Assert.Equal(StayProperty.MaxPerSite, list.Most);
        }

        [Fact]
        public async Task A_site_holds_only_so_many_properties()
        {
            for (var i = 0; i < StayProperty.MaxPerSite; i++)
            {
                host.Context.StayProperties.Add(Row($"p-{i}", StayPropertyStatuses.Draft, i));
            }
            await host.Context.SaveChangesAsync();

            Assert.Equal(StayProperties.TooMany, (await Assert.ThrowsAsync<ConflictException>(() => CreateAsync("One more"))).Message);
        }

        [Fact]
        public async Task Putting_a_property_on_the_site_needs_a_photo_that_is_ready()
        {
            var property = await CreateAsync("The Lake Cabin");

            Assert.Equal(StayProperties.NeedsPhoto, (await Assert.ThrowsAsync<ConflictException>(() => SetAsync(property.Id, StayPropertyStatuses.Listed))).Message);

            await PhotosAsync(property.Id, unreadyPhotoId);
            Assert.Equal(StayProperties.PhotoNotReady, (await Assert.ThrowsAsync<ConflictException>(() => SetAsync(property.Id, StayPropertyStatuses.Listed))).Message);
            Assert.Empty(edge.Calls);

            await PhotosAsync(property.Id, unreadyPhotoId, photoId);
            var listed = await SetAsync(property.Id, StayPropertyStatuses.Listed);
            Assert.Equal((StayPropertyStatuses.Listed, true, true), (listed.Status, listed.OnSite, listed.SlugLocked));
        }

        [Fact]
        public async Task Listing_writes_the_properties_before_the_version_that_says_they_are_there_and_nothing_private_with_them()
        {
            var property = await CreateAsync("The Lake Cabin");
            property = await UpdateAsync(property, summary: "A quiet cabin on the water", description: "Line one.\r\n\r\n\r\n\r\nLine two.  ",
                type: "cabin", guests: 6, bedrooms: 3, beds: 4, bathrooms: 2.5m, amenities: ["hot-tub", "wifi", "kitchen"], rules: "No smoking.\nNo parties.",
                address: new StayAddressModel("12 Shore Road", "Unit B", " Lake  Placid ", "NY", "12946", "us"), instructions: "The key is under the mat. Code 4471.");
            await PhotosAsync(property.Id, secondPhotoId, unreadyPhotoId, photoId);
            Assert.Empty(edge.Calls);

            property = await SetAsync(property.Id, StayPropertyStatuses.Listed);

            Assert.True(property.OnSite);
            Assert.Equal(["stays test 2", "write test 2 haven@1", "point test 2"], edge.Calls);

            using var content = JsonDocument.Parse(edge.Written[2]);
            var mark = content.RootElement.GetProperty("stays");
            Assert.Equal(1, mark.GetProperty("properties").GetInt32());
            Assert.Equal(16, mark.GetProperty("rev").GetString()!.Length);

            using var stays = JsonDocument.Parse(edge.Stays[2]);
            var published = stays.RootElement.GetProperty("properties")[0];
            Assert.Equal(("the-lake-cabin", "The Lake Cabin", "A quiet cabin on the water", "Line one.\n\nLine two.", "Cabin"),
                (published.GetProperty("slug").GetString(), published.GetProperty("name").GetString(), published.GetProperty("summary").GetString(),
                 published.GetProperty("description").GetString(), published.GetProperty("type").GetString()));
            Assert.Equal((6, 3, 4, 2.5m), (published.GetProperty("guests").GetInt32(), published.GetProperty("bedrooms").GetInt32(), published.GetProperty("beds").GetInt32(),
                published.GetProperty("bathrooms").GetDecimal()));
            Assert.Equal(("Lake Placid", "NY", "US", "15:00", "11:00", "America/New_York"),
                (published.GetProperty("city").GetString(), published.GetProperty("region").GetString(), published.GetProperty("country").GetString(),
                 published.GetProperty("checkIn").GetString(), published.GetProperty("checkOut").GetString(), published.GetProperty("timeZone").GetString()));
            // In the list's own order, whatever order they were ticked in
            Assert.Equal(["wifi", "kitchen", "hot-tub"], published.GetProperty("amenities").EnumerateArray().Select(a => a.GetString()));
            Assert.Equal([("wifi", "Wifi", StayAmenities.Essentials), ("kitchen", "Full kitchen", StayAmenities.Kitchen), ("hot-tub", "Hot tub", StayAmenities.Outdoors)],
                stays.RootElement.GetProperty("amenities").EnumerateArray().Select(a => (a.GetProperty("key").GetString()!, a.GetProperty("name").GetString()!, a.GetProperty("group").GetString()!)));

            // Its photos in its owner's order, each with what a page needs to draw it without moving; the one that isn't ready is left out
            var photos = published.GetProperty("photos").EnumerateArray().ToList();
            Assert.Equal([secondPhotoId, photoId], photos.Select(p => p.GetProperty("id").GetGuid()));
            Assert.Equal((2, 2400, 1600, "The kitchen"), (photos[0].GetProperty("version").GetInt32(), photos[0].GetProperty("width").GetInt32(), photos[0].GetProperty("height").GetInt32(), photos[0].GetProperty("alt").GetString()));
            Assert.Equal([480, 960, 1600], photos[0].GetProperty("widths").EnumerateArray().Select(w => w.GetInt32()));

            // A place to stay says nothing about the gallery: it is published as it was before there was such a thing
            Assert.False(published.TryGetProperty("galleryOnly", out _));

            // Where it is to the street, and how to get in, are for a guest with a confirmed stay
            Assert.DoesNotContain("Shore Road", edge.Stays[2]);
            Assert.DoesNotContain("Unit B", edge.Stays[2]);
            Assert.DoesNotContain("12946", edge.Stays[2]);
            Assert.DoesNotContain("4471", edge.Stays[2]);
            Assert.DoesNotContain("under the mat", edge.Stays[2]);
            // No ids of rows, and nothing about who wrote it
            Assert.DoesNotContain(property.Id.ToString(), edge.Stays[2]);
            Assert.DoesNotContain("admin@example.com", edge.Stays[2]);
            Assert.DoesNotContain("tenant-1", edge.Stays[2]);
        }

        [Fact]
        public async Task A_gallery_only_place_is_published_as_photos_and_is_not_somewhere_to_stay()
        {
            var grounds = await ListedAsync("The Grounds", photoId, secondPhotoId);
            // Even one that was given a price while it was a place to stay
            (await host.Context.StayProperties.SingleAsync()).NightlyRateCents = 20000;
            await host.Context.SaveChangesAsync();
            Assert.NotNull(await host.Context.ListedStayAsync("the-grounds", CancellationToken.None));
            edge.Calls.Clear();

            grounds = await UpdateAsync(grounds, galleryOnly: true);

            Assert.True(grounds.GalleryOnly);
            Assert.True(grounds.OnSite);
            Assert.Equal(["stays test 3", "write test 3 haven@1", "point test 3"], edge.Calls);
            using (var stays = JsonDocument.Parse(edge.Stays[3]))
            {
                var published = stays.RootElement.GetProperty("properties")[0];
                Assert.True(published.GetProperty("galleryOnly").GetBoolean());
                Assert.Equal(2, published.GetProperty("photos").GetArrayLength());
                // Nothing a page could offer dates from
                Assert.False(published.TryGetProperty("fromCents", out _));
                Assert.False(published.TryGetProperty("currency", out _));
                Assert.False(published.TryGetProperty("minNights", out _));
            }
            Assert.True(Assert.Single((await ListAsync()).Items).GalleryOnly);
            // A visitor's page can't ask for its nights, a price or a booking: every one of those finds it this way
            await Assert.ThrowsAsync<NotFoundException>(() => host.Context.ListedStayAsync("the-grounds", CancellationToken.None));

            // Left out of a save, it stays as it is
            grounds = await UpdateAsync(grounds, summary: "The lawns and the lake path");
            Assert.True(grounds.GalleryOnly);

            grounds = await UpdateAsync(grounds, galleryOnly: false);

            Assert.False(grounds.GalleryOnly);
            using var again = JsonDocument.Parse(edge.Stays[5]);
            Assert.False(again.RootElement.GetProperty("properties")[0].TryGetProperty("galleryOnly", out _));
            Assert.Equal(20000, again.RootElement.GetProperty("properties")[0].GetProperty("fromCents").GetInt64());
            Assert.NotNull(await host.Context.ListedStayAsync("the-grounds", CancellationToken.None));
        }

        [Fact]
        public async Task Hiding_the_contact_form_is_said_in_the_published_content_and_showing_it_takes_that_out_again()
        {
            // A site that never hid its form publishes what it always did
            Assert.Same(LiveContent, ContactEmails.WithContactForm(LiveContent, false));
            Assert.Same(LiveContent, await host.Context.WithExtrasAsync(LiveContent, CancellationToken.None));
            Assert.Equal(PolicyNames.SitePublish, typeof(SetContactFormCommand).GetCustomAttribute<AuthorizeAttribute>()?.Policy);

            Task<ContactEmailModel> Set(bool? hidden) =>
                new SetContactFormCommandHandler(host.Context, TimeProvider.System, Publisher()).Handle(new SetContactFormCommand(hidden), CancellationToken.None);

            var model = await Set(true);

            Assert.True(model.FormHidden);
            Assert.True(model.OnSite);
            Assert.Equal(["write test 2 haven@1", "point test 2"], edge.Calls);
            using (var content = JsonDocument.Parse(edge.Written[2]))
            {
                Assert.False(content.RootElement.GetProperty("contact").GetProperty("form").GetBoolean());
                // The owner's wording is as it was
                Assert.Equal("Hello", content.RootElement.GetProperty("text").GetProperty("home.heading").GetString());
            }

            // Chosen again, nothing is written
            edge.Calls.Clear();
            Assert.True((await Set(true)).FormHidden);
            Assert.Empty(edge.Calls);

            model = await Set(false);

            Assert.False(model.FormHidden);
            using var shown = JsonDocument.Parse(edge.Written[3]);
            Assert.False(shown.RootElement.TryGetProperty("contact", out _));

            await Assert.ThrowsAsync<CustomValidationException>(() => Set(null));
        }

        [Fact]
        public async Task Saving_a_listed_property_updates_the_site_and_saving_it_unchanged_does_not()
        {
            var property = await ListedAsync("The Lake Cabin");
            var calls = edge.Calls.Count;

            await UpdateAsync(property);
            Assert.Equal(calls, edge.Calls.Count);

            var changed = await UpdateAsync(property, summary: "Now with a dock");
            Assert.True(changed.OnSite);
            Assert.Contains("Now with a dock", edge.Stays[edge.Stays.Keys.Max()]);

            // What only a confirmed guest is told changes nothing a visitor sees, so nothing is published
            calls = edge.Calls.Count;
            await UpdateAsync(changed, instructions: "The key is in the lockbox.");
            Assert.Equal(calls, edge.Calls.Count);
        }

        [Fact]
        public async Task The_next_property_starts_in_the_last_ones_time_zone()
        {
            var first = await CreateAsync("The Lake Cabin");
            await UpdateAsync(first, timeZone: "America/Denver");
            Assert.Equal("America/Denver", (await CreateAsync("The Barn")).TimeZone);
        }

        [Fact]
        public async Task An_address_can_change_until_the_property_has_been_on_the_site()
        {
            var property = await CreateAsync("The Lake Cabin");
            var other = await CreateAsync("The Barn");

            Assert.Equal(StayProperties.SlugTaken, (await Assert.ThrowsAsync<ConflictException>(() => UpdateAsync(property, slug: other.Slug))).Message);
            property = await UpdateAsync(property, slug: "lake-cabin");
            Assert.Equal("lake-cabin", property.Slug);

            await PhotosAsync(property.Id, photoId);
            await SetAsync(property.Id, StayPropertyStatuses.Listed);
            // Hidden again, it has still been on the site: a guest may have saved the link
            property = await SetAsync(property.Id, StayPropertyStatuses.Hidden);
            Assert.True(property.SlugLocked);
            Assert.Equal(StayProperties.SlugFixed, (await Assert.ThrowsAsync<ConflictException>(() => UpdateAsync(property, slug: "somewhere-else"))).Message);
            // Leaving the address out keeps it
            Assert.Equal("lake-cabin", (await UpdateAsync(property, slug: null, keepSlug: false)).Slug);
        }

        [Fact]
        public async Task Hiding_and_deleting_take_a_property_off_the_site_and_a_deleted_one_gives_its_address_back()
        {
            var cabin = await ListedAsync("The Lake Cabin");
            var barn = await ListedAsync("The Barn");
            Assert.Equal(["the-lake-cabin", "the-barn"], Slugs(edge.Stays[edge.Stays.Keys.Max()]));

            var hidden = await SetAsync(barn.Id, StayPropertyStatuses.Hidden);
            Assert.True(hidden.OnSite);
            Assert.Equal(["the-lake-cabin"], Slugs(edge.Stays[edge.Stays.Keys.Max()]));

            var written = edge.Stays.Count;
            var left = await new DeleteStayPropertyCommandHandler(host.Context, Reader()).Handle(new DeleteStayPropertyCommand(cabin.Id), CancellationToken.None);
            Assert.Equal(["The Barn"], left.Items.Select(i => i.Name));
            Assert.True(left.OnSite);
            // With none listed there is nothing to write beside the content, and the content no longer says there are any
            Assert.Equal(written, edge.Stays.Count);
            Assert.DoesNotContain("\"stays\"", edge.Written[edge.Written.Keys.Max()]);
            // Its photos stay in the library
            Assert.Equal(3, await host.Context.Photos.CountAsync());
            Assert.Empty(await host.Context.StayPropertyPhotos.Where(l => l.StayPropertyId == cabin.Id).ToListAsync());

            Assert.Equal("the-lake-cabin", (await CreateAsync("The Lake Cabin")).Slug);
            await Assert.ThrowsAsync<NotFoundException>(() => SetAsync(cabin.Id, StayPropertyStatuses.Listed));
        }

        [Fact]
        public async Task A_propertys_photos_are_the_sites_own_in_the_order_given_and_a_listed_one_keeps_at_least_one()
        {
            var property = await CreateAsync("The Lake Cabin");

            var withPhotos = await PhotosAsync(property.Id, secondPhotoId, photoId);
            Assert.Equal([secondPhotoId, photoId], withPhotos.Photos.Select(p => p.Id));
            Assert.Equal($"https://img.example.com/test/{secondPhotoId}/v2", withPhotos.Photos[0].SrcBase);
            Assert.Equal([photoId, secondPhotoId], (await PhotosAsync(property.Id, photoId, secondPhotoId)).Photos.Select(p => p.Id));
            Assert.Equal(2, await host.Context.StayPropertyPhotos.CountAsync());
            Assert.Equal(photoId, (await ListAsync()).Items.Single().Cover!.Id);

            // Someone else's photo, or one that is gone, is not one of this site's
            var (theirs, _) = host.AsTenant(new ElysianTenantInfo { Id = "tenant-2", Identifier = "other", Name = "Other" });
            var theirPhoto = Guid.NewGuid();
            theirs.Photos.Add(ReadyPhoto(theirPhoto, "Theirs"));
            await theirs.SaveChangesAsync();
            Assert.Equal(StayProperties.NoSuchPhoto, (await Assert.ThrowsAsync<ConflictException>(() => PhotosAsync(property.Id, photoId, theirPhoto))).Message);

            var validator = new SetStayPropertyPhotosCommandValidator();
            Assert.False(validator.Validate(new SetStayPropertyPhotosCommand(property.Id, [photoId, photoId])).IsValid);
            Assert.False(validator.Validate(new SetStayPropertyPhotosCommand(property.Id, [.. Enumerable.Range(0, StayProperty.MaxPhotos + 1).Select(_ => Guid.NewGuid())])).IsValid);

            await SetAsync(property.Id, StayPropertyStatuses.Listed);
            Assert.Equal(StayProperties.LastPhoto, (await Assert.ThrowsAsync<ConflictException>(() => PhotosAsync(property.Id))).Message);
            var calls = edge.Calls.Count;
            Assert.True((await PhotosAsync(property.Id, secondPhotoId)).OnSite);
            Assert.True(edge.Calls.Count > calls);
        }

        [Fact]
        public async Task Deleting_a_photo_from_the_library_takes_it_off_the_property_and_off_the_site_before_its_files_go()
        {
            var property = await ListedAsync("The Lake Cabin", photoId, secondPhotoId);
            var steps = new List<string>();
            var storage = new Mock<IPhotoStorage>();
            storage.Setup(s => s.DeleteVariantsAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).Callback(() => steps.Add($"files after {edge.Calls.Count} edge calls")).Returns(Task.CompletedTask);
            var before = edge.Calls.Count;

            await new DeletePhotoCommandHandler(host.Context, storage.Object, host.TenantAccessor, Publisher()).Handle(new DeletePhotoCommand(photoId), CancellationToken.None);

            Assert.Equal([secondPhotoId], (await GetAsync(property.Id)).Photos.Select(p => p.Id));
            Assert.DoesNotContain(photoId.ToString(), edge.Stays[edge.Stays.Keys.Max()]);
            Assert.Equal([$"files after {before + 3} edge calls"], steps);

            // A photo no listed property shows is deleted as it always was, with nothing published
            before = edge.Calls.Count;
            await new DeletePhotoCommandHandler(host.Context, storage.Object, host.TenantAccessor, Publisher()).Handle(new DeletePhotoCommand(unreadyPhotoId), CancellationToken.None);
            Assert.Equal(before, edge.Calls.Count);
        }

        [Fact]
        public async Task The_hourly_job_republishes_a_site_only_when_what_it_shows_is_no_longer_true()
        {
            var job = Elysian.Application.Features.Platform.TenantJobCatalog.Find(Elysian.Application.Features.Platform.TenantJobCatalog.StayRefresh)!;
            Assert.Equal((false, ModuleNames.Stays), (job.OnRequest, job.Module));
            Assert.IsType<RefreshStaySiteCommand>(job.CreateRequest());

            var property = await ListedAsync("The Lake Cabin");
            var calls = edge.Calls.Count;

            // In step: read, and left alone
            Assert.Equal("The site shows today's properties", await new RefreshStaySiteCommandHandler(Publisher()).Handle(new RefreshStaySiteCommand(), CancellationToken.None));
            Assert.Equal(calls, edge.Calls.Count);

            // Out of step for a reason no request of the owner's would have caught, as a price is when a season ends
            var row = await host.Context.StayProperties.SingleAsync(p => p.StayPropertyId == property.Id);
            row.NightlyRateCents = 18000;
            await host.Context.SaveChangesAsync();
            Assert.Equal(calls, edge.Calls.Count);

            Assert.Equal("The site shows today's properties", await new RefreshStaySiteCommandHandler(Publisher()).Handle(new RefreshStaySiteCommand(), CancellationToken.None));
            Assert.True(edge.Calls.Count > calls);
            using var stays = JsonDocument.Parse(edge.Stays[edge.Stays.Keys.Max()]);
            Assert.Equal(18000, stays.RootElement.GetProperty("properties")[0].GetProperty("fromCents").GetInt64());

            // And once more changes nothing; nor does a host with no edge
            calls = edge.Calls.Count;
            await new RefreshStaySiteCommandHandler(Publisher()).Handle(new RefreshStaySiteCommand(), CancellationToken.None);
            Assert.Equal("No edge to publish to", await new RefreshStaySiteCommandHandler().Handle(new RefreshStaySiteCommand(), CancellationToken.None));
            Assert.Equal(calls, edge.Calls.Count);
        }

        [Fact]
        public async Task A_photo_that_finishes_being_made_goes_onto_its_listed_propertys_page_by_itself()
        {
            var property = await ListedAsync("The Lake Cabin", photoId, unreadyPhotoId);
            Assert.DoesNotContain(unreadyPhotoId.ToString(), edge.Stays[edge.Stays.Keys.Max()]);

            var storage = new Mock<IPhotoStorage>();
            storage.Setup(s => s.OpenOriginalAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(() => new MemoryStream([1]));
            var processor = new Mock<IPhotoProcessor>();
            processor.Setup(p => p.ProcessAsync(It.IsAny<Stream>(), It.IsAny<IReadOnlyCollection<int>>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new ProcessedPhoto(1200, 800, "data:", [new PhotoVariant(400, 267, [1], "image/webp"), new PhotoVariant(800, 533, [1], "image/webp")]));
            ProcessPhotoCommandHandler Handler(SiteExtrasPublisher? publisher) => new(host.Context, storage.Object, processor.Object,
                Microsoft.Extensions.Options.Options.Create(new Elysian.Infrastructure.Settings.PhotoStorageSettings()), host.TenantAccessor,
                NullLogger<ProcessPhotoCommandHandler>.Instance, publisher);
            var unready = await host.Context.Photos.SingleAsync(p => p.PhotoId == unreadyPhotoId);
            unready.OriginalBlobName = "the-new-one";
            await host.Context.SaveChangesAsync();

            Assert.Equal(PhotoStatus.Ready, await Handler(Publisher()).Handle(new ProcessPhotoCommand("the-new-one"), CancellationToken.None));

            using var stays = JsonDocument.Parse(edge.Stays[edge.Stays.Keys.Max()]);
            Assert.Equal([photoId, unreadyPhotoId], stays.RootElement.GetProperty("properties")[0].GetProperty("photos").EnumerateArray().Select(p => p.GetProperty("id").GetGuid()));

            // A photo on no listed property is made as it always was, with nothing published; and so is every photo on a host with no edge
            var calls = edge.Calls.Count;
            var loose = ReadyPhoto(Guid.NewGuid(), "Loose");
            (loose.Status, loose.OriginalBlobName) = (PhotoStatus.Uploaded, "loose");
            host.Context.Photos.Add(loose);
            await host.Context.SaveChangesAsync();
            await Handler(Publisher()).Handle(new ProcessPhotoCommand("loose"), CancellationToken.None);
            await Handler(null).Handle(new ProcessPhotoCommand("the-new-one"), CancellationToken.None);
            Assert.Equal(calls, edge.Calls.Count);
        }

        [Fact]
        public async Task The_order_of_the_list_is_the_owners_and_every_property_must_be_named()
        {
            var cabin = await ListedAsync("The Lake Cabin");
            var barn = await ListedAsync("The Barn");
            var draft = await CreateAsync("Not yet");

            var reordered = await new ReorderStayPropertiesCommandHandler(host.Context, Reader())
                .Handle(new ReorderStayPropertiesCommand([draft.Id, barn.Id, cabin.Id]), CancellationToken.None);

            Assert.Equal(["Not yet", "The Barn", "The Lake Cabin"], reordered.Items.Select(i => i.Name));
            Assert.True(reordered.OnSite);
            Assert.Equal(["the-barn", "the-lake-cabin"], Slugs(edge.Stays[edge.Stays.Keys.Max()]));

            await Assert.ThrowsAsync<ConflictException>(() => new ReorderStayPropertiesCommandHandler(host.Context, Reader())
                .Handle(new ReorderStayPropertiesCommand([barn.Id, cabin.Id]), CancellationToken.None));
            await Assert.ThrowsAsync<ConflictException>(() => new ReorderStayPropertiesCommandHandler(host.Context, Reader())
                .Handle(new ReorderStayPropertiesCommand([barn.Id, cabin.Id, Guid.NewGuid()]), CancellationToken.None));
        }

        [Fact]
        public async Task Another_site_sees_none_of_these_properties_and_can_change_none()
        {
            var mine = await ListedAsync("The Lake Cabin");
            var (theirs, accessor) = host.AsTenant(new ElysianTenantInfo { Id = "tenant-2", Identifier = "other", Name = "Other" });
            var reader = new StayPropertyReader(theirs, Storage(), accessor);

            Assert.Empty((await reader.ListAsync(null, CancellationToken.None)).Items);
            Assert.Empty((await theirs.PublishedStaysAsync(CancellationToken.None)).Properties);
            await Assert.ThrowsAsync<NotFoundException>(() => new GetStayPropertyQueryHandler(theirs, reader).Handle(new GetStayPropertyQuery(mine.Id), CancellationToken.None));
            await Assert.ThrowsAsync<NotFoundException>(() => new DeleteStayPropertyCommandHandler(theirs, reader).Handle(new DeleteStayPropertyCommand(mine.Id), CancellationToken.None));
            await Assert.ThrowsAsync<NotFoundException>(() => new SetStayPropertyPhotosCommandHandler(theirs, reader).Handle(new SetStayPropertyPhotosCommand(mine.Id, []), CancellationToken.None));

            // The same address is theirs to use
            var same = await new CreateStayPropertyCommandHandler(theirs, reader).Handle(new CreateStayPropertyCommand("The Lake Cabin"), CancellationToken.None);
            Assert.Equal("the-lake-cabin", same.Slug);
            Assert.Single((await ListAsync()).Items);
        }

        [Fact]
        public void What_an_owner_types_is_checked_and_each_problem_says_what_to_do()
        {
            var validator = new UpdateStayPropertyCommandValidator();
            string? Problem(UpdateStayPropertyCommand command) => validator.Validate(command).Errors.FirstOrDefault()?.ErrorMessage;
            var good = new UpdateStayPropertyCommand(Guid.NewGuid(), "The Lake Cabin", "the-lake-cabin", null, null, "cabin", 4, 2, 3, 1.5m, ["wifi"], null,
                new StayAddressModel("12 Shore Road", null, "Lake Placid", "NY", "12946", "US"), "America/New_York", "15:00", "11:00", null);

            Assert.Null(Problem(good));
            Assert.Null(Problem(good with { Slug = null, Address = null, Amenities = null, PropertyType = null, Bedrooms = 0, Bathrooms = 0 }));
            Assert.Equal("Give the property a name.", Problem(good with { Name = "  " }));
            Assert.NotNull(Problem(good with { Name = new string('a', StayProperty.MaxNameLength + 1) }));
            Assert.NotNull(Problem(good with { Slug = "Not A Slug" }));
            Assert.NotNull(Problem(good with { Summary = "two\nlines" }));
            Assert.NotNull(Problem(good with { Description = new string('a', StayProperty.MaxDescriptionLength + 1) }));
            Assert.Equal("Choose the kind of place from the list.", Problem(good with { PropertyType = "castle" }));
            Assert.Equal($"Guests must be between 1 and {StayProperty.MaxGuestsLimit}.", Problem(good with { MaxGuests = 0 }));
            Assert.NotNull(Problem(good with { MaxGuests = StayProperty.MaxGuestsLimit + 1 }));
            Assert.NotNull(Problem(good with { Bedrooms = -1 }));
            Assert.NotNull(Problem(good with { Beds = 0 }));
            Assert.Equal("Count bathrooms in wholes and halves, such as 1.5.", Problem(good with { Bathrooms = 1.25m }));
            Assert.Equal("Choose amenities from the list.", Problem(good with { Amenities = ["wifi", "helipad"] }));
            Assert.Equal("Please choose a time zone from the list.", Problem(good with { TimeZone = "Europe/Paris" }));
            Assert.NotNull(Problem(good with { TimeZone = null }));
            Assert.NotNull(Problem(good with { CheckInTime = "3pm" }));
            Assert.NotNull(Problem(good with { CheckOutTime = "25:00" }));
            Assert.Equal("Properties are in the United States for now.", Problem(good with { Address = good.Address! with { Country = "FR" } }));

            Assert.False(new CreateStayPropertyCommandValidator().Validate(new CreateStayPropertyCommand(" ")).IsValid);
            Assert.False(new SetStayPropertyStatusCommandValidator().Validate(new SetStayPropertyStatusCommand(Guid.NewGuid(), "published")).IsValid);
            Assert.False(new SetStayPropertyStatusCommandValidator().Validate(new SetStayPropertyStatusCommand(Guid.NewGuid(), null)).IsValid);
        }

        [Fact]
        public void The_lists_an_owner_chooses_from_have_one_of_each_key_and_words_are_cleaned_the_same_way_every_time()
        {
            Assert.Equal(StayAmenities.All.Count, StayAmenities.All.Select(a => a.Key).Distinct().Count());
            Assert.Equal(StayPropertyTypes.All.Count, StayPropertyTypes.All.Select(t => t.Key).Distinct().Count());
            Assert.All(StayAmenities.All, a => Assert.True(StayProperties.IsSlug(a.Key)));
            Assert.All(StayPropertyTypes.All, t => Assert.True(StayProperties.IsSlug(t.Key)));
            // A key a property once held and the list no longer has is dropped, not an error
            Assert.Equal(["wifi"], StayAmenities.InOrder(["gone", "wifi"]).Select(a => a.Key));

            Assert.Null(StayProperties.CleanText(" \n \r\n"));
            Assert.Equal("One\n\nTwo\nThree", StayProperties.CleanText("\n\nOne  \r\n\r\n\r\nTwo\rThree" + (char)7 + "\n\n"));
            Assert.Equal(new TimeOnly(15, 30), StayProperties.Clock(" 15:30 "));
            Assert.Null(StayProperties.Clock("15:30:00"));
            Assert.Equal("property", StayProperties.SlugFrom("!!!"));
        }

        // ---- Helpers

        private static List<string?> Slugs(string json)
        {
            using var stays = JsonDocument.Parse(json);
            return [.. stays.RootElement.GetProperty("properties").EnumerateArray().Select(p => p.GetProperty("slug").GetString())];
        }

        private static StayProperty Row(string slug, string status, int order) => new()
        {
            StayPropertyId = Guid.NewGuid(), Slug = slug, Name = slug, MaxGuests = 2, Bedrooms = 1, Beds = 1, Bathrooms = 1, TimeZone = "America/New_York",
            CheckInTime = StayProperties.DefaultCheckIn, CheckOutTime = StayProperties.DefaultCheckOut, Status = status, SortOrder = order,
        };

        private static IPhotoStorage Storage()
        {
            var storage = new Mock<IPhotoStorage>();
            storage.Setup(s => s.GetPublicUrl(It.IsAny<string>())).Returns<string>(path => "https://img.example.com/" + path);
            return storage.Object;
        }

        private SiteExtrasPublisher Publisher()
        {
            var accessor = new Mock<IMultiTenantContextAccessor<ElysianTenantInfo>>();
            accessor.Setup(a => a.MultiTenantContext).Returns(() => new MultiTenantContext<ElysianTenantInfo>(Site));
            return new SiteExtrasPublisher(host.Context, platform, edge, accessor.Object, NullLogger<SiteExtrasPublisher>.Instance);
        }

        private StayPropertyReader Reader() => new(host.Context, Storage(), host.TenantAccessor, Publisher());

        private Task<StayPropertiesModel> ListAsync() => new GetStayPropertiesQueryHandler(Reader()).Handle(new GetStayPropertiesQuery(), CancellationToken.None);

        private Task<StayPropertyModel> GetAsync(Guid id) => new GetStayPropertyQueryHandler(host.Context, Reader()).Handle(new GetStayPropertyQuery(id), CancellationToken.None);

        private Task<StayPropertyModel> CreateAsync(string name) =>
            new CreateStayPropertyCommandHandler(host.Context, Reader()).Handle(new CreateStayPropertyCommand(name), CancellationToken.None);

        private Task<StayPropertyModel> UpdateAsync(StayPropertyModel p, string? slug = null, string? summary = null, string? description = null, string? type = null,
            int? guests = null, int? bedrooms = null, int? beds = null, decimal? bathrooms = null, IReadOnlyList<string>? amenities = null, string? rules = null,
            StayAddressModel? address = null, string? timeZone = null, string? instructions = null, bool keepSlug = true, bool? galleryOnly = null) =>
            new UpdateStayPropertyCommandHandler(host.Context, Reader()).Handle(new UpdateStayPropertyCommand(p.Id, p.Name, slug ?? (keepSlug ? p.Slug : null),
                summary ?? p.Summary, description ?? p.Description, type ?? p.PropertyType, guests ?? p.MaxGuests, bedrooms ?? p.Bedrooms, beds ?? p.Beds,
                bathrooms ?? p.Bathrooms, amenities ?? p.Amenities, rules ?? p.HouseRules, address ?? p.Address, timeZone ?? p.TimeZone, p.CheckInTime, p.CheckOutTime,
                instructions ?? p.CheckInInstructions, galleryOnly), CancellationToken.None);

        private Task<StayPropertyModel> PhotosAsync(Guid id, params Guid[] photoIds) =>
            new SetStayPropertyPhotosCommandHandler(host.Context, Reader()).Handle(new SetStayPropertyPhotosCommand(id, photoIds), CancellationToken.None);

        private Task<StayPropertyModel> SetAsync(Guid id, string status)
        {
            var clock = new Mock<TimeProvider>();
            clock.Setup(c => c.GetUtcNow()).Returns(Now);
            return new SetStayPropertyStatusCommandHandler(host.Context, Reader(), clock.Object).Handle(new SetStayPropertyStatusCommand(id, status), CancellationToken.None);
        }

        private async Task<StayPropertyModel> ListedAsync(string name, params Guid[] photoIds)
        {
            var property = await CreateAsync(name);
            await PhotosAsync(property.Id, photoIds.Length == 0 ? [photoId] : photoIds);
            return await SetAsync(property.Id, StayPropertyStatuses.Listed);
        }

        private sealed class Edge : ISiteContentEdge
        {
            public List<string> Calls { get; } = [];
            public Dictionary<int, string> Written { get; } = [];
            public Dictionary<int, string> Stays { get; } = [];

            public Task WriteVersionAsync(string tenantIdentifier, int version, string templateKey, int templateVersion, string json, CancellationToken cancellationToken)
            {
                Calls.Add($"write {tenantIdentifier} {version} {templateKey}@{templateVersion}");
                Written[version] = json;
                return Task.CompletedTask;
            }

            public Task WriteStaysAsync(string tenantIdentifier, int version, string json, CancellationToken cancellationToken)
            {
                Calls.Add($"stays {tenantIdentifier} {version}");
                Stays[version] = json;
                return Task.CompletedTask;
            }

            public Task PointToVersionAsync(string tenantIdentifier, int version, CancellationToken cancellationToken)
            {
                Calls.Add($"point {tenantIdentifier} {version}");
                return Task.CompletedTask;
            }
        }
    }
}
