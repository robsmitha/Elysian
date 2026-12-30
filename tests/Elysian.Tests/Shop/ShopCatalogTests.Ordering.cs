using System.Text.Json;
using Elysian.Application.Exceptions;
using Elysian.Application.Features.Business;
using Elysian.Application.Features.Shop;
using Elysian.Domain.Data;
using Microsoft.EntityFrameworkCore;

namespace Elysian.Tests.Shop
{
    /// <summary>How a shop says an order reaches its customer: each location's pickup and delivery, the site's own settings, codes and stock</summary>
    public partial class ShopCatalogTests
    {
        private static readonly ShopMethodSettings Off = new(false, 30, 30, 10, 14, null);
        private static readonly ShopMethodSettings On = new(true, 45, 30, 4, 7, "14:00");

        private async Task<Guid> LocationAsync(string name = "Mill Street", bool hours = true)
        {
            var id = Guid.NewGuid();
            host.Context.BusinessLocations.Add(new BusinessLocation
            {
                BusinessLocationId = id, Slug = name.ToLowerInvariant().Replace(' ', '-'), Name = name, TimeZone = "America/New_York",
                SortOrder = await host.Context.BusinessLocations.CountAsync(),
                HoursJson = hours ? BusinessHours.WeekJson([new HoursWindow(1, "09:00", "17:00")]) : null,
            });
            await host.Context.SaveChangesAsync();
            return id;
        }

        private ShopOrderingReader Ordering() => new(host.Context, Reader(), null);

        private Task<ShopOrderingModel> SaveLocationAsync(Guid location, ShopMethodSettings pickup, ShopMethodSettings? delivery = null, long? freeOver = null, decimal tax = 0) =>
            new SaveShopLocationOrderingCommandHandler(host.Context, Ordering())
                .Handle(new SaveShopLocationOrderingCommand(location, pickup, delivery ?? Off, freeOver, tax), CancellationToken.None);

        private Task<ShopOrderingModel> SaveZonesAsync(Guid location, params ShopDeliveryZoneInput[] zones) =>
            new SaveShopDeliveryZonesCommandHandler(host.Context, Ordering()).Handle(new SaveShopDeliveryZonesCommand(location, zones), CancellationToken.None);

        private Task<ShopOrderingModel> SaveSiteAsync(SaveShopSiteSettingsCommand command) =>
            new SaveShopSiteSettingsCommandHandler(host.Context, Ordering()).Handle(command, CancellationToken.None);

        private Task<IReadOnlyList<ShopDiscountModel>> SaveDiscountAsync(SaveShopDiscountCommand command) =>
            new SaveShopDiscountCommandHandler(host.Context).Handle(command, CancellationToken.None);

        private string?[] Ways(int version) =>
            [.. JsonDocument.Parse(edge.Written[version]).RootElement.GetProperty("catalog").GetProperty("ways").EnumerateArray().Select(w => w.GetString())];

        private bool? OrderingOnSite(int version) =>
            JsonDocument.Parse(edge.Written[version]).RootElement.GetProperty("catalog").TryGetProperty("ordering", out var value) ? value.GetBoolean() : null;

        [Fact]
        public async Task The_site_draws_its_cart_only_once_an_order_can_reach_a_customer_and_is_told_only_when_that_changes()
        {
            var item = await CreateAsync("Sourdough loaf", priceCents: 800);
            await StatusAsync(item.Id, ShopItemStatuses.Active);
            var mill = await LocationAsync();
            // Something is for sale and nothing can be ordered: the site says nothing of ordering
            Assert.Null(OrderingOnSite(2));
            edge.Calls.Clear();

            var model = await SaveLocationAsync(mill, On, tax: 7.25m);

            Assert.Equal((true, true), (model.TakesOrders, model.OnSite));
            var saved = Assert.Single(model.Locations);
            Assert.Equal((mill, "Mill Street", true, false, On, Off, 7.25m), (saved.LocationId, saved.Name, saved.HasHours, saved.Paused, saved.Pickup, saved.Delivery, saved.TaxRate));
            // No Stripe account is known to this reader: nothing can be paid for yet, and the page is told so
            Assert.False(model.CanTakePayments);
            Assert.Equal(["catalog:3", "write:3", "point:3"], edge.Calls);
            Assert.True(OrderingOnSite(3));
            Assert.Equal([ShopMethods.Pickup], Ways(3));

            // A different preparation time changes what a cart is offered, and nothing a published page is drawn from
            edge.Calls.Clear();
            await SaveLocationAsync(mill, On with { PrepMinutes = 90, Cutoff = null }, tax: 7.25m);
            Assert.Empty(edge.Calls);
            var row = await host.OtherContext().ShopLocations.SingleAsync();
            Assert.Equal((90, (TimeOnly?)null, 4, 7), (row.PickupPrepMinutes, row.PickupCutoff, row.PickupPerSlot, row.PickupDaysAhead));

            // Delivery is switched on with nowhere to deliver to yet: not a way to order, so the site isn't told
            await SaveLocationAsync(mill, On with { PrepMinutes = 90, Cutoff = null }, On, tax: 7.25m);
            Assert.Empty(edge.Calls);
            // Its first ZIP code makes it one; a second changes nothing a page is drawn from
            await SaveZonesAsync(mill, new ShopDeliveryZoneInput("12534", 500, 0, null));
            Assert.Equal(["catalog:4", "write:4", "point:4"], edge.Calls);
            Assert.Equal([ShopMethods.Pickup, ShopMethods.Delivery], Ways(4));
            edge.Calls.Clear();
            await SaveZonesAsync(mill, new ShopDeliveryZoneInput("12534", 500, 0, null), new ShopDeliveryZoneInput("12075", 800, 0, null));
            Assert.Empty(edge.Calls);

            // Everything switched off again: the site stops drawing its cart
            await SaveLocationAsync(mill, Off);
            Assert.Equal(["catalog:5", "write:5", "point:5"], edge.Calls);
            Assert.Null(OrderingOnSite(5));
        }

        [Fact]
        public async Task The_site_is_told_which_ways_ask_for_a_tip_so_a_cart_can_leave_room_for_the_question()
        {
            var item = await CreateAsync("Sourdough loaf", priceCents: 800);
            await StatusAsync(item.Id, ShopItemStatuses.Active);
            var mill = await LocationAsync();
            await SaveLocationAsync(mill, On);
            string?[]? Tips(int version) => JsonDocument.Parse(edge.Written[version]).RootElement.GetProperty("catalog").TryGetProperty("tips", out var tips)
                ? [.. tips.EnumerateArray().Select(w => w.GetString())] : null;
            // Nobody is asked for a tip until the owner says so
            Assert.Null(Tips(3));
            edge.Calls.Clear();

            // Tips on pickup and on delivery, and only pickup is a way to order here: one is said
            await SaveSiteAsync(new SaveShopSiteSettingsCommand(false, true, true, false, false, false, 0, null, null, 5));
            Assert.Equal(["catalog:4", "write:4", "point:4"], edge.Calls);
            Assert.Equal([ShopMethods.Pickup], Tips(4));

            // Saved again as it is, nothing is published; switched off, the site is told
            edge.Calls.Clear();
            await SaveSiteAsync(new SaveShopSiteSettingsCommand(true, true, true, false, false, false, 0, null, null, 5));
            Assert.Empty(edge.Calls);
            await SaveSiteAsync(new SaveShopSiteSettingsCommand(true, false, true, false, false, false, 0, null, null, 5));
            Assert.Null(Tips(5));
        }

        [Fact]
        public async Task A_location_with_no_opening_hours_cant_offer_pickup_or_delivery()
        {
            var bare = await LocationAsync("Pop-up", hours: false);

            var refused = await Assert.ThrowsAsync<CustomValidationException>(() => SaveLocationAsync(bare, On));

            Assert.Equal(ShopOrdering.NoHours, Assert.Single(refused.Errors).Value.Single());
            Assert.Equal(0, await host.OtherContext().ShopLocations.CountAsync());
            // Its other settings can still be kept while both are off
            Assert.False((await SaveLocationAsync(bare, Off, tax: 6m)).TakesOrders);
            await Assert.ThrowsAsync<NotFoundException>(() => SaveLocationAsync(Guid.NewGuid(), Off));
        }

        [Fact]
        public void How_pickup_and_delivery_work_is_checked_in_plain_words()
        {
            var validator = new SaveShopLocationOrderingCommandValidator();
            IEnumerable<string> Problems(ShopMethodSettings? pickup, decimal tax = 0, long? freeOver = null) =>
                validator.Validate(new SaveShopLocationOrderingCommand(Guid.NewGuid(), pickup, Off, freeOver, tax)).Errors.Select(e => e.ErrorMessage);

            Assert.Empty(Problems(On));
            Assert.Contains("Say how pickup works.", Problems(null));
            Assert.Contains("Choose how long each pickup time is.", Problems(On with { SlotMinutes = 20 }));
            Assert.Contains("How long an order takes must be between nothing and 14 days.", Problems(On with { PrepMinutes = -1 }));
            Assert.Contains($"The most orders in one time must be {ShopLocation.MaxPerSlot} or fewer. Leave it at 0 for no limit.", Problems(On with { PerSlot = 501 }));
            Assert.Contains($"Orders can be placed up to {ShopLocation.MaxDaysAhead} days ahead.", Problems(On with { DaysAhead = 61 }));
            Assert.Contains("The last time to order for the same day isn't a time of day.", Problems(On with { Cutoff = "25:00" }));
            Assert.Contains("A tax rate must be between 0% and 20%.", Problems(On, tax: 20.5m));
            Assert.Contains("A tax rate can have up to three decimal places.", Problems(On, tax: 7.1234m));
            Assert.Empty(Problems(On, tax: 8.875m));
            Assert.Contains("Free delivery must start at an amount above nothing, or be left empty.", Problems(On, freeOver: 0));
        }

        [Fact]
        public async Task A_ZIP_code_is_delivered_to_from_one_location_and_the_list_saved_is_the_list()
        {
            var mill = await LocationAsync();
            var quay = await LocationAsync("Quay Road");

            var model = await SaveZonesAsync(mill, new ShopDeliveryZoneInput(" 12534-1234 ", 500, 2000, null), new ShopDeliveryZoneInput("12075", 800, 0, 8m));

            Assert.Equal([new ShopDeliveryZoneModel("12075", 800, 0, 8m), new ShopDeliveryZoneModel("12534", 500, 2000, null)],
                model.Locations.Single(l => l.LocationId == mill).Zones.OrderBy(z => z.Zip));

            var taken = await Assert.ThrowsAsync<CustomValidationException>(() => SaveZonesAsync(quay, new("12106", 300, 0, null), new("12534", 300, 0, null)));
            Assert.Equal("12534 is already delivered to from Mill Street. A ZIP code can belong to one location.", Assert.Single(taken.Errors).Value.Single());
            // Refused whole: the other ZIP code in that list wasn't kept either
            Assert.Equal(2, await host.OtherContext().ShopDeliveryZones.CountAsync());

            // Saving again replaces: one changed, one gone, one new
            model = await SaveZonesAsync(mill, new ShopDeliveryZoneInput("12534", 600, 2000, null), new ShopDeliveryZoneInput("12106", 300, 0, null));
            Assert.Equal(["12106", "12534"], model.Locations.Single(l => l.LocationId == mill).Zones.Select(z => z.Zip).Order());
            Assert.Equal(600, (await host.OtherContext().ShopDeliveryZones.SingleAsync(z => z.Zip == "12534")).FeeCents);
            // And the one that was let go can now be Quay Road's
            await SaveZonesAsync(quay, new ShopDeliveryZoneInput("12075", 900, 0, null));

            var validator = new SaveShopDeliveryZonesCommandValidator();
            string Problem(params ShopDeliveryZoneInput[] zones) => validator.Validate(new SaveShopDeliveryZonesCommand(mill, zones)).Errors.Single().ErrorMessage;
            Assert.Equal("\"1253\" isn't a five-digit ZIP code.", Problem(new ShopDeliveryZoneInput("1253", 0, 0, null)));
            Assert.Equal("12534 is in the list twice.", Problem(new ShopDeliveryZoneInput("12534", 0, 0, null), new ShopDeliveryZoneInput("12534-0001", 0, 0, null)));
            Assert.Equal("The tax rate for 12534 must be between 0% and 20%.", Problem(new ShopDeliveryZoneInput("12534", 0, 0, 21m)));
            Assert.StartsWith("The delivery fee for 12534 must be between nothing and ", Problem(new ShopDeliveryZoneInput("12534", -1, 0, null)));
            Assert.True(validator.Validate(new SaveShopDeliveryZonesCommand(mill, [])).IsValid);
        }

        [Fact]
        public async Task Shipping_is_from_one_location_which_a_shop_with_several_has_to_choose()
        {
            var settings = new SaveShopSiteSettingsCommand(true, true, false, false, true, true, 895, 7500, null, 3);
            var none = await Assert.ThrowsAsync<CustomValidationException>(() => SaveSiteAsync(settings));
            Assert.Equal("Add a location first: orders are shipped from one.", Assert.Single(none.Errors).Value.Single());

            // With one location there is nothing to choose
            var mill = await LocationAsync();
            var model = await SaveSiteAsync(settings);
            Assert.Equal(new ShopSiteSettingsModel(true, true, false, false, true, true, 895, 7500, mill, 3), model.Site);
            Assert.True(model.TakesOrders);

            var quay = await LocationAsync("Quay Road");
            var unsure = await Assert.ThrowsAsync<CustomValidationException>(() => SaveSiteAsync(settings));
            Assert.Equal(SaveShopSiteSettingsCommandHandler.NoShipFrom, Assert.Single(unsure.Errors).Value.Single());
            Assert.Equal(quay, (await SaveSiteAsync(settings with { ShipFromLocationId = quay })).Site.ShipFromLocationId);
            // One row for the site, however often it is saved
            Assert.Equal(1, await host.OtherContext().ShopSettings.CountAsync());

            var validator = new SaveShopSiteSettingsCommandValidator();
            Assert.False(validator.Validate(settings with { ShippingRateCents = ShopSetting.MaxShippingCents + 1 }).IsValid);
            Assert.False(validator.Validate(settings with { ShippingDays = 31 }).IsValid);
            Assert.False(validator.Validate(settings with { ShippingFreeOverCents = 0 }).IsValid);
            Assert.True(validator.Validate(settings).IsValid);
        }

        [Fact]
        public async Task A_location_is_paused_and_started_again_without_touching_the_site()
        {
            var mill = await LocationAsync();
            await SaveLocationAsync(mill, On);
            edge.Calls.Clear();

            var paused = await new SetShopLocationPausedCommandHandler(host.Context, Ordering()).Handle(new SetShopLocationPausedCommand(mill, true), CancellationToken.None);

            Assert.True(paused.Locations.Single().Paused);
            // Its settings are as they were, and nothing was published: a paused location's cart is refused when it is looked at
            Assert.True(paused.Locations.Single().Pickup.Enabled);
            Assert.Empty(edge.Calls);
            var started = await new SetShopLocationPausedCommandHandler(host.Context, Ordering()).Handle(new SetShopLocationPausedCommand(mill, false), CancellationToken.None);
            Assert.False(started.Locations.Single().Paused);
        }

        [Fact]
        public async Task A_discount_code_is_kept_in_capitals_and_is_one_of_a_kind()
        {
            var saved = Assert.Single(await SaveDiscountAsync(new SaveShopDiscountCommand(null, " spring-10 ", ShopDiscountKinds.Percent, 10, 2000, new DateOnly(2027, 3, 1),
                new DateOnly(2027, 3, 31), 50, true)));
            Assert.Equal(("SPRING-10", ShopDiscountKinds.Percent, 10L, 2000L, (int?)50, 0, true), (saved.Code, saved.Kind, saved.Value, saved.MinimumCents, saved.MaxUses, saved.Uses, saved.Active));

            var twice = await Assert.ThrowsAsync<CustomValidationException>(() =>
                SaveDiscountAsync(new SaveShopDiscountCommand(null, "Spring-10", ShopDiscountKinds.Amount, 500, 0, null, null, null, true)));
            Assert.Equal(ShopDiscounts.CodeTaken, Assert.Single(twice.Errors).Value.Single());

            // Changed: switched off, and how often it has been used is not something saving can change
            (await host.Context.ShopDiscounts.SingleAsync()).Uses = 7;
            await host.Context.SaveChangesAsync();
            var changed = Assert.Single(await SaveDiscountAsync(new SaveShopDiscountCommand(saved.Id, "SPRING-10", ShopDiscountKinds.Amount, 500, 0, null, null, null, false)));
            Assert.Equal((ShopDiscountKinds.Amount, 500L, 7, false), (changed.Kind, changed.Value, changed.Uses, changed.Active));

            Assert.Empty(await new DeleteShopDiscountCommandHandler(host.Context).Handle(new DeleteShopDiscountCommand(saved.Id), CancellationToken.None));
            await Assert.ThrowsAsync<NotFoundException>(() => new DeleteShopDiscountCommandHandler(host.Context).Handle(new DeleteShopDiscountCommand(saved.Id), CancellationToken.None));
            // A removed code can be made again
            Assert.Single(await SaveDiscountAsync(new SaveShopDiscountCommand(null, "SPRING-10", ShopDiscountKinds.Percent, 5, 0, null, null, null, true)));

            var validator = new SaveShopDiscountCommandValidator();
            IEnumerable<string> Problems(SaveShopDiscountCommand command) => validator.Validate(command).Errors.Select(e => e.ErrorMessage);
            var good = new SaveShopDiscountCommand(null, "HELLO", ShopDiscountKinds.Percent, 10, 0, null, null, null, true);
            Assert.Empty(Problems(good));
            Assert.Contains("A percentage must be between 1 and 100.", Problems(good with { Value = 101 }));
            Assert.Contains("Say how much comes off.", Problems(good with { Kind = ShopDiscountKinds.Amount, Value = 0 }));
            Assert.Contains("Choose a percentage or an amount.", Problems(good with { Kind = "bogus" }));
            Assert.Contains("The last day must be on or after the first.", Problems(good with { StartsOn = new DateOnly(2027, 3, 2), EndsOn = new DateOnly(2027, 3, 1) }));
            Assert.NotEmpty(Problems(good with { Code = "has space" }));
            Assert.NotEmpty(Problems(good with { Code = "<b>" }));
            Assert.NotEmpty(Problems(good with { MaxUses = 0 }));
        }

        [Fact]
        public async Task Each_location_counts_its_own_stock_and_every_change_of_a_count_is_written_down()
        {
            var mill = await LocationAsync();
            var quay = await LocationAsync("Quay Road");
            var loaf = await CreateAsync("Sourdough loaf", priceCents: 800);
            var jam = await CreateAsync("Plum jam", priceCents: 600);
            var counted = await host.Context.ShopItems.SingleAsync(i => i.ShopItemId == loaf.Id);
            counted.TracksStock = true;
            await host.Context.SaveChangesAsync();
            var (loafVariant, jamVariant) = (loaf.Variants[0].Id, jam.Variants[0].Id);
            Task<ShopStockModel> Save(Guid location, params ShopStockInput[] rows) =>
                new SaveShopStockCommandHandler(host.Context, host.ClaimsPrincipalAccessor, TimeProvider.System).Handle(new SaveShopStockCommand(location, rows), CancellationToken.None);

            var model = await Save(mill, new ShopStockInput(loafVariant, 12, false, false), new ShopStockInput(jamVariant, 40, true, false));

            var rows = model.Rows.ToDictionary(r => r.VariantId);
            Assert.Equal((true, (int?)12, false), (rows[loafVariant].Counted, rows[loafVariant].Available, rows[loafVariant].SoldOut));
            // Jam isn't counted: a number sent for it is ignored, and its "sold out" switch is kept
            Assert.Equal((false, (int?)null, true), (rows[jamVariant].Counted, rows[jamVariant].Available, rows[jamVariant].SoldOut));
            var move = await host.OtherContext().ShopStockMoves.SingleAsync();
            Assert.Equal((loafVariant, mill, 12, ShopStockReasons.Counted), (move.ShopVariantId, move.BusinessLocationId, move.Quantity, move.Reason));

            // Counted again, three fewer; and the same number saved twice writes nothing
            await Save(mill, new ShopStockInput(loafVariant, 9, false, false));
            await Save(mill, new ShopStockInput(loafVariant, 9, false, false));
            Assert.Equal([12, -3], (await host.OtherContext().ShopStockMoves.OrderBy(m => m.At).Select(m => m.Quantity).ToListAsync()));

            // The other location has its own: it doesn't sell the loaf at all
            await Save(quay, new ShopStockInput(loafVariant, null, false, true));
            var there = (await new GetShopStockQueryHandler(host.Context).Handle(new GetShopStockQuery(quay), CancellationToken.None)).Rows.Single(r => r.VariantId == loafVariant);
            Assert.Equal(((int?)null, true), (there.Available, there.NotSold));
            Assert.Equal(9, (await new GetShopStockQueryHandler(host.Context).Handle(new GetShopStockQuery(mill), CancellationToken.None)).Rows.Single(r => r.VariantId == loafVariant).Available);

            var unknown = await Assert.ThrowsAsync<CustomValidationException>(() => Save(mill, new ShopStockInput(Guid.NewGuid(), 1, false, false)));
            Assert.Equal(ShopStocks.NoSuchVariant, Assert.Single(unknown.Errors).Value.Single());
            var validator = new SaveShopStockCommandValidator();
            Assert.False(validator.Validate(new SaveShopStockCommand(mill, [])).IsValid);
            Assert.False(validator.Validate(new SaveShopStockCommand(mill, [new(loafVariant, -1, false, false)])).IsValid);
            Assert.False(validator.Validate(new SaveShopStockCommand(mill, [new(loafVariant, 1, false, false), new(loafVariant, 2, false, false)])).IsValid);
        }
    }
}
