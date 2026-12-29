using System.Text.Json;
using Elysian.Application.Exceptions;
using Elysian.Application.Features.Shop;
using Elysian.Application.Interfaces;
using Elysian.Domain.Data;
using Elysian.Domain.Platforms;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace Elysian.Tests.Shop
{
    /// <summary>A service in the catalogue, how a location books them, and the business's own calendar</summary>
    public partial class ShopCatalogTests
    {
        private static ITenantModuleService Modules(bool services)
        {
            var modules = new Mock<ITenantModuleService>();
            modules.Setup(m => m.IsEnabledAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync((string module, CancellationToken _) => services || module != ModuleNames.Services);
            return modules.Object;
        }

        private static IGoogleTokenStore Google(bool connected)
        {
            var store = new Mock<IGoogleTokenStore>();
            store.Setup(s => s.GetAsync(It.IsAny<CancellationToken>()))
                .ReturnsAsync(connected ? new GoogleToken("refresh", "owner@example.com", null, null, null, DateTimeOffset.UnixEpoch, null) : null);
            return store.Object;
        }

        private ShopOrderingReader Ordering(bool services, bool calendar = false) =>
            new(host.Context, Reader(), null, Modules(services), Google(calendar));

        private Task<ShopItemModel> CreateServiceAsync(string name, long priceCents = 0, bool services = true) =>
            new CreateShopItemCommandHandler(host.Context, new ShopCatalogReader(host.Context, Storage(), host.TenantAccessor, Publisher(), null, Modules(services)))
                .Handle(new CreateShopItemCommand(name, null, priceCents, ShopItemKinds.Service), CancellationToken.None);

        private Task<ShopItemModel> SaveServiceAsync(Guid id, int minutes, string? place, long? deposit = null) =>
            new SaveShopItemServiceCommandHandler(host.Context, Reader()).Handle(new SaveShopItemServiceCommand(id, minutes, place, deposit), CancellationToken.None);

        private Task<ShopOrderingModel> SaveServicesAsync(Guid location, bool enabled = true, int capacity = 1, int step = 30, int lead = 120, int days = 30) =>
            new SaveShopLocationServicesCommandHandler(host.Context, Ordering(services: true))
                .Handle(new SaveShopLocationServicesCommand(location, enabled, capacity, step, lead, days), CancellationToken.None);

        // ---- In the catalogue

        [Fact]
        public async Task A_service_starts_as_an_hour_at_the_business_paid_in_full_and_is_handed_over_no_way()
        {
            var cut = await CreateServiceAsync("Haircut", 3500);

            Assert.Equal((ShopItemKinds.Service, 60, ShopServicePlaces.Shop, (long?)null), (cut.Kind, cut.DurationMinutes, cut.ServicePlace, cut.DepositCents));
            Assert.Equal((false, false, false, false), (cut.Pickup, cut.Delivery, cut.Shipping, cut.TracksStock));
            var catalog = await CatalogAsync();
            Assert.Equal(ShopItemKinds.Service, Assert.Single(catalog.Items).Kind);

            // Saving its words leaves the ways alone, whatever the form sent, and counts nothing
            var saved = await UpdateAsync(cut.Id, new UpdateShopItemCommand(cut.Id, "Haircut", null, "Wash, cut and dry", null, null, 3500, TracksStock: true, Pickup: true, Delivery: true,
                PrepMinutes: 30));
            Assert.Equal((false, false, false, false, (int?)null), (saved.Pickup, saved.Delivery, saved.Shipping, saved.TracksStock, saved.PrepMinutes));
            Assert.Equal("Wash, cut and dry", saved.Summary);

            // A good, as it always was: no place and no deposit, and it has to be handed over somehow
            var loaf = await CreateAsync("Sourdough loaf", priceCents: 800);
            Assert.Equal((ShopItemKinds.Good, (string?)null, (long?)null, (int?)null), (loaf.Kind, loaf.ServicePlace, loaf.DepositCents, loaf.DurationMinutes));
            var refused = await Assert.ThrowsAsync<CustomValidationException>(() =>
                UpdateAsync(loaf.Id, new UpdateShopItemCommand(loaf.Id, "Sourdough loaf", null, null, null, null, 800, Pickup: false, Delivery: false)));
            Assert.Equal(ShopCatalogs.NeedsWay, refused.Errors["Pickup"].Single());
            var json = JsonSerializer.Serialize(loaf, new JsonSerializerOptions(JsonSerializerDefaults.Web));
            Assert.DoesNotContain("servicePlace", json);
            Assert.DoesNotContain("depositCents", json);
        }

        [Fact]
        public async Task A_site_that_books_no_services_cant_add_one_and_its_catalogue_doesnt_offer_to()
        {
            var refused = await Assert.ThrowsAsync<ConflictException>(() => CreateServiceAsync("Haircut", services: false));

            Assert.Equal(ShopCatalogs.NoServices, refused.Message);
            Assert.Equal(0, await host.OtherContext().ShopItems.CountAsync());
            var without = new ShopCatalogReader(host.Context, Storage(), host.TenantAccessor, Publisher(), null, Modules(false));
            Assert.False((await without.CatalogAsync(null, CancellationToken.None)).Services);
            Assert.True((await CatalogAsync()).Services);
            Assert.False(new CreateShopItemCommandValidator().Validate(new CreateShopItemCommand("Haircut", null, 0, "subscription")).IsValid);
        }

        [Fact]
        public async Task A_services_length_place_and_deposit_are_checked_and_go_to_its_page()
        {
            var cut = await CreateServiceAsync("Haircut", 3500);
            await StatusAsync(cut.Id, ShopItemStatuses.Active);

            var validator = new SaveShopItemServiceCommandValidator();
            SaveShopItemServiceCommand With(int minutes = 45, string? place = ShopServicePlaces.Shop, long? deposit = null) => new(cut.Id, minutes, place, deposit);
            Assert.True(validator.Validate(With()).IsValid);
            Assert.True(validator.Validate(With(minutes: 480, place: ShopServicePlaces.Either, deposit: 50)).IsValid);
            // Ten minutes, nine hours, fifty minutes; nowhere; a deposit too small to charge
            Assert.False(validator.Validate(With(minutes: 10)).IsValid);
            Assert.False(validator.Validate(With(minutes: 540)).IsValid);
            Assert.False(validator.Validate(With(minutes: 50)).IsValid);
            Assert.False(validator.Validate(With(place: null)).IsValid);
            Assert.False(validator.Validate(With(place: "moon")).IsValid);
            Assert.False(validator.Validate(With(deposit: 49)).IsValid);
            Assert.False(validator.Validate(With(deposit: 0)).IsValid);

            // A deposit that is the whole price is no deposit
            var tooMuch = await Assert.ThrowsAsync<CustomValidationException>(() => SaveServiceAsync(cut.Id, 45, ShopServicePlaces.Shop, 3500));
            Assert.Equal(SaveShopItemServiceCommandHandler.DepositTooMuch, tooMuch.Errors[nameof(SaveShopItemServiceCommand.DepositCents)].Single());

            var saved = await SaveServiceAsync(cut.Id, 45, ShopServicePlaces.Either, 1000);

            Assert.Equal((45, ShopServicePlaces.Either, (long?)1000, true), (saved.DurationMinutes, saved.ServicePlace, saved.DepositCents, saved.OnSite));
            var version = edge.Catalogs.Keys.Max();
            var card = JsonDocument.Parse(edge.Catalogs[version]).RootElement.GetProperty("items")[0];
            Assert.Equal((ShopItemKinds.Service, 45), (card.GetProperty("kind").GetString(), card.GetProperty("durationMinutes").GetInt32()));
            var page = JsonDocument.Parse(edge.Items[(cut.Id, card.GetProperty("rev").GetString()!)]).RootElement;
            Assert.Equal((ShopItemKinds.Service, 45, ShopServicePlaces.Either, 1000L),
                (page.GetProperty("kind").GetString(), page.GetProperty("durationMinutes").GetInt32(), page.GetProperty("servicePlace").GetString(), page.GetProperty("depositCents").GetInt64()));

            // What a good is given isn't a service's to have
            var loaf = await CreateAsync("Sourdough loaf", priceCents: 800);
            Assert.Equal(ShopCatalogs.NotAService, (await Assert.ThrowsAsync<ConflictException>(() => SaveServiceAsync(loaf.Id, 45, ShopServicePlaces.Shop))).Message);
        }

        [Fact]
        public async Task A_goods_page_is_written_exactly_as_it_was_before_there_were_services()
        {
            var loaf = await CreateAsync("Sourdough loaf", priceCents: 800);
            await StatusAsync(loaf.Id, ShopItemStatuses.Active);

            var card = JsonDocument.Parse(edge.Catalogs[2]).RootElement.GetProperty("items")[0];
            var json = edge.Items[(loaf.Id, card.GetProperty("rev").GetString()!)];
            Assert.False(card.TryGetProperty("durationMinutes", out _));

            Assert.DoesNotContain("servicePlace", json);
            Assert.DoesNotContain("depositCents", json);
            Assert.DoesNotContain("durationMinutes", json);
        }

        // ---- How a location books them

        [Fact]
        public async Task A_location_that_takes_bookings_makes_booking_one_of_the_ways_the_site_is_told_of()
        {
            var cut = await CreateServiceAsync("Haircut", 3500);
            await StatusAsync(cut.Id, ShopItemStatuses.Active);
            var mill = await LocationAsync();
            edge.Calls.Clear();

            var model = await SaveServicesAsync(mill, capacity: 3, step: 15, lead: 60, days: 14);

            Assert.True(model.TakesOrders);
            Assert.Equal(new ShopServiceSettings(true, 3, 15, 60, 14), Assert.Single(model.Locations).Services);
            Assert.NotNull(model.Services);
            Assert.Equal((false, 24, false, false), (model.Services!.Tips, model.Services.CancelHours, model.Services.FollowCalendar, model.Services.CalendarConnected));
            Assert.Equal(["catalog:3", "write:3", "point:3"], edge.Calls);
            Assert.Equal([ShopMethods.Service], Ways(3));

            // How many at once changes what a customer is offered, and nothing a published page is drawn from
            edge.Calls.Clear();
            await SaveServicesAsync(mill, capacity: 1);
            Assert.Empty(edge.Calls);
            var row = await host.OtherContext().ShopLocations.SingleAsync();
            Assert.Equal((true, 1, 30, 120, 30), (row.ServicesEnabled, row.ServiceCapacity, row.ServiceStepMinutes, row.ServiceLeadMinutes, row.ServiceDaysAhead));
            // Pickup was never switched on by any of it
            Assert.Equal((false, false), (row.PickupEnabled, row.DeliveryEnabled));

            await SaveServicesAsync(mill, enabled: false);
            Assert.Null(OrderingOnSite(4));
        }

        [Fact]
        public async Task A_locations_booking_settings_are_checked_and_it_needs_opening_hours()
        {
            var validator = new SaveShopLocationServicesCommandValidator();
            SaveShopLocationServicesCommand With(int capacity = 1, int step = 30, int lead = 120, int days = 30) => new(Guid.NewGuid(), true, capacity, step, lead, days);
            Assert.True(validator.Validate(With()).IsValid);
            Assert.True(validator.Validate(With(capacity: 20, step: 60, lead: 0, days: 90)).IsValid);
            Assert.False(validator.Validate(With(capacity: 0)).IsValid);
            Assert.False(validator.Validate(With(capacity: 21)).IsValid);
            Assert.False(validator.Validate(With(step: 20)).IsValid);
            Assert.False(validator.Validate(With(lead: -1)).IsValid);
            Assert.False(validator.Validate(With(lead: 15 * 24 * 60)).IsValid);
            Assert.False(validator.Validate(With(days: 0)).IsValid);
            Assert.False(validator.Validate(With(days: 91)).IsValid);

            var bare = await LocationAsync("Pop-up", hours: false);
            var refused = await Assert.ThrowsAsync<CustomValidationException>(() => SaveServicesAsync(bare));
            Assert.Equal(ShopOrdering.NoHours, refused.Errors[nameof(SaveShopLocationServicesCommand.Enabled)].Single());
            Assert.Equal(0, await host.OtherContext().ShopLocations.CountAsync());
            // Switched off, it can be saved without them
            await SaveServicesAsync(bare, enabled: false);
        }

        [Fact]
        public async Task A_site_that_books_no_services_is_shown_nothing_about_them()
        {
            await LocationAsync();

            var model = await Ordering(services: false).ModelAsync(null, CancellationToken.None);

            Assert.Null(model.Services);
            Assert.Null(Assert.Single(model.Locations).Services);
            var json = JsonSerializer.Serialize(model, new JsonSerializerOptions(JsonSerializerDefaults.Web));
            Assert.DoesNotContain("services", json);
        }

        [Fact]
        public async Task Following_a_calendar_needs_one_to_be_connected()
        {
            Task<ShopOrderingModel> Save(bool follow, bool connected, int cancelHours = 48) =>
                new SaveShopServiceSettingsCommandHandler(host.Context, Ordering(services: true, calendar: connected))
                    .Handle(new SaveShopServiceSettingsCommand(true, cancelHours, follow), CancellationToken.None);

            var refused = await Assert.ThrowsAsync<CustomValidationException>(() => Save(follow: true, connected: false));
            Assert.Equal(ShopOrdering.NoCalendar, refused.Errors[nameof(SaveShopServiceSettingsCommand.FollowCalendar)].Single());
            Assert.Equal(0, await host.OtherContext().ShopSettings.CountAsync());

            var off = await Save(follow: false, connected: false);
            Assert.Equal((true, 48, false, false), (off.Services!.Tips, off.Services.CancelHours, off.Services.FollowCalendar, off.Services.CalendarConnected));

            var on = await Save(follow: true, connected: true, cancelHours: 0);
            Assert.Equal((0, true, true), (on.Services!.CancelHours, on.Services.FollowCalendar, on.Services.CalendarConnected));
            // Disconnected later, the other settings can still be saved: nothing new is being asked of a calendar that isn't there
            var after = await Save(follow: true, connected: false, cancelHours: 12);
            Assert.Equal((12, true, false), (after.Services!.CancelHours, after.Services.FollowCalendar, after.Services.CalendarConnected));
            // None of it touched what the shop's other settings were
            var row = await host.OtherContext().ShopSettings.SingleAsync();
            Assert.Equal((false, false, false), (row.AcceptByHand, row.ShippingEnabled, row.TipsOnPickup));

            var validator = new SaveShopServiceSettingsCommandValidator();
            Assert.False(validator.Validate(new SaveShopServiceSettingsCommand(false, -1, false)).IsValid);
            Assert.False(validator.Validate(new SaveShopServiceSettingsCommand(false, ShopSetting.MaxServiceCancelHours + 1, false)).IsValid);
        }

        // ---- The business's own calendar

        private static readonly TimeZoneInfo NewYork = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");
        private static readonly DateTimeOffset Morning = new(2026, 12, 24, 15, 0, 0, TimeSpan.Zero);

        private GoogleShopCalendar Calendar(IGoogleCalendarService google, IMemoryCache? cache = null) =>
            new(google, host.TenantAccessor, NullLogger<GoogleShopCalendar>.Instance, cache);

        [Fact]
        public async Task What_is_on_the_calendar_is_busy_except_the_sites_own_bookings_and_what_is_marked_free()
        {
            var google = new Mock<IGoogleCalendarService>();
            google.Setup(g => g.GetEventsAsync(It.IsAny<DateTimeOffset>(), It.IsAny<DateTimeOffset>(), It.IsAny<CancellationToken>())).ReturnsAsync(
            [
                CalendarEvent.Timed(Morning.AddHours(1), Morning.AddHours(2)),
                // An appointment this site wrote there: its time is counted from the database
                CalendarEvent.Timed(Morning.AddHours(3), Morning.AddHours(4)) with { IsBooking = true },
                CalendarEvent.Timed(Morning.AddHours(5), Morning.AddHours(6)) with { IsFree = true },
                // A day off, which is the location's own day and not UTC's
                CalendarEvent.AllDay(new DateOnly(2026, 12, 26), new DateOnly(2026, 12, 27)),
                // Something with no length takes no time
                CalendarEvent.Timed(Morning, Morning),
            ]);
            var cache = new MemoryCache(new MemoryCacheOptions());

            var busy = await Calendar(google.Object, cache).BusyAsync(Morning, Morning.AddDays(7), NewYork, CancellationToken.None);

            Assert.Equal(
            [
                new ShopBusy(Morning.AddHours(1), Morning.AddHours(2)),
                new ShopBusy(new DateTimeOffset(2026, 12, 26, 5, 0, 0, TimeSpan.Zero), new DateTimeOffset(2026, 12, 27, 5, 0, 0, TimeSpan.Zero)),
            ], busy);

            // A customer choosing a time asks several times in a minute: Google is asked once
            await Calendar(google.Object, cache).BusyAsync(Morning.AddSeconds(20), Morning.AddDays(7).AddSeconds(20), NewYork, CancellationToken.None);
            google.Verify(g => g.GetEventsAsync(It.IsAny<DateTimeOffset>(), It.IsAny<DateTimeOffset>(), It.IsAny<CancellationToken>()), Times.Once);
        }

        [Fact]
        public async Task A_calendar_that_fails_says_nothing_is_busy_and_never_throws()
        {
            var google = new Mock<IGoogleCalendarService>();
            google.Setup(g => g.GetEventsAsync(It.IsAny<DateTimeOffset>(), It.IsAny<DateTimeOffset>(), It.IsAny<CancellationToken>())).ThrowsAsync(new HttpRequestException("down"));
            google.Setup(g => g.CreateEventAsync(It.IsAny<NewCalendarEvent>(), It.IsAny<CancellationToken>())).ThrowsAsync(new InvalidOperationException("revoked"));
            google.Setup(g => g.DeleteEventAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ThrowsAsync(new HttpRequestException("down"));
            var order = new ShopOrder { ShopOrderId = Guid.NewGuid(), Number = 1001, WindowStart = Morning, WindowEnd = Morning.AddHours(1), TimeZone = "America/New_York" };
            var calendar = Calendar(google.Object, new MemoryCache(new MemoryCacheOptions()));

            Assert.Empty(await calendar.BusyAsync(Morning, Morning.AddDays(7), NewYork, CancellationToken.None));
            Assert.Null(await calendar.PutAsync(order, "Haircut: Ana Reyes", null, CancellationToken.None));
            Assert.False(await calendar.RemoveAsync("shop123", CancellationToken.None));
            // A failure isn't kept: the next customer's page asks again
            await calendar.BusyAsync(Morning, Morning.AddDays(7), NewYork, CancellationToken.None);
            google.Verify(g => g.GetEventsAsync(It.IsAny<DateTimeOffset>(), It.IsAny<DateTimeOffset>(), It.IsAny<CancellationToken>()), Times.Exactly(2));
        }

        [Fact]
        public async Task An_appointments_copy_is_written_under_an_id_made_from_its_order_and_marked_as_the_sites_own()
        {
            NewCalendarEvent? written = null;
            var google = new Mock<IGoogleCalendarService>();
            google.Setup(g => g.CreateEventAsync(It.IsAny<NewCalendarEvent>(), It.IsAny<CancellationToken>()))
                .Callback<NewCalendarEvent, CancellationToken>((e, _) => written = e).ReturnsAsync(false);
            google.Setup(g => g.DeleteEventAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(false);
            var order = new ShopOrder { ShopOrderId = Guid.NewGuid(), Number = 1001, WindowStart = Morning, WindowEnd = Morning.AddHours(1), TimeZone = "America/New_York" };

            var id = await Calendar(google.Object).PutAsync(order, "Haircut: Ana Reyes", "Booking #1001", CancellationToken.None);

            // "It is there already" is the same appointment written twice, which is what was wanted
            Assert.Equal($"shop{order.ShopOrderId:N}", id);
            Assert.Matches("^[a-v0-9]{5,1024}$", id);
            Assert.Equal((id, "Haircut: Ana Reyes", "Booking #1001", Morning, Morning.AddHours(1), "America/New_York", false),
                (written!.Id, written.Summary, written.Description, written.Start, written.End, written.TimeZone, written.Tentative));
            Assert.Equal("true", written.PrivateProperties["elysianBooking"]);
            Assert.Equal(order.ShopOrderId.ToString(), written.PrivateProperties[GoogleShopCalendar.OrderProperty]);
            // Already gone is gone
            Assert.True(await Calendar(google.Object).RemoveAsync(id!, CancellationToken.None));
            // An order with no time has nothing to copy
            Assert.Null(await Calendar(google.Object).PutAsync(new ShopOrder { ShopOrderId = Guid.NewGuid() }, "x", null, CancellationToken.None));
        }
    }
}
