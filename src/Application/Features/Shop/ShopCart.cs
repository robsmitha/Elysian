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
        int? TipPercent, long? TipCents, DateTimeOffset? WindowStart)
    {
        /// <summary>For a service that can be done in either place: one of <see cref="ShopServicePlaces"/>, the business's or the customer's</summary>
        public string? ServiceAt { get; init; }

        /// <summary>For a service: the day whose times are wanted, at the location. Left out, the first day with a time free.</summary>
        public DateOnly? Day { get; init; }
    }

    public sealed record ShopQuoteAddOn(string Name, long PriceCents);

    /// <param name="Options">What was chosen, in words: "Large, Red"</param>
    /// <param name="Problem">Why this line can't be ordered as it is, in words for the customer; null when it can</param>
    public sealed record ShopQuoteLine(Guid ItemId, Guid VariantId, string Name, string? Options, IReadOnlyList<ShopQuoteAddOn> AddOns, long UnitCents, int Quantity,
        long TotalCents, string? Note, string? Problem)
    {
        /// <summary>None are there: it is ready from this day</summary>
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public DateOnly? ReadyFrom { get; init; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public bool? Preorder { get; init; }

        /// <summary>What one cost before the sale it is in, extras included. Left out when it isn't on sale.</summary>
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public long? WasCents { get; init; }
    }

    public sealed record ShopQuoteWindow(DateTimeOffset Start, DateTimeOffset End, bool Full);

    public sealed record ShopQuoteLocation(Guid Id, string Name, string? Line1, string? City, string? Region, string? PostalCode, bool Pickup, bool Delivery, bool Paused)
    {
        /// <summary>Services can be booked here</summary>
        public bool Service { get; init; }
    }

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

        /// <summary>A service that can be done in either place, and the customer hasn't said which</summary>
        public const string Place = "place";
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
        int? ShippingDays, bool Test, string Currency)
    {
        /// <summary>For a service booked with a deposit: what is paid now. The rest of the total is paid to the business in person. Null when all of it is paid now.</summary>
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public long? DepositCents { get; init; }

        /// <summary>For a service: where it is done, one of <see cref="ShopServicePlaces"/> but never "either"</summary>
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? ServiceAt { get; init; }

        /// <summary>For a service the customer chooses the place of: what there is to choose between</summary>
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public IReadOnlyList<string>? ServicePlaces { get; init; }

        /// <summary>For a service: how long it takes</summary>
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public int? DurationMinutes { get; init; }

        /// <summary>For a service: the days with a time still free, at the location. <see cref="Windows"/> are the times of <see cref="Day"/> alone.</summary>
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public IReadOnlyList<DateOnly>? Days { get; init; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public DateOnly? Day { get; init; }

        /// <summary>For a service: how many hours before it the customer can still call it off themselves</summary>
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public int? CancelHours { get; init; }

        /// <summary>Something in the cart isn't there yet: the whole order is ready from this day, and no earlier time is offered. Left out when nothing is waited for.</summary>
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public DateOnly? ReadyFrom { get; init; }

        /// <summary>What took something off, by name: said when it is more than the one code the customer typed</summary>
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public IReadOnlyList<ShopOfferLine>? Offers { get; init; }
    }

    /// <summary>What booking a service takes: its length, where it is done, and how many the location serves at once</summary>
    public sealed record ShopServiceTake(int DurationMinutes, int Capacity, string At, long? DepositCents);

    /// <summary>One line of a cart, found in the catalogue and priced</summary>
    public sealed record ShopCartLine(ShopItem Item, ShopVariant Variant, IReadOnlyList<ShopQuoteAddOn> AddOns, long UnitCents, int Quantity, string? Note, string? Options)
    {
        /// <summary>Its count at the order's location is lowered when the order is made</summary>
        public bool Counted { get; init; }

        /// <summary>What one costs now without its extras, before any offer: the part of the price an offer can change</summary>
        public long BaseCents { get; init; }

        /// <summary>It is on sale by itself</summary>
        public bool OnSale { get; init; }

        /// <summary>It is sold beyond what the location has: what its customer is promised. Null for one that is there.</summary>
        public ShopPromise? Promise { get; init; }
    }

    /// <summary>
    /// A cart worked out in full: what the customer is shown (<see cref="Quote"/>) and, when nothing is wrong,
    /// everything an order is made from.
    /// </summary>
    public sealed record ShopCart
    {
        public required ShopQuoteModel Quote { get; init; }
        public IReadOnlyList<ShopCartLine> Lines { get; init; } = [];
        public BusinessLocation? Location { get; init; }
        public ShopWindowRules? Rules { get; init; }
        public ShopWindow? Window { get; init; }
        public ShopDiscount? Discount { get; init; }

        /// <summary>Everything that took something off, the code included: each one's use is held by the order</summary>
        public IReadOnlyList<ShopDiscount> Offers { get; init; } = [];

        /// <summary>The same as the order keeps them</summary>
        public IReadOnlyList<ShopOfferLine>? OfferLines { get; init; }
        public ShopSums? Sums { get; init; }

        /// <summary>What each of <see cref="Lines"/> has taken off it, in the same order. Together they are the discount.</summary>
        public IReadOnlyList<long> LineDiscounts { get; init; } = [];
        public decimal TaxRate { get; init; }
        public bool FeeTaxed { get; init; }
        public bool Test { get; init; }

        /// <summary>Set for a service, and for nothing else</summary>
        public ShopServiceTake? Service { get; init; }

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
    public class ShopCarts(ElysianContext context, ShopPayments payments, IOptions<ShopPlatformSettings> platform, TimeProvider timeProvider,
        Interfaces.ITenantModuleService? modules = null, IShopCalendar? calendar = null)
    {
        public const string BookingNotOpen = "Online booking isn't open right now. Please get in touch and we'll find you a time.";
        public const string ServiceAlone = "This is booked for a time of its own, not ordered with other things. Please take it out of your cart.";
        public const string OneAtATime = "One appointment is booked at a time. Please take this out, and book it after the first.";

        public const string NotOpen = "Online ordering isn't open right now. Please get in touch and we'll sort your order out together.";
        public const string EmptyCart = "Your cart is empty.";
        public const string GoneLine = "This isn't for sale any more. Please take it out of your cart.";
        public const string ChooseTime = "Choose a time.";
        public const string TimeGone = "That time has just been taken. Please choose another.";

        private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

        public static string QuoteJson(ShopQuoteModel quote) => JsonSerializer.Serialize(quote with { Windows = [], Locations = [] }, Json);

        /// <param name="testKey">The key of the site's test link, when the visitor's browser holds one</param>
        /// <param name="email">Who is ordering, once they say: an offer each customer has once isn't theirs a second time</param>
        public async Task<ShopCart> ResolveAsync(ShopCartInput input, string? testKey, CancellationToken cancellationToken, string? email = null)
        {
            var test = payments.Tests(testKey);
            var now = timeProvider.GetUtcNow();
            var setting = await context.ShopSettingAsync(cancellationToken);
            var locations = await context.BusinessLocations.AsNoTracking().Where(l => !l.IsHidden).OrderBy(l => l.SortOrder).ThenBy(l => l.Name).ToListAsync(cancellationToken);
            var rows = (await context.ShopLocations.AsNoTracking().ToListAsync(cancellationToken)).ToDictionary(l => l.BusinessLocationId);
            var zones = await context.ShopDeliveryZones.AsNoTracking().ToListAsync(cancellationToken);

            ShopLocation Row(BusinessLocation l) => rows.GetValueOrDefault(l.BusinessLocationId) ?? new ShopLocation();
            bool HasHours(BusinessLocation l) => BusinessHours.ReadWeek(l.HoursJson).Count > 0;
            // What a site sells online is its modules' to say: goods with one, services with the other. Switches left
            // on by a site that no longer has the module offer nothing.
            var sells = modules == null || await modules.IsEnabledAsync(Domain.Platforms.ModuleNames.Shop, cancellationToken);
            var serves = modules == null || await modules.IsEnabledAsync(Domain.Platforms.ModuleNames.Services, cancellationToken);
            bool Picks(BusinessLocation l) => sells && Row(l).PickupEnabled && HasHours(l);
            bool Delivers(BusinessLocation l) => sells && Row(l).DeliveryEnabled && HasHours(l) && zones.Any(z => z.BusinessLocationId == l.BusinessLocationId);
            bool Serves(BusinessLocation l) => serves && Row(l).ServicesEnabled && HasHours(l);

            var shipFrom = sells && setting.ShippingEnabled ? locations.FirstOrDefault(l => l.BusinessLocationId == setting.ShipFromLocationId) ?? (locations.Count == 1 ? locations[0] : null) : null;
            var methods = new List<string>();
            if (locations.Any(Picks)) { methods.Add(ShopMethods.Pickup); }
            if (locations.Any(Delivers)) { methods.Add(ShopMethods.Delivery); }
            if (shipFrom != null) { methods.Add(ShopMethods.Shipping); }
            if (locations.Any(Serves)) { methods.Add(ShopMethods.Service); }
            var shown = locations.Where(l => Picks(l) || Delivers(l) || Serves(l))
                .Select(l => new ShopQuoteLocation(l.BusinessLocationId, l.Name, l.AddressLine1, l.City, l.Region, l.PostalCode, Picks(l), Delivers(l), Row(l).IsPaused) { Service = Serves(l) })
                .ToList();

            var lines = await LinesAsync(input.Lines ?? [], cancellationToken);
            // A cart of nothing but a service is a booking, whatever the page said; goods go the one way there is, when there is one
            var booking = lines.Count > 0 && lines.All(l => l.Line?.Item.Kind == ShopItemKinds.Service);
            var ways = methods.Where(m => m != ShopMethods.Service).ToList();
            var method = booking ? methods.Contains(ShopMethods.Service) ? ShopMethods.Service : null
                : methods.Contains(input.Method ?? string.Empty) ? input.Method!
                : ways.Count == 1 ? ways[0] : null;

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
            if (booking && method == null)
            {
                return Stop(ShopQuoteProblems.Closed, BookingNotOpen);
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
            else if (method == ShopMethods.Service)
            {
                var places = locations.Where(Serves).ToList();
                location = places.FirstOrDefault(l => l.BusinessLocationId == input.LocationId) ?? (places.Count == 1 ? places[0] : null);
                if (location == null)
                {
                    return Stop(ShopQuoteProblems.Location, "Choose where you'd like to book.");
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
            var today = location.Today(timeProvider);
            var checkedLines = await HereAsync(lines, location.BusinessLocationId, location.Name, method, today, false, cancellationToken);
            var quoteLines = checkedLines.Select(l => l.Shown).ToList();
            // The order goes as a whole, so it waits for the last of its things
            var readyFrom = quoteLines.Max(l => l.ReadyFrom);

            // ---- What it comes to
            var code = ShopDiscounts.Clean(input.DiscountCode);
            var discount = code == null ? null : await context.ShopDiscounts.AsNoTracking().FirstOrDefaultAsync(d => d.Code == code, cancellationToken);
            var discountProblem = string.IsNullOrWhiteSpace(input.DiscountCode) ? null : ShopDiscounts.Problem(discount, quoteLines.Sum(l => l.TotalCents), today);
            if (discountProblem != null)
            {
                discount = null;
            }
            var running = await context.RunningOffersAsync(cancellationToken);
            if (email != null && (discount?.OncePerCustomer == true || running.Any(o => o.OncePerCustomer)))
            {
                var had = await context.ShopOfferUses.AsNoTracking().Where(u => u.Email == email).Select(u => u.ShopDiscountId).ToListAsync(cancellationToken);
                running = [.. running.Where(o => !(o.OncePerCustomer && had.Contains(o.ShopDiscountId)))];
                if (discount is { OncePerCustomer: true } && had.Contains(discount.ShopDiscountId))
                {
                    (discount, discountProblem) = (null, ShopDiscounts.AlreadyHad);
                }
            }

            long? freeOver = method switch { ShopMethods.Delivery => row.DeliveryFreeOverCents, ShopMethods.Shipping => setting.ShippingFreeOverCents, _ => null };
            var charge = method switch { ShopMethods.Delivery => zone!.FeeCents, ShopMethods.Shipping => setting.ShippingRateCents, _ => 0 };
            long Fee(long goods) => freeOver is { } free && goods >= free ? 0 : charge;
            var things = checkedLines.Where(l => l.Line != null).Select(l => new ShopOfferThing(l.Line!.Item.ShopItemId, l.Line.Item.ShopCategoryId, l.Line.BaseCents,
                l.Line.UnitCents - l.Line.BaseCents, l.Line.Quantity, l.Line.Item.Taxable, l.Line.OnSale)).ToList();
            var best = ShopOffers.Best(things, discount == null ? running : [discount, .. running], Fee);
            if (discount != null && best.Used.All(u => u.Offer != discount))
            {
                // It could be used, and it isn't: something else saves more, or it is for things that aren't here
                var alone = ShopOffers.Of(things, [discount], Fee);
                var names = string.Join(" and ", best.Used.Select(u => u.Offer.Title()));
                discountProblem = alone.Used.Count == 0 ? ShopDiscounts.TakesNothing
                    : $"{(names.Length == 0 ? "The sale prices in your cart save" : $"{names} {(best.Used.Count > 1 ? "save" : "saves")}")} you more than that code, and they can't be used together.";
                discount = null;
            }
            if (best.Prices)
            {
                // An offer that is simply their price now: the cart says what the page did
                var place = 0;
                checkedLines = [.. checkedLines.Select(l =>
                {
                    if (l.Line == null) { return l; }
                    var unit = best.UnitCents[place++];
                    return unit == l.Line.UnitCents ? l : (l.Line with { UnitCents = unit }, l.Shown with
                    {
                        UnitCents = unit, TotalCents = unit * l.Line.Quantity, WasCents = l.Shown.WasCents ?? l.Line.UnitCents,
                    });
                })];
                quoteLines = [.. checkedLines.Select(l => l.Shown)];
            }
            var subtotal = quoteLines.Sum(l => l.TotalCents);
            var fee = best.FeeCents;
            var held = ShopOffers.ToName(best.Used);
            var offers = held?.Select(o => o with { Id = null }).ToList();
            // Sales tax is the shop's own rate where it is: a delivery ZIP code may have its own, and an order
            // shipped out of the shop's state is charged none
            var taxRate = method switch
            {
                ShopMethods.Delivery => zone!.TaxRate ?? row.TaxRate,
                ShopMethods.Shipping => region != null && string.Equals(region, ShopStates.Code(location.Region), StringComparison.Ordinal) ? row.TaxRate : 0m,
                _ => row.TaxRate,
            };
            // The service being booked, when that is what this is. A deposit is part of the price, so no tip is asked with one.
            var booked = method == ShopMethods.Service && checkedLines[0].Line?.Item is { Kind: ShopItemKinds.Service } service ? service : null;
            var feeTaxed = setting.TaxDeliveryFee && fee > 0;
            List<ShopPricedLine> priced = [.. checkedLines.Where(l => l.Line != null).Select(l => new ShopPricedLine(l.Line!.UnitCents, l.Line.Quantity, l.Line.Item.Taxable))];
            priced = [.. priced.Select((l, i) => l with { OffCents = best.OffCents[i] })];
            ShopSums Sum(bool withTip) => ShopQuoteCalculator.Sum(priced,
                new ShopSumTerms(taxRate, fee, feeTaxed, null,
                    withTip && input.TipCents == null ? input.TipPercent : null, withTip ? input.TipCents : null, test ? 0 : PlatformFeeBps));

            // ---- A service: where it is done, how long it takes and what is paid for it now
            // A deposit is a deposit only when it is less than what the service comes to; otherwise the whole price is paid, as if none were set
            long? deposit = booked?.DepositCents is { } part && part > 0 && part < Sum(false).TotalCents ? part : null;
            var asks = Asks(setting, method) && deposit == null;
            var sums = Sum(asks);
            var duration = booked?.DurationMinutes ?? 60;
            IReadOnlyList<string>? choices = null;
            string? at = null;
            if (booked != null)
            {
                var place = booked.ServicePlace ?? ShopServicePlaces.Shop;
                choices = place == ShopServicePlaces.Either ? [ShopServicePlaces.Shop, ShopServicePlaces.Customer] : null;
                at = choices == null ? place : choices.Contains(input.ServiceAt ?? string.Empty) ? input.ServiceAt : null;
            }
            IReadOnlyList<DateOnly>? days = null;
            DateOnly? day = null;

            // What a service's quote says beside the sums, whether or not it can be booked as it stands
            ShopCart Dress(ShopCart cart) => booked == null ? readyFrom == null && offers == null ? cart : cart with { Quote = cart.Quote with { ReadyFrom = readyFrom, Offers = offers } } : cart with
            {
                Quote = cart.Quote with
                {
                    Offers = offers, DepositCents = deposit, ServiceAt = at, ServicePlaces = choices, DurationMinutes = duration, Days = days, Day = day,
                    CancelHours = Math.Clamp(setting.ServiceCancelHours, 0, ShopSetting.MaxServiceCancelHours),
                },
            };

            ShopCart StopHere(string problemCode, string message, IReadOnlyList<ShopQuoteWindow>? windows = null) =>
                Dress(Stop(problemCode, message, location, quoteLines, sums, zone?.MinimumCents > 0 ? zone.MinimumCents : null, freeOver, discount?.Code, discountProblem, windows));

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
            if (booked != null && at == null)
            {
                return StopHere(ShopQuoteProblems.Place, "Choose where you'd like it done.");
            }
            if (!ShopPayments.Payable(deposit ?? sums.TotalCents))
            {
                return StopHere(ShopQuoteProblems.Amount, (deposit ?? sums.TotalCents) < ShopPayments.MinCents
                    ? $"An order has to come to at least {ShopMoney.Format(ShopPayments.MinCents)} to be paid for by card."
                    : "That is more than can be paid for in one order. Please get in touch.");
            }

            // ---- When
            ShopWindowRules? rules = null;
            IReadOnlyList<ShopWindow> offered = [];
            ShopWindow? window = null;
            ShopServiceRules? serving = null;
            if (booked != null)
            {
                serving = ShopServiceRules.For(row);
                var zoneInfo = location.Zone();
                var since = now.AddMinutes(-ShopAppointments.MaxDurationMinutes);
                var marks = (await context.ShopAppointmentSlots.AsNoTracking()
                        .Where(s => s.BusinessLocationId == location.BusinessLocationId && s.Start >= since).Select(s => new { s.Start, s.Lane }).ToListAsync(cancellationToken))
                    .Select(s => (s.Start.ToUniversalTime(), s.Lane)).ToHashSet();
                // The business's own calendar takes times away when it is followed. One that can't be read takes none:
                // a booking is never refused because Google is slow.
                var busy = setting.ServicesFollowCalendar && calendar != null
                    ? await calendar.BusyAsync(now, now.AddDays(Math.Clamp(serving.DaysAhead, 0, ShopAppointments.MaxDaysAhead) + 16), zoneInfo, cancellationToken)
                    : [];
                var all = ShopAppointments.Offer(BusinessHours.ReadWeek(location.HoursJson), BusinessHours.ReadSpecial(location.SpecialDaysJson), zoneInfo, serving, duration,
                    now, marks, busy);
                DateOnly DayOf(ShopWindow w) => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(w.Start, zoneInfo).DateTime);
                days = [.. all.Where(w => !w.Full).Select(DayOf).Distinct()];
                if (days.Count == 0)
                {
                    return StopHere(ShopQuoteProblems.Window, $"{location.Name} has no times open for this just now. Please get in touch.");
                }

                // The page is sent one day's times: the day of the time chosen, the day asked for, or the first with one free
                window = ShopWindows.Find(all, input.WindowStart);
                day = window != null ? DayOf(window) : input.Day is { } asked && days.Contains(asked) ? asked : days[0];
                offered = [.. all.Where(w => DayOf(w) == day)];
                if (input.WindowStart != null && window is not { Full: false })
                {
                    return StopHere(ShopQuoteProblems.Window, TimeGone, [.. offered.Select(w => new ShopQuoteWindow(w.Start, w.End, w.Full))]);
                }
            }
            else if (ShopMethods.Timed.Contains(method))
            {
                rules = ShopWindowRules.For(row, method);
                var taken = await context.ShopSlots.AsNoTracking()
                    .Where(s => s.BusinessLocationId == location.BusinessLocationId && s.Method == method && s.Start >= now && s.Taken > 0)
                    .ToDictionaryAsync(s => s.Start, s => s.Taken, cancellationToken);
                offered = ShopWindows.Offer(BusinessHours.ReadWeek(location.HoursJson), BusinessHours.ReadSpecial(location.SpecialDaysJson), location.Zone(), rules, now,
                    taken, checkedLines.Max(l => l.Line?.Item.PrepMinutes ?? 0), readyFrom);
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

            return Dress(new ShopCart
            {
                Service = booked == null ? null : new ShopServiceTake(duration, Math.Clamp(serving!.Capacity, 1, ShopAppointments.MaxCapacity), at!, deposit),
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
                Offers = [.. best.Used.Select(u => u.Offer)],
                OfferLines = held,
                Sums = sums,
                LineDiscounts = best.OffCents,
                TaxRate = taxRate,
                FeeTaxed = feeTaxed,
                Test = test,
            });
        }

        /// <summary>The platform's share of an order's goods, in hundredths of a percent</summary>
        public int PlatformFeeBps => Domain.Platforms.SiteSandboxes.IsSandbox(context.TenantInfo as ElysianTenantInfo) ? 0 : platform.Value.Fee;

        /// <summary>Things the shop is putting in an order that exists: priced as they are today, and checked against what the order's location has</summary>
        public async Task<List<(ShopCartLine? Line, ShopQuoteLine Shown)>> ForOrderAsync(ShopOrder order, IReadOnlyList<ShopCartLineInput> asked, CancellationToken cancellationToken)
        {
            var zone = TimeZoneInfo.TryFindSystemTimeZoneById(order.TimeZone, out var found) ? found : TimeZoneInfo.Utc;
            var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(timeProvider.GetUtcNow(), zone).DateTime);
            var running = await context.RunningOffersAsync(cancellationToken);
            var lines = (await LinesAsync(asked, cancellationToken)).Select(l =>
            {
                // At the price its page says today
                if (l.Line == null) { return l; }
                var item = l.Line.Item;
                var unit = ShopOffers.Price(running, item.ShopItemId, item.ShopCategoryId, l.Line.BaseCents, l.Line.OnSale) + l.Line.UnitCents - l.Line.BaseCents;
                return unit == l.Line.UnitCents ? l : (l.Line with { UnitCents = unit }, l.Shown with { UnitCents = unit, TotalCents = unit * l.Line.Quantity, WasCents = l.Shown.WasCents ?? l.Line.UnitCents });
            }).ToList();
            return await HereAsync(lines, order.BusinessLocationId, order.LocationName, order.Method, today, true, cancellationToken);
        }

        /// <summary>What a location has of each thing, whether it can go this way, and what is promised of one that isn't there</summary>
        /// <param name="forShop">Said to someone at the shop rather than to a customer</param>
        private async Task<List<(ShopCartLine? Line, ShopQuoteLine Shown)>> HereAsync(List<(ShopCartLine? Line, ShopQuoteLine Shown)> lines, Guid locationId, string place, string method,
            DateOnly today, bool forShop, CancellationToken cancellationToken)
        {
            var variantIds = lines.Where(l => l.Line != null).Select(l => l.Line!.Variant.ShopVariantId).Distinct().ToList();
            var stock = (await context.ShopStock.AsNoTracking()
                    .Where(s => s.BusinessLocationId == locationId && variantIds.Contains(s.ShopVariantId)).ToListAsync(cancellationToken))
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
                var isService = line.Item.Kind == ShopItemKinds.Service;
                // More than are there: whether it can be sold all the same, and how many of it
                var want = wanted[line.Variant.ShopVariantId];
                var promise = counted && want > here!.Available ? line.Item.PastZero(today) : null;
                var most = !counted ? null : promise == null ? here!.Available : line.Item.RoomPastZero(here!.Available!.Value);
                var way = method switch
                {
                    ShopMethods.Pickup => !isService && line.Item.Pickup,
                    ShopMethods.Delivery => !isService && line.Item.Delivery,
                    ShopMethods.Shipping => !isService && line.Item.Shipping,
                    _ => isService,
                };
                var problem = !way && forShop ? isService ? "A service is booked, not added to an order."
                        : $"This can't be {method switch { ShopMethods.Pickup => "collected", ShopMethods.Delivery => "delivered", _ => "shipped" }}."
                    : !way ? isService ? ServiceAlone : method switch
                    {
                        ShopMethods.Pickup => "This can't be collected. Choose another way to get your order, or take it out of your cart.",
                        ShopMethods.Delivery => "This can't be delivered. Choose another way to get your order, or take it out of your cart.",
                        ShopMethods.Shipping => "This can't be shipped. Choose another way to get your order, or take it out of your cart.",
                        _ => "This is ordered, not booked for a time. Please take it out to book your appointment.",
                    }
                    // An appointment is one service, once: its time is its own
                    : method == ShopMethods.Service && (checkedLines.Count > 0 || line.Quantity != 1) ? OneAtATime
                    : here?.NotSold == true ? $"{place} doesn't sell this."
                    : here?.IsSoldOut == true || most <= 0 ? "Sold out."
                    : want > most ? $"Only {most} left."
                    : null;
                checkedLines.Add((line with { Counted = counted, Promise = promise },
                    shownLine with { Problem = problem, ReadyFrom = problem == null ? promise?.ReadyFrom : null, Preorder = problem == null && promise?.Preorder == true ? true : null }));
            }
            return checkedLines;
        }

        private static bool Asks(ShopSetting setting, string method) => method switch
        {
            ShopMethods.Pickup => setting.TipsOnPickup,
            ShopMethods.Delivery => setting.TipsOnDelivery,
            ShopMethods.Service => setting.TipsOnServices,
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
                string? problem = variant.IsSoldOut ? "Sold out."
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

                var unit = variant.PriceNow(item) + extras.Sum(e => e.PriceCents);
                var label = ShopOptions.Label(ShopOptions.Read(item.OptionsJson), variant.Key);
                var options = label.Length == 0 ? null : label;
                lines.Add((new ShopCartLine(item, variant, extras, unit, quantity, note, options) { BaseCents = variant.PriceNow(item), OnSale = variant.PriceBefore(item) != null },
                    new ShopQuoteLine(item.ShopItemId, variant.ShopVariantId, item.Name, options, extras, unit, quantity, unit * quantity, note, problem)
                    {
                        WasCents = variant.PriceBefore(item) is { } before ? before + extras.Sum(e => e.PriceCents) : null,
                    }));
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
