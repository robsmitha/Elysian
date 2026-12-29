using System.Text.RegularExpressions;
using Elysian.Application.Exceptions;
using Elysian.Application.Features.Business;
using Elysian.Application.Features.Testimonials;
using Elysian.Domain.Data;
using Elysian.Domain.Platforms;
using Elysian.Domain.Security;
using Elysian.Infrastructure.Context;
using FluentValidation;
using FluentValidation.Results;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace Elysian.Application.Features.Shop
{
    /// <summary>How one way of getting an order works at a location, as the admin app's form holds it</summary>
    /// <param name="Cutoff">"HH:mm" where the location is; null for none</param>
    public sealed record ShopMethodSettings(bool Enabled, int PrepMinutes, int SlotMinutes, int PerSlot, int DaysAhead, string? Cutoff);

    /// <param name="TaxRate">A rate of its own, as a percentage; null to use the location's</param>
    public sealed record ShopDeliveryZoneModel(string Zip, long FeeCents, long MinimumCents, decimal? TaxRate);

    /// <param name="HasHours">The location has opening hours: without them no time can be offered, so nothing can be collected or delivered</param>
    public sealed record ShopLocationOrderingModel(Guid LocationId, string Name, bool Hidden, bool HasHours, bool Paused, ShopMethodSettings Pickup,
        ShopMethodSettings Delivery, long? DeliveryFreeOverCents, decimal TaxRate, IReadOnlyList<ShopDeliveryZoneModel> Zones)
    {
        /// <summary>How services are booked here. Left out for a site that books none.</summary>
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        public ShopServiceSettings? Services { get; init; }
    }

    /// <summary>How a location books services</summary>
    /// <param name="Capacity">How many customers can be seen at the same moment: the people, chairs or rooms there are</param>
    /// <param name="StepMinutes">How far apart the times offered start</param>
    /// <param name="LeadMinutes">The least notice a booking needs</param>
    public sealed record ShopServiceSettings(bool Enabled, int Capacity, int StepMinutes, int LeadMinutes, int DaysAhead);

    /// <summary>What the owner chooses about services for the whole site</summary>
    /// <param name="CancelHours">A customer can cancel a booking themselves until this many hours before it</param>
    /// <param name="FollowCalendar">The business's Google Calendar takes times away, and is given a copy of each booking</param>
    /// <param name="CalendarConnected">A Google Calendar is connected to the site: without one there is nothing to follow</param>
    public sealed record ShopServiceSiteModel(bool Tips, int CancelHours, bool FollowCalendar, bool CalendarConnected, IReadOnlyList<int> Steps, int MaxCapacity,
        int MaxLeadMinutes, int MaxDaysAhead, int MaxCancelHours);

    public sealed record ShopSiteSettingsModel(bool AcceptByHand, bool TipsOnPickup, bool TipsOnDelivery, bool TipsOnShipping, bool TaxDeliveryFee,
        bool ShippingEnabled, long ShippingRateCents, long? ShippingFreeOverCents, Guid? ShipFromLocationId, int ShippingDays);

    public sealed record ShopOrderingLimits(IReadOnlyList<int> SlotLengths, int MaxPrepMinutes, int MaxPerSlot, int MaxDaysAhead, int MaxZones, long MaxFeeCents,
        long MaxShippingCents, int MaxShippingDays, decimal MaxTaxRate, int AcceptMinutes);

    /// <param name="CanTakePayments">The site's Stripe account can take a card right now. Until it can, nothing can be ordered whatever is set here.</param>
    /// <param name="TakesOrders">Some way of ordering is switched on: the site shows its cart</param>
    public sealed record ShopOrderingModel(IReadOnlyList<ShopLocationOrderingModel> Locations, ShopSiteSettingsModel Site, bool CanTakePayments, bool TakesOrders,
        ShopOrderingLimits Limits, bool OnSite)
    {
        /// <summary>The site's settings for services. Left out for a site that books none: the admin app shows nothing about them.</summary>
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        public ShopServiceSiteModel? Services { get; init; }
    }

    public static partial class ShopOrdering
    {
        public const long MaxFeeCents = 500_00;
        public const decimal MaxTaxRate = 20m;
        public const string NoHours = "Give this location its opening hours first: the times a customer can choose come from them.";
        public const string ZipTaken = "{0} is already delivered to from {1}. A ZIP code can belong to one location.";
        public const string NoCalendar = "Connect your Google Calendar first, under Calendar.";
        public const string NoServices = "Booking services isn't part of this site's plan.";

        public static readonly ShopOrderingLimits Limits = new(ShopLocation.SlotLengths, ShopLocation.MaxPrepMinutes, ShopLocation.MaxPerSlot,
            ShopLocation.MaxDaysAhead, ShopDeliveryZone.MaxPerLocation, MaxFeeCents, ShopSetting.MaxShippingCents, ShopSetting.MaxShippingDays, MaxTaxRate,
            ShopSetting.AcceptMinutes);

        [GeneratedRegex("^[0-9]{5}$")]
        public static partial Regex Zip();

        /// <summary>The first five digits of what was typed, when that is a ZIP code: "33602-1234" is 33602</summary>
        public static string? CleanZip(string? typed)
        {
            var value = (typed ?? string.Empty).Trim();
            var five = value.Length >= 5 ? value[..5] : value;
            var rest = value.Length > 5 ? value[5..] : string.Empty;
            return Zip().IsMatch(five) && (rest.Length == 0 || Regex.IsMatch(rest, "^-[0-9]{4}$")) ? five : null;
        }

        /// <summary>The site's settings as they stand; the defaults for a site that has saved none. Not tracked.</summary>
        public static async Task<ShopSetting> ShopSettingAsync(this ElysianContext context, CancellationToken cancellationToken) =>
            await context.ShopSettings.AsNoTracking().FirstOrDefaultAsync(cancellationToken) ?? new ShopSetting();

        /// <summary>
        /// The ways an order can reach a customer of this shop, in the order they are offered: pickup where a
        /// shown location with opening hours offers it, delivery where one also has a ZIP code to deliver to,
        /// and shipping when it is switched on and there is somewhere to ship from. The rules are the cart's
        /// own (<see cref="ShopCarts"/>), so a published page never offers a way a cart would then refuse.
        /// That is all the published site is told. Whether an order can be taken this minute (payments ready,
        /// the location not paused) is asked when a cart is looked at.
        /// </summary>
        public static async Task<IReadOnlyList<string>> OrderWaysAsync(this ElysianContext context, CancellationToken cancellationToken)
        {
            var open = (await context.BusinessLocations.AsNoTracking().Where(l => !l.IsHidden).Select(l => new { l.BusinessLocationId, l.HoursJson }).ToListAsync(cancellationToken))
                .ToDictionary(l => l.BusinessLocationId, l => BusinessHours.ReadWeek(l.HoursJson).Count > 0);
            if (open.Count == 0)
            {
                return [];
            }

            var rows = await context.ShopLocations.AsNoTracking().Where(l => l.PickupEnabled || l.DeliveryEnabled || l.ServicesEnabled).ToListAsync(cancellationToken);
            var timed = rows.Where(l => open.GetValueOrDefault(l.BusinessLocationId)).ToList();
            var zoned = (await context.ShopDeliveryZones.AsNoTracking().Select(z => z.BusinessLocationId).Distinct().ToListAsync(cancellationToken)).ToHashSet();
            var setting = await context.ShopSettingAsync(cancellationToken);
            var ways = new List<string>();
            if (timed.Any(l => l.PickupEnabled)) { ways.Add(ShopMethods.Pickup); }
            if (timed.Any(l => l.DeliveryEnabled && zoned.Contains(l.BusinessLocationId))) { ways.Add(ShopMethods.Delivery); }
            if (setting.ShippingEnabled && (open.Count == 1 || (setting.ShipFromLocationId is { } from && open.ContainsKey(from)))) { ways.Add(ShopMethods.Shipping); }
            // A service is booked where a shown location with opening hours takes bookings
            if (timed.Any(l => l.ServicesEnabled)) { ways.Add(ShopMethods.Service); }
            return ways;
        }

        /// <summary>
        /// Which of those ways ask for a tip. The published site is told so a cart can leave room for the
        /// question before the first quote answers; whether a tip is really asked is the quote's to say (a
        /// booking with a deposit asks for none).
        /// </summary>
        public static async Task<IReadOnlyList<string>> TipWaysAsync(this ElysianContext context, IReadOnlyList<string> ways, CancellationToken cancellationToken)
        {
            if (ways.Count == 0)
            {
                return [];
            }
            var setting = await context.ShopSettingAsync(cancellationToken);
            return [.. ways.Where(way => way switch
            {
                ShopMethods.Pickup => setting.TipsOnPickup,
                ShopMethods.Delivery => setting.TipsOnDelivery,
                ShopMethods.Service => setting.TipsOnServices,
                _ => setting.TipsOnShipping,
            })];
        }

        /// <summary>
        /// Everything about ordering a published page is drawn from, as one list to compare before and after a
        /// change: the ways, then the ways that ask for a tip
        /// </summary>
        public static async Task<IReadOnlyList<string>> OrderMarkAsync(this ElysianContext context, CancellationToken cancellationToken)
        {
            var ways = await context.OrderWaysAsync(cancellationToken);
            return [.. ways, .. (await context.TipWaysAsync(ways, cancellationToken)).Select(way => $"tip:{way}")];
        }

        /// <summary>Whether the site has any way of ordering: it draws its cart or it doesn't</summary>
        public static async Task<bool> TakesOrdersAsync(this ElysianContext context, CancellationToken cancellationToken) =>
            (await context.OrderWaysAsync(cancellationToken)).Count > 0;

        public static ShopMethodSettings Pickup(this ShopLocation location) => new(location.PickupEnabled, location.PickupPrepMinutes, location.PickupSlotMinutes,
            location.PickupPerSlot, location.PickupDaysAhead, location.PickupCutoff?.ToString("HH\\:mm"));

        public static ShopMethodSettings Delivery(this ShopLocation location) => new(location.DeliveryEnabled, location.DeliveryPrepMinutes, location.DeliverySlotMinutes,
            location.DeliveryPerSlot, location.DeliveryDaysAhead, location.DeliveryCutoff?.ToString("HH\\:mm"));

        public static ShopServiceSettings Services(this ShopLocation location) => new(location.ServicesEnabled, location.ServiceCapacity, location.ServiceStepMinutes,
            location.ServiceLeadMinutes, location.ServiceDaysAhead);

        public static ShopSiteSettingsModel ToModel(this ShopSetting s) => new(s.AcceptByHand, s.TipsOnPickup, s.TipsOnDelivery, s.TipsOnShipping, s.TaxDeliveryFee,
            s.ShippingEnabled, s.ShippingRateCents, s.ShippingFreeOverCents, s.ShipFromLocationId, s.ShippingDays);

        public static TimeOnly? Cutoff(string? clock) => BusinessHours.Minutes(clock) is { } minutes and < BusinessHours.MinutesInDay
            ? TimeOnly.FromTimeSpan(TimeSpan.FromMinutes(minutes)) : null;

        public static string? Problem(ShopMethodSettings? method, string what)
        {
            if (method == null)
            {
                return $"Say how {what} works.";
            }
            if (method.PrepMinutes is < 0 or > ShopLocation.MaxPrepMinutes)
            {
                return $"How long an order takes must be between nothing and {ShopLocation.MaxPrepMinutes / (24 * 60)} days.";
            }
            if (!ShopLocation.SlotLengths.Contains(method.SlotMinutes))
            {
                return $"Choose how long each {what} time is.";
            }
            if (method.PerSlot is < 0 or > ShopLocation.MaxPerSlot)
            {
                return $"The most orders in one time must be {ShopLocation.MaxPerSlot} or fewer. Leave it at 0 for no limit.";
            }
            if (method.DaysAhead is < 0 or > ShopLocation.MaxDaysAhead)
            {
                return $"Orders can be placed up to {ShopLocation.MaxDaysAhead} days ahead.";
            }
            if (!string.IsNullOrWhiteSpace(method.Cutoff) && Cutoff(method.Cutoff) == null)
            {
                return "The last time to order for the same day isn't a time of day.";
            }
            return null;
        }
    }

    /// <summary>Everything the admin app's ordering pages show: each location's settings, the site's, and whether a card can be taken</summary>
    [Authorize(Policy = PolicyNames.ProductRead)]
    public record GetShopOrderingQuery : IRequest<ShopOrderingModel>;

    public class ShopOrderingReader(ElysianContext context, ShopCatalogReader catalog, ShopPayments? payments = null, Interfaces.ITenantModuleService? modules = null,
        Interfaces.IGoogleTokenStore? google = null)
    {
        /// <summary>Whether the site books services at all: it has the module for them</summary>
        public async Task<bool> ServesAsync(CancellationToken cancellationToken) =>
            modules == null || await modules.IsEnabledAsync(Domain.Platforms.ModuleNames.Services, cancellationToken);

        public async Task<bool> CalendarConnectedAsync(CancellationToken cancellationToken)
        {
            try
            {
                return google != null && await google.GetAsync(cancellationToken) != null;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // A page of settings is drawn either way
                return false;
            }
        }

        public async Task<ShopOrderingModel> ModelAsync(bool? onSite, CancellationToken cancellationToken)
        {
            var locations = await context.BusinessLocations.AsNoTracking().OrderBy(l => l.SortOrder).ThenBy(l => l.Name).ToListAsync(cancellationToken);
            var rows = (await context.ShopLocations.AsNoTracking().ToListAsync(cancellationToken)).ToDictionary(l => l.BusinessLocationId);
            var zones = (await context.ShopDeliveryZones.AsNoTracking().OrderBy(z => z.Zip).ToListAsync(cancellationToken)).ToLookup(z => z.BusinessLocationId);
            var setting = await context.ShopSettingAsync(cancellationToken);
            var serves = await ServesAsync(cancellationToken);
            return new ShopOrderingModel(
                [.. locations.Select(l =>
                {
                    var row = rows.GetValueOrDefault(l.BusinessLocationId) ?? new ShopLocation();
                    return new ShopLocationOrderingModel(l.BusinessLocationId, l.Name, l.IsHidden, BusinessHours.ReadWeek(l.HoursJson).Count > 0, row.IsPaused,
                        row.Pickup(), row.Delivery(), row.DeliveryFreeOverCents, row.TaxRate,
                        [.. zones[l.BusinessLocationId].Select(z => new ShopDeliveryZoneModel(z.Zip, z.FeeCents, z.MinimumCents, z.TaxRate))])
                    {
                        Services = serves ? row.Services() : null,
                    };
                })],
                setting.ToModel(), payments != null && await payments.CanOrderAsync(test: false, cancellationToken),
                await context.TakesOrdersAsync(cancellationToken), ShopOrdering.Limits, onSite ?? await catalog.IsCurrentAsync(cancellationToken))
            {
                Services = !serves ? null : new ShopServiceSiteModel(setting.TipsOnServices, setting.ServiceCancelHours, setting.ServicesFollowCalendar,
                    await CalendarConnectedAsync(cancellationToken), ShopAppointments.Steps, ShopAppointments.MaxCapacity, ShopAppointments.MaxLeadMinutes,
                    ShopAppointments.MaxDaysAhead, ShopSetting.MaxServiceCancelHours),
            };
        }

        /// <summary>
        /// Saves, and puts the change on the site when it changed the ways the shop takes orders or which of
        /// them ask for a tip: those are what a published page is drawn from.
        /// </summary>
        /// <param name="before">What the site was told before the change (<see cref="ShopOrdering.OrderMarkAsync"/>)</param>
        public async Task<ShopOrderingModel> SaveAsync(IReadOnlyList<string> before, CancellationToken cancellationToken)
        {
            await context.SaveChangesAsync(cancellationToken);
            return await SavedAsync(before, cancellationToken);
        }

        /// <summary>The same, for a change that is already saved</summary>
        public async Task<ShopOrderingModel> SavedAsync(IReadOnlyList<string> before, CancellationToken cancellationToken)
        {
            var now = await context.OrderMarkAsync(cancellationToken);
            var onSite = await catalog.PublishAsync(!before.SequenceEqual(now), cancellationToken);
            return await ModelAsync(onSite, cancellationToken);
        }
    }

    public class GetShopOrderingQueryHandler(ShopOrderingReader reader) : IRequestHandler<GetShopOrderingQuery, ShopOrderingModel>
    {
        public Task<ShopOrderingModel> Handle(GetShopOrderingQuery request, CancellationToken cancellationToken) => reader.ModelAsync(null, cancellationToken);
    }

    /// <summary>
    /// How one location takes orders: pickup, delivery and its tax rate. Its delivery ZIP codes are saved by
    /// themselves (<see cref="SaveShopDeliveryZonesCommand"/>).
    /// </summary>
    /// <param name="TaxRate">A percentage: 6.5 is 6.5%</param>
    [Authorize(Policy = PolicyNames.ProductWrite)]
    public record SaveShopLocationOrderingCommand(Guid LocationId, ShopMethodSettings? Pickup, ShopMethodSettings? Delivery, long? DeliveryFreeOverCents,
        decimal TaxRate) : IRequest<ShopOrderingModel>;

    public class SaveShopLocationOrderingCommandValidator : AbstractValidator<SaveShopLocationOrderingCommand>
    {
        public SaveShopLocationOrderingCommandValidator()
        {
            RuleFor(v => v.Pickup).Custom((m, c) => { if (ShopOrdering.Problem(m, "pickup") is { } p) { c.AddFailure(nameof(SaveShopLocationOrderingCommand.Pickup), p); } });
            RuleFor(v => v.Delivery).Custom((m, c) => { if (ShopOrdering.Problem(m, "delivery") is { } p) { c.AddFailure(nameof(SaveShopLocationOrderingCommand.Delivery), p); } });
            RuleFor(v => v.DeliveryFreeOverCents).Must(c => c is null or (> 0 and <= ShopItem.MaxPriceCents)).WithMessage("Free delivery must start at an amount above nothing, or be left empty.");
            RuleFor(v => v.TaxRate).InclusiveBetween(0m, ShopOrdering.MaxTaxRate).WithMessage($"A tax rate must be between 0% and {ShopOrdering.MaxTaxRate:0}%.")
                .Must(r => decimal.Round(r, 3) == r).WithMessage("A tax rate can have up to three decimal places.");
        }
    }

    public class SaveShopLocationOrderingCommandHandler(ElysianContext context, ShopOrderingReader reader) : IRequestHandler<SaveShopLocationOrderingCommand, ShopOrderingModel>
    {
        public async Task<ShopOrderingModel> Handle(SaveShopLocationOrderingCommand request, CancellationToken cancellationToken)
        {
            var location = await context.BusinessLocationAsync(request.LocationId, cancellationToken);
            var (pickup, delivery) = (request.Pickup!, request.Delivery!);
            if ((pickup.Enabled || delivery.Enabled) && BusinessHours.ReadWeek(location.HoursJson).Count == 0)
            {
                throw new CustomValidationException([new ValidationFailure(nameof(request.Pickup), ShopOrdering.NoHours)]);
            }

            var took = await context.OrderMarkAsync(cancellationToken);
            var row = await context.ShopLocations.FirstOrDefaultAsync(l => l.BusinessLocationId == location.BusinessLocationId, cancellationToken);
            if (row == null)
            {
                row = new ShopLocation { ShopLocationId = Guid.NewGuid(), BusinessLocationId = location.BusinessLocationId };
                context.ShopLocations.Add(row);
            }

            (row.PickupEnabled, row.PickupPrepMinutes, row.PickupSlotMinutes, row.PickupPerSlot, row.PickupDaysAhead, row.PickupCutoff) =
                (pickup.Enabled, pickup.PrepMinutes, pickup.SlotMinutes, pickup.PerSlot, pickup.DaysAhead, ShopOrdering.Cutoff(pickup.Cutoff));
            (row.DeliveryEnabled, row.DeliveryPrepMinutes, row.DeliverySlotMinutes, row.DeliveryPerSlot, row.DeliveryDaysAhead, row.DeliveryCutoff) =
                (delivery.Enabled, delivery.PrepMinutes, delivery.SlotMinutes, delivery.PerSlot, delivery.DaysAhead, ShopOrdering.Cutoff(delivery.Cutoff));
            row.DeliveryFreeOverCents = request.DeliveryFreeOverCents;
            row.TaxRate = request.TaxRate;
            return await reader.SaveAsync(took, cancellationToken);
        }
    }

    public sealed record ShopDeliveryZoneInput(string? Zip, long FeeCents, long MinimumCents, decimal? TaxRate);

    /// <summary>
    /// The ZIP codes one location delivers to, all of them at once: what isn't in the list is no longer
    /// delivered to. A ZIP code another location already has is refused, naming both.
    /// </summary>
    [Authorize(Policy = PolicyNames.ProductWrite)]
    public record SaveShopDeliveryZonesCommand(Guid LocationId, IReadOnlyList<ShopDeliveryZoneInput>? Zones) : IRequest<ShopOrderingModel>;

    public class SaveShopDeliveryZonesCommandValidator : AbstractValidator<SaveShopDeliveryZonesCommand>
    {
        public SaveShopDeliveryZonesCommandValidator()
        {
            RuleFor(v => v.Zones).Custom((zones, c) =>
            {
                var list = zones ?? [];
                if (list.Count > ShopDeliveryZone.MaxPerLocation)
                {
                    c.AddFailure(nameof(SaveShopDeliveryZonesCommand.Zones), $"A location can deliver to {ShopDeliveryZone.MaxPerLocation} ZIP codes at most.");
                    return;
                }
                var seen = new HashSet<string>(StringComparer.Ordinal);
                foreach (var zone in list)
                {
                    var zip = ShopOrdering.CleanZip(zone.Zip);
                    var problem = zip == null ? $"\"{(zone.Zip ?? string.Empty).Trim()}\" isn't a five-digit ZIP code."
                        : !seen.Add(zip) ? $"{zip} is in the list twice."
                        : zone.FeeCents is < 0 or > ShopOrdering.MaxFeeCents ? $"The delivery fee for {zip} must be between nothing and {ShopMoney.Format(ShopOrdering.MaxFeeCents)}."
                        : zone.MinimumCents is < 0 or > ShopItem.MaxPriceCents ? $"The smallest order for {zip} isn't an amount."
                        : zone.TaxRate is < 0 or > ShopOrdering.MaxTaxRate ? $"The tax rate for {zip} must be between 0% and {ShopOrdering.MaxTaxRate:0}%."
                        : null;
                    if (problem != null)
                    {
                        c.AddFailure(nameof(SaveShopDeliveryZonesCommand.Zones), problem);
                        return;
                    }
                }
            });
        }
    }

    public class SaveShopDeliveryZonesCommandHandler(ElysianContext context, ShopOrderingReader reader) : IRequestHandler<SaveShopDeliveryZonesCommand, ShopOrderingModel>
    {
        public async Task<ShopOrderingModel> Handle(SaveShopDeliveryZonesCommand request, CancellationToken cancellationToken)
        {
            var location = await context.BusinessLocationAsync(request.LocationId, cancellationToken);
            var wanted = (request.Zones ?? []).ToDictionary(z => ShopOrdering.CleanZip(z.Zip)!);
            var all = await context.ShopDeliveryZones.ToListAsync(cancellationToken);

            // Checked before anything is changed
            if (all.FirstOrDefault(z => z.BusinessLocationId != location.BusinessLocationId && wanted.ContainsKey(z.Zip)) is { } taken)
            {
                var other = await context.BusinessLocations.AsNoTracking().Where(l => l.BusinessLocationId == taken.BusinessLocationId).Select(l => l.Name)
                    .FirstOrDefaultAsync(cancellationToken) ?? "another location";
                throw new CustomValidationException([new ValidationFailure(nameof(request.Zones), string.Format(ShopOrdering.ZipTaken, taken.Zip, other))]);
            }

            var took = await context.OrderMarkAsync(cancellationToken);
            var mine = all.Where(z => z.BusinessLocationId == location.BusinessLocationId).ToList();
            context.ShopDeliveryZones.RemoveRange(mine.Where(z => !wanted.ContainsKey(z.Zip)));
            foreach (var (zip, zone) in wanted)
            {
                var row = mine.FirstOrDefault(z => z.Zip == zip);
                if (row == null)
                {
                    row = new ShopDeliveryZone { ShopDeliveryZoneId = Guid.NewGuid(), BusinessLocationId = location.BusinessLocationId, Zip = zip };
                    context.ShopDeliveryZones.Add(row);
                }
                (row.FeeCents, row.MinimumCents, row.TaxRate) = (zone.FeeCents, zone.MinimumCents, zone.TaxRate);
            }

            try
            {
                await context.SaveChangesAsync(cancellationToken);
            }
            catch (DbUpdateException)
            {
                // Another location was given one of these in the same moment
                throw new ConflictException("Another location was given one of those ZIP codes a moment ago. Reload the page and try again.");
            }
            // A location's first ZIP code is what makes delivery a way to order; its last going takes it away
            return await reader.SavedAsync(took, cancellationToken);
        }
    }

    /// <summary>
    /// Stops or starts one location taking orders, at once: its things for sale stay on the site, and a cart
    /// for it is refused with a line saying it isn't taking orders just now. The order desk's own switch, so
    /// whoever is behind the counter can use it.
    /// </summary>
    [Authorize(Policy = PolicyNames.OrderWrite)]
    public record SetShopLocationPausedCommand(Guid LocationId, bool Paused) : IRequest<ShopOrderingModel>;

    public class SetShopLocationPausedCommandHandler(ElysianContext context, ShopOrderingReader reader) : IRequestHandler<SetShopLocationPausedCommand, ShopOrderingModel>
    {
        public async Task<ShopOrderingModel> Handle(SetShopLocationPausedCommand request, CancellationToken cancellationToken)
        {
            var location = await context.BusinessLocationAsync(request.LocationId, cancellationToken);
            var row = await context.ShopLocations.FirstOrDefaultAsync(l => l.BusinessLocationId == location.BusinessLocationId, cancellationToken);
            if (row == null)
            {
                row = new ShopLocation { ShopLocationId = Guid.NewGuid(), BusinessLocationId = location.BusinessLocationId };
                context.ShopLocations.Add(row);
            }
            row.IsPaused = request.Paused;
            await context.SaveChangesAsync(cancellationToken);
            return await reader.ModelAsync(null, cancellationToken);
        }
    }

    /// <summary>
    /// How one location books services: whether it does, how many customers at once, how far apart the times
    /// start, how much notice a booking needs and how far ahead one can be made. The times themselves come
    /// from the location's opening hours and each service's length.
    /// </summary>
    [Authorize(Policy = PolicyNames.ProductWrite)]
    [RequiresModule(ModuleNames.Services)]
    public record SaveShopLocationServicesCommand(Guid LocationId, bool Enabled, int Capacity, int StepMinutes, int LeadMinutes, int DaysAhead) : IRequest<ShopOrderingModel>;

    public class SaveShopLocationServicesCommandValidator : AbstractValidator<SaveShopLocationServicesCommand>
    {
        public SaveShopLocationServicesCommandValidator()
        {
            RuleFor(v => v.Capacity).InclusiveBetween(1, ShopAppointments.MaxCapacity).WithMessage($"Say how many customers can be seen at once, from 1 to {ShopAppointments.MaxCapacity}.");
            RuleFor(v => v.StepMinutes).Must(m => ShopAppointments.Steps.Contains(m)).WithMessage("Choose how far apart the times start.");
            RuleFor(v => v.LeadMinutes).InclusiveBetween(0, ShopAppointments.MaxLeadMinutes)
                .WithMessage($"The notice a booking needs must be between nothing and {ShopAppointments.MaxLeadMinutes / (24 * 60)} days.");
            RuleFor(v => v.DaysAhead).InclusiveBetween(1, ShopAppointments.MaxDaysAhead).WithMessage($"A booking can be made from 1 to {ShopAppointments.MaxDaysAhead} days ahead.");
        }
    }

    public class SaveShopLocationServicesCommandHandler(ElysianContext context, ShopOrderingReader reader) : IRequestHandler<SaveShopLocationServicesCommand, ShopOrderingModel>
    {
        public async Task<ShopOrderingModel> Handle(SaveShopLocationServicesCommand request, CancellationToken cancellationToken)
        {
            var location = await context.BusinessLocationAsync(request.LocationId, cancellationToken);
            if (request.Enabled && BusinessHours.ReadWeek(location.HoursJson).Count == 0)
            {
                throw new CustomValidationException([new ValidationFailure(nameof(request.Enabled), ShopOrdering.NoHours)]);
            }

            var took = await context.OrderMarkAsync(cancellationToken);
            var row = await context.ShopLocations.FirstOrDefaultAsync(l => l.BusinessLocationId == location.BusinessLocationId, cancellationToken);
            if (row == null)
            {
                row = new ShopLocation { ShopLocationId = Guid.NewGuid(), BusinessLocationId = location.BusinessLocationId };
                context.ShopLocations.Add(row);
            }

            // Fewer at once than before leaves what is already booked as it is: the times offered from now on are worked out with the new number
            (row.ServicesEnabled, row.ServiceCapacity, row.ServiceStepMinutes, row.ServiceLeadMinutes, row.ServiceDaysAhead) =
                (request.Enabled, request.Capacity, request.StepMinutes, request.LeadMinutes, request.DaysAhead);
            return await reader.SaveAsync(took, cancellationToken);
        }
    }

    /// <summary>What the owner chooses about services for the whole site: tips, how late a customer may cancel, and whether the business's calendar is followed</summary>
    [Authorize(Policy = PolicyNames.ProductWrite)]
    [RequiresModule(ModuleNames.Services)]
    public record SaveShopServiceSettingsCommand(bool Tips, int CancelHours, bool FollowCalendar) : IRequest<ShopOrderingModel>;

    public class SaveShopServiceSettingsCommandValidator : AbstractValidator<SaveShopServiceSettingsCommand>
    {
        public SaveShopServiceSettingsCommandValidator() =>
            RuleFor(v => v.CancelHours).InclusiveBetween(0, ShopSetting.MaxServiceCancelHours)
                .WithMessage($"Say how many hours before, up to {ShopSetting.MaxServiceCancelHours / 24} days. 0 lets a customer cancel right up to the time.");
    }

    public class SaveShopServiceSettingsCommandHandler(ElysianContext context, ShopOrderingReader reader) : IRequestHandler<SaveShopServiceSettingsCommand, ShopOrderingModel>
    {
        public async Task<ShopOrderingModel> Handle(SaveShopServiceSettingsCommand request, CancellationToken cancellationToken)
        {
            var took = await context.OrderMarkAsync(cancellationToken);
            var row = await context.ShopSettings.FirstOrDefaultAsync(cancellationToken);
            // Following a calendar that isn't there would quietly follow nothing: said before it is saved
            if (request.FollowCalendar && row?.ServicesFollowCalendar != true && !await reader.CalendarConnectedAsync(cancellationToken))
            {
                throw new CustomValidationException([new ValidationFailure(nameof(request.FollowCalendar), ShopOrdering.NoCalendar)]);
            }
            if (row == null)
            {
                row = new ShopSetting { ShopSettingId = Guid.NewGuid() };
                context.ShopSettings.Add(row);
            }
            (row.TipsOnServices, row.ServiceCancelHours, row.ServicesFollowCalendar) = (request.Tips, request.CancelHours, request.FollowCalendar);
            return await reader.SaveAsync(took, cancellationToken);
        }
    }

    /// <summary>What the shop's owner chooses for the whole site: accepting by hand, tips, tax on delivery, and shipping</summary>
    [Authorize(Policy = PolicyNames.ProductWrite)]
    public record SaveShopSiteSettingsCommand(bool AcceptByHand, bool TipsOnPickup, bool TipsOnDelivery, bool TipsOnShipping, bool TaxDeliveryFee,
        bool ShippingEnabled, long ShippingRateCents, long? ShippingFreeOverCents, Guid? ShipFromLocationId, int ShippingDays) : IRequest<ShopOrderingModel>;

    public class SaveShopSiteSettingsCommandValidator : AbstractValidator<SaveShopSiteSettingsCommand>
    {
        public SaveShopSiteSettingsCommandValidator()
        {
            RuleFor(v => v.ShippingRateCents).InclusiveBetween(0, ShopSetting.MaxShippingCents)
                .WithMessage($"The shipping rate must be between nothing and {ShopMoney.Format(ShopSetting.MaxShippingCents)}.");
            RuleFor(v => v.ShippingFreeOverCents).Must(c => c is null or (> 0 and <= ShopItem.MaxPriceCents)).WithMessage("Free shipping must start at an amount above nothing, or be left empty.");
            RuleFor(v => v.ShippingDays).InclusiveBetween(0, ShopSetting.MaxShippingDays).WithMessage($"Say how many working days, up to {ShopSetting.MaxShippingDays}. Leave it at 0 to say nothing.");
        }
    }

    public class SaveShopSiteSettingsCommandHandler(ElysianContext context, ShopOrderingReader reader) : IRequestHandler<SaveShopSiteSettingsCommand, ShopOrderingModel>
    {
        public const string NoShipFrom = "Choose the location orders are shipped from.";

        public async Task<ShopOrderingModel> Handle(SaveShopSiteSettingsCommand request, CancellationToken cancellationToken)
        {
            var locations = await context.BusinessLocations.AsNoTracking().OrderBy(l => l.SortOrder).ThenBy(l => l.Name).Select(l => l.BusinessLocationId).ToListAsync(cancellationToken);
            // One location is the one; with several, the owner says which
            var from = request.ShipFromLocationId is { } chosen && locations.Contains(chosen) ? chosen : locations.Count == 1 ? locations[0] : (Guid?)null;
            if (request.ShippingEnabled && from == null)
            {
                throw new CustomValidationException([new ValidationFailure(nameof(request.ShipFromLocationId),
                    locations.Count == 0 ? "Add a location first: orders are shipped from one." : NoShipFrom)]);
            }

            var took = await context.OrderMarkAsync(cancellationToken);
            var row = await context.ShopSettings.FirstOrDefaultAsync(cancellationToken);
            if (row == null)
            {
                row = new ShopSetting { ShopSettingId = Guid.NewGuid() };
                context.ShopSettings.Add(row);
            }
            (row.AcceptByHand, row.TipsOnPickup, row.TipsOnDelivery, row.TipsOnShipping, row.TaxDeliveryFee) =
                (request.AcceptByHand, request.TipsOnPickup, request.TipsOnDelivery, request.TipsOnShipping, request.TaxDeliveryFee);
            (row.ShippingEnabled, row.ShippingRateCents, row.ShippingFreeOverCents, row.ShipFromLocationId, row.ShippingDays) =
                (request.ShippingEnabled, request.ShippingRateCents, request.ShippingFreeOverCents, from, request.ShippingDays);
            return await reader.SaveAsync(took, cancellationToken);
        }
    }

    public sealed record ShopDiscountModel(Guid Id, string Code, string Kind, long Value, long MinimumCents, DateOnly? StartsOn, DateOnly? EndsOn, int? MaxUses,
        int Uses, bool Active);

    public static partial class ShopDiscounts
    {
        public const string NotFound = "That discount isn't here any more.";
        public const string CodeTaken = "Another discount already has that code.";
        public const string TooMany = "Your shop has 100 discount codes, which is the most it can hold. Delete one before adding another.";

        [GeneratedRegex("^[A-Z0-9][A-Z0-9-]{1,23}$")]
        public static partial Regex Code();

        /// <summary>A code as it is kept and compared: capitals, with nothing around it</summary>
        public static string? Clean(string? typed)
        {
            var code = (typed ?? string.Empty).Trim().ToUpperInvariant();
            return Code().IsMatch(code) ? code : null;
        }

        public static ShopDiscountModel ToModel(this ShopDiscount d) => new(d.ShopDiscountId, d.Code, d.Kind, d.Value, d.MinimumCents, d.StartsOn, d.EndsOn, d.MaxUses, d.Uses, d.IsActive);

        public static async Task<IReadOnlyList<ShopDiscountModel>> ShopDiscountsAsync(this ElysianContext context, CancellationToken cancellationToken) =>
            [.. (await context.ShopDiscounts.AsNoTracking().OrderByDescending(d => d.IsActive).ThenBy(d => d.Code).ToListAsync(cancellationToken)).Select(d => d.ToModel())];

        /// <summary>
        /// Why a code can't be used on an order, in words for the customer; null when it can. Checked when a
        /// cart is priced and again as the order is made.
        /// </summary>
        /// <param name="today">Today's date where the order's location is</param>
        public static string? Problem(ShopDiscount? discount, long subtotalCents, DateOnly today)
        {
            if (discount is not { IsActive: true } || (discount.StartsOn is { } starts && today < starts))
            {
                return "That code isn't one we know.";
            }
            if (discount.EndsOn is { } ends && today > ends)
            {
                return "That code has ended.";
            }
            if (discount.MaxUses is { } most && discount.Uses >= most)
            {
                return "That code has been used as many times as it can be.";
            }
            if (subtotalCents < discount.MinimumCents)
            {
                return $"That code is for orders of {ShopMoney.Format(discount.MinimumCents)} or more.";
            }
            return null;
        }
    }

    [Authorize(Policy = PolicyNames.ProductRead)]
    public record GetShopDiscountsQuery : IRequest<IReadOnlyList<ShopDiscountModel>>;

    public class GetShopDiscountsQueryHandler(ElysianContext context) : IRequestHandler<GetShopDiscountsQuery, IReadOnlyList<ShopDiscountModel>>
    {
        public Task<IReadOnlyList<ShopDiscountModel>> Handle(GetShopDiscountsQuery request, CancellationToken cancellationToken) => context.ShopDiscountsAsync(cancellationToken);
    }

    /// <summary>Makes a discount code, or changes one. An order already made with it keeps what it was given.</summary>
    /// <param name="Value">A whole percentage (1 to 100), or cents off</param>
    [Authorize(Policy = PolicyNames.ProductWrite)]
    public record SaveShopDiscountCommand(Guid? Id, string? Code, string? Kind, long Value, long MinimumCents, DateOnly? StartsOn, DateOnly? EndsOn, int? MaxUses,
        bool Active = true) : IRequest<IReadOnlyList<ShopDiscountModel>>;

    public class SaveShopDiscountCommandValidator : AbstractValidator<SaveShopDiscountCommand>
    {
        public SaveShopDiscountCommandValidator()
        {
            RuleFor(v => v.Code).Must(c => ShopDiscounts.Clean(c) != null)
                .WithMessage($"A code is 2 to {ShopDiscount.MaxCodeLength} letters, numbers and hyphens, starting with a letter or a number.");
            RuleFor(v => v.Kind).Must(k => ShopDiscountKinds.All.Contains(k)).WithMessage("Choose a percentage or an amount.");
            RuleFor(v => v.Value).InclusiveBetween(1, 100).When(v => v.Kind == ShopDiscountKinds.Percent).WithMessage("A percentage must be between 1 and 100.");
            RuleFor(v => v.Value).InclusiveBetween(1, ShopItem.MaxPriceCents).When(v => v.Kind == ShopDiscountKinds.Amount).WithMessage("Say how much comes off.");
            RuleFor(v => v.MinimumCents).InclusiveBetween(0, ShopItem.MaxPriceCents).WithMessage("The smallest order isn't an amount.");
            RuleFor(v => v.EndsOn).Must((v, ends) => ends == null || v.StartsOn == null || ends >= v.StartsOn).WithMessage("The last day must be on or after the first.");
            RuleFor(v => v.MaxUses).Must(m => m is null or (>= 1 and <= 1_000_000)).WithMessage("Say how many orders can use it, or leave it empty for no limit.");
        }
    }

    public class SaveShopDiscountCommandHandler(ElysianContext context) : IRequestHandler<SaveShopDiscountCommand, IReadOnlyList<ShopDiscountModel>>
    {
        public async Task<IReadOnlyList<ShopDiscountModel>> Handle(SaveShopDiscountCommand request, CancellationToken cancellationToken)
        {
            var code = ShopDiscounts.Clean(request.Code)!;
            if (await context.ShopDiscounts.AnyAsync(d => d.Code == code && d.ShopDiscountId != request.Id, cancellationToken))
            {
                throw new CustomValidationException([new ValidationFailure(nameof(request.Code), ShopDiscounts.CodeTaken)]);
            }

            ShopDiscount discount;
            if (request.Id is { } id)
            {
                discount = await context.ShopDiscounts.FirstOrDefaultAsync(d => d.ShopDiscountId == id, cancellationToken) ?? throw new NotFoundException(ShopDiscounts.NotFound);
            }
            else
            {
                if (await context.ShopDiscounts.CountAsync(cancellationToken) >= ShopDiscount.MaxPerSite)
                {
                    throw new ConflictException(ShopDiscounts.TooMany);
                }
                discount = new ShopDiscount { ShopDiscountId = Guid.NewGuid() };
                context.ShopDiscounts.Add(discount);
            }

            (discount.Code, discount.Kind, discount.Value, discount.MinimumCents) = (code, request.Kind!, request.Value, request.MinimumCents);
            (discount.StartsOn, discount.EndsOn, discount.MaxUses, discount.IsActive) = (request.StartsOn, request.EndsOn, request.MaxUses, request.Active);
            try
            {
                await context.SaveChangesAsync(cancellationToken);
            }
            catch (DbUpdateException)
            {
                throw new CustomValidationException([new ValidationFailure(nameof(request.Code), ShopDiscounts.CodeTaken)]);
            }
            return await context.ShopDiscountsAsync(cancellationToken);
        }
    }

    [Authorize(Policy = PolicyNames.ProductWrite)]
    public record DeleteShopDiscountCommand(Guid Id) : IRequest<IReadOnlyList<ShopDiscountModel>>;

    public class DeleteShopDiscountCommandHandler(ElysianContext context) : IRequestHandler<DeleteShopDiscountCommand, IReadOnlyList<ShopDiscountModel>>
    {
        public async Task<IReadOnlyList<ShopDiscountModel>> Handle(DeleteShopDiscountCommand request, CancellationToken cancellationToken)
        {
            var discount = await context.ShopDiscounts.FirstOrDefaultAsync(d => d.ShopDiscountId == request.Id, cancellationToken) ?? throw new NotFoundException(ShopDiscounts.NotFound);
            context.ShopDiscounts.Remove(discount);
            await context.SaveChangesAsync(cancellationToken);
            return await context.ShopDiscountsAsync(cancellationToken);
        }
    }

    /// <summary>One combination of one item at one location, as the stock page's table shows it</summary>
    /// <param name="Available">How many are left; null when this location doesn't count it</param>
    /// <param name="SoldOutEverywhere">The item's own switch, which no location can undo</param>
    public sealed record ShopStockRow(Guid ItemId, string ItemName, Guid VariantId, string Label, bool Counted, int? Available, bool SoldOut, bool NotSold,
        bool SoldOutEverywhere, bool OnSite);

    public sealed record ShopStockModel(Guid LocationId, IReadOnlyList<ShopStockRow> Rows);

    public static class ShopStocks
    {
        public const string NoSuchVariant = "One of those isn't in your shop any more. Reload the page and try again.";

        public static async Task<ShopStockModel> ShopStockAsync(this ElysianContext context, Guid locationId, CancellationToken cancellationToken)
        {
            var items = await context.ShopItems.AsNoTracking().Include(i => i.Variants).Where(i => i.Kind == ShopItemKinds.Good)
                .OrderBy(i => i.SortOrder).ThenBy(i => i.Name).ThenBy(i => i.ShopItemId).ToListAsync(cancellationToken);
            var stock = (await context.ShopStock.AsNoTracking().Where(s => s.BusinessLocationId == locationId).ToListAsync(cancellationToken))
                .ToDictionary(s => s.ShopVariantId);
            var rows = new List<ShopStockRow>();
            foreach (var item in items)
            {
                var groups = ShopOptions.Read(item.OptionsJson);
                foreach (var variant in item.Variants.Where(v => !v.IsDeleted && !v.IsHidden).OrderBy(v => v.SortOrder).ThenBy(v => v.ShopVariantId))
                {
                    var row = stock.GetValueOrDefault(variant.ShopVariantId);
                    rows.Add(new ShopStockRow(item.ShopItemId, item.Name, variant.ShopVariantId, ShopOptions.Label(groups, variant.Key), item.TracksStock,
                        item.TracksStock ? row?.Available : null, row?.IsSoldOut ?? false, row?.NotSold ?? false, variant.IsSoldOut, item.Status == ShopItemStatuses.Active));
                }
            }
            return new ShopStockModel(locationId, rows);
        }
    }

    /// <summary>What one location has of everything: the counts, and its own "sold out" and "not sold here" switches</summary>
    [Authorize(Policy = PolicyNames.OrderRead)]
    public record GetShopStockQuery(Guid LocationId) : IRequest<ShopStockModel>;

    public class GetShopStockQueryHandler(ElysianContext context) : IRequestHandler<GetShopStockQuery, ShopStockModel>
    {
        public async Task<ShopStockModel> Handle(GetShopStockQuery request, CancellationToken cancellationToken)
        {
            var location = await context.BusinessLocationAsync(request.LocationId, cancellationToken);
            return await context.ShopStockAsync(location.BusinessLocationId, cancellationToken);
        }
    }

    /// <param name="Available">The count as it now is; null to stop counting it here. Left as it was when the item isn't counted at all.</param>
    public sealed record ShopStockInput(Guid VariantId, int? Available, bool SoldOut, bool NotSold);

    /// <summary>
    /// Sets what one location has, for the rows given: a new count, sold out, not sold here. The order desk's
    /// own switch too ("we've run out of the lemon ones"), so whoever is behind the counter can use it. A
    /// count typed here replaces the old one, and the difference is written in the item's history.
    /// </summary>
    [Authorize(Policy = PolicyNames.OrderWrite)]
    public record SaveShopStockCommand(Guid LocationId, IReadOnlyList<ShopStockInput>? Rows) : IRequest<ShopStockModel>;

    public class SaveShopStockCommandValidator : AbstractValidator<SaveShopStockCommand>
    {
        public SaveShopStockCommandValidator()
        {
            RuleFor(v => v.Rows).NotEmpty().WithMessage("Nothing was changed.")
                .Must(r => (r?.Count ?? 0) <= ShopItem.MaxPerSite * 4).WithMessage("That is too many at once. Save a few at a time.")
                .Must(r => (r ?? []).All(x => x.Available is null or (>= 0 and <= ShopStock.MaxCount))).WithMessage($"A count must be between 0 and {ShopStock.MaxCount:N0}.")
                .Must(r => (r ?? []).Select(x => x.VariantId).Distinct().Count() == (r?.Count ?? 0)).WithMessage("Something is in the list twice.");
        }
    }

    public class SaveShopStockCommandHandler(ElysianContext context, Interfaces.IClaimsPrincipalAccessor user, TimeProvider timeProvider)
        : IRequestHandler<SaveShopStockCommand, ShopStockModel>
    {
        public async Task<ShopStockModel> Handle(SaveShopStockCommand request, CancellationToken cancellationToken)
        {
            var location = await context.BusinessLocationAsync(request.LocationId, cancellationToken);
            var rows = request.Rows!;
            var ids = rows.Select(r => r.VariantId).ToList();
            var variants = await context.ShopVariants.AsNoTracking().Where(v => ids.Contains(v.ShopVariantId)).Select(v => new { v.ShopVariantId, v.Item.TracksStock })
                .ToDictionaryAsync(v => v.ShopVariantId, v => v.TracksStock, cancellationToken);
            if (variants.Count != ids.Count)
            {
                throw new CustomValidationException([new ValidationFailure(nameof(request.Rows), ShopStocks.NoSuchVariant)]);
            }

            var stock = await context.ShopStock.Where(s => s.BusinessLocationId == location.BusinessLocationId && ids.Contains(s.ShopVariantId))
                .ToDictionaryAsync(s => s.ShopVariantId, cancellationToken);
            var now = timeProvider.GetUtcNow();
            foreach (var input in rows)
            {
                if (!stock.TryGetValue(input.VariantId, out var row))
                {
                    row = new ShopStock { ShopStockId = Guid.NewGuid(), ShopVariantId = input.VariantId, BusinessLocationId = location.BusinessLocationId };
                    context.ShopStock.Add(row);
                }
                (row.IsSoldOut, row.NotSold) = (input.SoldOut, input.NotSold);
                if (variants[input.VariantId] && row.Available != input.Available)
                {
                    context.ShopStockMoves.Add(new ShopStockMove
                    {
                        ShopStockMoveId = Guid.NewGuid(), ShopVariantId = input.VariantId, BusinessLocationId = location.BusinessLocationId,
                        Quantity = (input.Available ?? 0) - (row.Available ?? 0), Reason = ShopStockReasons.Counted, By = SiteTestimonials.CleanLine(user.UserName), At = now,
                    });
                    row.Available = input.Available;
                }
            }
            await context.SaveChangesAsync(cancellationToken);
            return await context.ShopStockAsync(location.BusinessLocationId, cancellationToken);
        }
    }
}
