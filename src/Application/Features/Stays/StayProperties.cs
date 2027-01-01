using System.Globalization;
using System.Text.RegularExpressions;
using Elysian.Application.Exceptions;
using Elysian.Application.Features.Booking;
using Elysian.Application.Features.Photos.Models;
using Elysian.Application.Features.Sites;
using Elysian.Application.Features.Stories;
using Elysian.Application.Features.Testimonials;
using Elysian.Application.Interfaces;
using Elysian.Domain.Constants;
using Elysian.Domain.Data;
using Elysian.Infrastructure.Context;
using Microsoft.EntityFrameworkCore;

namespace Elysian.Application.Features.Stays
{
    /// <summary>One of a property's photos, for the admin app: enough to show it small and say whether it is ready</summary>
    /// <param name="SrcBase">Its renditions are at <c>{SrcBase}/{width}.webp</c>; null until it has been processed</param>
    public sealed record StayPhotoModel(Guid Id, string? AltText, int? Width, int? Height, string? SrcBase, IReadOnlyList<int> Widths,
        string Status, string? Placeholder);

    /// <param name="Cover">Its first photo, or null when it has none</param>
    /// <param name="GalleryOnly">It is photos for the Gallery page, not a place to stay</param>
    /// <param name="NightsBooked">How many of the next 30 nights somebody is staying</param>
    /// <param name="Missing">What it still needs, as the keys of the pages to do it on</param>
    public sealed record StayPropertySummaryModel(Guid Id, string Slug, string Name, string Status, string? City, string? Region,
        int MaxGuests, int Bedrooms, decimal Bathrooms, StayPhotoModel? Cover, int Photos, DateTimeOffset ModifiedAt, bool GalleryOnly = false,
        StayNextModel? Next = null, int NightsBooked = 0, IReadOnlyList<string>? Missing = null, long? NightlyCents = null);

    /// <param name="Items">Every property, in the order the site lists them</param>
    /// <param name="Most">The most properties a site can have</param>
    /// <param name="OnSite">False when a change is saved and the live site doesn't show it yet</param>
    /// <param name="Address">The site's address, for a link to a property's page, or null for a site with none</param>
    /// <param name="Assistant">A listing can be pasted in and read</param>
    /// <param name="Types">The kinds of place a new one can be</param>
    public sealed record StayPropertiesModel(IReadOnlyList<StayPropertySummaryModel> Items, int Most, bool OnSite, string? Address, bool Assistant = false,
        IReadOnlyList<StayPropertyType>? Types = null);

    /// <summary>What a property's editing screen offers to choose from</summary>
    public sealed record StayOptionsModel(IReadOnlyList<StayAmenity> Amenities, IReadOnlyList<StayPropertyType> Types,
        IReadOnlyList<BookingTimeZoneOption> TimeZones, int MaxPhotos, int MaxGuests, string PhotoCategory);

    public sealed record StayAddressModel(string? Line1, string? Line2, string? City, string? Region, string? PostalCode, string? Country);

    /// <param name="SlugLocked">It has been on the site, so its address no longer changes</param>
    /// <param name="CheckInTime">On the property's own clock, as "15:00"</param>
    /// <param name="OnSite">False when a change is saved and the live site doesn't show it yet</param>
    /// <param name="SiteAddress">The site's address, for a link to the property's page, or null for a site with none</param>
    /// <param name="GalleryOnly">It is photos for the Gallery page, not a place to stay: it has no page of its own</param>
    public sealed record StayPropertyModel(Guid Id, string Slug, bool SlugLocked, string Name, string? Summary, string? Description, string? PropertyType,
        int MaxGuests, int Bedrooms, int Beds, decimal Bathrooms, IReadOnlyList<string> Amenities, string? HouseRules, StayAddressModel Address,
        string TimeZone, string CheckInTime, string CheckOutTime, string? CheckInInstructions, string Status, IReadOnlyList<StayPhotoModel> Photos,
        DateTimeOffset ModifiedAt, bool OnSite, string? SiteAddress, StayOptionsModel Options, bool GalleryOnly = false);

    public static partial class StayProperties
    {
        public const string NotFound = "That property isn't here any more.";
        public const string TooMany = "Your site has 50 properties, which is the most it can hold. Delete one before adding another.";
        public const string SlugTaken = "Another property already has that address. Choose a different one.";
        public const string SlugFixed = "This property has been on your site, so its address can't change: a guest may have saved the link.";
        public const string NeedsPhoto = "Add at least one photo before putting this property on your site.";
        public const string PhotoNotReady = "Its photos are still being prepared. Try again in a moment.";
        public const string NoSuchPhoto = "One of those photos isn't in your library any more. Choose another or remove it.";
        public const string HasStays = "This property has stays that haven't ended. Cancel them first, or hide the property instead.";
        public const string LastPhoto = "A property on your site needs at least one photo. Hide it first, or add another photo.";

        /// <summary>The collection a property's photos are filed under in the site's library. Every stays template has it.</summary>
        public const string PhotoCategory = "properties";

        public static readonly TimeOnly DefaultCheckIn = new(15, 0);
        public static readonly TimeOnly DefaultCheckOut = new(11, 0);

        public static readonly StayOptionsModel Options = new(StayAmenities.All, StayPropertyTypes.All, BookingTimeZones.All,
            StayProperty.MaxPhotos, StayProperty.MaxGuestsLimit, PhotoCategory);

        [GeneratedRegex("^[a-z0-9]+(?:-[a-z0-9]+)*$")]
        private static partial Regex SlugPattern();

        public static bool IsSlug(string? slug) => !string.IsNullOrEmpty(slug) && slug.Length <= StayProperty.MaxSlugLength && SlugPattern().IsMatch(slug);

        public static string SlugFrom(string name)
        {
            var slug = StorySlugs.FromTitle(name);
            return slug == "story" ? "property" : slug;
        }

        /// <summary><paramref name="slug"/>, or it with "-2", "-3"... when another property already has it</summary>
        public static async Task<string> UniqueStaySlugAsync(this ElysianContext context, string slug, CancellationToken cancellationToken)
        {
            var taken = await context.StayProperties.Where(p => p.Slug == slug || p.Slug.StartsWith(slug + "-")).Select(p => p.Slug).ToListAsync(cancellationToken);
            if (!taken.Contains(slug))
            {
                return slug;
            }
            for (var n = 2; ; n++)
            {
                var candidate = $"{slug}-{n}";
                if (!taken.Contains(candidate))
                {
                    return candidate;
                }
            }
        }

        /// <summary>"15:00" as a time, or null when it isn't one</summary>
        public static TimeOnly? Clock(string? value) =>
            TimeOnly.TryParseExact(value?.Trim(), "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var time) ? time : null;

        /// <summary>
        /// Words an owner typed over several lines, as they are kept: line ends made the same, nothing a page
        /// can't show, no line of only spaces, at most one empty line between two. Null when nothing is left.
        /// </summary>
        public static string? CleanText(string? value)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                return null;
            }
            var lines = value.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n')
                .Select(line => new string([.. line.Where(c => !char.IsControl(c) || c == '\t')]).Replace('\t', ' ').TrimEnd());
            var kept = new List<string>();
            foreach (var line in lines)
            {
                if (line.Length == 0 && (kept.Count == 0 || kept[^1].Length == 0))
                {
                    continue;
                }
                kept.Add(line);
            }
            var text = string.Join('\n', kept).Trim();
            return text.Length == 0 ? null : text;
        }

        public static async Task<StayProperty> StayPropertyAsync(this ElysianContext context, Guid id, CancellationToken cancellationToken) =>
            await context.StayProperties.FirstOrDefaultAsync(p => p.StayPropertyId == id, cancellationToken) ?? throw new NotFoundException(NotFound);

        /// <summary>Gives a property a new address, unless it has been on the site or another has it. Nothing is changed when it is the same or left out.</summary>
        public static async Task SetSlugAsync(this ElysianContext context, StayProperty property, string? wanted, CancellationToken cancellationToken)
        {
            var slug = wanted ?? property.Slug;
            if (slug == property.Slug)
            {
                return;
            }
            if (property.ListedAt != null)
            {
                throw new ConflictException(SlugFixed);
            }
            if (await context.StayProperties.AnyAsync(p => p.StayPropertyId != property.StayPropertyId && p.Slug == slug, cancellationToken))
            {
                throw new ConflictException(SlugTaken);
            }
            property.Slug = slug;
        }

        /// <summary>What a property still needs before guests get the most from it, as the keys of the pages to do it on</summary>
        public static IReadOnlyList<string> Missing(this StayProperty property, bool hasPhoto)
        {
            var missing = new List<string>();
            void Need(bool isMissing, string page)
            {
                if (isMissing)
                {
                    missing.Add(page);
                }
            }
            Need(property.Description == null, "overview");
            Need(!hasPhoto, "photos");
            if (!property.GalleryOnly)
            {
                Need(property.RoomsJson == null, "rooms");
                Need(property.Amenities.Count == 0, "amenities");
                Need(property.AddressLine1 == null || property.City == null, "location");
                Need(property.RulesJson == null && property.HouseRules == null, "rules");
                Need(property.NightlyRateCents == null, "prices");
                Need(property.CheckInInstructions == null && property.DoorCode == null && property.EntryMethod == null, "arrival");
            }
            return missing;
        }

        /// <summary>A property's photos that are still in the library, in its own order</summary>
        public static async Task<ILookup<Guid, StayPhotoModel>> StayPhotosAsync(this ElysianContext context, IPhotoStorage photoStorage, string tenantIdentifier,
            IReadOnlyCollection<Guid> propertyIds, CancellationToken cancellationToken)
        {
            var links = await context.StayPropertyPhotos.AsNoTracking()
                .Where(l => propertyIds.Contains(l.StayPropertyId))
                .OrderBy(l => l.SortOrder)
                .Select(l => new { l.StayPropertyId, l.PhotoId })
                .ToListAsync(cancellationToken);
            var photoIds = links.Select(l => l.PhotoId).Distinct().ToList();
            // Only this site's photos: the tenant filter leaves out everyone else's
            var photos = (await context.Photos.AsNoTracking().Where(p => photoIds.Contains(p.PhotoId)).ToListAsync(cancellationToken))
                .ToDictionary(p => p.PhotoId, p => new StayPhotoModel(p.PhotoId, p.AltText, p.Width, p.Height, p.SrcBase(photoStorage, tenantIdentifier),
                    [.. p.VariantWidths.Order()], p.Status.ToString(), p.Placeholder));
            return links.Where(l => photos.ContainsKey(l.PhotoId)).ToLookup(l => l.StayPropertyId, l => photos[l.PhotoId]);
        }

        public static StayPropertyModel ToModel(this StayProperty property, IEnumerable<StayPhotoModel> photos, bool onSite, string? siteAddress) =>
            new(property.StayPropertyId, property.Slug, property.ListedAt != null, property.Name, property.Summary, property.Description, property.PropertyType,
                property.MaxGuests, property.Bedrooms, property.Beds, property.Bathrooms, [.. StayAmenities.InOrder(property.Amenities).Select(a => a.Key)],
                property.HouseRules,
                new StayAddressModel(property.AddressLine1, property.AddressLine2, property.City, property.Region, property.PostalCode, property.Country),
                property.TimeZone, PublishedStayProperties.Clock(property.CheckInTime), PublishedStayProperties.Clock(property.CheckOutTime),
                property.CheckInInstructions, property.Status, [.. photos], property.ModifiedAt, onSite, siteAddress, Options, property.GalleryOnly);

        /// <summary>Whether a property has a photo a page could draw right now</summary>
        public static async Task<bool> HasReadyPhotoAsync(this ElysianContext context, Guid propertyId, CancellationToken cancellationToken)
        {
            var photoIds = await context.StayPropertyPhotos.Where(l => l.StayPropertyId == propertyId).Select(l => l.PhotoId).ToListAsync(cancellationToken);
            return photoIds.Count > 0 && await context.Photos.AnyAsync(p => photoIds.Contains(p.PhotoId) && p.Status == PhotoStatus.Ready && p.Version > 0, cancellationToken);
        }
    }
}
