using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Elysian.Application.Exceptions;
using Elysian.Application.Features.Booking;
using Elysian.Application.Features.SiteContent;
using Elysian.Application.Features.Stories;
using Elysian.Application.Features.Testimonials;
using Elysian.Domain.Data;
using Elysian.Infrastructure.Context;
using Microsoft.EntityFrameworkCore;

namespace Elysian.Application.Features.Business
{
    public sealed record BusinessAddressModel(string? Line1, string? Line2, string? City, string? Region, string? PostalCode, string? Country);

    /// <summary>One of a site's places as a list shows it</summary>
    /// <param name="OpenNow">Whether it is open this minute, on its own clock</param>
    public sealed record BusinessLocationSummaryModel(Guid Id, string Slug, string Name, string? City, string? Region, string? Phone, bool Hidden,
        bool HasHours, bool HasAddress, bool OpenNow, DateTimeOffset ModifiedAt);

    /// <param name="Items">Every place, in the order the site lists them</param>
    /// <param name="Most">The most places a site can have</param>
    /// <param name="OnSite">False when a change is saved and the live site doesn't show it yet</param>
    /// <param name="Address">The site's address, for a link to its pages, or null for a site with none</param>
    public sealed record BusinessLocationsModel(IReadOnlyList<BusinessLocationSummaryModel> Items, int Most, bool OnSite, string? Address);

    /// <summary>What a place's editing screen offers to choose from, and the limits it works within</summary>
    public sealed record BusinessOptionsModel(IReadOnlyList<BookingTimeZoneOption> TimeZones, int MaxWindowsPerDay, int MaxSpecialDays);

    /// <param name="Hours">An ordinary week, by day then opening time. A day with none is closed.</param>
    /// <param name="SpecialDays">Dates that differ from the ordinary week, in date order, past ones included until they are removed</param>
    /// <param name="OnSite">False when a change is saved and the live site doesn't show it yet</param>
    /// <param name="SiteAddress">The site's address, for a link to its pages, or null for a site with none</param>
    /// <param name="Only">It is the site's only place, so it can't be deleted or hidden</param>
    public sealed record BusinessLocationModel(Guid Id, string Slug, string Name, BusinessAddressModel Address, string? Phone, string? Email, string TimeZone,
        IReadOnlyList<HoursWindow> Hours, IReadOnlyList<SpecialDay> SpecialDays, string? ServiceArea, string? Note, bool Hidden, bool Only,
        DateTimeOffset ModifiedAt, bool OnSite, string? SiteAddress, BusinessOptionsModel Options);

    public static partial class BusinessLocations
    {
        public const string NotFound = "That location isn't here any more.";
        public const string TooMany = "Your site has 10 locations, which is the most it can hold. Delete one before adding another.";
        public const string SlugTaken = "Another location already has that address. Choose a different one.";
        public const string LastOne = "A site keeps at least one location. Change this one's details instead.";
        public const string LastShown = "A site shows at least one location. Show another one first.";

        public static readonly BusinessOptionsModel Options = new(BookingTimeZones.All, BusinessLocation.MaxWindowsPerDay, BusinessLocation.MaxSpecialDays);

        [GeneratedRegex("^[a-z0-9]+(?:-[a-z0-9]+)*$")]
        private static partial Regex SlugPattern();

        /// <summary>Digits and what people put between them, and an extension. Nothing a page would have to escape.</summary>
        [GeneratedRegex(@"^[0-9+()./\- ]{7,32}(?: ?(?:x|ext\.?) ?[0-9]{1,6})?$", RegexOptions.IgnoreCase)]
        private static partial Regex PhonePattern();

        public static bool IsSlug(string? slug) => !string.IsNullOrEmpty(slug) && slug.Length <= BusinessLocation.MaxSlugLength && SlugPattern().IsMatch(slug);

        /// <summary>Whether what was typed reads as a phone number: at least seven digits, and nothing a number doesn't have</summary>
        public static bool IsPhone(string? phone) =>
            phone != null && PhonePattern().IsMatch(phone.Trim()) && phone.Count(char.IsAsciiDigit) >= 7;

        public static string SlugFrom(string name)
        {
            var slug = StorySlugs.FromTitle(name);
            return slug == "story" ? "location" : slug;
        }

        /// <summary><paramref name="slug"/>, or it with "-2", "-3"... when another place already has it</summary>
        public static async Task<string> UniqueLocationSlugAsync(this ElysianContext context, string slug, CancellationToken cancellationToken)
        {
            var taken = await context.BusinessLocations.Where(l => l.Slug == slug || l.Slug.StartsWith(slug + "-")).Select(l => l.Slug).ToListAsync(cancellationToken);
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

        /// <summary>One of this site's places. Another site's is not found: the tenant filter leaves it out.</summary>
        public static async Task<BusinessLocation> BusinessLocationAsync(this ElysianContext context, Guid id, CancellationToken cancellationToken) =>
            await context.BusinessLocations.FirstOrDefaultAsync(l => l.BusinessLocationId == id, cancellationToken) ?? throw new NotFoundException(NotFound);

        /// <summary>The time on a place's own clock</summary>
        public static DateTime LocalNow(this BusinessLocation location, TimeProvider timeProvider) =>
            TimeZoneInfo.ConvertTime(timeProvider.GetUtcNow(), location.Zone()).DateTime;

        public static TimeZoneInfo Zone(this BusinessLocation location) =>
            TimeZoneInfo.TryFindSystemTimeZoneById(location.TimeZone, out var found) ? found : TimeZoneInfo.Utc;

        public static DateOnly Today(this BusinessLocation location, TimeProvider timeProvider) => DateOnly.FromDateTime(location.LocalNow(timeProvider));

        public static bool HasAddress(this BusinessLocation location) =>
            !string.IsNullOrEmpty(location.AddressLine1) && !string.IsNullOrEmpty(location.City);

        public static BusinessLocationSummaryModel ToSummary(this BusinessLocation location, TimeProvider timeProvider)
        {
            var week = BusinessHours.ReadWeek(location.HoursJson);
            return new(location.BusinessLocationId, location.Slug, location.Name, location.City, location.Region, location.Phone, location.IsHidden,
                week.Count > 0, location.HasAddress(), BusinessHours.IsOpen(week, BusinessHours.ReadSpecial(location.SpecialDaysJson), location.LocalNow(timeProvider)),
                location.ModifiedAt);
        }

        public static BusinessLocationModel ToModel(this BusinessLocation location, bool only, bool onSite, string? siteAddress) =>
            new(location.BusinessLocationId, location.Slug, location.Name,
                new BusinessAddressModel(location.AddressLine1, location.AddressLine2, location.City, location.Region, location.PostalCode, location.Country),
                location.Phone, location.Email, location.TimeZone, BusinessHours.ReadWeek(location.HoursJson), BusinessHours.ReadSpecial(location.SpecialDaysJson),
                location.ServiceArea, location.Note, location.IsHidden, only, location.ModifiedAt, onSite, siteAddress, Options);
    }

    /// <summary>
    /// A shown place as the site's pages draw it. Everything here is meant for visitors: a business's address,
    /// phone number and hours are what its site is for.
    /// </summary>
    /// <param name="Id">What an order or a booking names the place by</param>
    /// <param name="Hours">An ordinary week, by day then opening time; a day with none is closed</param>
    /// <param name="SpecialDays">Dates that differ from the ordinary week, in date order</param>
    public sealed record PublishedLocation(Guid Id, string Slug, string Name, string? Line1, string? Line2, string? City, string? Region, string? PostalCode,
        string? Country, string? Phone, string? Email, string TimeZone, IReadOnlyList<HoursWindow> Hours, IReadOnlyList<SpecialDay> SpecialDays,
        string? ServiceArea, string? Note);

    /// <summary>Every shown place of a site, in its owner's order: what the edge draws its hours and addresses from</summary>
    public sealed record PublishedBusiness(IReadOnlyList<PublishedLocation> Locations)
    {
        public static readonly PublishedBusiness None = new([]);
    }

    public static class PublishedBusinesses
    {
        /// <summary>The key the published content says "there are locations" under: how many, and a mark that changes when any of them does</summary>
        public const string ContentKey = "business";

        private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

        /// <summary>
        /// Every shown place as the edge draws it, dates with their own hours included as they are kept: a
        /// date that has passed is dropped when its owner next saves the hours, and a page leaves it out by
        /// itself before then. Nothing here depends on what day it is, so the same places always make the
        /// same document. A site with no places costs one small read.
        /// </summary>
        public static async Task<PublishedBusiness> PublishedBusinessAsync(this ElysianContext context, CancellationToken cancellationToken)
        {
            var locations = await context.BusinessLocations.AsNoTracking()
                .Where(l => !l.IsHidden)
                .OrderBy(l => l.SortOrder).ThenBy(l => l.Name).ThenBy(l => l.BusinessLocationId)
                .Take(BusinessLocation.MaxPerSite)
                .ToListAsync(cancellationToken);
            if (locations.Count == 0)
            {
                return PublishedBusiness.None;
            }
            return new PublishedBusiness([.. locations.Select(l => new PublishedLocation(l.BusinessLocationId, l.Slug, l.Name, l.AddressLine1, l.AddressLine2,
                l.City, l.Region, l.PostalCode, l.Country, l.Phone, l.Email, l.TimeZone, BusinessHours.ReadWeek(l.HoursJson),
                BusinessHours.ReadSpecial(l.SpecialDaysJson), l.ServiceArea, l.Note))]);
        }

        public static string ToJson(this PublishedBusiness business) => JsonSerializer.Serialize(business, Json);

        /// <summary>
        /// Published content that says whether the site has places: how many, and a mark made from all of them,
        /// so changing one makes a new version and the edge draws its pages again. With none the key is left
        /// out, so a site with no places (every photographer's, every stays site) publishes exactly what it
        /// would have before there were any.
        /// </summary>
        public static string WithBusiness(string contentJson, PublishedBusiness business)
        {
            if (business.Locations.Count == 0 && !contentJson.Contains($"\"{ContentKey}\"", StringComparison.Ordinal))
            {
                return contentJson;
            }
            var root = JsonNode.Parse(contentJson)!.AsObject();
            root.Remove(ContentKey);
            if (business.Locations.Count > 0)
            {
                var mark = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(business.ToJson())))[..16].ToLowerInvariant();
                root[ContentKey] = new JsonObject { ["locations"] = business.Locations.Count, ["rev"] = mark };
            }
            return root.ToJsonString(SiteTemplate.JsonOptions);
        }
    }
}
