using System.Text.Json;
using System.Text.Json.Serialization;
using Elysian.Application.Features.Business;
using Elysian.Application.Features.Stays;
using Elysian.Domain.Data;
using Elysian.Infrastructure.Context;
using Elysian.Infrastructure.Settings;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Elysian.Application.Features.Shop
{
    /// <summary>One thing in a customer's cart, as their browser holds it: which, how many, and what they chose and wrote</summary>
    /// <param name="AddOns">The ids of the paid extras chosen</param>
    public sealed record ShopCartLineInput(Guid ItemId, Guid VariantId, IReadOnlyList<string>? AddOns, int Quantity, string? Note);

    /// <summary>
    /// A cart, and how its customer wants it. Everything here came from a browser: it says which things and
    /// how many, never what anything costs.
    /// </summary>
    /// <param name="Method">One of <see cref="ShopMethods"/></param>
    /// <param name="LocationId">Where it is collected from, when the site has more than one such place</param>
    /// <param name="PostalCode">Where it is delivered or shipped to</param>
    /// <param name="Region">The state it is shipped to, as two letters</param>
    /// <param name="WindowStart">The time chosen, as one of the times offered</param>
    public record ShopCartInput(IReadOnlyList<ShopCartLineInput>? Lines, string? Method, Guid? LocationId, string? PostalCode, string? Region, string? DiscountCode,
        int? TipPercent, long? TipCents, DateTimeOffset? WindowStart);

    public sealed record ShopQuoteAddOn(string Name, long PriceCents);

    /// <param name="Options">What was chosen, in words: "Large, Red"</param>
    /// <param name="Problem">Why this line can't be ordered as it is, in words for the customer; null when it can</param>
    public sealed record ShopQuoteLine(Guid ItemId, Guid VariantId, string Name, string? Options, IReadOnlyList<ShopQuoteAddOn> AddOns, long UnitCents, int Quantity,
        long TotalCents, string? Note, string? Problem);

    public sealed record ShopQuoteWindow(DateTimeOffset Start, DateTimeOffset End, bool Full);

    public sealed record ShopQuoteLocation(Guid Id, string Name, string? Line1, string? City, string? Region, string? PostalCode, bool Pickup, bool Delivery, bool Paused);

    public static class ShopQuoteProblems
    {
        /// <summary>The site isn't taking orders at all right now</summary>
        public const string Closed = "closed";
        public const string Empty = "empty";
        public const string Method = "method";
        public const string Location = "location";
        public const string Paused = "paused";
        public const string Zip = "zip";
        public const string State = "state";
        public const string Minimum = "minimum";
        public const string Lines = "lines";
        public const string Window = "window";
        public const string Amount = "amount";
    }

    /// <summary>
    /// A cart priced by the backend, with everything the checkout page shows beside it: the ways and places
    /// on offer, the times, and what is wrong when something is. The page draws from this and adds nothing up.
    /// </summary>
    /// <param name="Ok">Nothing stands in the way but a time not yet chosen and the customer's own details</param>
    /// <param name="ProblemCode">One of <see cref="ShopQuoteProblems"/></param>
    /// <param name="Methods">The ways this site offers at all</param>
    /// <param name="Windows">The times on offer for this way at this place; empty for an order that is shipped</param>
    /// <param name="AsksTip">Whether the page offers a tip, for this way of getting the order</param>
    /// <param name="MinimumCents">The least the goods must come to for delivery to this ZIP code</param>
    /// <param name="FreeOverCents">Orders of this much are delivered or shipped for nothing</param>
    /// <param name="Test">The owner trying payments out: the page says so</param>
    public sealed record ShopQuoteModel(bool Ok, string? ProblemCode, string? Problem, string? Method, IReadOnlyList<string> Methods,
        IReadOnlyList<ShopQuoteLocation> Locations, Guid? LocationId, string? LocationName, string? TimeZone, IReadOnlyList<ShopQuoteLine> Lines, long SubtotalCents,
        long DiscountCents, string? DiscountCode, string? DiscountProblem, long FeeCents, long TaxCents, long TipCents, long TotalCents,
        IReadOnlyList<ShopQuoteWindow> Windows, DateTimeOffset? WindowStart, bool AsksTip, IReadOnlyList<int> TipPercents, long? MinimumCents, long? FreeOverCents,
        int? ShippingDays, bool Test, string Currency);

    /// <summary>One line of a cart, found in the catalogue and priced</summary>
    public sealed record ShopCartLine(ShopItem Item, ShopVariant Variant, IReadOnlyList<ShopQuoteAddOn> AddOns, long UnitCents, int Quantity, string? Note, string? Options)
    {
        /// <summary>Its count at the order's location is lowered when the order is made</summary>
        public bool Counted { get; init; }
    }

    /// <summary>
    /// A cart worked out in full: what the customer is shown (<see cref="Quote"/>) and, when nothing is wrong,
    /// everything an order is made from.
    /// </summary>
    public sealed class ShopCart
    {
        public required ShopQuoteModel Quote { get; init; }
        public IReadOnlyList<ShopCartLine> Lines { get; init; } = [];
        public BusinessLocation? Location { get; init; }
        public ShopWindowRules? Rules { get; init; }
        public ShopWindow? Window { get; init; }
        public ShopDiscount? Discount { get; init; }
        public ShopSums? Sums { get; init; }
        public decimal TaxRate { get; init; }
        public bool FeeTaxed { get; init; }
        public bool Test { get; init; }

        public bool Timed => Quote.Method != null && ShopMethods.Timed.Contains(Quote.Method);
    }

    public static class ShopStates
    {
        /// <summary>Where an order can be shipped: the states and the District of Columbia</summary>
        public static readonly IReadOnlyDictionary<string, string> Names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["AL"] = "Alabama", ["AK"] = "Alaska", ["AZ"] = "Arizona", ["AR"] = "Arkansas", ["CA"] = "California", ["CO"] = "Colorado", ["CT"] = "Connecticut",
            ["DE"] = "Delaware", ["DC"] = "District of Columbia", ["FL"] = "Florida", ["GA"] = "Georgia", ["HI"] = "Hawaii", ["ID"] = "Idaho", ["IL"] = "Illinois",
            ["IN"] = "Indiana", ["IA"] = "Iowa", ["KS"] = "Kansas", ["KY"] = "Kentucky", ["LA"] = "Louisiana", ["ME"] = "Maine", ["MD"] = "Maryland",
            ["MA"] = "Massachusetts", ["MI"] = "Michigan", ["MN"] = "Minnesota", ["MS"] = "Mississippi", ["MO"] = "Missouri", ["MT"] = "Montana", ["NE"] = "Nebraska",
            ["NV"] = "Nevada", ["NH"] = "New Hampshire", ["NJ"] = "New Jersey", ["NM"] = "New Mexico", ["NY"] = "New York", ["NC"] = "North Carolina",
            ["ND"] = "North Dakota", ["OH"] = "Ohio", ["OK"] = "Oklahoma", ["OR"] = "Oregon", ["PA"] = "Pennsylvania", ["RI"] = "Rhode Island", ["SC"] = "South Carolina",
            ["SD"] = "South Dakota", ["TN"] = "Tennessee", ["TX"] = "Texas", ["UT"] = "Utah", ["VT"] = "Vermont", ["VA"] = "Virginia", ["WA"] = "Washington",
            ["WV"] = "West Virginia", ["WI"] = "Wisconsin", ["WY"] = "Wyoming",
        };

        /// <summary>A state as its two letters, from the letters or its name in any case; null for anything else</summary>
        public static string? Code(string? typed)
        {
            var value = (typed ?? string.Empty).Trim();
            if (Names.ContainsKey(value))
            {
                return value.ToUpperInvariant();
            }
            return Names.FirstOrDefault(s => string.Equals(s.Value, value, StringComparison.OrdinalIgnoreCase)).Key;
        }
    }

    /// <summary>
    /// Works a cart out: finds each thing in the catalogue, prices it, decides which location the order goes
    /// to, what delivery costs, what tax is charged, and which times are open. Nothing a browser said about
    /// a price is ever used. Changes nothing.
    /// </summary>
    public class ShopCarts(ElysianContext context, ShopPayments payments, IOptions<ShopPlatformSettings> platform, TimeProvider timeProvider)
    {
        public const string NotOpen = "Online ordering isn't open right now. Please get in touch and we'll sort your order out together.";
        public const string EmptyCart = "Your cart is empty.";
        public const string GoneLine = "This isn't for sale any more. Please take it out of your cart.";
        public const string ChooseTime = "Choose a time.";
        public const string TimeGone = "That time has just been taken. Please choose another.";

        private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

        public static string QuoteJson(ShopQuoteModel quote) => JsonSerializer.Serialize(quote with { Windows = [], Locations = [] }, Json);

        /// <param name="testKey">The key of the site's test link, when the visitor's browser holds one</param>
        public async Task<ShopCart> ResolveAsync(ShopCartInput input, string? testKey, CancellationToken cancellationToken)
        {
            var test = payments.Tests(testKey);
            var now = timeProvider.GetUtcNow();
            var setting = await context.ShopSettingAsync(cancellationToken);
            var locations = await context.BusinessLocations.AsNoTracking().Where(l => !l.IsHidden).OrderBy(l => l.SortOrder).ThenBy(l => l.Name).ToListAsync(cancellationToken);
            var rows = (await context.ShopLocations.AsNoTracking().ToListAsync(cancellationToken)).ToDictionary(l => l.BusinessLocationId);
            var zones = await context.ShopDeliveryZones.AsNoTracking().ToListAsync(cancellationToken);

            ShopLocation Row(BusinessLocation l) => rows.GetValueOrDefault(l.BusinessLocationId) ?? new ShopLocation();
            bool HasHours(BusinessLocation l) => BusinessHours.ReadWeek(l.HoursJson).Count > 0;
            bool Picks(BusinessLocation l) => Row(l).PickupEnabled && HasHours(l);
            bool Delivers(BusinessLocation l) => Row(l).DeliveryEnabled && HasHours(l) && zones.Any(z => z.BusinessLocationId == l.BusinessLocationId);

            var shipFrom = setting.ShippingEnabled ? locations.FirstOrDefault(l => l.BusinessLocationId == setting.ShipFromLocationId) ?? (locations.Count == 1 ? locations[0] : null) : null;
            var methods = new List<string>();
            if (locations.Any(Picks)) { methods.Add(ShopMethods.Pickup); }
            if (locations.Any(Delivers)) { methods.Add(ShopMethods.Delivery); }
            if (shipFrom != null) { methods.Add(ShopMethods.Shipping); }
            var shown = locations.Where(l => Picks(l) || Delivers(l))
                .Select(l => new ShopQuoteLocation(l.BusinessLocationId, l.Name, l.AddressLine1, l.City, l.Region, l.PostalCode, Picks(l), Delivers(l), Row(l).IsPaused)).ToList();

            var lines = await LinesAsync(input.Lines ?? [], cancellationToken);
            var method = methods.Contains(input.Method ?? string.Empty) ? input.Method! : methods.Count == 1 ? methods[0] : null;

            ShopCart Stop(string code, string message, BusinessLocation? location = null, IReadOnlyList<ShopQuoteLine>? shownLines = null, ShopSums? sums = null,
                long? minimum = null, long? freeOver = null, string? discountCode = null, string? discountProblem = null, IReadOnlyList<ShopQuoteWindow>? windows = null) => new()
            {
                Quote = new ShopQuoteModel(false, code, message, method, methods, shown, location?.BusinessLocationId, location?.Name, location?.TimeZone,
                    shownLines ?? [.. lines.Select(l => l.Shown)], sums?.SubtotalCents ?? lines.Sum(l => l.Shown.TotalCents), sums?.DiscountCents ?? 0, discountCode,
                    discountProblem, sums?.FeeCents ?? 0, sums?.TaxCents ?? 0, sums?.TipCents ?? 0, sums?.TotalCents ?? lines.Sum(l => l.Shown.TotalCents),
                    windows ?? [], null, method != null && Asks(setting, method), ShopQuoteCalculator.TipPercents, minimum, freeOver,
                    method == ShopMethods.Shipping && setting.ShippingDays > 0 ? setting.ShippingDays : null, test, ShopMoney.Currency),
                Test = test,
            };

            if (methods.Count == 0 || !await payments.CanOrderAsync(test, cancellationToken))
            {
                return Stop(ShopQuoteProblems.Closed, NotOpen);
            }
            if (lines.Count == 0)
            {
                return Stop(ShopQuoteProblems.Empty, EmptyCart);
            }
            if (method == null)
            {
                return Stop(ShopQuoteProblems.Method, "Choose how you'd like to get your order.");
            }

            // ---- Which location the order goes to
            BusinessLocation? location;
            ShopDeliveryZone? zone = null;
            string? region = null;
            if (method == ShopMethods.Pickup)
            {
                var places = locations.Where(Picks).ToList();
                location = places.FirstOrDefault(l => l.BusinessLocationId == input.LocationId) ?? (places.Count == 1 ? places[0] : null);
                if (location == null)
                {
                    return Stop(ShopQuoteProblems.Location, "Choose where you'd like to collect your order.");
                }
            }
            else if (method == ShopMethods.Delivery)
            {
                var zip = ShopOrdering.CleanZip(input.PostalCode);
                if (zip == null)
                {
                    return Stop(ShopQuoteProblems.Zip, string.IsNullOrWhiteSpace(input.PostalCode) ? "Enter your ZIP code to see whether we deliver to you." : "That doesn't look like a ZIP code.");
                }
                zone = zones.FirstOrDefault(z => z.Zip == zip);
                location = zone == null ? null : locations.Where(Delivers).FirstOrDefault(l => l.BusinessLocationId == zone.BusinessLocationId);
                if (zone == null || location == null)
                {
                    return Stop(ShopQuoteProblems.Zip, $"Sorry, we don't deliver to {zip}.");
                }
            }
            else
            {
                location = shipFrom!;
                region = ShopStates.Code(input.Region);
            }

            var row = Row(location);
            if (row.IsPaused)
            {
                return Stop(ShopQuoteProblems.Paused, $"{location.Name} isn't taking orders right now. Please try again a little later.", location);
            }

            // ---- What this location has, and whether each thing can go this way
            var variantIds = lines.Where(l => l.Line != null).Select(l => l.Line!.Variant.ShopVariantId).Distinct().ToList();
            var stock = (await context.ShopStock.AsNoTracking()
                    .Where(s => s.BusinessLocationId == location.BusinessLocationId && variantIds.Contains(s.ShopVariantId)).ToListAsync(cancellationToken))
                .ToDictionary(s => s.ShopVariantId);
            var wanted = lines.Where(l => l.Line != null).GroupBy(l => l.Line!.Variant.ShopVariantId).ToDictionary(g => g.Key, g => g.Sum(l => l.Line!.Quantity));
            var checkedLines = new List<(ShopCartLine? Line, ShopQuoteLine Shown)>();
            foreach (var (line, shownLine) in lines)
            {
                if (line == null || shownLine.Problem != null)
                {
                    checkedLines.Add((line, shownLine));
                    continue;
                }

                var here = stock.GetValueOrDefault(line.Variant.ShopVariantId);
                var counted = line.Item.TracksStock && here?.Available != null;
                var way = method switch { ShopMethods.Pickup => line.Item.Pickup, ShopMethods.Delivery => line.Item.Delivery, _ => line.Item.Shipping };
                var problem = !way ? method switch
                    {
                        ShopMethods.Pickup => "This can't be collected. Choose another way to get your order, or take it out of your cart.",
                        ShopMethods.Delivery => "This can't be delivered. Choose another way to get your order, or take it out of your cart.",
                        _ => "This can't be shipped. Choose another way to get your order, or take it out of your cart.",
                    }
                    : here?.NotSold == true ? $"{location.Name} doesn't sell this."
                    : here?.IsSoldOut == true || (counted && here!.Available <= 0) ? "Sold out."
                    : counted && wanted[line.Variant.ShopVariantId] > here!.Available ? $"Only {here.Available} left."
                    : null;
                checkedLines.Add((line with { Counted = counted }, shownLine with { Problem = problem }));
            }
            var quoteLines = checkedLines.Select(l => l.Shown).ToList();

            // ---- What it comes to
            var subtotal = quoteLines.Sum(l => l.TotalCents);
            var today = location.Today(timeProvider);
            var code = ShopDiscounts.Clean(input.DiscountCode);
            var discount = code == null ? null : await context.ShopDiscounts.AsNoTracking().FirstOrDefaultAsync(d => d.Code == code, cancellationToken);
            var discountProblem = string.IsNullOrWhiteSpace(input.DiscountCode) ? null : ShopDiscounts.Problem(discount, subtotal, today);
            if (discountProblem != null)
            {
                discount = null;
            }

            long? freeOver = method switch { ShopMethods.Delivery => row.DeliveryFreeOverCents, ShopMethods.Shipping => setting.ShippingFreeOverCents, _ => null };
            var charge = method switch { ShopMethods.Delivery => zone!.FeeCents, ShopMethods.Shipping => setting.ShippingRateCents, _ => 0 };
            var fee = freeOver is { } free && subtotal >= free ? 0 : charge;
            // Sales tax is the shop's own rate where it is: a delivery ZIP code may have its own, and an order
            // shipped out of the shop's state is charged none
            var taxRate = method switch
            {
                ShopMethods.Delivery => zone!.TaxRate ?? row.TaxRate,
                ShopMethods.Shipping => region != null && string.Equals(region, ShopStates.Code(location.Region), StringComparison.Ordinal) ? row.TaxRate : 0m,
                _ => row.TaxRate,
            };
            var asks = Asks(setting, method);
            var feeTaxed = setting.TaxDeliveryFee && fee > 0;
            var sums = ShopQuoteCalculator.Sum(
                [.. checkedLines.Where(l => l.Line != null).Select(l => new ShopPricedLine(l.Line!.UnitCents, l.Line.Quantity, l.Line.Item.Taxable))],
                new ShopSumTerms(taxRate, fee, feeTaxed, discount == null ? null : new ShopDiscountTerms(discount.Kind, discount.Value),
                    asks && input.TipCents == null ? input.TipPercent : null, asks ? input.TipCents : null, test ? 0 : platform.Value.Fee));

            ShopCart StopHere(string problemCode, string message, IReadOnlyList<ShopQuoteWindow>? windows = null) =>
                Stop(problemCode, message, location, quoteLines, sums, zone?.MinimumCents > 0 ? zone.MinimumCents : null, freeOver, discount?.Code, discountProblem, windows);

            if (quoteLines.Any(l => l.Problem != null))
            {
                return StopHere(ShopQuoteProblems.Lines, "Something in your cart needs a look before you can order.");
            }
            if (method == ShopMethods.Shipping && region == null)
            {
                return StopHere(ShopQuoteProblems.State, "Choose the state your order is going to.");
            }
            if (zone != null && subtotal < zone.MinimumCents)
            {
                return StopHere(ShopQuoteProblems.Minimum, $"Delivery to {zone.Zip} needs an order of {ShopMoney.Format(zone.MinimumCents)} or more.");
            }
            if (!ShopPayments.Payable(sums.TotalCents))
            {
                return StopHere(ShopQuoteProblems.Amount, sums.TotalCents < ShopPayments.MinCents
                    ? $"An order has to come to at least {ShopMoney.Format(ShopPayments.MinCents)} to be paid for by card."
                    : "That is more than can be paid for in one order. Please get in touch.");
            }

            // ---- When
            ShopWindowRules? rules = null;
            IReadOnlyList<ShopWindow> offered = [];
            ShopWindow? window = null;
            if (ShopMethods.Timed.Contains(method))
            {
                rules = ShopWindowRules.For(row, method);
                var taken = await context.ShopSlots.AsNoTracking()
                    .Where(s => s.BusinessLocationId == location.BusinessLocationId && s.Method == method && s.Start >= now && s.Taken > 0)
                    .ToDictionaryAsync(s => s.Start, s => s.Taken, cancellationToken);
                offered = ShopWindows.Offer(BusinessHours.ReadWeek(location.HoursJson), BusinessHours.ReadSpecial(location.SpecialDaysJson), location.Zone(), rules, now,
                    taken, checkedLines.Max(l => l.Line?.Item.PrepMinutes ?? 0));
                var windows = offered.Select(w => new ShopQuoteWindow(w.Start, w.End, w.Full)).ToList();
                if (offered.All(w => w.Full))
                {
                    return StopHere(ShopQuoteProblems.Window, $"{location.Name} has no times open for {(method == ShopMethods.Pickup ? "pickup" : "delivery")} just now. Please get in touch.", windows);
                }
                if (input.WindowStart != null)
                {
                    window = ShopWindows.Find(offered, input.WindowStart);
                    if (window is not { Full: false })
                    {
                        return StopHere(ShopQuoteProblems.Window, TimeGone, windows);
                    }
                }
            }

            return new ShopCart
            {
                Quote = new ShopQuoteModel(true, null, null, method, methods, shown, location.BusinessLocationId, location.Name, location.TimeZone, quoteLines,
                    sums.SubtotalCents, sums.DiscountCents, discount?.Code, discountProblem, sums.FeeCents, sums.TaxCents, sums.TipCents, sums.TotalCents,
                    [.. offered.Select(w => new ShopQuoteWindow(w.Start, w.End, w.Full))], window?.Start, asks, ShopQuoteCalculator.TipPercents,
                    zone?.MinimumCents > 0 ? zone.MinimumCents : null, freeOver, method == ShopMethods.Shipping && setting.ShippingDays > 0 ? setting.ShippingDays : null,
                    test, ShopMoney.Currency),
                Lines = [.. checkedLines.Select(l => l.Line!)],
                Location = location,
                Rules = rules,
                Window = window,
                Discount = discount,
                Sums = sums,
                TaxRate = taxRate,
                FeeTaxed = feeTaxed,
                Test = test,
            };
        }

        private static bool Asks(ShopSetting setting, string method) => method switch
        {
            ShopMethods.Pickup => setting.TipsOnPickup,
            ShopMethods.Delivery => setting.TipsOnDelivery,
            _ => setting.TipsOnShipping,
        };

        /// <summary>
        /// Each line of the cart found in the catalogue and priced. A line that can't be sold is still shown,
        /// with why, so the customer sees which thing to take out; it has no priced half.
        /// </summary>
        private async Task<List<(ShopCartLine? Line, ShopQuoteLine Shown)>> LinesAsync(IReadOnlyList<ShopCartLineInput> asked, CancellationToken cancellationToken)
        {
            asked = [.. asked.Take(ShopOrder.MaxLines)];
            var ids = asked.Select(l => l.ItemId).Distinct().ToList();
            var items = (await context.ShopItems.AsNoTracking().Include(i => i.Variants).Where(i => ids.Contains(i.ShopItemId)).ToListAsync(cancellationToken))
                .ToDictionary(i => i.ShopItemId);
            var hidden = (await context.ShopCategories.AsNoTracking().Where(c => c.IsHidden).Select(c => c.ShopCategoryId).ToListAsync(cancellationToken)).ToHashSet();

            var lines = new List<(ShopCartLine?, ShopQuoteLine)>();
            foreach (var line in asked)
            {
                var quantity = Math.Clamp(line.Quantity, 1, ShopOrder.MaxQuantity);
                var item = items.GetValueOrDefault(line.ItemId);
                var variant = item?.Offered().FirstOrDefault(v => v.ShopVariantId == line.VariantId);
                if (item == null || variant == null || item.Status != ShopItemStatuses.Active || (item.ShopCategoryId is { } category && hidden.Contains(category)))
                {
                    lines.Add((null, new ShopQuoteLine(line.ItemId, line.VariantId, item?.Name ?? "Something that has gone", null, [], 0, quantity, 0, null, GoneLine)));
                    continue;
                }

                var groups = ShopOptions.ReadAddOns(item.AddOnsJson);
                var chosen = (line.AddOns ?? []).Distinct(StringComparer.Ordinal).ToList();
                var extras = new List<ShopQuoteAddOn>();
                string? problem = item.Kind != ShopItemKinds.Good ? "This is booked for a time of its own, not ordered. Please take it out of your cart."
                    : variant.IsSoldOut ? "Sold out."
                    : line.Quantity is < 1 or > ShopOrder.MaxQuantity ? $"Choose between 1 and {ShopOrder.MaxQuantity}."
                    : null;
                foreach (var group in groups)
                {
                    var picked = group.Items.Where(a => chosen.Contains(a.Id)).ToList();
                    extras.AddRange(picked.Select(a => new ShopQuoteAddOn(a.Name, a.PriceCents)));
                    problem ??= picked.FirstOrDefault(a => a.SoldOut) is { } gone ? $"{gone.Name} has run out. Please choose again."
                        : picked.Count < group.Min ? $"Choose {(group.Min == 1 ? "one" : $"at least {group.Min}")} under \"{group.Name}\"."
                        : group.Max > 0 && picked.Count > group.Max ? $"Choose {group.Max} at most under \"{group.Name}\"."
                        : null;
                }
                // An extra that is no longer offered: the customer chose something that can't be made as they saw it
                if (problem == null && chosen.Count != extras.Count)
                {
                    problem = "The extras for this have changed. Please choose again.";
                }

                var note = StayProperties.CleanText(line.Note);
                if (item.NoteLabel == null)
                {
                    note = null;
                }
                problem ??= item.NoteLabel != null && item.NoteRequired && note == null ? $"Please fill in \"{item.NoteLabel}\"."
                    : (note?.Length ?? 0) > ShopOrder.MaxNoteLength ? $"\"{item.NoteLabel}\" must be {ShopOrder.MaxNoteLength} characters or fewer."
                    : null;

                var unit = variant.Price(item) + extras.Sum(e => e.PriceCents);
                var label = ShopOptions.Label(ShopOptions.Read(item.OptionsJson), variant.Key);
                var options = label.Length == 0 ? null : label;
                lines.Add((new ShopCartLine(item, variant, extras, unit, quantity, note, options),
                    new ShopQuoteLine(item.ShopItemId, variant.ShopVariantId, item.Name, options, extras, unit, quantity, unit * quantity, note, problem)));
            }
            return lines;
        }
    }

    /// <summary>
    /// What a cart comes to and how it can be had: the public site's checkout page asks this each time the
    /// cart, the way or the address changes. Changes nothing, so it can be asked as often as the page likes.
    /// </summary>
    public record GetShopQuoteQuery(IReadOnlyList<ShopCartLineInput>? Lines, string? Method, Guid? LocationId, string? PostalCode, string? Region, string? DiscountCode,
        int? TipPercent, long? TipCents, DateTimeOffset? WindowStart)
        : ShopCartInput(Lines, Method, LocationId, PostalCode, Region, DiscountCode, TipPercent, TipCents, WindowStart), IRequest<ShopQuoteModel>
    {
        /// <summary>The key of the site's test link, when the visitor's browser holds one. Set by the host from a header. Never log it.</summary>
        [JsonIgnore]
        public string? TestKey { get; init; }

        public override string ToString() => $"{nameof(GetShopQuoteQuery)} {{ Lines = {Lines?.Count ?? 0}, Method = {Method} }}";
    }

    public class GetShopQuoteQueryHandler(ShopCarts carts) : IRequestHandler<GetShopQuoteQuery, ShopQuoteModel>
    {
        public async Task<ShopQuoteModel> Handle(GetShopQuoteQuery request, CancellationToken cancellationToken) =>
            (await carts.ResolveAsync(request, request.TestKey, cancellationToken)).Quote;
    }
}
