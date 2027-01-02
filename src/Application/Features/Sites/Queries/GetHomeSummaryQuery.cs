using System.Text.Json;
using Elysian.Application.Features.ClientGalleries.Queries;
using Elysian.Application.Features.SiteContent;
using Elysian.Application.Interfaces;
using Elysian.Domain.Constants;
using Elysian.Domain.Data;
using Elysian.Domain.Platforms;
using Elysian.Domain.Security;
using Elysian.Infrastructure.Context;
using Elysian.Application.Features.Samples;
using Elysian.Infrastructure.Settings;
using Finbuckle.MultiTenant.Abstractions;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace Elysian.Application.Features.Sites.Queries
{
    /// <summary>
    /// The figures the admin app's Home shows for one site, in one answer. A part is null when the site
    /// doesn't have the module it is about, so the page never shows a number for something the site can't use.
    /// </summary>
    /// <param name="Template">The name of the template a site drawn from one is drawn with; null otherwise</param>
    /// <param name="Checklist">The steps of getting the site ready that apply to it, in the order they are shown</param>
    public sealed record HomeSummaryModel(string? Template, HomeWebsiteModel? Website, HomeBookingsModel? Bookings, HomeGalleriesModel? Galleries,
        IReadOnlyList<HomeChecklistItemModel> Checklist,
        HomeStaysModel? Stays = null,
        HomeShopModel? Shop = null,
        HomePaymentsModel? Payments = null);

    /// <summary>
    /// Whether the site's visitors can pay by card, on a site that sells online (a shop, or places to stay), and
    /// what is in the way when they can't. Read from what is saved: Stripe isn't asked.
    /// </summary>
    /// <param name="Available">The site is offered payments at all</param>
    /// <param name="Live">The platform's people have switched its payments on for its visitors</param>
    /// <param name="Ready">Its own Stripe account can take a card</param>
    /// <param name="CanTest">Its test link takes test payments</param>
    /// <param name="LiveRequestedAt">When its owner asked for payments to be switched on; null once they are, or if they never asked</param>
    public sealed record HomePaymentsModel(bool Available, bool Live, bool Ready, bool CanTest, DateTimeOffset? LiveRequestedAt);

    /// <summary>What is waiting at a shop's order desk. Each is a count the database makes.</summary>
    /// <param name="New">Paid for and not yet started on</param>
    /// <param name="Open">Paid for and not finished, the new ones among them</param>
    /// <param name="NeedALook">Money was taken for an order that isn't going ahead, and hasn't gone back</param>
    /// <param name="Low">Things running low at some location; 0 for a shop that hasn't said how few is low</param>
    /// <param name="Ways">The ways an order can reach a customer, as the published site offers them: some of <see cref="Shop.ShopMethods"/></param>
    /// <param name="TakingAt">The names of the locations those are offered at that take orders now</param>
    /// <param name="PausedAt">The names of the ones the order desk has paused</param>
    public sealed record HomeShopModel(int New, int Open, int NeedALook, int Low = 0, IReadOnlyList<string>? Ways = null, IReadOnlyList<string>? TakingAt = null,
        IReadOnlyList<string>? PausedAt = null);

    /// <summary>What is waiting on the owner of a stays site. Each is a count the database makes.</summary>
    /// <param name="Requests">Guests who asked to book and are waiting for an answer</param>
    /// <param name="DepositsToReturn">Security deposits that couldn't be returned by themselves and need the owner</param>
    /// <param name="BookedTwice">Reservations read from another site's calendar that cross a stay booked here</param>
    /// <param name="BalancesOverdue">Confirmed stays whose second payment is past its day and still owed</param>
    /// <param name="Messages">Stays with a message from their guest nobody has opened</param>
    /// <param name="ChangesAsked">Stays whose guest asked for other dates or guests</param>
    /// <param name="CleansDeclined">Jobs whose cleaner can't</param>
    /// <param name="ReviewsWaiting">Guests' reviews nobody has looked at</param>
    public sealed record HomeStaysModel(int Requests, int DepositsToReturn, int BookedTwice, int BalancesOverdue, int Messages = 0, int ChangesAsked = 0, int CleansDeclined = 0, int ReviewsWaiting = 0);

    /// <summary>The photos module: what visitors see</summary>
    /// <param name="Photos">Photos in the site's collections; a story's photos are its own and aren't counted</param>
    /// <param name="Collections">The site's collections that hold at least one of those photos</param>
    /// <param name="Stories">Published, so listed on the site</param>
    /// <param name="StoryDrafts">Not public yet</param>
    /// <param name="TestimonialsWaiting">
    /// What clients have written that the photographer hasn't looked at yet. Nothing else tells them one has
    /// arrived, and it is not shown on the site until they say so.
    /// </param>
    public sealed record HomeWebsiteModel(int Photos, int Collections, int Stories, int StoryDrafts, int TestimonialsWaiting = 0);

    /// <summary>The booking module, from the bookings made through the site</summary>
    /// <param name="Upcoming">Starting in the next <see cref="GetHomeSummaryQueryHandler.UpcomingDays"/> days, and not declined or let go</param>
    /// <param name="AwaitingDeposit">
    /// Approved and still waiting for the client's deposit, of those still to come. Null on a site that takes no
    /// deposits and has none waiting.
    /// </param>
    public sealed record HomeBookingsModel(int Upcoming, int? AwaitingDeposit);

    /// <summary>The delivery module: client galleries</summary>
    /// <param name="OpenComments">Conversations on photos not marked as done, across every gallery: the sum of each gallery's own count</param>
    /// <param name="ListsSent">Lists of favorites clients sent in the last <see cref="GetHomeSummaryQueryHandler.ListsSentDays"/> days</param>
    /// <param name="ClosingSoon">Published galleries that close within <see cref="GetHomeSummaryQueryHandler.ClosingDays"/> days</param>
    /// <param name="Views">In the last <see cref="GetHomeSummaryQueryHandler.ViewsDays"/> days, as the activity page counts them</param>
    public sealed record HomeGalleriesModel(int Published, int Drafts, int OpenComments, int ListsSent, int ClosingSoon, int Views);

    /// <param name="Key">One of <see cref="HomeChecklistKeys"/></param>
    public sealed record HomeChecklistItemModel(string Key, bool Done);

    /// <summary>The steps of getting a site ready. The admin app words them and links each to its page.</summary>
    public static class HomeChecklistKeys
    {
        /// <summary>A site drawn from a template has one chosen</summary>
        public const string Template = "template";

        /// <summary>Every reserved image on the home page has a photo picked for it</summary>
        public const string HomePhotos = "homePhotos";

        /// <summary>The About text visitors see is the owner's own, not the template's</summary>
        public const string About = "about";

        /// <summary>Google Calendar is connected</summary>
        public const string Calendar = "calendar";

        /// <summary>The owner has saved when clients can book</summary>
        public const string Availability = "availability";

        /// <summary>There is a session of the owner's own that clients can book online</summary>
        public const string BookableSession = "bookableSession";

        /// <summary>A client gallery has been published and someone invited to it</summary>
        public const string FirstGallery = "firstGallery";

        /// <summary>A stays site has a place to stay listed on it</summary>
        public const string StayProperty = "stayProperty";

        /// <summary>A stays site can take a guest's card: its Stripe account is connected and ready</summary>
        public const string StayPayments = "stayPayments";

        /// <summary>A local business has said where it is and when it is open: a shown location with an address and hours</summary>
        public const string BusinessDetails = "businessDetails";

        /// <summary>A shop has something for sale that visitors can see</summary>
        public const string ShopItems = "shopItems";

        /// <summary>A shop has said how an order reaches its customer: pickup or delivery at a location, or shipping</summary>
        public const string ShopOrdering = "shopOrdering";

        /// <summary>A shop can take a customer's card: its Stripe account is connected and ready</summary>
        public const string ShopPayments = "shopPayments";

        /// <summary>The site's visitors can pay by card: the platform's people have switched its payments on. The owner's part is to ask.</summary>
        public const string PaymentsLive = "paymentsLive";

        /// <summary>The owner has placed an order through their test link, or no longer needs to</summary>
        public const string ShopTestOrder = "shopTestOrder";

        public static readonly IReadOnlyList<string> All = [Template, HomePhotos, About, Calendar, Availability, BookableSession, FirstGallery, StayProperty, StayPayments,
            BusinessDetails, ShopItems, ShopOrdering, ShopPayments, PaymentsLive, ShopTestOrder];
    }

    /// <summary>
    /// What the admin app's Home needs for the current site: a few counts per module the site has, and how far
    /// its setting up has got. Any member of the site may read it. It runs on every visit to Home, so each part
    /// is a count the database makes, never a list brought back to count, and nothing here calls an outside
    /// service.
    /// </summary>
    [Authorize]
    public record GetHomeSummaryQuery : IRequest<HomeSummaryModel>;

    public class GetHomeSummaryQueryHandler(
        ElysianContext context,
        ITenantModuleService modules,
        SiteManifestReader manifests,
        IMultiTenantContextAccessor<ElysianTenantInfo> multiTenantContextAccessor,
        TimeProvider timeProvider,
        SiteTemplateCatalog? templates = null,
        Payments.Deposits? deposits = null,
        Payments.PaymentConnections? connections = null) : IRequestHandler<GetHomeSummaryQuery, HomeSummaryModel>
    {
        public const int UpcomingDays = 7;
        public const int ClosingDays = 7;
        public const int ListsSentDays = 14;
        public const int ViewsDays = 30;

        /// <summary>The key of the home page in a site's manifest, the same in every template</summary>
        public const string HomePage = "home";

        /// <summary>The template field holding the owner's About text</summary>
        public const string AboutField = "about.body";

        private async Task<HomeStaysModel> StaysAsync(CancellationToken cancellationToken)
        {
            // Test bookings are the owner trying things out: Home counts what is real
            var bookings = context.StayBookings.AsNoTracking().Where(b => !b.IsTest);
            return new HomeStaysModel(
                await bookings.CountAsync(b => b.Status == StayBookingStatuses.Requested, cancellationToken),
                await bookings.CountAsync(b => b.DepositNeedsOwnerAt != null && b.DepositReturnedAt == null, cancellationToken),
                await context.StayBlocks.AsNoTracking().CountAsync(b => b.ConflictAt != null, cancellationToken),
                // Marked by the hourly job on the day after it was due, in the property's own day, and cleared when it is paid
                await bookings.CountAsync(b => b.Status == StayBookingStatuses.Confirmed && b.BalanceOverdueAt != null, cancellationToken),
                await context.StayMessages.AsNoTracking().Where(m => m.FromGuest && m.ReadAt == null && bookings.Any(b => b.StayBookingId == m.StayBookingId))
                    .Select(m => m.StayBookingId).Distinct().CountAsync(cancellationToken),
                await context.StayChanges.AsNoTracking().CountAsync(c => c.Status == StayChangeStatuses.Asked, cancellationToken),
                await context.StayCleans.AsNoTracking().CountAsync(c => c.Status == StayCleanStatuses.Declined, cancellationToken),
                await context.StayReviews.AsNoTracking().CountAsync(r => r.Status == StayReviewStatuses.Waiting, cancellationToken));
        }

        public async Task<HomeSummaryModel> Handle(GetHomeSummaryQuery request, CancellationToken cancellationToken)
        {
            var tenant = multiTenantContextAccessor.MultiTenantContext.TenantInfo!;
            var active = await modules.GetActiveModulesAsync(cancellationToken);
            bool Has(string module) => active.Contains(module, StringComparer.OrdinalIgnoreCase);

            var now = timeProvider.GetUtcNow();
            var template = templates?.Find(tenant.TemplateKey, tenant.TemplateVersion);
            var cloud = string.Equals(tenant.Runtime, RuntimeNames.Cloud, StringComparison.OrdinalIgnoreCase);
            var checklist = new List<HomeChecklistItemModel>();

            if (cloud)
            {
                checklist.Add(new(HomeChecklistKeys.Template, !string.IsNullOrEmpty(tenant.TemplateKey)));
            }

            HomeWebsiteModel? website = null;
            if (Has(ModuleNames.Photos))
            {
                var manifest = await ManifestAsync(cancellationToken);
                website = await WebsiteAsync(manifest, cancellationToken);
                if (await HomePhotosAsync(manifest, cancellationToken) is bool homePhotos)
                {
                    checklist.Add(new(HomeChecklistKeys.HomePhotos, homePhotos));
                }
            }

            // The About text is only known to be the owner's own on a site whose template this host has
            if (cloud && template?.FindField(AboutField) is { } aboutField)
            {
                checklist.Add(new(HomeChecklistKeys.About, await AboutWrittenAsync(aboutField, cancellationToken)));
            }

            HomeBookingsModel? bookings = null;
            if (Has(ModuleNames.Booking))
            {
                bookings = await BookingsAsync(now, cancellationToken);
                checklist.Add(new(HomeChecklistKeys.Calendar, await context.OAuthTokens.AsNoTracking()
                    .AnyAsync(t => t.OAuthProvider == OAuthProviders.Google && t.RefreshToken != null, cancellationToken)));
                checklist.Add(new(HomeChecklistKeys.Availability, await AvailabilitySavedAsync(cancellationToken)));
                // As ProductSessions.CanBeBooked: a sample is there to look at, and is never booked
                checklist.Add(new(HomeChecklistKeys.BookableSession, await context.ProductSessions.AsNoTracking()
                    .AnyAsync(s => s.IsBookable && !s.IsSample && context.Products.Any(p => p.ProductId == s.ProductId), cancellationToken)));
            }

            HomeGalleriesModel? galleries = null;
            if (Has(ModuleNames.Delivery))
            {
                galleries = await GalleriesAsync(now, cancellationToken);
                checklist.Add(new(HomeChecklistKeys.FirstGallery, await context.ClientGalleryActivities.AsNoTracking()
                    .AnyAsync(a => a.Kind == ClientGalleryActivityKinds.Invited
                        && context.ClientGalleries.Any(g => g.GalleryId == a.GalleryId && g.PublishedAt != null), cancellationToken)));
            }

            // The account as a payment asks about it: one that was disconnected takes nothing
            var sells = Has(ModuleNames.Stays) || Has(ModuleNames.Shop);
            var ready = sells && await context.PaymentAccounts.AsNoTracking().AnyAsync(a => a.CanTakePayments && a.DisconnectedAt == null, cancellationToken);
            // A site's sandbox takes test payments from the start, with no account of its own
            ready |= sells && connections is { InSandbox: true } && await connections.FindAccountAsync(cancellationToken) is { CanTakePayments: true };
            var payments = !sells || connections == null ? null
                : new HomePaymentsModel(connections.Available, connections.Live, ready, connections.CanTest, connections.Live ? null : connections.Tenant.PaymentsLiveRequestedAt);

            HomeStaysModel? stays = null;
            if (Has(ModuleNames.Stays))
            {
                checklist.Add(new(HomeChecklistKeys.StayProperty, await context.StayProperties.AsNoTracking()
                    .AnyAsync(p => p.Status == StayPropertyStatuses.Listed, cancellationToken)));
                checklist.Add(new(HomeChecklistKeys.StayPayments, ready));
                stays = await StaysAsync(cancellationToken);
            }

            if (Has(ModuleNames.Business))
            {
                checklist.Add(new(HomeChecklistKeys.BusinessDetails, await context.BusinessLocations.AsNoTracking()
                    .AnyAsync(l => !l.IsHidden && l.AddressLine1 != null && l.City != null && l.HoursJson != null, cancellationToken)));
            }

            HomeShopModel? shop = null;
            if (Has(ModuleNames.Shop))
            {
                checklist.Add(new(HomeChecklistKeys.ShopItems, await context.ShopItems.AsNoTracking().AnyAsync(i => i.Status == ShopItemStatuses.Active, cancellationToken)));
                var places = await Shop.ShopOrdering.OrderPlacesAsync(context, cancellationToken);
                checklist.Add(new(HomeChecklistKeys.ShopOrdering, places.Ways.Count > 0));
                checklist.Add(new(HomeChecklistKeys.ShopPayments, ready));
                // Test orders are the owner trying things out: Home counts what is real
                var orders = context.ShopOrders.AsNoTracking().Where(o => !o.IsTest);
                shop = new HomeShopModel(
                    await orders.CountAsync(o => o.Status == ShopOrderStatuses.New, cancellationToken),
                    await orders.CountAsync(o => o.Status == ShopOrderStatuses.New || o.Status == ShopOrderStatuses.Preparing || o.Status == ShopOrderStatuses.Ready, cancellationToken),
                    await orders.CountAsync(o => (o.Status == ShopOrderStatuses.Expired || o.Status == ShopOrderStatuses.Cancelled) && o.PaidCents > o.RefundedCents, cancellationToken),
                    await Shop.ShopLowStock.LowCountAsync(context, cancellationToken), places.Ways, places.Taking, places.Paused);
            }

            if (payments != null)
            {
                checklist.Add(new(HomeChecklistKeys.PaymentsLive, payments.Live));
                // Test orders are removed when a site goes live, and there is nothing left to try
                if (shop != null)
                {
                    checklist.Add(new(HomeChecklistKeys.ShopTestOrder, payments.Live || await context.ShopOrders.AsNoTracking().AnyAsync(o => o.IsTest && o.PaidAt != null, cancellationToken)));
                }
            }

            return new HomeSummaryModel(template?.Name, website, bookings, galleries, checklist, stays, shop, payments);
        }

        /// <summary>The site's manifest, or none when it can't be read: Home still draws, without what needs it</summary>
        private async Task<SiteManifestDocument?> ManifestAsync(CancellationToken cancellationToken)
        {
            try
            {
                return (await manifests.GetAsync(cancellationToken))?.Document;
            }
            catch (InvalidOperationException)
            {
                return null;
            }
        }

        private async Task<HomeWebsiteModel> WebsiteAsync(SiteManifestDocument? manifest, CancellationToken cancellationToken)
        {
            var byCategory = await context.Photos.AsNoTracking()
                .Where(p => p.StoryId == null)
                .GroupBy(p => p.Category)
                .Select(g => new { Category = g.Key, Count = g.Count() })
                .ToListAsync(cancellationToken);
            var collections = (manifest?.Categories ?? []).Select(c => c.Slug).ToHashSet(StringComparer.Ordinal);

            var stories = await context.Stories.AsNoTracking()
                .GroupBy(s => s.Status)
                .Select(g => new { Status = g.Key, Count = g.Count() })
                .ToListAsync(cancellationToken);

            var testimonialsWaiting = await context.Testimonials.AsNoTracking()
                .CountAsync(t => t.Status == TestimonialStatuses.Waiting, cancellationToken);

            return new HomeWebsiteModel(
                byCategory.Sum(c => c.Count),
                byCategory.Count(c => c.Count > 0 && collections.Contains(c.Category)),
                stories.Where(s => s.Status == StoryStatus.Published).Sum(s => s.Count),
                stories.Where(s => s.Status == StoryStatus.Draft).Sum(s => s.Count),
                testimonialsWaiting);
        }

        /// <summary>
        /// Whether every reserved image on the home page has a photo picked for it, one that still exists. Null
        /// when the site's home page has none, so the step doesn't apply.
        /// </summary>
        private async Task<bool?> HomePhotosAsync(SiteManifestDocument? manifest, CancellationToken cancellationToken)
        {
            if (manifest?.Placements == null)
            {
                return null;
            }

            var onHome = manifest.Spots.Where(s => s.Page == HomePage).Select(s => s.Key).ToHashSet(StringComparer.Ordinal);
            var slots = manifest.Placements.Slots.Select(s => s.Key).Where(onHome.Contains).Distinct().ToList();
            if (slots.Count == 0)
            {
                return null;
            }

            var filled = await context.Placements.AsNoTracking()
                .Where(p => slots.Contains(p.Key) && context.Photos.Any(photo => photo.PhotoId == p.PhotoId))
                .Select(p => p.Key)
                .Distinct()
                .CountAsync(cancellationToken);
            return filled == slots.Count;
        }

        /// <summary>
        /// Whether the About text visitors see is the owner's own: the published content has one, and it isn't
        /// the template's default. Only published content counts, since a draft is on nobody's screen.
        /// </summary>
        private async Task<bool> AboutWrittenAsync(SiteTemplateField field, CancellationToken cancellationToken)
        {
            var json = await context.SiteContentVersions.AsNoTracking()
                .OrderByDescending(v => v.Version)
                .Select(v => v.Json)
                .FirstOrDefaultAsync(cancellationToken);
            if (json == null)
            {
                return false;
            }

            try
            {
                var content = SiteContentDocument.FromJson(json);
                // Sample wording, published as it was, is not theirs either
                if (await context.SampleStateAsync(cancellationToken) is { } samples && samples.Unchanged(content).Contains(field.Key))
                {
                    return false;
                }
                var text = content.Text.GetValueOrDefault(field.Key);
                var written = SiteContentRules.NormalizeText(text ?? string.Empty);
                return written.Length > 0 && written != SiteContentRules.NormalizeText(field.Default ?? string.Empty);
            }
            catch (InvalidOperationException)
            {
                return false;
            }
        }

        private async Task<HomeBookingsModel> BookingsAsync(DateTimeOffset now, CancellationToken cancellationToken)
        {
            var until = now.AddDays(UpcomingDays);
            var coming = context.SessionBookings.AsNoTracking()
                // Test bookings are the owner trying things out: Home counts what is real
                .Where(b => b.Start >= now && !b.IsTest && !SessionBookingStatuses.Ended.Contains(b.Status));

            var upcoming = await coming.CountAsync(b => b.Start < until, cancellationToken);
            var awaiting = await coming.CountAsync(b => b.Status == SessionBookingStatuses.AwaitingDeposit, cancellationToken);

            // A site that stopped taking deposits still has the ones it asked for to see through
            var takesDeposits = deposits != null && deposits.ModeFor(test: false) != BookingDepositModes.Off;
            return new HomeBookingsModel(upcoming, takesDeposits || awaiting > 0 ? awaiting : null);
        }

        /// <summary>
        /// Whether the owner has saved their booking hours. Until then the site books at the host's defaults,
        /// which nobody chose. Deposits and the time zone are kept in the same settings, so the row alone
        /// doesn't say; the hours are always saved together, with the start times among them.
        /// </summary>
        private async Task<bool> AvailabilitySavedAsync(CancellationToken cancellationToken)
        {
            var json = await context.TenantSettings.AsNoTracking()
                .Where(s => s.Section == BookingSettings.SectionName)
                .Select(s => s.Json)
                .FirstOrDefaultAsync(cancellationToken);
            if (string.IsNullOrWhiteSpace(json))
            {
                return false;
            }

            try
            {
                using var document = JsonDocument.Parse(json);
                return document.RootElement.ValueKind == JsonValueKind.Object
                    && document.RootElement.EnumerateObject().Any(p => string.Equals(p.Name, nameof(BookingSettings.StartWindows), StringComparison.OrdinalIgnoreCase));
            }
            catch (JsonException)
            {
                return false;
            }
        }

        private async Task<HomeGalleriesModel> GalleriesAsync(DateTimeOffset now, CancellationToken cancellationToken)
        {
            var closes = now.AddDays(ClosingDays);
            var galleries = await context.ClientGalleries.AsNoTracking()
                .GroupBy(g => g.Status)
                .Select(g => new
                {
                    Status = g.Key,
                    Count = g.Count(),
                    Closing = g.Count(x => x.ExpiresAt != null && x.ExpiresAt > now && x.ExpiresAt <= closes),
                })
                .ToListAsync(cancellationToken);

            // As each gallery's own count: first comments not marked done, on a photo that is still there
            var openComments = await context.ClientGalleryComments.AsNoTracking()
                .OfLiveGalleries(context, c => c.GalleryId)
                .CountAsync(c => c.ParentId == null && c.ResolvedAt == null
                    && context.ClientGalleryMedia.Any(m => m.GalleryId == c.GalleryId && m.MediaId == c.MediaId), cancellationToken);

            // Nothing records a list being opened by the photographer, so this is "sent lately", not "unread"
            var since = now.AddDays(-ListsSentDays);
            var listsSent = await context.ClientGalleryFavoriteLists.AsNoTracking()
                .OfLiveGalleries(context, l => l.GalleryId)
                .CountAsync(l => l.SubmittedAt != null && l.SubmittedAt >= since, cancellationToken);

            var views = await ClientGalleryFigures.ViewsAsync(context, timeProvider, ViewsDays, cancellationToken);

            var published = galleries.Where(g => g.Status == ClientGalleryStatus.Published).ToList();
            return new HomeGalleriesModel(
                published.Sum(g => g.Count),
                galleries.Where(g => g.Status == ClientGalleryStatus.Draft).Sum(g => g.Count),
                openComments,
                listsSent,
                published.Sum(g => g.Closing),
                views);
        }
    }
}
