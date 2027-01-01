using Elysian.Application.Exceptions;
using Elysian.Application.Features.Stays;
using Elysian.Application.Interfaces;
using Elysian.Domain.Constants;
using Elysian.Domain.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace Elysian.Tests.Stays
{
    /// <summary>A property's pages: each saved alone, copied, started from a pasted listing, and its map</summary>
    public partial class StayPropertyTests
    {
        private sealed class Clock : TimeProvider
        {
            public override DateTimeOffset GetUtcNow() => Now;
        }

        private Task<StayPropertyPagesModel> SavePagesAsync(SaveStayPropertyPagesCommand command, StayMaps? maps = null)
        {
            Assert.Empty(new SaveStayPropertyPagesCommandValidator().Validate(command).Errors);
            return new SaveStayPropertyPagesCommandHandler(host.Context, Reader(), new Clock(), maps).Handle(command, CancellationToken.None);
        }

        private static StayFeesPart Fees(long cleaning = 9500) => new(cleaning, null, 0, 0, null, 0, [new StayTax("Lodging tax", 10, false)]);

        [Fact]
        public async Task Saving_one_page_leaves_every_other_as_it_was()
        {
            var property = await CreateAsync("The Lake Cabin");
            await SavePagesAsync(new(property.Id, Rooms: new(4, new StayRooms([new("r1", "bedroom", "Main bedroom", [new("king", 1), new("king", 1)])], 1, 1))));
            await SavePagesAsync(new(property.Id, Arrival: new("16:00", null, null, "4417", "Lake", "loons", "Turn left.")));
            var pages = await SavePagesAsync(new(property.Id, Prices: new(18000, 22000, [5, 6], null)));

            // Two of one kind of bed are one line, and the counts on the site are those of the rooms
            Assert.Equal((4, 1, 2, 1.5m), (pages.Property.MaxGuests, pages.Property.Bedrooms, pages.Property.Beds, pages.Property.Bathrooms));
            Assert.Equal(("16:00", "4417", "loons"), (pages.Property.CheckInTime, pages.Details.DoorCode, pages.Details.WifiPassword));
            Assert.Equal(18000, pages.Pricing.NightlyCents);
            Assert.Equal(StayPropertyStatuses.Draft, pages.Property.Status);
        }

        [Fact]
        public async Task A_door_code_is_never_published_nor_written_in_a_log()
        {
            var property = await ListedAsync("The Lake Cabin");
            var save = new SaveStayPropertyPagesCommand(property.Id, Arrival: new("16:00", null, null, "4417-secret", "Lake", "loons-secret", "Turn left at the red barn."), Guide: new StayGuide([]));
            await SavePagesAsync(save);

            Assert.DoesNotContain("secret", save.ToString());
            Assert.DoesNotContain("secret", save.Arrival!.ToString());
            Assert.NotEmpty(edge.Stays);
            Assert.All(edge.Stays.Values, json => Assert.DoesNotContain("secret", json));
            Assert.All(edge.Stays.Values, json => Assert.DoesNotContain("red barn", json));
        }

        [Fact]
        public async Task A_price_is_shown_before_it_is_saved_and_saves_nothing()
        {
            var property = await CreateAsync("The Lake Cabin");
            var preview = (await new PreviewStayPriceQueryHandler(host.Context, new Clock()).Handle(new(property.Id, 3, new(20000, null, null, null), Fees()), CancellationToken.None)).Quote!;

            // Three nights at $200, $95 to clean, and a tenth of the nights
            Assert.Equal((60000, 9500, 6000, 75500), (preview.NightsCents, preview.CleaningCents, preview.TaxCents, preview.TotalCents));
            host.Context.ChangeTracker.Clear();
            Assert.Null((await host.Context.StayProperties.SingleAsync()).NightlyRateCents);
            Assert.Null((await new PreviewStayPriceQueryHandler(host.Context, new Clock()).Handle(new(property.Id, 3), CancellationToken.None)).Quote);
        }

        [Fact]
        public async Task A_copy_has_the_prices_and_rules_and_nothing_that_is_one_places_alone()
        {
            var property = await ListedAsync("The Lake Cabin");
            await SavePagesAsync(new(property.Id, Prices: new(18000, null, null, null), Fees: Fees(), Arrival: new("16:00", null, null, "4417", "Lake", "loons", "Turn left."),
                Location: new(new StayAddressModel("1 Shore Rd", null, "Ely", "MN", "55731", "US"), "America/Chicago", false, [new StayNearby("The lake", "2 min walk")])));
            await new SaveStaySeasonCommandHandler(host.Context, Reader(), new Clock()).Handle(new(property.Id, null, "Summer", new(2027, 6, 1), new(2027, 8, 31), 24000, null, 3), CancellationToken.None);

            var copy = await new CopyStayPropertyCommandHandler(host.Context, Reader()).Handle(new(property.Id, "The Loft"), CancellationToken.None);
            host.Context.ChangeTracker.Clear();
            var made = await host.Context.StayProperties.SingleAsync(p => p.StayPropertyId == copy.Id);

            Assert.Equal(("The Loft", "the-loft", StayPropertyStatuses.Draft, 18000L, 9500L), (made.Name, made.Slug, made.Status, made.NightlyRateCents!.Value, made.CleaningFeeCents));
            Assert.Equal(new TimeOnly(16, 0), made.CheckInTime);
            Assert.All(new[] { made.DoorCode, made.WifiName, made.WifiPassword, made.CheckInInstructions, made.AddressLine1, made.City, made.NearbyJson, made.MapKey, made.FeedKey }, Assert.Null);
            Assert.Empty(copy.Photos);
            Assert.Equal("Summer", (await host.Context.StayRates.SingleAsync(r => r.StayPropertyId == copy.Id)).Name);
            Assert.Equal("4417", (await host.Context.StayProperties.SingleAsync(p => p.StayPropertyId == property.Id)).DoorCode);
        }

        [Fact]
        public async Task A_pasted_listing_starts_a_draft_from_the_parts_that_make_sense_and_keeps_nothing_of_the_rest()
        {
            var read = new StayListingRead("The Lake Cabin", "cabin", "Quiet, on the water", "A cabin.", 4, [new("r1", "bedroom", "Main bedroom", [new("king", 1)])], 1, 0,
                ["wifi", "made-up"], "Ely", "MN", "25:99", "10:00", null, null, null, null, null, ["Start the dishwasher"], null);
            var assistant = new Assistant { Listing = read };
            var made = await new CreateStayFromListingCommandHandler(host.Context, new StayAssistance(host.Context, assistant, new Clock()), Reader())
                .Handle(new(new string('x', 100)), CancellationToken.None);

            Assert.Equal(("The Lake Cabin", StayPropertyStatuses.Draft, "Quiet, on the water", 4, 1), (made.Property.Name, made.Property.Status, made.Property.Summary, made.Property.MaxGuests, made.Property.Beds));
            Assert.Equal(["wifi"], made.Property.Amenities);
            // A time that isn't one is left as most places have it
            Assert.Equal(("15:00", "10:00"), (made.Property.CheckInTime, made.Property.CheckOutTime));
            Assert.Equal(["overview", "rooms", "amenities", "location", "checkout"], made.Filled);
            Assert.Equal(StayAssistance.ListingPrompt, (await host.Context.AssistantUsages.SingleAsync()).PromptVersion);
            Assert.Empty(edge.Calls);
        }

        [Fact]
        public async Task The_assistant_answers_plainly_when_it_is_off_used_up_or_has_no_answer_and_makes_nothing()
        {
            async Task<string> Refused(IStayAssistant? assistant) => (await Assert.ThrowsAsync<ConflictException>(() =>
                new CreateStayFromListingCommandHandler(host.Context, new StayAssistance(host.Context, assistant, new Clock()), Reader()).Handle(new(new string('x', 100)), CancellationToken.None))).Message;

            Assert.Equal(StayAssistance.NotHere, await Refused(null));
            Assert.Equal(StayAssistance.NotHere, await Refused(new Assistant { Available = false }));
            // What was asked and not answered still counts
            Assert.Equal(StayAssistance.NotNow, await Refused(new Assistant()));
            Assert.Equal(StayAssistance.NotNow, await Refused(new Assistant()));
            Assert.Equal(StayAssistance.UsedUp, await Refused(new Assistant()));
            Assert.Empty(await host.Context.StayProperties.ToListAsync());
        }

        [Fact]
        public async Task Photos_are_sorted_only_into_rooms_there_are_and_nothing_is_saved()
        {
            var property = await CreateAsync("The Lake Cabin");
            await PhotosAsync(property.Id, photoId, secondPhotoId);
            await SavePagesAsync(new(property.Id, Rooms: new(4, new StayRooms([new("r1", "bedroom", "Main bedroom", [new("king", 1)])], 1, 0))));
            var assistant = new Assistant { Sorted = [new(0, "r1"), new(1, "somebody-elses"), new(7, "r1"), new(0, "kitchen")] };

            var sorted = await new SortStayPhotosCommandHandler(host.Context, new StayAssistance(host.Context, assistant, new Clock()), Storage(), host.TenantAccessor).Handle(new(property.Id), CancellationToken.None);

            Assert.Equal(new Dictionary<Guid, string> { [photoId] = "r1" }, sorted);
            Assert.All(assistant.Asked, photo => Assert.StartsWith("https://img.example.com/", photo.Address));
            Assert.All(await host.Context.StayPropertyPhotos.ToListAsync(), p => Assert.Null(p.RoomKey));
        }

        [Fact]
        public async Task A_map_is_drawn_from_the_town_and_never_the_street_and_only_when_the_town_changes()
        {
            var property = await CreateAsync("The Lake Cabin");
            var maps = Maps(out var pictures);
            StayLocationPart At(string street, string city, bool off = false) => new(new StayAddressModel(street, null, city, "MN", "55731", "US"), "America/Chicago", off, null);

            await SavePagesAsync(new(property.Id, Location: At("1 Shore Rd", "Ely")), maps);
            var first = (await host.Context.StayProperties.SingleAsync()).MapKey;
            Assert.NotNull(first);
            await SavePagesAsync(new(property.Id, Location: At("2 Shore Rd", "Ely")), maps);
            Assert.Equal(first, (await host.Context.StayProperties.SingleAsync()).MapKey);
            Assert.Equal(["Ely, MN, 55731"], pictures.Asked);

            // Somewhere else, and the service has no answer: no map rather than the old town's, and the page still saves
            pictures.Fails = true;
            var pages = await SavePagesAsync(new(property.Id, Location: At("1 Main St", "Duluth")), maps);
            Assert.Equal("Duluth", pages.Property.Address.City);
            Assert.Null((await host.Context.StayProperties.SingleAsync()).MapKey);
        }

        [Fact]
        public async Task A_code_is_one_of_a_kind_whatever_its_capitals_and_takes_a_share_or_an_amount()
        {
            Task<StayOffersModel> Save(string code, int? percent, long? cents = null, Guid? id = null) =>
                new SaveStayCodeCommandHandler(host.Context).Handle(new(id, code, percent, cents, null, null, null, null, null), CancellationToken.None);

            var saved = Assert.Single((await Save(" fall10 ", 10)).Codes);
            Assert.Equal(("FALL10", 10, 0), (saved.Code, saved.Percent!.Value, saved.Used));
            Assert.Equal(StayOffers.CodeTaken, (await Assert.ThrowsAsync<ConflictException>(() => Save("Fall10", 20))).Message);
            Assert.Equal(5000, Assert.Single((await Save("FALL10", null, 5000, saved.Id)).Codes).Cents);

            var rules = new SaveStayCodeCommandValidator();
            Assert.False(rules.Validate(new SaveStayCodeCommand(null, "BOTH", 10, 5000, null, null, null, null, null)).IsValid);
            Assert.False(rules.Validate(new SaveStayCodeCommand(null, "NEITHER", null, null, null, null, null, null, null)).IsValid);
            Assert.False(rules.Validate(new SaveStayCodeCommand(null, "TWO WORDS", 10, null, null, null, null, null, null)).IsValid);
            Assert.Empty((await new DeleteStayCodeCommandHandler(host.Context).Handle(new(saved.Id), CancellationToken.None)).Codes);
        }

        private StayMaps Maps(out Pictures pictures)
        {
            pictures = new Pictures();
            var processor = new Mock<IPhotoProcessor>();
            processor.Setup(p => p.ProcessAsync(It.IsAny<Stream>(), It.IsAny<IReadOnlyCollection<int>>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((Stream _, IReadOnlyCollection<int> widths, CancellationToken _) => new ProcessedPhoto(1200, 600, "data:", [.. widths.Select(w => new PhotoVariant(w, w / 2, [1], "image/webp"))]));
            return new StayMaps(host.Context, pictures, processor.Object, Storage(), host.TenantAccessor, NullLogger<StayMaps>.Instance);
        }

        private sealed class Pictures : IMapPictures
        {
            public bool Available => true;
            public bool Fails { get; set; }
            public List<string> Asked { get; } = [];

            public Task<byte[]?> DrawAsync(string area, int width, int height, CancellationToken cancellationToken = default)
            {
                Asked.Add(area);
                return Fails ? throw new HttpRequestException("down") : Task.FromResult<byte[]?>([1, 2, 3]);
            }
        }

        private sealed class Assistant : IStayAssistant
        {
            public bool Available { get; init; } = true;
            public int PerDay => 2;
            public StayListingRead? Listing { get; init; }
            public IReadOnlyList<StaySortedPhoto>? Sorted { get; init; }
            public IReadOnlyList<StayAskPhoto> Asked { get; private set; } = [];

            public Task<StayAssistantSaid<StayListingRead>> ReadListingAsync(string listing, CancellationToken cancellationToken = default) =>
                Task.FromResult(new StayAssistantSaid<StayListingRead>(Listing, Listing == null ? AssistantOutcome.Error : AssistantOutcome.Answered));

            public Task<StayAssistantSaid<IReadOnlyList<StaySortedPhoto>>> SortPhotosAsync(IReadOnlyList<StayAskPhoto> photos, IReadOnlyList<StayAskRoom> rooms, CancellationToken cancellationToken = default)
            {
                Asked = photos;
                return Task.FromResult(new StayAssistantSaid<IReadOnlyList<StaySortedPhoto>>(Sorted, AssistantOutcome.Answered));
            }
        }
    }
}
