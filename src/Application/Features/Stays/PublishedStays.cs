using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Elysian.Application.Features.Blog;
using Elysian.Application.Features.Contracts;
using Elysian.Application.Features.SiteContent;
using Elysian.Domain.Constants;
using Elysian.Domain.Data;
using Elysian.Infrastructure.Context;
using Microsoft.EntityFrameworkCore;

namespace Elysian.Application.Features.Stays
{
    /// <summary>
    /// A listed property as its page draws it. Nothing private is in it: no street address and no arrival
    /// instructions, which a guest is given once a stay is confirmed.
    /// </summary>
    /// <param name="Type">The kind of place in words ("Cabin"), or null when unsaid</param>
    /// <param name="Amenities">Keys of <see cref="PublishedStays.Amenities"/>, in that list's order</param>
    /// <param name="CheckIn">On the property's own clock, as "15:00"</param>
    /// <param name="Photos">In the order its owner put them; the first is its cover. Each can be drawn with no layout shift.</param>
    /// <param name="FromCents">The least a night costs, for "from $180 a night"; left out while the property can't be booked online</param>
    /// <param name="MinNights">The shortest stay, with the price; left out with it</param>
    /// <param name="GalleryOnly">
    /// True for one that is only photos for the Gallery page: the edge gives it no card and no page, and it
    /// never has a price. Left out for every place to stay, so those are published exactly as they were.
    /// </param>
    /// <param name="Agreement">Which of <see cref="PublishedStays.Agreements"/> a guest here will be asked to sign; left out when none is</param>
    public sealed record PublishedStayProperty(string Slug, string Name, string? Summary, string? Description, string? Type,
        int Guests, int Bedrooms, int Beds, decimal Bathrooms, IReadOnlyList<string> Amenities, string? Rules,
        string? City, string? Region, string? Country, string CheckIn, string CheckOut, string TimeZone, IReadOnlyList<PublishedPhoto> Photos,
        long? FromCents = null, string? Currency = null, int? MinNights = null, bool? GalleryOnly = null, string? Agreement = null)
    {
        // Each of these is left out where its owner has said nothing, so a property from before there were any is published exactly as it was

        public string? Permit { get; init; }

        /// <summary>The rooms people sleep in, with their beds in words</summary>
        public IReadOnlyList<PublishedStayRoom>? Rooms { get; init; }

        /// <summary>Keys of the amenities its owner wants seen first</summary>
        public IReadOnlyList<string>? Featured { get; init; }

        /// <summary>The house rules in sentences; <see cref="PublishedStayProperty.Rules"/> has what the owner added in their own words</summary>
        public IReadOnlyList<string>? RuleLines { get; init; }
        public IReadOnlyList<StayNearby>? Nearby { get; init; }
        public PublishedStayMap? Map { get; init; }
        public IReadOnlyList<string>? CheckoutTasks { get; init; }

        /// <summary>What a guest can save, in sentences</summary>
        public IReadOnlyList<string>? Discounts { get; init; }

        /// <summary>"$20 a night for each guest after 4"</summary>
        public string? ExtraGuests { get; init; }

        /// <summary>"22:00": the latest a guest can check in</summary>
        public string? CheckInUntil { get; init; }

        /// <summary>No pets at all: the booking form doesn't ask</summary>
        public bool? NoPets { get; init; }
        public PublishedStayReviews? Reviews { get; init; }
    }

    /// <param name="Beds">"1 queen bed, 2 twin beds"</param>
    /// <param name="Photo">One of the property's photos, of this room</param>
    public sealed record PublishedStayRoom(string Name, string Beds, Guid? Photo = null);

    /// <summary>A still picture of the area, at the address any photo of the site's has</summary>
    public sealed record PublishedStayMap(string Id, IReadOnlyList<int> Widths, int Width, int Height);

    /// <param name="Average">Of the guests who booked here; left out when one of theirs isn't shown</param>
    /// <param name="Count">How many reviews the average is of</param>
    /// <param name="Chosen">Some were left off, and the page has to say so</param>
    public sealed record PublishedStayReviews(decimal? Average, int Count, bool? Chosen, IReadOnlyList<PublishedStayReview> Items);

    /// <param name="On">The month they stayed: "2026-12"</param>
    /// <param name="From">The site it was brought in from; left out for a guest who booked here</param>
    public sealed record PublishedStayReview(string Name, int? Stars, string Text, string On, string? From = null, string? Reply = null);

    /// <summary>Every listed property of a site, in its owner's order: what the edge draws their pages from</summary>
    /// <param name="Amenities">The name and heading of each amenity any of them has, once, in the order to list them</param>
    /// <param name="Agreements">The rental agreements a guest can read before they book, once each; left out when the site sends none</param>
    public sealed record PublishedStays(IReadOnlyList<PublishedStayProperty> Properties, IReadOnlyList<StayAmenity> Amenities,
        IReadOnlyList<PublishedStayAgreement>? Agreements = null)
    {
        public static readonly PublishedStays None = new([], []);
    }

    public static class PublishedStayProperties
    {
        /// <summary>The key the published content says "there are properties" under: how many, and a mark that changes when any of them does</summary>
        public const string ContentKey = "stays";

        private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

        public static string Clock(TimeOnly time) => time.ToString("HH:mm", CultureInfo.InvariantCulture);

        /// <summary>
        /// Every listed property as the edge draws it. A photo that has been deleted or isn't ready is left
        /// out, so a page never shows a broken image. A site with no properties costs one small read.
        /// </summary>
        public static Task<PublishedStays> PublishedStaysAsync(this ElysianContext context, CancellationToken cancellationToken) =>
            context.PublishedStaysAsync(TimeProvider.System, cancellationToken);

        /// <param name="timeProvider">Says what today is, which a seasonal rate that has ended depends on</param>
        public static async Task<PublishedStays> PublishedStaysAsync(this ElysianContext context, TimeProvider timeProvider, CancellationToken cancellationToken)
        {
            var properties = await context.StayProperties.AsNoTracking()
                .Where(p => p.Status == StayPropertyStatuses.Listed)
                .OrderBy(p => p.SortOrder).ThenBy(p => p.Name).ThenBy(p => p.StayPropertyId)
                .Take(StayProperty.MaxPerSite)
                .ToListAsync(cancellationToken);
            if (properties.Count == 0)
            {
                return PublishedStays.None;
            }

            var ids = properties.Select(p => p.StayPropertyId).ToList();
            var links = await context.StayPropertyPhotos.AsNoTracking()
                .Where(l => ids.Contains(l.StayPropertyId))
                .OrderBy(l => l.SortOrder)
                .Select(l => new { l.StayPropertyId, l.PhotoId, l.RoomKey })
                .ToListAsync(cancellationToken);
            var reviews = (await context.StayReviews.AsNoTracking().Where(r => ids.Contains(r.StayPropertyId)).ToListAsync(cancellationToken)).ToLookup(r => r.StayPropertyId);
            var photoIds = links.Select(l => l.PhotoId).Distinct().ToList();
            // Only this site's photos: the tenant filter leaves out everyone else's
            var photos = (await context.Photos.AsNoTracking().Where(p => photoIds.Contains(p.PhotoId) && p.Status == PhotoStatus.Ready).ToListAsync(cancellationToken))
                .Where(p => p.Version > 0 && p.Width > 0 && p.Height > 0 && p.VariantWidths.Count > 0)
                .ToDictionary(p => p.PhotoId, p => new PublishedPhoto(p.PhotoId, p.Version, [.. p.VariantWidths.Order()], p.Width!.Value, p.Height!.Value, p.AltText));
            var byProperty = links.ToLookup(l => l.StayPropertyId, l => l.PhotoId);
            var seasons = (await context.StayRates.AsNoTracking().Where(r => ids.Contains(r.StayPropertyId)).ToListAsync(cancellationToken))
                .ToLookup(r => r.StayPropertyId, r => r.ToSeason());

            var nightPrices = (await context.StayNightPrices.AsNoTracking().Where(n => ids.Contains(n.StayPropertyId)).ToListAsync(cancellationToken))
                .ToLookup(n => n.StayPropertyId);
            StayPricing PricingOf(StayProperty p) => p.Pricing() with { NightPrices = nightPrices[p.StayPropertyId].ToDictionary(n => n.Night, n => n.Cents) };

            var agreements = await context.PublishedAgreementsAsync(cancellationToken);
            // A property's own in place of the general one, as it is sent
            string? AgreementFor(StayProperty property) => property.GalleryOnly || agreements.Count == 0 ? null
                : agreements.Where(a => a.PropertyId == property.StayPropertyId || a.PropertyId == null).OrderBy(a => a.PropertyId == null).Select(a => a.Words.Key).FirstOrDefault();

            var published = properties.Select(p => new PublishedStayProperty(p.Slug, p.Name, p.Summary, p.Description, StayPropertyTypes.Find(p.PropertyType)?.Name,
                p.MaxGuests, p.Bedrooms, p.Beds, p.Bathrooms, [.. StayAmenities.InOrder(p.Amenities).Select(a => a.Key)], p.HouseRules,
                p.City, p.Region, p.Country, Clock(p.CheckInTime), Clock(p.CheckOutTime), p.TimeZone,
                [.. byProperty[p.StayPropertyId].Where(photos.ContainsKey).Select(id => photos[id]).Take(StayProperty.MaxPhotos)],
                !p.GalleryOnly && StayQuoteCalculator.FromCents(PricingOf(p), [.. seasons[p.StayPropertyId]], p.Today(timeProvider)) is { } from ? from : null,
                !p.GalleryOnly && p.Pricing().Bookable ? StayQuoteCalculator.Currency : null,
                !p.GalleryOnly && p.Pricing().Bookable ? p.MinNights : null,
                p.GalleryOnly ? true : null, AgreementFor(p))).ToList();
            published = [.. published.Zip(properties, (page, p) => p.GalleryOnly ? page : page with
            {
                Permit = p.PermitNumber,
                Rooms = RoomsOf(p, links.Where(l => l.StayPropertyId == p.StayPropertyId && l.RoomKey != null && photos.ContainsKey(l.PhotoId)).DistinctBy(l => l.RoomKey).ToDictionary(l => l.RoomKey!, l => l.PhotoId)),
                Featured = OrNull(p.Featured()),
                RuleLines = OrNull(p.RuleLines()),
                Nearby = OrNull(p.Nearby()),
                Map = !p.MapOff && p.MapKey is { } map ? new PublishedStayMap(map, StayMaps.Widths, StayMaps.Width, StayMaps.Height) : null,
                CheckoutTasks = OrNull(p.CheckoutTasks()),
                Discounts = p.Pricing().Bookable ? OrNull(p.DiscountLines()) : null,
                ExtraGuests = p.Pricing().Bookable && p is { ExtraGuestAfter: { } after, ExtraGuestCents: > 0 } && after < p.MaxGuests
                    ? $"{StayDetails.Money(p.ExtraGuestCents)} a night for each guest after {after}" : null,
                CheckInUntil = p.CheckInUntil is { } latest ? Clock(latest) : null,
                NoPets = p.Rules().Pets == StayRules.No ? true : null,
                Reviews = ReviewsOf([.. reviews[p.StayPropertyId]]),
            })];

            var used = agreements.Select(a => a.Words).Where(a => published.Any(p => p.Agreement == a.Key)).ToList();
            return new PublishedStays(published, StayAmenities.InOrder(published.SelectMany(p => p.Amenities)), used.Count == 0 ? null : used);
        }

        private static IReadOnlyList<T>? OrNull<T>(IReadOnlyList<T> items) => items.Count == 0 ? null : items;

        private static IReadOnlyList<PublishedStayRoom>? RoomsOf(StayProperty property, Dictionary<string, Guid> photoOf) => property.Rooms() is not { Rooms.Count: > 0 } rooms ? null
            : OrNull(rooms.Rooms.Where(r => r.Beds.Count > 0).Select(r => new PublishedStayRoom(r.Name, string.Join(", ", r.Beds.Select(StayRoomKinds.Words)), photoOf.TryGetValue(r.Key, out var photo) ? photo : null)).ToList());

        private static PublishedStayReviews? ReviewsOf(IReadOnlyList<StayReview> all)
        {
            var shown = all.Where(r => r.Status == StayReviewStatuses.Shown).OrderByDescending(r => r.StayedOn).ThenByDescending(r => r.CreatedAt).ThenBy(r => r.StayReviewId).ToList();
            return shown.Count == 0 ? null : new PublishedStayReviews(StayReviews.Average(all), shown.Count(r => r.Source == StayReviewSources.Guest),
                all.Any(r => r.Source == StayReviewSources.Guest && r.Status == StayReviewStatuses.Off) ? true : null,
                [.. shown.Take(StayReviews.MostPublished).Select(r => new PublishedStayReview(r.Name, r.Stars, r.Text, r.StayedOn.ToString("yyyy-MM", CultureInfo.InvariantCulture),
                    r.Source == StayReviewSources.Guest ? null : r.Source, r.Reply))]);
        }

        public static string ToJson(this PublishedStays stays) => JsonSerializer.Serialize(stays, Json);

        /// <summary>
        /// Published content that says whether the site has properties: how many, and a mark made from all of
        /// them, so changing one makes a new version and the edge draws its pages again. With none the key is
        /// left out, so a site with no properties publishes exactly what it would have before there were any.
        /// </summary>
        public static string WithStays(string contentJson, PublishedStays stays)
        {
            if (stays.Properties.Count == 0 && !contentJson.Contains($"\"{ContentKey}\"", StringComparison.Ordinal))
            {
                return contentJson;
            }
            var root = JsonNode.Parse(contentJson)!.AsObject();
            root.Remove(ContentKey);
            if (stays.Properties.Count > 0)
            {
                var mark = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(stays.ToJson())))[..16].ToLowerInvariant();
                root[ContentKey] = new JsonObject { ["properties"] = stays.Properties.Count, ["rev"] = mark };
            }
            return root.ToJsonString(SiteTemplate.JsonOptions);
        }
    }
}
