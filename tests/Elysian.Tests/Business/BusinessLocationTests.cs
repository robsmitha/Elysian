using System.Reflection;
using System.Text.Json;
using Elysian.Application.Behaviors;
using Elysian.Application.Exceptions;
using Elysian.Application.Features.Business;
using Elysian.Application.Features.SiteContent;
using Elysian.Application.Features.Sites.Queries;
using Elysian.Application.Features.Testimonials;
using Elysian.Application.Interfaces;
using Elysian.Domain.Data;
using Elysian.Domain.Platforms;
using Elysian.Domain.Security;
using Elysian.Infrastructure.Context;
using Finbuckle.MultiTenant.Abstractions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace Elysian.Tests.Business
{
    /// <summary>
    /// A local business's locations: added, filled in, shown and hidden, and published to the edge beside the
    /// content, each site's own and nobody else's
    /// </summary>
    public class BusinessLocationTests : IDisposable
    {
        // A Thursday, 10 in the morning in New York
        private static readonly DateTimeOffset Now = new(2026, 12, 24, 15, 0, 0, TimeSpan.Zero);
        private static readonly ElysianTenantInfo Site = TestHost.Tenant with { Platform = PlatformNames.Shop, Runtime = RuntimeNames.Cloud, TemplateKey = "counter", TemplateVersion = 1 };
        private const string LiveContent = """{"theme":{"palette":"paper","accent":null,"font":"sans"},"text":{"home.heading":"Hello"},"links":{},"categories":[]}""";

        private readonly TestHost host = new();
        private readonly PlatformContext platform;
        private readonly Edge edge = new();
        private readonly TimeProvider clock = new Clock();

        private sealed class Clock : TimeProvider
        {
            public override DateTimeOffset GetUtcNow() => Now;
        }

        public BusinessLocationTests()
        {
            platform = new PlatformContext(new DbContextOptionsBuilder<PlatformContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
            platform.Tenants.Add(Site with { });
            platform.SaveChanges();
            host.Context.SiteContentVersions.Add(new SiteContentVersion { Version = 1, Json = LiveContent, TemplateKey = "counter", TemplateVersion = 1 });
            host.Context.SaveChanges();
        }

        public void Dispose()
        {
            host.Dispose();
            platform.Dispose();
        }

        [Fact]
        public void Every_request_needs_the_business_module_and_a_policy()
        {
            var requests = typeof(GetBusinessLocationsQuery).Assembly.GetTypes()
                .Where(t => t.Namespace == "Elysian.Application.Features.Business"
                    && t.GetInterfaces().Any(i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(MediatR.IRequest<>)))
                .ToList();

            Assert.NotEmpty(requests);
            Assert.All(requests, r => Assert.Equal(ModuleNames.Business, RequestModules.For(r)));
            // Nothing a visitor's page asks for: locations reach a page from the edge, never from here
            Assert.All(requests.Where(r => r.Name.StartsWith("Get")), r => Assert.Equal(PolicyNames.SiteRead, r.GetCustomAttribute<AuthorizeAttribute>()?.Policy));
            Assert.All(requests.Where(r => !r.Name.StartsWith("Get")), r => Assert.Equal(PolicyNames.SiteWrite, r.GetCustomAttribute<AuthorizeAttribute>()?.Policy));
        }

        [Fact]
        public async Task A_site_with_no_locations_publishes_what_it_always_did()
        {
            Assert.Same(LiveContent, PublishedBusinesses.WithBusiness(LiveContent, PublishedBusiness.None));
            Assert.Same(LiveContent, await host.Context.WithExtrasAsync(LiveContent, CancellationToken.None));
            Assert.Empty(edge.Calls);
        }

        [Fact]
        public async Task A_sites_first_location_is_shown_at_once_and_a_later_one_starts_hidden()
        {
            var first = await CreateAsync("  Main   Street ");
            var second = await CreateAsync("Main Street");

            Assert.Equal(("Main Street", "main-street", false, true), (first.Name, first.Slug, first.Hidden, first.Only));
            Assert.Equal(("main-street-2", true, false), (second.Slug, second.Hidden, second.Only));
            Assert.Equal(("America/New_York", "US"), (first.TimeZone, first.Address.Country));
            Assert.Empty(first.Hours);
            Assert.Same(BusinessLocations.Options, first.Options);
            Assert.True(first.OnSite);

            // The first went to the edge with the content that names it; the hidden one changed nothing there
            Assert.Equal(["business:2", "write:2", "point:2"], edge.Calls);
            var content = JsonDocument.Parse(edge.Written[2]).RootElement.GetProperty("business");
            Assert.Equal(1, content.GetProperty("locations").GetInt32());
            Assert.Equal(16, content.GetProperty("rev").GetString()!.Length);

            var list = await ListAsync();
            Assert.Equal(["Main Street", "Main Street"], list.Items.Select(i => i.Name));
            Assert.Equal(BusinessLocation.MaxPerSite, list.Most);
        }

        [Fact]
        public async Task A_site_holds_only_so_many_locations()
        {
            for (var i = 0; i < BusinessLocation.MaxPerSite; i++)
            {
                host.Context.BusinessLocations.Add(Row($"l-{i}", i));
            }
            await host.Context.SaveChangesAsync();

            Assert.Equal(BusinessLocations.TooMany, (await Assert.ThrowsAsync<ConflictException>(() => CreateAsync("One more"))).Message);
        }

        [Fact]
        public async Task Saving_a_locations_details_puts_them_on_the_site_as_typed_and_cleaned()
        {
            var location = await CreateAsync("Main Street");
            edge.Calls.Clear();

            var saved = await UpdateAsync(location.Id, new UpdateBusinessLocationCommand(location.Id, "Main  Street Bakery", "downtown",
                new BusinessAddressModel(" 12 Main St ", null, "Winter Park", "FL", "32789", "us"), " (407) 555-0134 ", " Hello@Example.com ",
                "america/chicago", "Deliveries across  Winter Park", "Parking is behind\r\n\r\n\r\nthe building."));

            Assert.Equal(("Main Street Bakery", "downtown", "(407) 555-0134", "hello@example.com", "America/Chicago"),
                (saved.Name, saved.Slug, saved.Phone, saved.Email, saved.TimeZone));
            Assert.Equal(new BusinessAddressModel("12 Main St", null, "Winter Park", "FL", "32789", "US"), saved.Address);
            Assert.Equal(("Deliveries across Winter Park", "Parking is behind\n\nthe building."), (saved.ServiceArea, saved.Note));
            Assert.True(saved.OnSite);

            var published = JsonDocument.Parse(edge.Business[3]).RootElement.GetProperty("locations")[0];
            Assert.Equal("downtown", published.GetProperty("slug").GetString());
            Assert.Equal("12 Main St", published.GetProperty("line1").GetString());
            Assert.Equal("(407) 555-0134", published.GetProperty("phone").GetString());
            Assert.Equal(location.Id, published.GetProperty("id").GetGuid());
            // Nothing that is empty is written at all
            Assert.False(published.TryGetProperty("line2", out _));
        }

        [Theory]
        [InlineData("(407) 555-0134", true)]
        [InlineData("407.555.0134 x12", true)]
        [InlineData("+1 407 555 0134", true)]
        [InlineData("555-01", false)]
        [InlineData("call me maybe", false)]
        [InlineData("<script>4075550134</script>", false)]
        public void A_phone_number_is_digits_and_what_people_put_between_them(string phone, bool valid)
        {
            Assert.Equal(valid, BusinessLocations.IsPhone(phone));
            var result = new UpdateBusinessLocationCommandValidator().Validate(new UpdateBusinessLocationCommand(Guid.NewGuid(), "Main", null, null, phone, null,
                "America/New_York", null, null));
            Assert.Equal(valid, result.IsValid);
        }

        [Fact]
        public void A_locations_details_are_checked_before_anything_is_saved()
        {
            var validator = new UpdateBusinessLocationCommandValidator();
            UpdateBusinessLocationCommand With(string? name = "Main", string? slug = null, string? email = null, string? zone = "America/New_York", string? country = null) =>
                new(Guid.NewGuid(), name, slug, new BusinessAddressModel(null, null, null, null, null, country), null, email, zone, null, null);

            Assert.True(validator.Validate(With()).IsValid);
            Assert.False(validator.Validate(With(name: " ")).IsValid);
            Assert.False(validator.Validate(With(name: new string('a', BusinessLocation.MaxNameLength + 1))).IsValid);
            Assert.False(validator.Validate(With(slug: "Main Street")).IsValid);
            Assert.False(validator.Validate(With(email: "not an email")).IsValid);
            Assert.False(validator.Validate(With(zone: "Mars/Olympus")).IsValid);
            Assert.False(validator.Validate(With(country: "CA")).IsValid);
        }

        [Fact]
        public async Task Two_locations_cannot_share_an_address_on_the_site()
        {
            var first = await CreateAsync("Main Street");
            var second = await CreateAsync("Mill Road");

            var command = new UpdateBusinessLocationCommand(second.Id, second.Name, first.Slug, null, null, null, second.TimeZone, null, null);
            Assert.Equal(BusinessLocations.SlugTaken, (await Assert.ThrowsAsync<ConflictException>(() => UpdateAsync(second.Id, command))).Message);
        }

        [Fact]
        public async Task Hours_are_kept_in_order_and_a_date_that_has_passed_is_dropped()
        {
            var location = await CreateAsync("Main Street");
            edge.Calls.Clear();

            var saved = await HoursAsync(location.Id,
                [new HoursWindow(2, "14:00", "18:00"), new HoursWindow(1, "9:00".PadLeft(5, '0'), "17:00"), new HoursWindow(2, "09:00", "12:00"), new HoursWindow(6, "08:00", "24:00")],
                [new SpecialDay("2026-12-25", true, [new DayWindow("09:00", "10:00")], " Christmas Day "), new SpecialDay("2026-12-01", true),
                    new SpecialDay("2026-12-24", false, [new DayWindow("09:00", "13:00")])]);

            Assert.Equal([new HoursWindow(1, "09:00", "17:00"), new HoursWindow(2, "09:00", "12:00"), new HoursWindow(2, "14:00", "18:00"), new HoursWindow(6, "08:00", "24:00")],
                saved.Hours);
            // Today counts as still to come; the first of the month has gone. A closed day keeps no hours.
            Assert.Equal(["2026-12-24", "2026-12-25"], saved.SpecialDays.Select(d => d.Date));
            Assert.Equal((true, null, "Christmas Day"), (saved.SpecialDays[1].Closed, saved.SpecialDays[1].Windows, saved.SpecialDays[1].Note));

            var published = JsonDocument.Parse(edge.Business[3]).RootElement.GetProperty("locations")[0];
            Assert.Equal(4, published.GetProperty("hours").GetArrayLength());
            Assert.Equal(2, published.GetProperty("specialDays").GetArrayLength());

            // The same hours saved again change nothing on the site: no new version is made
            edge.Calls.Clear();
            await HoursAsync(location.Id, saved.Hours, saved.SpecialDays);
            Assert.Empty(edge.Calls);
        }

        [Fact]
        public async Task Hours_that_make_no_sense_are_refused_with_words_for_the_owner()
        {
            var validator = new SaveBusinessHoursCommandValidator();
            string? Problem(IReadOnlyList<HoursWindow>? hours = null, IReadOnlyList<SpecialDay>? days = null) =>
                validator.Validate(new SaveBusinessHoursCommand(Guid.NewGuid(), hours, days)).Errors.FirstOrDefault()?.ErrorMessage;

            Assert.Null(Problem());
            Assert.Null(Problem([new HoursWindow(0, "00:00", "24:00")]));
            Assert.Contains("closing time must be after opening time", Problem([new HoursWindow(1, "17:00", "09:00")]));
            Assert.Contains("Monday has hours that overlap", Problem([new HoursWindow(1, "09:00", "13:00"), new HoursWindow(1, "12:00", "17:00")]));
            Assert.Contains("as times", Problem([new HoursWindow(1, "nine", "17:00")]));
            Assert.Contains("as times", Problem([new HoursWindow(1, "24:00", "24:00")]));
            Assert.Contains("day of the week", Problem([new HoursWindow(7, "09:00", "17:00")]));
            Assert.Contains("up to 3", Problem([.. Enumerable.Range(0, 4).Select(i => new HoursWindow(1, $"{8 + i * 2:00}:00", $"{9 + i * 2:00}:00"))]));
            Assert.Contains("Choose a date", Problem(days: [new SpecialDay("Christmas", true)]));
            Assert.Contains("listed twice", Problem(days: [new SpecialDay("2027-01-01", true), new SpecialDay("2027-01-01", true)]));
            Assert.Contains("say when it is open", Problem(days: [new SpecialDay("2027-01-01", false)]));
            Assert.Contains("up to 60", Problem(days: [.. Enumerable.Range(0, 61).Select(i => new SpecialDay(new DateOnly(2027, 1, 1).AddDays(i).ToString("yyyy-MM-dd"), true))]));

            // And nothing is saved by a handler that was never reached: the row is as it was
            var location = await CreateAsync("Main Street");
            Assert.Empty((await GetAsync(location.Id)).Hours);
        }

        [Fact]
        public async Task A_site_always_keeps_a_location_and_always_shows_one()
        {
            var first = await CreateAsync("Main Street");
            Assert.Equal(BusinessLocations.LastOne, (await Assert.ThrowsAsync<ConflictException>(() => DeleteAsync(first.Id))).Message);
            Assert.Equal(BusinessLocations.LastShown, (await Assert.ThrowsAsync<ConflictException>(() => HideAsync(first.Id, true))).Message);

            var second = await CreateAsync("Mill Road");
            // The second is hidden, so the first is still the only one shown
            Assert.Equal(BusinessLocations.LastShown, (await Assert.ThrowsAsync<ConflictException>(() => HideAsync(first.Id, true))).Message);
            Assert.Equal(BusinessLocations.LastShown, (await Assert.ThrowsAsync<ConflictException>(() => DeleteAsync(first.Id))).Message);

            Assert.False((await HideAsync(second.Id, false)).Hidden);
            var left = await DeleteAsync(first.Id);
            Assert.Equal(["Mill Road"], left.Items.Select(i => i.Name));

            // Its address on the site is free again
            Assert.Equal("main-street", (await CreateAsync("Main Street")).Slug);
            var published = await host.Context.PublishedBusinessAsync(CancellationToken.None);
            Assert.Equal(["mill-road"], published.Locations.Select(l => l.Slug));
        }

        [Fact]
        public async Task Something_that_hangs_on_a_location_can_stop_it_being_deleted()
        {
            var first = await CreateAsync("Main Street");
            var second = await CreateAsync("Mill Road");
            await HideAsync(second.Id, false);
            var guard = new Mock<IBusinessLocationGuard>();
            guard.Setup(g => g.BlocksDeleteAsync(It.Is<BusinessLocation>(l => l.BusinessLocationId == first.Id), It.IsAny<CancellationToken>()))
                .ReturnsAsync("This location has orders that haven't been collected.");

            var refused = await Assert.ThrowsAsync<ConflictException>(() =>
                new DeleteBusinessLocationCommandHandler(host.Context, Reader(), [guard.Object]).Handle(new DeleteBusinessLocationCommand(first.Id), CancellationToken.None));

            Assert.Equal("This location has orders that haven't been collected.", refused.Message);
            Assert.Equal(2, (await ListAsync()).Items.Count);
        }

        [Fact]
        public async Task The_order_of_locations_is_the_order_the_site_lists_them_in()
        {
            var a = await CreateAsync("Alpha");
            var b = await CreateAsync("Beta");
            await HideAsync(b.Id, false);

            var reordered = await new ReorderBusinessLocationsCommandHandler(host.Context, Reader()).Handle(new ReorderBusinessLocationsCommand([b.Id, a.Id]), CancellationToken.None);

            Assert.Equal(["Beta", "Alpha"], reordered.Items.Select(i => i.Name));
            Assert.Equal(["beta", "alpha"], (await host.Context.PublishedBusinessAsync(CancellationToken.None)).Locations.Select(l => l.Slug));
            await Assert.ThrowsAsync<ConflictException>(() =>
                new ReorderBusinessLocationsCommandHandler(host.Context, Reader()).Handle(new ReorderBusinessLocationsCommand([a.Id]), CancellationToken.None));
        }

        [Fact]
        public async Task The_list_says_whether_each_location_is_open_this_minute_on_its_own_clock()
        {
            var east = await CreateAsync("East");
            // Thursday 10:00 in New York is Thursday 07:00 in Los Angeles
            await HoursAsync(east.Id, [new HoursWindow(4, "09:00", "17:00")], null);
            var west = await CreateAsync("West");
            await UpdateAsync(west.Id, new UpdateBusinessLocationCommand(west.Id, "West", null, null, null, null, "America/Los_Angeles", null, null));
            await HoursAsync(west.Id, [new HoursWindow(4, "09:00", "17:00")], null);

            var list = await ListAsync();

            Assert.Equal([("East", true, true), ("West", false, true)], list.Items.Select(i => (i.Name, i.OpenNow, i.HasHours)));
        }

        [Fact]
        public async Task One_site_never_sees_or_changes_anothers_locations()
        {
            var mine = await CreateAsync("Main Street");
            var (theirs, _) = host.AsTenant(new ElysianTenantInfo { Id = "tenant-2", Identifier = "other", Name = "Other", Platform = PlatformNames.Shop });
            var reader = new BusinessLocationReader(theirs, clock);

            Assert.Empty((await reader.ListAsync(null, CancellationToken.None)).Items);
            Assert.Empty((await theirs.PublishedBusinessAsync(CancellationToken.None)).Locations);
            Assert.Same(LiveContent, PublishedBusinesses.WithBusiness(LiveContent, await theirs.PublishedBusinessAsync(CancellationToken.None)));
            await Assert.ThrowsAsync<NotFoundException>(() => new GetBusinessLocationQueryHandler(theirs, reader).Handle(new GetBusinessLocationQuery(mine.Id), CancellationToken.None));
            await Assert.ThrowsAsync<NotFoundException>(() => new UpdateBusinessLocationCommandHandler(theirs, reader)
                .Handle(new UpdateBusinessLocationCommand(mine.Id, "Theirs now", null, null, null, null, "America/New_York", null, null), CancellationToken.None));
            await Assert.ThrowsAsync<NotFoundException>(() => new SaveBusinessHoursCommandHandler(theirs, reader, clock)
                .Handle(new SaveBusinessHoursCommand(mine.Id, [], []), CancellationToken.None));
            await Assert.ThrowsAsync<NotFoundException>(() => new SetBusinessLocationHiddenCommandHandler(theirs, reader)
                .Handle(new SetBusinessLocationHiddenCommand(mine.Id, true), CancellationToken.None));
            await Assert.ThrowsAsync<NotFoundException>(() => new DeleteBusinessLocationCommandHandler(theirs, reader, [])
                .Handle(new DeleteBusinessLocationCommand(mine.Id), CancellationToken.None));
            // Naming mine in a reorder of theirs is refused, and mine is where it was
            await Assert.ThrowsAsync<ConflictException>(() => new ReorderBusinessLocationsCommandHandler(theirs, reader)
                .Handle(new ReorderBusinessLocationsCommand([mine.Id]), CancellationToken.None));

            // The other site may use the same address on its own site: it is unique per site, not across them
            var theirOwn = await new CreateBusinessLocationCommandHandler(theirs, reader).Handle(new CreateBusinessLocationCommand("Main Street"), CancellationToken.None);
            Assert.Equal("main-street", theirOwn.Slug);
            Assert.Equal("Main Street", (await GetAsync(mine.Id)).Name);
            Assert.Single((await ListAsync()).Items);
        }

        [Fact]
        public async Task Home_asks_a_local_business_for_its_address_and_hours_and_no_other_kind_of_site()
        {
            using var cache = new Microsoft.Extensions.Caching.Memory.MemoryCache(new Microsoft.Extensions.Caching.Memory.MemoryCacheOptions());
            string[] modules = [ModuleNames.Business];
            async Task<bool?> StepAsync() => (await Elysian.Tests.Sites.HomeSummaryTests.Handler(host.Context, host.TenantAccessor, cache, new SiteTemplateCatalog(), clock, modules)
                    .Handle(new GetHomeSummaryQuery(), CancellationToken.None))
                .Checklist.FirstOrDefault(c => c.Key == HomeChecklistKeys.BusinessDetails)?.Done;

            Assert.False(await StepAsync());

            var location = await CreateAsync("Main Street");
            await UpdateAsync(location.Id, new UpdateBusinessLocationCommand(location.Id, "Main Street", null,
                new BusinessAddressModel("12 Main St", null, "Winter Park", "FL", "32789", null), null, null, "America/New_York", null, null));
            Assert.False(await StepAsync());
            await HoursAsync(location.Id, [new HoursWindow(1, "09:00", "17:00")], null);
            Assert.True(await StepAsync());

            // A photographer's site is never asked
            modules = [ModuleNames.Photos];
            Assert.Null(await StepAsync());
        }

        private BusinessLocation Row(string slug, int order) => new()
        {
            BusinessLocationId = Guid.NewGuid(), Slug = slug, Name = slug, TimeZone = "America/New_York", SortOrder = order,
        };

        private SiteExtrasPublisher Publisher()
        {
            var accessor = new Mock<IMultiTenantContextAccessor<ElysianTenantInfo>>();
            accessor.Setup(a => a.MultiTenantContext).Returns(() => new MultiTenantContext<ElysianTenantInfo>(Site));
            return new SiteExtrasPublisher(host.Context, platform, edge, accessor.Object, NullLogger<SiteExtrasPublisher>.Instance);
        }

        private BusinessLocationReader Reader() => new(host.Context, clock, Publisher());

        private Task<BusinessLocationsModel> ListAsync() => new GetBusinessLocationsQueryHandler(Reader()).Handle(new GetBusinessLocationsQuery(), CancellationToken.None);

        private Task<BusinessLocationModel> GetAsync(Guid id) => new GetBusinessLocationQueryHandler(host.Context, Reader()).Handle(new GetBusinessLocationQuery(id), CancellationToken.None);

        private Task<BusinessLocationModel> CreateAsync(string name) =>
            new CreateBusinessLocationCommandHandler(host.Context, Reader()).Handle(new CreateBusinessLocationCommand(name), CancellationToken.None);

        private Task<BusinessLocationModel> UpdateAsync(Guid id, UpdateBusinessLocationCommand command) =>
            new UpdateBusinessLocationCommandHandler(host.Context, Reader()).Handle(command with { Id = id }, CancellationToken.None);

        private Task<BusinessLocationModel> HoursAsync(Guid id, IReadOnlyList<HoursWindow>? hours, IReadOnlyList<SpecialDay>? days) =>
            new SaveBusinessHoursCommandHandler(host.Context, Reader(), clock).Handle(new SaveBusinessHoursCommand(id, hours, days), CancellationToken.None);

        private Task<BusinessLocationModel> HideAsync(Guid id, bool hidden) =>
            new SetBusinessLocationHiddenCommandHandler(host.Context, Reader()).Handle(new SetBusinessLocationHiddenCommand(id, hidden), CancellationToken.None);

        private Task<BusinessLocationsModel> DeleteAsync(Guid id) =>
            new DeleteBusinessLocationCommandHandler(host.Context, Reader(), []).Handle(new DeleteBusinessLocationCommand(id), CancellationToken.None);

        private sealed class Edge : ISiteContentEdge
        {
            public List<string> Calls { get; } = [];
            public Dictionary<int, string> Written { get; } = [];
            public Dictionary<int, string> Business { get; } = [];

            public Task WriteVersionAsync(string tenantIdentifier, int version, string templateKey, int templateVersion, string json, CancellationToken cancellationToken)
            {
                Calls.Add($"write:{version}");
                Written[version] = json;
                return Task.CompletedTask;
            }

            public Task WriteBusinessAsync(string tenantIdentifier, int version, string json, CancellationToken cancellationToken)
            {
                Calls.Add($"business:{version}");
                Business[version] = json;
                return Task.CompletedTask;
            }

            public Task PointToVersionAsync(string tenantIdentifier, int version, CancellationToken cancellationToken)
            {
                Calls.Add($"point:{version}");
                return Task.CompletedTask;
            }
        }
    }

    /// <summary>When a place is open, worked out from plain values</summary>
    public class BusinessHoursTests
    {
        private static readonly IReadOnlyList<HoursWindow> Week =
        [
            new(1, "09:00", "12:00"), new(1, "13:00", "17:00"), new(2, "09:00", "17:00"), new(6, "20:00", "24:00"),
        ];

        private static readonly IReadOnlyList<SpecialDay> Special =
        [
            new("2027-01-04", true, null, "Closed for a day"),
            new("2027-01-05", false, [new DayWindow("10:00", "14:00")]),
        ];

        [Theory]
        [InlineData("09:00", 540)]
        [InlineData("00:00", 0)]
        [InlineData("23:59", 1439)]
        [InlineData("24:00", 1440)]
        [InlineData("9:00", null)]
        [InlineData("25:00", null)]
        [InlineData("", null)]
        [InlineData(null, null)]
        public void A_time_is_hours_and_minutes_and_midnight_can_end_a_day(string? clock, int? minutes)
        {
            Assert.Equal(minutes, BusinessHours.Minutes(clock));
            if (minutes is { } value)
            {
                Assert.Equal(clock, BusinessHours.Clock(value));
            }
        }

        [Fact]
        public void A_days_hours_are_the_dates_own_when_it_has_them_and_the_weeks_otherwise()
        {
            // 2027-01-04 is a Monday
            Assert.Equal([new OpenSpan(540, 720), new OpenSpan(780, 1020)], BusinessHours.SpansOn(Week, [], new DateOnly(2027, 1, 4)));
            Assert.Empty(BusinessHours.SpansOn(Week, Special, new DateOnly(2027, 1, 4)));
            Assert.Equal([new OpenSpan(600, 840)], BusinessHours.SpansOn(Week, Special, new DateOnly(2027, 1, 5)));
            // A day the week says nothing about is closed
            Assert.Empty(BusinessHours.SpansOn(Week, Special, new DateOnly(2027, 1, 6)));
            Assert.Equal([new OpenSpan(1200, 1440)], BusinessHours.SpansOn(Week, Special, new DateOnly(2027, 1, 9)));
        }

        [Theory]
        [InlineData("2027-01-11T09:00:00", true)]
        [InlineData("2027-01-11T11:59:00", true)]
        [InlineData("2027-01-11T12:00:00", false)]
        [InlineData("2027-01-11T12:30:00", false)]
        [InlineData("2027-01-11T16:59:00", true)]
        [InlineData("2027-01-11T17:00:00", false)]
        [InlineData("2027-01-04T10:00:00", false)]
        [InlineData("2027-01-05T09:30:00", false)]
        [InlineData("2027-01-05T10:00:00", true)]
        [InlineData("2027-01-09T23:59:00", true)]
        [InlineData("2027-01-10T00:00:00", false)]
        public void Open_means_inside_one_of_the_days_stretches_and_closing_time_is_closed(string local, bool open)
        {
            Assert.Equal(open, BusinessHours.IsOpen(Week, Special, DateTime.Parse(local, System.Globalization.CultureInfo.InvariantCulture)));
        }

        [Fact]
        public void Hours_that_cannot_be_read_are_no_hours()
        {
            Assert.Empty(BusinessHours.ReadWeek(null));
            Assert.Empty(BusinessHours.ReadWeek("not json"));
            Assert.Empty(BusinessHours.ReadSpecial("{"));
            Assert.Null(BusinessHours.WeekJson([]));
            Assert.Null(BusinessHours.SpecialJson([]));
            // A stretch that was written wrongly by hand is left out, never thrown on
            Assert.Empty(BusinessHours.SpansOn([new HoursWindow(1, "x", "y"), new HoursWindow(1, "17:00", "09:00")], [], new DateOnly(2027, 1, 4)));

            var json = BusinessHours.WeekJson(Week)!;
            Assert.Equal(Week, BusinessHours.ReadWeek(json));
            Assert.Equal(Special.Select(d => d.Date), BusinessHours.ReadSpecial(BusinessHours.SpecialJson(Special)).Select(d => d.Date));
        }
    }
}
