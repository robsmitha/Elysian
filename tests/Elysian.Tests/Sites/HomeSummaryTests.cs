using System.Reflection;
using Elysian.Application.Behaviors;
using Elysian.Application.Features.Payments;
using Elysian.Application.Features.SiteContent;
using Elysian.Application.Features.Sites;
using Elysian.Application.Features.Sites.Queries;
using Elysian.Application.Features.Stays;
using Elysian.Application.Interfaces;
using Elysian.Domain.Constants;
using Elysian.Domain.Data;
using Elysian.Domain.Platforms;
using Elysian.Domain.Security;
using Elysian.Infrastructure.Context;
using Elysian.Infrastructure.Services;
using Elysian.Infrastructure.Settings;
using Elysian.Tests.ClientGalleries;
using Elysian.Tests.Payments;
using Finbuckle.MultiTenant.Abstractions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;
using Moq;

namespace Elysian.Tests.Sites
{
    /// <summary>
    /// The admin app's Home: a part for each module the site has, counts that are the site's own, and the
    /// steps of getting it ready. The admin app's tests (admin/test/home.test.ts) turn the same cases into
    /// the lines the page shows.
    /// </summary>
    public sealed class HomeSummaryTests : IDisposable
    {
        internal const string Schema = """
            {
              "key": "classic", "version": 1, "name": "Classic",
              "palettes": [ { "key": "paper", "name": "Paper", "background": "#ffffff", "surface": "#f3f5f7", "text": "#16181d", "muted": "#4a5160", "accent": "#1f5f4f", "onAccent": "#ffffff" } ],
              "fonts": [ { "key": "sans", "name": "Sans" } ],
              "fields": [
                { "key": "about.heading", "label": "Heading", "group": "About", "maxLength": 60, "required": true, "default": "Hello" },
                { "key": "about.body", "label": "About you", "group": "About", "type": "multiline", "maxLength": 2000, "default": "A few words about you." }
              ],
              "links": [],
              "categories": [ { "slug": "weddings", "name": "Weddings" }, { "slug": "families", "name": "Families" }, { "slug": "seniors", "name": "Seniors" } ]
            }
            """;

        internal const string Manifest = """
            {
              "version": 1,
              "site": { "name": "", "publicUrl": "" },
              "categories": [
                { "slug": "weddings", "name": "Weddings", "hasStories": true },
                { "slug": "families", "name": "Families" },
                { "slug": "seniors", "name": "Seniors" }
              ],
              "pages": [
                { "key": "home", "name": "Home", "path": "/" },
                { "key": "portfolio", "name": "Portfolio", "path": "/portfolio" },
                { "key": "site", "name": "Whole site", "path": "/" }
              ],
              "spots": [
                { "key": "home-hero", "label": "Hero", "page": "home" },
                { "key": "home-about", "label": "About", "page": "home" },
                { "key": "portfolio-cover-weddings", "label": "Weddings cover", "page": "portfolio" },
                { "key": "site-default", "label": "Fallback", "page": "site" }
              ],
              "placements": {
                "recipeVersion": 1,
                "siteDefaultKey": "site-default",
                "slots": [
                  { "key": "home-hero", "name": "home-hero", "ratio": 2, "widths": [640, 1280], "alt": "Featured" },
                  { "key": "home-about", "name": "home-about", "ratio": 0.8, "widths": [400, 800], "alt": "About" },
                  { "key": "portfolio-cover-weddings", "name": "portfolio-cover-weddings", "ratio": 0.75, "widths": [320, 480], "alt": "Weddings", "fallbackCategory": "weddings" }
                ]
              }
            }
            """;

        internal static readonly string[] Every = [ModuleNames.Photos, ModuleNames.Booking, ModuleNames.Delivery];

        private static readonly ElysianTenantInfo Mine = TestHost.Tenant with { Runtime = RuntimeNames.Cloud, TemplateKey = "classic", TemplateVersion = 1 };
        private static readonly ElysianTenantInfo Theirs = new()
        {
            Id = "tenant-2", Identifier = "other", Name = "Other", Runtime = RuntimeNames.Cloud, TemplateKey = "classic", TemplateVersion = 1,
        };

        private readonly TestHost host = new();
        private readonly MemoryCache cache = new(new MemoryCacheOptions());
        private readonly SiteTemplateCatalog catalog = SiteTemplateCatalog.FromFiles([(Schema, Manifest)]);
        private readonly GalleryWorld world = new();
        private readonly GalleryKit mine;
        private readonly GalleryKit theirs;

        public HomeSummaryTests()
        {
            mine = Kit(Mine);
            theirs = Kit(Theirs);
        }

        public void Dispose()
        {
            cache.Dispose();
            host.Dispose();
        }

        private DateTimeOffset Now => world.Clock.Now;

        // ---- Parts

        [Fact]
        public async Task A_site_gets_a_part_only_for_each_module_it_has()
        {
            var none = await Summary(mine);
            Assert.Null(none.Website);
            Assert.Null(none.Bookings);
            Assert.Null(none.Galleries);
            Assert.Equal("Classic", none.Template);
            Assert.Equal([HomeChecklistKeys.Template, HomeChecklistKeys.About], none.Checklist.Select(i => i.Key));

            var every = await Summary(mine, Every);
            Assert.NotNull(every.Website);
            Assert.NotNull(every.Bookings);
            Assert.NotNull(every.Galleries);
            // Everything a photographer's site can have, and nothing of a stays site's or a local business's
            Assert.Equal(HomeChecklistKeys.All.Where(k => k is not (HomeChecklistKeys.StayProperty or HomeChecklistKeys.StayPayments or HomeChecklistKeys.BusinessDetails
                    or HomeChecklistKeys.ShopItems or HomeChecklistKeys.ShopOrdering or HomeChecklistKeys.ShopPayments or HomeChecklistKeys.PaymentsLive
                    or HomeChecklistKeys.ShopTestOrder)),
                every.Checklist.Select(i => i.Key));
        }

        [Fact]
        public async Task A_stays_site_is_asked_for_a_place_to_stay_and_a_way_to_be_paid_and_each_is_done_only_by_its_own()
        {
            string[] stays = [ModuleNames.Photos, ModuleNames.Stays];
            var before = await Summary(mine, stays);
            Assert.Null(before.Bookings);
            Assert.Null(before.Galleries);
            Assert.Equal([HomeChecklistKeys.StayProperty, HomeChecklistKeys.StayPayments], before.Checklist.Select(i => i.Key).TakeLast(2));
            Assert.False(Done(before, HomeChecklistKeys.StayProperty));
            Assert.False(Done(before, HomeChecklistKeys.StayPayments));
            Assert.DoesNotContain(before.Checklist, i => i.Key is HomeChecklistKeys.Calendar or HomeChecklistKeys.Availability or HomeChecklistKeys.FirstGallery);

            // A draft is not on the site yet, and an account Stripe is still asking about can't take a card
            StayProperty Place(string slug, string status) => new()
            {
                StayPropertyId = Guid.NewGuid(), Slug = slug, Name = slug, MaxGuests = 4, Bedrooms = 1, Beds = 1, Bathrooms = 1, TimeZone = "America/New_York",
                CheckInTime = new TimeOnly(15, 0), CheckOutTime = new TimeOnly(11, 0), Status = status, NightlyRateCents = 20000,
            };
            mine.Context.StayProperties.Add(Place("draft-place", StayPropertyStatuses.Draft));
            mine.Context.PaymentAccounts.Add(new PaymentAccount { StripeAccountId = "acct_mine", CanTakePayments = false });
            // Another site's are not this one's
            theirs.Context.StayProperties.Add(Place("their-place", StayPropertyStatuses.Listed));
            theirs.Context.PaymentAccounts.Add(new PaymentAccount { StripeAccountId = "acct_theirs", CanTakePayments = true });
            await mine.Context.SaveChangesAsync();
            await theirs.Context.SaveChangesAsync();
            var half = await Summary(mine, stays);
            Assert.False(Done(half, HomeChecklistKeys.StayProperty));
            Assert.False(Done(half, HomeChecklistKeys.StayPayments));

            (await mine.Context.StayProperties.SingleAsync()).Status = StayPropertyStatuses.Listed;
            (await mine.Context.PaymentAccounts.SingleAsync()).CanTakePayments = true;
            await mine.Context.SaveChangesAsync();
            var done = await Summary(mine, stays);
            Assert.True(Done(done, HomeChecklistKeys.StayProperty));
            Assert.True(Done(done, HomeChecklistKeys.StayPayments));
        }

        [Fact]
        public async Task A_stays_site_is_told_how_many_stays_are_waiting_on_its_owner_and_a_photographer_is_told_nothing_of_stays()
        {
            string[] stays = [ModuleNames.Photos, ModuleNames.Stays];
            Assert.Null((await Summary(mine, [ModuleNames.Photos, ModuleNames.Booking])).Stays);
            Assert.Equal(new HomeStaysModel(0, 0, 0, 0), (await Summary(mine, stays)).Stays);

            var place = Guid.NewGuid();
            var now = DateTimeOffset.UtcNow;
            var n = 0;
            StayBooking Stay(string status, Action<StayBooking>? with = null)
            {
                var stay = new StayBooking
                {
                    StayBookingId = Guid.NewGuid(), Reference = $"S000000{++n}", StayPropertyId = place, PropertyName = "The Lake Cabin", PropertySlug = "lake-cabin",
                    GuestName = "Ana Reyes", Status = status, Source = "site", Currency = "usd", TotalCents = 87500,
                };
                with?.Invoke(stay);
                return stay;
            }
            mine.Context.StayBookings.AddRange(
                Stay(StayBookingStatuses.Requested), Stay(StayBookingStatuses.Requested),
                // Answered, paid for or over: not waiting on anyone
                Stay(StayBookingStatuses.Approved), Stay(StayBookingStatuses.Confirmed), Stay(StayBookingStatuses.Declined),
                // A deposit that couldn't go back by itself, and one that did after the owner stepped in
                Stay(StayBookingStatuses.Confirmed, s => s.DepositNeedsOwnerAt = now),
                Stay(StayBookingStatuses.Confirmed, s => (s.DepositNeedsOwnerAt, s.DepositReturnedAt) = (now, now)),
                // The rest is late; and one that was late when it was cancelled
                Stay(StayBookingStatuses.Confirmed, s => s.BalanceOverdueAt = now),
                Stay(StayBookingStatuses.Confirmed, s => s.BalanceOverdueAt = now),
                Stay(StayBookingStatuses.Confirmed, s => s.BalanceOverdueAt = now),
                Stay(StayBookingStatuses.Cancelled, s => s.BalanceOverdueAt = now));
            StayBlock Block(DateTimeOffset? conflict, bool deleted = false) => new()
            {
                StayBlockId = Guid.NewGuid(), StayPropertyId = place, Start = new DateOnly(2027, 1, 4), End = new DateOnly(2027, 1, 8), Source = StayBlockSources.Feed,
                ConflictAt = conflict, IsDeleted = deleted,
            };
            mine.Context.StayBlocks.AddRange(Block(now), Block(now), Block(now), Block(now), Block(null), Block(now, deleted: true));
            // Another site's are not this one's
            theirs.Context.StayBookings.Add(Stay(StayBookingStatuses.Requested, s => (s.DepositNeedsOwnerAt, s.BalanceOverdueAt) = (now, now)));
            theirs.Context.StayBlocks.Add(Block(now));
            await mine.Context.SaveChangesAsync();
            await theirs.Context.SaveChangesAsync();

            Assert.Equal(new HomeStaysModel(Requests: 2, DepositsToReturn: 1, BookedTwice: 4, BalancesOverdue: 3), (await Summary(mine, stays)).Stays);
        }

        private PaymentConnections Connections(GalleryKit kit, bool live = false, DateTimeOffset? asked = null, bool sandbox = true)
        {
            var tenant = Accessor(kit).MultiTenantContext.TenantInfo! with { PaymentsMode = live ? PaymentsModes.Live : PaymentsModes.Sandbox, PaymentsLiveRequestedAt = asked };
            var accessor = Mock.Of<IMultiTenantContextAccessor<ElysianTenantInfo>>(a => a.MultiTenantContext == Mock.Of<IMultiTenantContext<ElysianTenantInfo>>(c => c.TenantInfo == tenant));
            var gateway = new FakePaymentGateway();
            var stripe = new StripeSettings { SecretKey = "sk_test_placeholder", Tenants = "*", SandboxAccountId = "acct_practice" };
            return new PaymentConnections(kit.Context, gateway, Options.Create(stripe), accessor, world.Clock, new FakePaymentGateways(gateway, sandbox ? new FakePaymentGateway { IsLive = false } : null));
        }

        [Fact]
        public async Task A_shop_is_told_whether_it_can_take_orders_and_what_is_in_the_way()
        {
            string[] modules = [ModuleNames.Business, ModuleNames.Shop];
            var start = await Summary(mine, modules, connections: Connections(mine));
            Assert.Empty(start.Shop!.Ways!);
            Assert.Equal(new HomePaymentsModel(true, false, false, true, null), start.Payments);
            Assert.Equal([HomeChecklistKeys.BusinessDetails, HomeChecklistKeys.ShopItems, HomeChecklistKeys.ShopOrdering, HomeChecklistKeys.ShopPayments, HomeChecklistKeys.PaymentsLive,
                HomeChecklistKeys.ShopTestOrder], start.Checklist.Select(i => i.Key).TakeLast(6));
            Assert.All(start.Checklist.TakeLast(6), i => Assert.False(i.Done));

            BusinessLocation Place(string name, int order, bool hours = true) => new()
            {
                BusinessLocationId = Guid.NewGuid(), Slug = name.ToLowerInvariant(), Name = name, TimeZone = "America/New_York", SortOrder = order,
                HoursJson = hours ? "[{\"day\":1,\"open\":\"09:00\",\"close\":\"17:00\"}]" : null,
            };
            var (main, lake, shut) = (Place("Main", 1), Place("Lake", 2), Place("Shut", 3, hours: false));
            mine.Context.BusinessLocations.AddRange(main, lake, shut);
            ShopLocation Row(BusinessLocation at) => new() { ShopLocationId = Guid.NewGuid(), BusinessLocationId = at.BusinessLocationId, PickupEnabled = true };
            var (mainRow, lakeRow, shutRow) = (Row(main), Row(lake), Row(shut));
            // Nothing can be collected where there are no hours, so whether it is paused says nothing
            shutRow.IsPaused = true;
            lakeRow.IsPaused = true;
            mine.Context.ShopLocations.AddRange(mainRow, lakeRow, shutRow);
            var account = new PaymentAccount { StripeAccountId = "acct_mine", CanTakePayments = true };
            mine.Context.PaymentAccounts.Add(account);
            await mine.Context.SaveChangesAsync();

            // Everything of the owner's is done, and customers still can't pay: that is said, not hidden
            var asked = await Summary(mine, modules, connections: Connections(mine, asked: Now));
            Assert.Equal(["pickup"], asked.Shop!.Ways!);
            Assert.Equal(["Main"], asked.Shop.TakingAt!);
            Assert.Equal(["Lake"], asked.Shop.PausedAt!);
            Assert.Equal(new HomePaymentsModel(true, false, true, true, Now), asked.Payments);
            Assert.True(Done(asked, HomeChecklistKeys.ShopOrdering));
            Assert.True(Done(asked, HomeChecklistKeys.ShopPayments));
            Assert.False(Done(asked, HomeChecklistKeys.PaymentsLive));
            Assert.False(Done(asked, HomeChecklistKeys.ShopTestOrder));

            mainRow.IsPaused = true;
            await mine.Context.SaveChangesAsync();
            var live = await Summary(mine, modules, connections: Connections(mine, live: true, asked: Now));
            Assert.Empty(live.Shop!.TakingAt!);
            Assert.Equal(["Main", "Lake"], live.Shop.PausedAt!);
            Assert.Equal(new HomePaymentsModel(true, true, true, false, null), live.Payments);
            Assert.True(Done(live, HomeChecklistKeys.PaymentsLive));
            Assert.True(Done(live, HomeChecklistKeys.ShopTestOrder));

            // A disconnected account takes nothing, whatever it could do before
            account.DisconnectedAt = Now;
            await mine.Context.SaveChangesAsync();
            var gone = await Summary(mine, modules, connections: Connections(mine, live: true));
            Assert.False(gone.Payments!.Ready);
            Assert.False(Done(gone, HomeChecklistKeys.ShopPayments));
        }

        [Fact]
        public async Task Only_a_site_that_sells_online_is_told_about_card_payments()
        {
            Assert.Null((await Summary(mine, Every, connections: Connections(mine))).Payments);
            var stays = await Summary(mine, [ModuleNames.Stays], connections: Connections(mine));
            Assert.NotNull(stays.Payments);
            Assert.Contains(stays.Checklist, i => i.Key == HomeChecklistKeys.PaymentsLive);
            Assert.DoesNotContain(stays.Checklist, i => i.Key == HomeChecklistKeys.ShopTestOrder);
        }

        [Fact]
        public async Task A_site_with_its_own_code_has_no_template_and_no_template_steps()
        {
            var custom = Kit(TestHost.Tenant with { Runtime = RuntimeNames.Custom });

            var summary = await Summary(custom, Every);

            Assert.Null(summary.Template);
            // Its own manifest has no reserved images on a home page here, so that step doesn't apply either
            Assert.Equal([HomeChecklistKeys.Calendar, HomeChecklistKeys.Availability, HomeChecklistKeys.BookableSession, HomeChecklistKeys.FirstGallery], summary.Checklist.Select(i => i.Key));
        }

        [Fact]
        public async Task A_site_on_a_template_this_host_lacks_still_has_its_parts_without_the_about_step()
        {
            var unknown = Kit(Mine with { TemplateVersion = 9 });

            var summary = await Summary(unknown, Every);

            Assert.Null(summary.Template);
            Assert.NotNull(summary.Website);
            Assert.DoesNotContain(summary.Checklist, i => i.Key == HomeChecklistKeys.About);
            Assert.True(Done(summary, HomeChecklistKeys.Template));
        }

        [Fact]
        public void Any_member_may_read_it_and_it_belongs_to_no_module()
        {
            var authorize = typeof(GetHomeSummaryQuery).GetCustomAttribute<AuthorizeAttribute>();
            Assert.NotNull(authorize);
            Assert.Empty(authorize.Policy);
            Assert.Empty(authorize.Roles);
            Assert.Null(RequestModules.For(typeof(GetHomeSummaryQuery)));
        }

        // ---- Website

        [Fact]
        public async Task Photos_are_counted_in_the_collections_that_hold_them_and_a_storys_photos_are_its_own()
        {
            var story = await AddStory(mine, StoryStatus.Published);
            await AddStory(mine, StoryStatus.Published);
            await AddStory(mine, StoryStatus.Draft);
            await AddStory(mine, StoryStatus.Unlisted);
            await AddPhoto(mine, "weddings");
            await AddPhoto(mine, "weddings");
            await AddPhoto(mine, "families");
            // A story's photo, and one in a collection the site no longer lists
            await AddPhoto(mine, "weddings", story);
            await AddPhoto(mine, "retired");
            var deleted = await AddPhoto(mine, "seniors");
            deleted.IsDeleted = true;
            await mine.Context.SaveChangesAsync();

            var website = (await Summary(mine, Every)).Website!;

            Assert.Equal(new HomeWebsiteModel(Photos: 4, Collections: 2, Stories: 2, StoryDrafts: 1), website);
        }

        [Fact]
        public async Task Testimonials_a_client_sent_are_counted_until_the_photographer_has_decided_on_them()
        {
            await AddTestimonial(mine, TestimonialStatuses.Waiting);
            await AddTestimonial(mine, TestimonialStatuses.Waiting);
            await AddTestimonial(mine, TestimonialStatuses.Shown);
            await AddTestimonial(mine, TestimonialStatuses.Hidden);
            var deleted = await AddTestimonial(mine, TestimonialStatuses.Waiting);
            deleted.IsDeleted = true;
            await mine.Context.SaveChangesAsync();
            // Another site's are its own
            await AddTestimonial(theirs, TestimonialStatuses.Waiting);

            Assert.Equal(2, (await Summary(mine, Every)).Website!.TestimonialsWaiting);
            Assert.Equal(1, (await Summary(theirs, Every)).Website!.TestimonialsWaiting);
        }

        [Fact]
        public async Task With_no_testimonials_waiting_the_count_is_zero()
        {
            await AddTestimonial(mine, TestimonialStatuses.Shown);

            Assert.Equal(0, (await Summary(mine, Every)).Website!.TestimonialsWaiting);
        }

        // ---- Bookings

        [Fact]
        public async Task Bookings_in_the_next_seven_days_are_counted_and_those_let_go_are_not()
        {
            await AddBooking(mine, Now.AddDays(1), SessionBookingStatuses.Requested);
            await AddBooking(mine, Now.AddDays(3), SessionBookingStatuses.Confirmed);
            await AddBooking(mine, Now.AddDays(6), SessionBookingStatuses.PendingPayment);
            await AddBooking(mine, Now.AddDays(2), SessionBookingStatuses.Declined);
            await AddBooking(mine, Now.AddDays(2), SessionBookingStatuses.Expired);
            await AddBooking(mine, Now.AddDays(-1), SessionBookingStatuses.Confirmed);
            await AddBooking(mine, Now.AddDays(8), SessionBookingStatuses.Confirmed);

            var bookings = (await Summary(mine, Every)).Bookings!;

            Assert.Equal(3, bookings.Upcoming);
            // No deposits taken, none waiting: nothing to say about them
            Assert.Null(bookings.AwaitingDeposit);
        }

        [Fact]
        public async Task On_a_site_that_takes_deposits_the_bookings_still_waiting_for_one_are_counted()
        {
            var deposits = Deposits(mine, BookingDepositModes.AfterApproval);
            Assert.Equal(0, (await Summary(mine, Every, deposits)).Bookings!.AwaitingDeposit);

            await AddBooking(mine, Now.AddDays(2), SessionBookingStatuses.AwaitingDeposit);
            await AddBooking(mine, Now.AddDays(30), SessionBookingStatuses.AwaitingDeposit);
            await AddBooking(mine, Now.AddDays(-2), SessionBookingStatuses.AwaitingDeposit);
            await AddBooking(mine, Now.AddDays(2), SessionBookingStatuses.Confirmed);

            Assert.Equal(2, (await Summary(mine, Every, deposits)).Bookings!.AwaitingDeposit);
        }

        [Fact]
        public async Task A_site_that_stopped_taking_deposits_still_sees_the_ones_it_is_waiting_for()
        {
            await AddBooking(mine, Now.AddDays(2), SessionBookingStatuses.AwaitingDeposit);

            Assert.Equal(1, (await Summary(mine, Every, Deposits(mine, BookingDepositModes.Off))).Bookings!.AwaitingDeposit);
            Assert.Equal(1, (await Summary(mine, Every)).Bookings!.AwaitingDeposit);
        }

        // ---- Client galleries

        [Fact]
        public async Task Galleries_are_counted_by_where_they_stand_and_those_closing_this_week_are_picked_out()
        {
            var soon = (await mine.Published(title: "Soon")).Gallery;
            var later = (await mine.Published(title: "Later")).Gallery;
            var closed = (await mine.Published(title: "Closed")).Gallery;
            var open = (await mine.Published(title: "Open")).Gallery;
            var draft = await mine.Create("Draft");
            await mine.Create("Another draft");
            var archived = (await mine.Published(title: "Archived")).Gallery;
            await mine.SetStatus(archived.Id, "archived");
            var gone = (await mine.Published(title: "Gone")).Gallery;
            await Closes(mine, gone.Id, Now.AddDays(2));
            await mine.Delete(gone.Id);

            await Closes(mine, soon.Id, Now.AddDays(6));
            await Closes(mine, later.Id, Now.AddDays(8));
            await Closes(mine, closed.Id, Now.AddDays(-1));
            await Closes(mine, draft.Id, Now.AddDays(2));
            await Closes(mine, archived.Id, Now.AddDays(2));

            var galleries = (await Summary(mine, Every)).Galleries!;

            Assert.Equal(4, galleries.Published);
            Assert.Equal(2, galleries.Drafts);
            Assert.Equal(1, galleries.ClosingSoon);
            Assert.True(open.ExpiresAt is null || open.ExpiresAt > Now.AddDays(7), "A new gallery doesn't close within the week");
        }

        [Fact]
        public async Task Comments_to_answer_are_every_gallerys_open_conversations_added_up()
        {
            var (first, photo) = await mine.Published(title: "First");
            var (second, other) = await mine.Published(title: "Second");
            var (gone, gonePhoto) = await mine.Published(title: "Gone");

            await AddComment(mine, first.Id, photo.MediaId);
            await AddComment(mine, first.Id, photo.MediaId);
            await AddComment(mine, second.Id, other.MediaId);
            // Marked done, a reply, and a conversation on a photo that has since been deleted
            await AddComment(mine, second.Id, other.MediaId, resolved: true);
            await AddComment(mine, second.Id, other.MediaId, parent: Guid.NewGuid());
            await AddComment(mine, second.Id, Guid.NewGuid());
            // In a gallery that was deleted
            await AddComment(mine, gone.Id, gonePhoto.MediaId);
            await mine.Delete(gone.Id);

            Assert.Equal(3, (await Summary(mine, Every)).Galleries!.OpenComments);
            // The same as each gallery's own count
            Assert.Equal(2, (await mine.ProofingCounts(first.Id)).OpenComments);
            Assert.Equal(1, (await mine.ProofingCounts(second.Id)).OpenComments);
        }

        [Fact]
        public async Task Lists_sent_in_the_last_two_weeks_are_counted()
        {
            var (gallery, _) = await mine.Published();
            await AddList(mine, gallery.Id, Now.AddDays(-3));
            await AddList(mine, gallery.Id, Now.AddDays(-13));
            await AddList(mine, gallery.Id, Now.AddDays(-20));
            await AddList(mine, gallery.Id, null);

            Assert.Equal(2, (await Summary(mine, Every)).Galleries!.ListsSent);
        }

        [Fact]
        public async Task Views_are_the_last_thirty_days_as_the_activity_page_counts_them()
        {
            var (gallery, _) = await mine.Published();
            var today = DateOnly.FromDateTime(Now.UtcDateTime);
            await AddViews(mine, gallery.Id, today, 12);
            await AddViews(mine, gallery.Id, today.AddDays(-29), 10);
            await AddViews(mine, gallery.Id, today.AddDays(-30), 100);

            var summary = await Summary(mine, Every);

            Assert.Equal(22, summary.Galleries!.Views);
            Assert.Equal((await mine.SiteStats(30)).Totals.Views, summary.Galleries.Views);
        }

        // ---- The checklist

        [Fact]
        public async Task The_home_photos_are_done_when_every_home_image_has_a_photo_that_still_exists()
        {
            Assert.False(Done(await Summary(mine, Every), HomeChecklistKeys.HomePhotos));

            var hero = await AddPhoto(mine, "weddings");
            await Place(mine, "home-hero", hero.PhotoId);
            // A spot elsewhere on the site doesn't count towards the home page
            await Place(mine, "portfolio-cover-weddings", hero.PhotoId);
            Assert.False(Done(await Summary(mine, Every), HomeChecklistKeys.HomePhotos));

            var about = await AddPhoto(mine, "families");
            await Place(mine, "home-about", about.PhotoId);
            Assert.True(Done(await Summary(mine, Every), HomeChecklistKeys.HomePhotos));

            about.IsDeleted = true;
            await mine.Context.SaveChangesAsync();
            Assert.False(Done(await Summary(mine, Every), HomeChecklistKeys.HomePhotos));
        }

        [Fact]
        public async Task The_about_text_is_done_once_visitors_see_the_owners_own_words()
        {
            Assert.False(Done(await Summary(mine), HomeChecklistKeys.About));

            // The template's own words, published, are not the owner's
            await Publish(mine, 1, new Dictionary<string, string> { ["about.body"] = "A few words about you." });
            Assert.False(Done(await Summary(mine), HomeChecklistKeys.About));

            // Only the heading changed
            await Publish(mine, 2, new Dictionary<string, string> { ["about.heading"] = "Hi there" });
            Assert.False(Done(await Summary(mine), HomeChecklistKeys.About));

            await Publish(mine, 3, new Dictionary<string, string> { ["about.body"] = "I photograph weddings on the coast." });
            Assert.True(Done(await Summary(mine), HomeChecklistKeys.About));

            // A draft is on nobody's screen: what was published last is what counts
            mine.Context.SiteContentDrafts.Add(new SiteContentDraft { Json = Content([]).ToJson(), TemplateKey = "classic", TemplateVersion = 1 });
            await mine.Context.SaveChangesAsync();
            Assert.True(Done(await Summary(mine), HomeChecklistKeys.About));
        }

        [Fact]
        public async Task The_calendar_is_done_once_google_calendar_is_connected()
        {
            Assert.False(Done(await Summary(mine, Every), HomeChecklistKeys.Calendar));

            await Connect(mine, refreshToken: null);
            Assert.False(Done(await Summary(mine, Every), HomeChecklistKeys.Calendar));

            await Connect(mine, refreshToken: "refresh");
            Assert.True(Done(await Summary(mine, Every), HomeChecklistKeys.Calendar));
        }

        [Fact]
        public async Task Availability_is_done_once_the_owner_has_saved_the_hours_and_not_by_saving_deposits()
        {
            Assert.False(Done(await Summary(mine, Every), HomeChecklistKeys.Availability));

            var row = new TenantSetting { Section = BookingSettings.SectionName, Json = """{"DepositMode":"AfterApproval","DepositCents":5000}""" };
            mine.Context.TenantSettings.Add(row);
            await mine.Context.SaveChangesAsync();
            Assert.False(Done(await Summary(mine, Every), HomeChecklistKeys.Availability));

            row.Json = """{"DepositMode":"AfterApproval","Days":["Saturday"],"StartWindows":[{"Start":"09:00","End":"11:00"}],"MaxSessionsPerDay":1}""";
            await mine.Context.SaveChangesAsync();
            Assert.True(Done(await Summary(mine, Every), HomeChecklistKeys.Availability));

            // Settings that can't be read are not a reason for Home to fail
            row.Json = "not json";
            await mine.Context.SaveChangesAsync();
            Assert.False(Done(await Summary(mine, Every), HomeChecklistKeys.Availability));
        }

        [Fact]
        public async Task The_first_gallery_is_done_once_one_is_published_and_someone_invited()
        {
            var draft = await mine.Create("Draft");
            await mine.AddActivity(draft.Id, ClientGalleryActivityKinds.Invited);
            Assert.False(Done(await Summary(mine, Every), HomeChecklistKeys.FirstGallery));

            var (published, _) = await mine.Published();
            await mine.AddActivity(published.Id, ClientGalleryActivityKinds.Registered);
            Assert.False(Done(await Summary(mine, Every), HomeChecklistKeys.FirstGallery));

            await mine.AddActivity(published.Id, ClientGalleryActivityKinds.Invited);
            Assert.True(Done(await Summary(mine, Every), HomeChecklistKeys.FirstGallery));
        }

        [Fact]
        public async Task A_session_counts_once_it_can_be_booked_and_isnt_a_sample()
        {
            var session = await AddSession(mine);
            session.IsSample = true;
            await mine.Context.SaveChangesAsync();
            Assert.False(Done(await Summary(mine, Every), HomeChecklistKeys.BookableSession));

            (session.IsSample, session.IsBookable) = (false, false);
            await mine.Context.SaveChangesAsync();
            Assert.False(Done(await Summary(mine, Every), HomeChecklistKeys.BookableSession));

            session.IsBookable = true;
            await mine.Context.SaveChangesAsync();
            Assert.True(Done(await Summary(mine, Every), HomeChecklistKeys.BookableSession));
        }

        // ---- Keeping sites apart

        [Fact]
        public async Task Another_sites_rows_never_count_in_this_sites_summary()
        {
            await Everything(theirs);

            var summary = await Summary(mine, Every, Deposits(mine, BookingDepositModes.AfterApproval));

            Assert.Equal(new HomeWebsiteModel(0, 0, 0, 0), summary.Website);
            Assert.Equal(new HomeBookingsModel(0, 0), summary.Bookings);
            Assert.Equal(new HomeGalleriesModel(0, 0, 0, 0, 0, 0), summary.Galleries);
            Assert.All(summary.Checklist.Where(i => i.Key != HomeChecklistKeys.Template), item => Assert.False(item.Done, item.Key));

            // And theirs has everything, so the rows were there to be counted
            var theirSummary = await Summary(theirs, Every, Deposits(theirs, BookingDepositModes.AfterApproval));
            Assert.Equal(new HomeWebsiteModel(1, 1, 1, 0), theirSummary.Website);
            Assert.Equal(new HomeBookingsModel(1, 1), theirSummary.Bookings);
            Assert.Equal(new HomeGalleriesModel(1, 0, 1, 1, 1, 5), theirSummary.Galleries);
            Assert.All(theirSummary.Checklist, item => Assert.True(item.Done, item.Key));
        }

        // ---- Helpers

        /// <summary>One of everything Home counts or checks, all of it done</summary>
        internal static async Task Everything(GalleryKit kit)
        {
            var now = kit.World.Clock.GetUtcNow();
            await AddStory(kit, StoryStatus.Published);
            var photo = await AddPhoto(kit, "weddings");
            await Place(kit, "home-hero", photo.PhotoId);
            await Place(kit, "home-about", photo.PhotoId);
            await Publish(kit, 1, new Dictionary<string, string> { ["about.body"] = "Their own words." });
            await Connect(kit, "refresh");
            kit.Context.TenantSettings.Add(new TenantSetting { Section = BookingSettings.SectionName, Json = """{"StartWindows":[]}""" });
            await kit.Context.SaveChangesAsync();
            await AddSession(kit);
            await AddBooking(kit, now.AddDays(2), SessionBookingStatuses.AwaitingDeposit);

            var (gallery, media) = await kit.Published(title: "Theirs");
            await Closes(kit, gallery.Id, now.AddDays(3));
            await AddComment(kit, gallery.Id, media.MediaId);
            await AddList(kit, gallery.Id, now.AddDays(-1));
            await AddViews(kit, gallery.Id, DateOnly.FromDateTime(now.UtcDateTime), 5);
            await kit.AddActivity(gallery.Id, ClientGalleryActivityKinds.Invited);
        }

        private static async Task<ProductSession> AddSession(GalleryKit kit)
        {
            var product = new Product { Name = "Portraits", SerialNumber = "portraits", Description = "An hour", Grade = "", Code = "", Sku = "", LookupCode = "", ProductTypeId = (int)ProductTypes.Session, PriceTypeId = (int)PriceTypes.Fixed,
                UnitTypeId = (int)UnitTypes.Quantity,
                Merchant = new Merchant { MerchantIdentifier = $"home-{Guid.NewGuid():N}", Name = "Test", Description = "Test", WebsiteUrl = "https://example.com", MerchantTypeId = (int)MerchantTypes.Portfolio } };
            kit.Context.Products.Add(product);
            await kit.Context.SaveChangesAsync();
            var session = new ProductSession { ProductId = product.ProductId, DurationMinutes = 60, Collection = "Portraits", Location = "", IsBookable = true };
            kit.Context.ProductSessions.Add(session);
            await kit.Context.SaveChangesAsync();
            return session;
        }

        /// <summary>The tenant each kit acts as, for the handler to be given the same one</summary>
        private readonly Dictionary<GalleryKit, IMultiTenantContextAccessor<ElysianTenantInfo>> accessors = [];

        private GalleryKit Kit(ElysianTenantInfo tenant)
        {
            var (context, accessor) = host.AsTenant(tenant);
            var kit = new GalleryKit(context, accessor, world);
            accessors[kit] = accessor;
            return kit;
        }

        private IMultiTenantContextAccessor<ElysianTenantInfo> Accessor(GalleryKit kit) => accessors[kit];

        private Task<HomeSummaryModel> Summary(GalleryKit kit, string[]? modules = null, Deposits? deposits = null, PaymentConnections? connections = null) =>
            Handler(kit.Context, Accessor(kit), cache, catalog, world.Clock, modules ?? [], deposits, connections).Handle(new GetHomeSummaryQuery(), default);

        internal static GetHomeSummaryQueryHandler Handler(ElysianContext context, IMultiTenantContextAccessor<ElysianTenantInfo> accessor, IMemoryCache cache,
            SiteTemplateCatalog catalog, TimeProvider clock, string[] modules, Deposits? deposits = null, PaymentConnections? connections = null)
        {
            var active = new Mock<ITenantModuleService>();
            active.Setup(m => m.GetActiveModulesAsync(It.IsAny<CancellationToken>()))
                .ReturnsAsync(modules.ToHashSet(StringComparer.OrdinalIgnoreCase));
            var manifests = new SiteManifestReader(context, accessor, cache, Options.Create(new TenantSettingsOptions()), catalog);
            return new GetHomeSummaryQueryHandler(context, active.Object, manifests, accessor, clock, catalog, deposits, connections);
        }

        private Deposits Deposits(GalleryKit kit, string mode) => Deposits(kit.Context, Accessor(kit), world.Clock, mode);

        /// <summary>A site offered payments and live, with deposits set to <paramref name="mode"/></summary>
        internal static Deposits Deposits(ElysianContext context, IMultiTenantContextAccessor<ElysianTenantInfo> accessor, TimeProvider clock, string mode)
        {
            var tenant = accessor.MultiTenantContext.TenantInfo!.Identifier!;
            var stripe = new StripeSettings { SecretKey = "sk_test_placeholder", AdminAppUrl = "https://manage.example.com", Tenants = tenant };
            var connections = new PaymentConnections(context, new FakePaymentGateway(), Options.Create(stripe), accessor, clock);
            return new Deposits(connections, new FixedTenantSettings<BookingSettings>(new BookingSettings { DepositMode = mode, DepositCents = 5000 }));
        }

        private static bool Done(HomeSummaryModel summary, string key) => Assert.Single(summary.Checklist, i => i.Key == key).Done;

        internal static async Task<Photo> AddPhoto(GalleryKit kit, string category, Guid? story = null)
        {
            var photo = new Photo
            {
                PhotoId = Guid.NewGuid(), Category = category, StoryId = story, OriginalFileName = "DSC_0001.jpg",
                OriginalBlobName = $"photos/{kit.Tenant}/{Guid.NewGuid()}/original.jpg", Status = PhotoStatus.Ready,
            };
            kit.Context.Photos.Add(photo);
            await kit.Context.SaveChangesAsync();
            return photo;
        }

        internal static async Task<Guid> AddStory(GalleryKit kit, StoryStatus status)
        {
            var story = new Story { StoryId = Guid.NewGuid(), Slug = Guid.NewGuid().ToString("N"), Category = "weddings", Title = "A wedding", Status = status };
            kit.Context.Stories.Add(story);
            await kit.Context.SaveChangesAsync();
            return story.StoryId;
        }

        internal static async Task<Testimonial> AddTestimonial(GalleryKit kit, string status)
        {
            var testimonial = new Testimonial
            {
                TestimonialId = Guid.NewGuid(), Quote = "Lovely.", Name = "Ana", Status = status,
                Source = status == TestimonialStatuses.Waiting ? TestimonialSources.Client : TestimonialSources.Owner,
            };
            kit.Context.Testimonials.Add(testimonial);
            await kit.Context.SaveChangesAsync();
            return testimonial;
        }

        internal static async Task Place(GalleryKit kit, string key, Guid photoId)
        {
            kit.Context.Placements.Add(new Placement { Key = key, PhotoId = photoId });
            await kit.Context.SaveChangesAsync();
        }

        private static SiteContentDocument Content(Dictionary<string, string> text) =>
            new SiteContentDocument { Theme = new SiteContentTheme("paper", null, "sans"), Text = text }.Normalize();

        internal static async Task Publish(GalleryKit kit, int version, Dictionary<string, string> text)
        {
            kit.Context.SiteContentVersions.Add(new SiteContentVersion { Version = version, Json = Content(text).ToJson(), TemplateKey = "classic", TemplateVersion = 1 });
            await kit.Context.SaveChangesAsync();
        }

        internal static async Task Connect(GalleryKit kit, string? refreshToken)
        {
            kit.Context.OAuthTokens.Add(new OAuthToken
            {
                OAuthProvider = OAuthProviders.Google, AccessToken = string.Empty, TokenType = "Bearer", Scope = "calendar", UserId = $"owner-{Guid.NewGuid():N}@example.com",
                RefreshToken = refreshToken, CreatedAt = DateTime.UtcNow,
            });
            await kit.Context.SaveChangesAsync();
        }

        internal static async Task AddBooking(GalleryKit kit, DateTimeOffset start, string status)
        {
            kit.Context.SessionBookings.Add(new SessionBooking
            {
                SessionBookingId = Guid.NewGuid(), ProductId = 1, SessionSlug = "family", SessionName = "Family session", DurationMinutes = 60,
                Start = start, End = start.AddHours(1), ClientName = "Dana Castillo", ClientEmail = "dana@example.com", Status = status,
                CalendarEventId = Guid.NewGuid().ToString("N"),
            });
            await kit.Context.SaveChangesAsync();
        }

        internal static async Task Closes(GalleryKit kit, Guid galleryId, DateTimeOffset at)
        {
            var gallery = await kit.Context.ClientGalleries.SingleAsync(g => g.GalleryId == galleryId);
            gallery.ExpiresAt = at;
            await kit.Context.SaveChangesAsync();
        }

        internal static async Task AddComment(GalleryKit kit, Guid galleryId, Guid mediaId, bool resolved = false, Guid? parent = null)
        {
            kit.Context.ClientGalleryComments.Add(new ClientGalleryComment
            {
                CommentId = Guid.NewGuid(), GalleryId = galleryId, MediaId = mediaId, ThreadVisitorId = Guid.NewGuid(), ParentId = parent,
                AuthorName = "Ann", Email = "ann@example.com", Text = "Can this one be brighter?", ResolvedAt = resolved ? kit.World.Clock.GetUtcNow() : null,
            });
            await kit.Context.SaveChangesAsync();
        }

        internal static async Task AddList(GalleryKit kit, Guid galleryId, DateTimeOffset? sentAt)
        {
            kit.Context.ClientGalleryFavoriteLists.Add(new ClientGalleryFavoriteList
            {
                ListId = Guid.NewGuid(), GalleryId = galleryId, VisitorId = Guid.NewGuid(), Name = ClientGalleryFavoriteList.DefaultName, IsDefault = true, SubmittedAt = sentAt,
            });
            await kit.Context.SaveChangesAsync();
        }

        internal static async Task AddViews(GalleryKit kit, Guid galleryId, DateOnly day, int views)
        {
            kit.Context.ClientGalleryDailyStats.Add(new ClientGalleryDailyStat { GalleryId = galleryId, Day = day, Views = views, Visitors = 1 });
            await kit.Context.SaveChangesAsync();
        }
    }
}
