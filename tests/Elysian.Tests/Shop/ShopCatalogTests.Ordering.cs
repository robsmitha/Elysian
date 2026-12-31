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
            Assert.Equal(new ShopSiteSettingsModel(true, true, false, false, true, true, 895, 7500, mill, 3) { ReorderWeeks = 4, TellWhenBack = true }, model.Site);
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

        private int presses;

        private Task<ShopStockModel> ChangeStock(Guid location, params ShopStockChange[] changes) => ChangeStock(location, $"press-of-a-button-{++presses:0000}", changes);

        private async Task<ShopStockModel> ChangeStock(Guid location, string key, ShopStockChange[] changes, string? note = null)
        {
            var command = new ChangeShopStockCommand(location, key, changes, note);
            Assert.Empty(new ChangeShopStockCommandValidator().Validate(command).Errors);
            return await new ChangeShopStockCommandHandler(host.Context, host.ClaimsPrincipalAccessor, TimeProvider.System).Handle(command, CancellationToken.None);
        }

        private static async Task Refused(string message, Func<Task> act) =>
            Assert.Equal(message, Assert.Single((await Assert.ThrowsAsync<CustomValidationException>(act)).Errors).Value.Single());

        private async Task<Guid> CountedAsync(string name)
        {
            var made = await CreateAsync(name, priceCents: 800);
            (await host.Context.ShopItems.SingleAsync(i => i.ShopItemId == made.Id)).TracksStock = true;
            await host.Context.SaveChangesAsync();
            return made.Variants[0].Id;
        }

        [Fact]
        public async Task Each_location_counts_its_own_stock_and_every_change_of_a_count_is_written_down()
        {
            var mill = await LocationAsync();
            var quay = await LocationAsync("Quay Road");
            var loaf = await CountedAsync("Sourdough loaf");
            var jam = (await CreateAsync("Plum jam", priceCents: 600)).Variants[0].Id;

            var row = (await ChangeStock(mill, new ShopStockChange(loaf, ShopStockChanges.Count, 12))).Rows.Single(r => r.VariantId == loaf);
            Assert.Equal((true, (int?)12, (int?)12, false), (row.Counted, row.Available, row.OnHand, row.SoldOut));
            var move = await host.OtherContext().ShopStockMoves.SingleAsync();
            Assert.Equal((loaf, mill, 12, 12, ShopStockReasons.Counted), (move.ShopVariantId, move.BusinessLocationId, move.Quantity, move.After, move.Reason));

            // Counted again, three fewer; and a count that finds what was thought writes nothing
            await ChangeStock(mill, new ShopStockChange(loaf, ShopStockChanges.Count, 9, Shown: 12));
            await ChangeStock(mill, new ShopStockChange(loaf, ShopStockChanges.Count, 9, Shown: 9));
            Assert.Equal([12, -3], await host.OtherContext().ShopStockMoves.OrderBy(m => m.At).Select(m => m.Quantity).ToListAsync());

            // An item that isn't counted has no count to change, and one never counted here has nothing to add to
            await Refused(ShopStocks.NotCountedItem, () => ChangeStock(mill, new ShopStockChange(jam, ShopStockChanges.Count, 4)));
            await Refused(ShopStocks.NotCounted, () => ChangeStock(quay, new ShopStockChange(loaf, ShopStockChanges.Add, 4, Reason: ShopStockReasons.Received)));
            await Refused(ShopStocks.AlreadyCounted, () => ChangeStock(mill, new ShopStockChange(loaf, ShopStockChanges.Count, 4)));
            await Refused(ShopStocks.NoSuchVariant, () => ChangeStock(mill, new ShopStockChange(Guid.NewGuid(), ShopStockChanges.Count, 4)));

            // The switches are each location's own, and leave its count alone
            Task<ShopStockModel> Switch(Guid location, params ShopStockInput[] rows) =>
                new SaveShopStockCommandHandler(host.Context).Handle(new SaveShopStockCommand(location, rows), CancellationToken.None);
            await Switch(quay, new ShopStockInput(loaf, null, false, true));
            var switched = (await Switch(mill, new ShopStockInput(loaf, null, true, false), new ShopStockInput(jam, null, true, false))).Rows;
            Assert.All(switched, r => Assert.True(r.SoldOut));
            Assert.Equal(9, switched.Single(r => r.VariantId == loaf).Available);
            var there = (await new GetShopStockQueryHandler(host.Context).Handle(new GetShopStockQuery(quay), CancellationToken.None)).Rows.Single(r => r.VariantId == loaf);
            Assert.Equal(((int?)null, true), (there.Available, there.NotSold));

            await Refused(ShopStocks.NoSuchVariant, () => Switch(mill, new ShopStockInput(Guid.NewGuid(), null, false, false)));
            var validator = new SaveShopStockCommandValidator();
            Assert.False(validator.Validate(new SaveShopStockCommand(mill, [])).IsValid);
            Assert.False(validator.Validate(new SaveShopStockCommand(mill, [new(loaf, 9, false, false)])).IsValid);
            Assert.False(validator.Validate(new SaveShopStockCommand(mill, [new(loaf, null, false, false), new(loaf, null, true, false)])).IsValid);
        }

        [Fact]
        public async Task Stock_is_added_taken_set_aside_and_expected_with_a_reason_for_each()
        {
            var mill = await LocationAsync();
            var loaf = await CountedAsync("Sourdough loaf");
            async Task<ShopStockRow> Do(string kind, int quantity, string? reason = null, DateOnly? on = null) =>
                (await ChangeStock(mill, new ShopStockChange(loaf, kind, quantity, Reason: reason, On: on))).Rows.Single();
            await Do(ShopStockChanges.Count, 10);

            var due = new DateOnly(2027, 1, 8);
            var row = await Do(ShopStockChanges.Expect, 24, on: due);
            Assert.Equal((10, 24, due), (row.Available, row.Incoming, row.IncomingOn));
            // Some of it comes: the rest is still on its way. A thing brought back was never on the way.
            row = await Do(ShopStockChanges.Add, 20, ShopStockReasons.Received);
            Assert.Equal((30, 4, due), (row.Available, row.Incoming, row.IncomingOn));
            row = await Do(ShopStockChanges.Add, 1, ShopStockReasons.BroughtBack);
            Assert.Equal((31, 4), (row.Available, row.Incoming));
            row = await Do(ShopStockChanges.Add, 6, ShopStockReasons.Received);
            Assert.Equal((37, 0, (DateOnly?)null), (row.Available, row.Incoming, row.IncomingOn));

            // Set aside is still there, and not for sale
            row = await Do(ShopStockChanges.SetAside, 7);
            Assert.Equal((30, 7, 37), (row.Available, row.SetAside, row.OnHand));
            await Refused(ShopStocks.TooManyAside, () => Do(ShopStockChanges.SetAside, 31));
            await Refused(ShopStocks.TooManyBack, () => Do(ShopStockChanges.PutBack, 8));
            row = await Do(ShopStockChanges.PutBack, 5);
            Assert.Equal((35, 2, 37), (row.Available, row.SetAside, row.OnHand));

            row = await Do(ShopStockChanges.Take, 5, ShopStockReasons.SoldInPerson);
            Assert.Equal((30, 32), (row.Available, row.OnHand));
            await Refused(ShopStocks.TooManyTaken, () => Do(ShopStockChanges.Take, 31, ShopStockReasons.Lost));

            // The same press again changes nothing
            ShopStockChange[] three = [new(loaf, ShopStockChanges.Add, 3, Reason: ShopStockReasons.Received)];
            Assert.Equal(33, (await ChangeStock(mill, "the-very-same-press", three, "  From the  Tuesday van ")).Rows.Single().Available);
            Assert.Equal(33, (await ChangeStock(mill, "the-very-same-press", three)).Rows.Single().Available);

            var history = await new GetShopStockHistoryQueryHandler(host.Context).Handle(new GetShopStockHistoryQuery(mill), CancellationToken.None);
            // Setting aside is one line, not two; and a delivery that was on the way is one line too
            Assert.Equal(
                [ShopStockReasons.Received, ShopStockReasons.SoldInPerson, ShopStockReasons.PutBack, ShopStockReasons.SetAside, ShopStockReasons.Received, ShopStockReasons.BroughtBack,
                    ShopStockReasons.Received, ShopStockReasons.Expected, ShopStockReasons.Counted],
                history.Lines.Select(l => l.Reason));
            Assert.Equal(("From the Tuesday van", 33, 3, "Sourdough loaf"), (history.Lines[0].Note, history.Lines[0].After, history.Lines[0].Quantity, history.Lines[0].ItemName));
            Assert.False(history.More);

            row = await Do(ShopStockChanges.Stop, 0);
            Assert.Equal(((int?)null, (int?)null, 0), (row.Available, row.OnHand, row.SetAside));

            var validator = new ChangeShopStockCommandValidator();
            bool Valid(ShopStockChange change, string? key = "a-perfectly-good-key") => validator.Validate(new ChangeShopStockCommand(mill, key, [change])).IsValid;
            Assert.True(Valid(new(loaf, ShopStockChanges.Add, 1, Reason: ShopStockReasons.Received)));
            Assert.False(Valid(new(loaf, ShopStockChanges.Add, 1, Reason: ShopStockReasons.Received), key: null));
            Assert.False(Valid(new(loaf, ShopStockChanges.Add, 1)));
            Assert.False(Valid(new(loaf, ShopStockChanges.Add, 1, Reason: ShopStockReasons.Damaged)));
            Assert.False(Valid(new(loaf, ShopStockChanges.Take, 0, Reason: ShopStockReasons.Damaged)));
            Assert.False(Valid(new(loaf, ShopStockChanges.Count, -1)));
            Assert.False(Valid(new(loaf, "bogus", 1)));
        }

        [Fact]
        public async Task What_is_promised_is_what_has_not_left_the_shop()
        {
            var mill = await LocationAsync();
            var loaf = await CountedAsync("Sourdough loaf");
            await ChangeStock(mill, new ShopStockChange(loaf, ShopStockChanges.Count, 10));
            void Order(string status, string method, int quantity, bool held = true, int refunded = 0) => host.Context.ShopOrders.Add(new ShopOrder
            {
                ShopOrderId = Guid.NewGuid(), Number = 1000 + host.Context.ShopOrders.Local.Count, BusinessLocationId = mill, LocationName = "Mill", TimeZone = "UTC", Status = status, Method = method,
                CustomerName = "Ada", CustomerEmail = "ada@example.com", Currency = "usd", HoldEndsAt = DateTimeOffset.UtcNow,
                Lines = [new ShopOrderLine { ShopOrderLineId = Guid.NewGuid(), ShopVariantId = loaf, Name = "Loaf", Quantity = quantity, RefundedQuantity = refunded, StockHeld = held }],
            });
            Order(ShopOrderStatuses.Pending, ShopMethods.Pickup, 1);
            Order(ShopOrderStatuses.New, ShopMethods.Shipping, 2);
            Order(ShopOrderStatuses.Preparing, ShopMethods.Delivery, 5, refunded: 1);
            Order(ShopOrderStatuses.Ready, ShopMethods.Pickup, 8);
            // Gone, or never counted
            Order(ShopOrderStatuses.Ready, ShopMethods.Shipping, 100);
            Order(ShopOrderStatuses.Ready, ShopMethods.Delivery, 100);
            Order(ShopOrderStatuses.Completed, ShopMethods.Pickup, 100);
            Order(ShopOrderStatuses.Cancelled, ShopMethods.Pickup, 100);
            Order(ShopOrderStatuses.Expired, ShopMethods.Pickup, 100);
            Order(ShopOrderStatuses.New, ShopMethods.Pickup, 100, held: false);
            await host.Context.SaveChangesAsync();

            var row = (await host.Context.ShopStockAsync(mill, default)).Rows.Single();

            Assert.Equal((10, 15, 25), (row.Available, row.Promised, row.OnHand));
            // Broken after it was promised: the shop is short, and says so
            row = (await ChangeStock(mill, new ShopStockChange(loaf, ShopStockChanges.Take, 12, Reason: ShopStockReasons.Damaged))).Rows.Single();
            Assert.Equal((-2, 13), (row.Available, row.OnHand));
        }
    }
}
