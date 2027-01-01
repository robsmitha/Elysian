using System.Collections.Concurrent;
using Elysian.Application.Features.SiteContent;
using Elysian.Application.Features.Sites.Queries;
using Elysian.Domain.Constants;
using Elysian.Domain.Data;
using Elysian.Domain.Platforms;
using Elysian.Infrastructure.Context;
using Elysian.Infrastructure.Identity;
using Elysian.Infrastructure.Settings;
using Elysian.Tests.ClientGalleries;
using Finbuckle.MultiTenant;
using Finbuckle.MultiTenant.Abstractions;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;

namespace Elysian.Tests.Sites
{
    /// <summary>
    /// Home's summary against a real SQL Server: every count is a query the database can run, and row-level
    /// security keeps another site's rows out of it even below the application's own filter. Set
    /// ELYSIAN_TEST_SQL to a server-level connection string (no database), as for the client gallery SQL
    /// tests; each run creates and drops its own database. Without the variable these tests pass without
    /// doing anything.
    /// </summary>
    public sealed class HomeSummarySqlTests : IDisposable
    {
        private static readonly string? Server = Environment.GetEnvironmentVariable("ELYSIAN_TEST_SQL");

        private static readonly ElysianTenantInfo TenantA = new()
        {
            Id = "tenant-a", Identifier = "a", Name = "A", Runtime = RuntimeNames.Cloud, TemplateKey = "classic", TemplateVersion = 1,
            // Live, as TestHost's site is: a site in sandbox asks its visitors for no deposit, so it has none to count
            PaymentsMode = PaymentsModes.Live,
        };
        private static readonly ElysianTenantInfo TenantB = TenantA with { Id = "tenant-b", Identifier = "b", Name = "B" };

        private readonly string database = $"Elysian_HomeTest_{Guid.NewGuid():N}";
        private readonly ConcurrentBag<ElysianContext> contexts = [];
        private readonly GalleryWorld world = new();
        private readonly MemoryCache cache = new(new MemoryCacheOptions());
        private readonly SiteTemplateCatalog catalog = SiteTemplateCatalog.FromFiles([(HomeSummaryTests.Schema, HomeSummaryTests.Manifest)]);

        private string ConnectionString => new SqlConnectionStringBuilder(Server) { InitialCatalog = database }.ConnectionString;

        public HomeSummarySqlTests()
        {
            if (Server == null)
            {
                return;
            }

            // Design time: no tenant, with the bypass, exactly as dotnet ef database update runs
            using var migrator = Context(new ElysianTenantInfo(), bypass: true);
            migrator.Database.Migrate();
        }

        public void Dispose()
        {
            cache.Dispose();
            foreach (var context in contexts)
            {
                context.Dispose();
            }
            if (Server == null)
            {
                return;
            }

            SqlConnection.ClearAllPools();
            using var connection = new SqlConnection(Server);
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = $"IF DB_ID(N'{database}') IS NOT NULL BEGIN ALTER DATABASE [{database}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{database}]; END";
            command.ExecuteNonQuery();
        }

        private sealed class FixedTenantAccessor(ElysianTenantInfo tenant) : IMultiTenantContextAccessor<ElysianTenantInfo>, IMultiTenantContextAccessor
        {
            public IMultiTenantContext<ElysianTenantInfo> MultiTenantContext { get; } = new MultiTenantContext<ElysianTenantInfo>(tenant);

            IMultiTenantContext IMultiTenantContextAccessor.MultiTenantContext => (IMultiTenantContext)MultiTenantContext;
        }

        private ElysianContext Context(ElysianTenantInfo tenant, bool bypass = false)
        {
            var builder = new DbContextOptionsBuilder<ElysianContext>()
                .UseSqlServer(ConnectionString)
                .AddInterceptors(new TenantSessionContextInterceptor(bypass), new AuditableEntityInterceptor(new ClaimsPrincipalAccessor(), world.Clock));
            var context = new ElysianContext(new FixedTenantAccessor(tenant), builder.Options);
            contexts.Add(context);
            return context;
        }

        private GalleryKit Kit(ElysianTenantInfo tenant) => new(Context(tenant), new FixedTenantAccessor(tenant), world);

        /// <summary>A request of its own, as Home makes one</summary>
        private Task<HomeSummaryModel> Summary(ElysianTenantInfo tenant)
        {
            var context = Context(tenant);
            var accessor = new FixedTenantAccessor(tenant);
            return HomeSummaryTests.Handler(context, accessor, cache, catalog, world.Clock, HomeSummaryTests.Every,
                HomeSummaryTests.Deposits(context, accessor, world.Clock, BookingDepositModes.AfterApproval)).Handle(new GetHomeSummaryQuery(), default);
        }

        [Fact]
        public async Task The_database_runs_every_count_and_each_site_counts_only_its_own()
        {
            if (Server == null) return;

            await HomeSummaryTests.Everything(Kit(TenantB));
            // A has a draft gallery of its own and a booking let go, so its numbers are not all zero by chance
            await Kit(TenantA).Create("Mine");
            await HomeSummaryTests.AddBooking(Kit(TenantA), world.Clock.GetUtcNow().AddDays(1), SessionBookingStatuses.Declined);

            var mine = await Summary(TenantA);
            Assert.Equal("Classic", mine.Template);
            Assert.Equal(new HomeWebsiteModel(0, 0, 0, 0), mine.Website);
            Assert.Equal(new HomeBookingsModel(0, 0), mine.Bookings);
            Assert.Equal(new HomeGalleriesModel(0, 1, 0, 0, 0, 0), mine.Galleries);
            Assert.All(mine.Checklist.Where(i => i.Key != HomeChecklistKeys.Template), item => Assert.False(item.Done, item.Key));

            var theirs = await Summary(TenantB);
            Assert.Equal(new HomeWebsiteModel(1, 1, 1, 0), theirs.Website);
            Assert.Equal(new HomeBookingsModel(1, 1), theirs.Bookings);
            Assert.Equal(new HomeGalleriesModel(1, 0, 1, 1, 1, 5), theirs.Galleries);
            Assert.All(theirs.Checklist, item => Assert.True(item.Done, item.Key));
        }

        [Fact]
        public async Task Without_the_applications_filter_the_database_still_shows_a_site_none_of_anothers_rows()
        {
            if (Server == null) return;

            await HomeSummaryTests.Everything(Kit(TenantB));

            // Every table Home reads, under A's session, with the application's own tenant filter taken away
            var a = Context(TenantA);
            Assert.Equal(0, await a.Photos.IgnoreQueryFilters().CountAsync());
            Assert.Equal(0, await a.Stories.IgnoreQueryFilters().CountAsync());
            Assert.Equal(0, await a.Placements.IgnoreQueryFilters().CountAsync());
            Assert.Equal(0, await a.SiteContentVersions.IgnoreQueryFilters().CountAsync());
            Assert.Equal(0, await a.OAuthTokens.IgnoreQueryFilters().CountAsync());
            Assert.Equal(0, await a.TenantSettings.IgnoreQueryFilters().CountAsync());
            Assert.Equal(0, await a.SessionBookings.IgnoreQueryFilters().CountAsync());
            Assert.Equal(0, await a.ClientGalleries.IgnoreQueryFilters().CountAsync());
            Assert.Equal(0, await a.ClientGalleryComments.IgnoreQueryFilters().CountAsync());
            Assert.Equal(0, await a.ClientGalleryFavoriteLists.IgnoreQueryFilters().CountAsync());
            Assert.Equal(0, await a.ClientGalleryDailyStats.IgnoreQueryFilters().CountAsync());
            Assert.Equal(0, await a.ClientGalleryActivities.IgnoreQueryFilters().CountAsync());
            Assert.Equal(0, await a.ProductSessions.IgnoreQueryFilters().CountAsync());

            // While B, the same way, sees its own
            var b = Context(TenantB);
            Assert.Equal(1, await b.SessionBookings.IgnoreQueryFilters().CountAsync());
            Assert.Equal(1, await b.ClientGalleryComments.IgnoreQueryFilters().CountAsync());
        }
    }
}
