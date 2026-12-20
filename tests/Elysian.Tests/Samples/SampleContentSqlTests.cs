using System.Collections.Concurrent;
using Elysian.Application.Features.Placements;
using Elysian.Application.Features.Samples;
using Elysian.Application.Features.SiteContent;
using Elysian.Application.Features.Sites;
using Elysian.Application.Features.Testimonials;
using Elysian.Application.Interfaces;
using Elysian.Domain.Constants;
using Elysian.Domain.Data;
using Elysian.Domain.Platforms;
using Elysian.Infrastructure.Context;
using Elysian.Infrastructure.Identity;
using Elysian.Infrastructure.Settings;
using Finbuckle.MultiTenant;
using Finbuckle.MultiTenant.Abstractions;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;

namespace Elysian.Tests.Samples
{
    /// <summary>
    /// Sample content against a real SQL Server: one save that is all there or not at all, one set however many
    /// ask at once, and row-level security between two sites. Set ELYSIAN_TEST_SQL to a server-level
    /// connection string (no database), as for the other SQL tests; each run creates and drops its own
    /// database. Without the variable these tests pass without doing anything.
    /// </summary>
    public sealed class SampleContentSqlTests : IDisposable
    {
        private static readonly string? Server = Environment.GetEnvironmentVariable("ELYSIAN_TEST_SQL");
        private static readonly SampleAsk Ask = new("weddings", "Jane", "Tampa");

        private static readonly ElysianTenantInfo TenantA = new()
        {
            Id = "tenant-a", Identifier = "site-a", Name = "Jane Doe Photo", Runtime = RuntimeNames.Cloud, TemplateKey = "classic", TemplateVersion = 1,
        };
        private static readonly ElysianTenantInfo TenantB = TenantA with { Id = "tenant-b", Identifier = "site-b", Name = "B" };

        private readonly string database = $"Elysian_SampleTest_{Guid.NewGuid():N}";
        private readonly ConcurrentBag<DbContext> contexts = [];

        private string ConnectionString => new SqlConnectionStringBuilder(Server) { InitialCatalog = database }.ConnectionString;

        public SampleContentSqlTests()
        {
            if (Server == null) return;

            using (var migrator = Context(new ElysianTenantInfo(), bypass: true)) migrator.Database.Migrate();
            using var platform = Platform();
            platform.Tenants.AddRange(TenantA with { }, TenantB with { });
            platform.SaveChanges();
            foreach (var tenant in new[] { TenantA, TenantB })
            {
                using var context = Context(tenant);
                context.Merchants.Add(new Merchant { MerchantIdentifier = tenant.Identifier!, Name = tenant.Name!, Description = "Test", WebsiteUrl = string.Empty, MerchantTypeId = 1 });
                context.SaveChanges();
            }
        }

        public void Dispose()
        {
            foreach (var context in contexts) context.Dispose();
            if (Server == null) return;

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
            var context = new ElysianContext(new FixedTenantAccessor(tenant), new DbContextOptionsBuilder<ElysianContext>().UseSqlServer(ConnectionString)
                .AddInterceptors(new TenantSessionContextInterceptor(bypass), new AuditableEntityInterceptor(new ClaimsPrincipalAccessor(), TimeProvider.System)).Options);
            contexts.Add(context);
            return context;
        }

        private PlatformContext Platform()
        {
            var context = new PlatformContext(new DbContextOptionsBuilder<PlatformContext>().UseSqlServer(ConnectionString)
                .AddInterceptors(new TenantSessionContextInterceptor(true)).Options);
            contexts.Add(context);
            return context;
        }

        /// <summary>A request of its own, with connections of its own</summary>
        private SampleContentService Service(ElysianTenantInfo tenant)
        {
            var context = Context(tenant);
            var platform = Platform();
            var accessor = new FixedTenantAccessor(tenant);
            var modules = new Mock<ITenantModuleService>();
            modules.Setup(m => m.GetActiveModulesAsync(It.IsAny<CancellationToken>())).ReturnsAsync(new HashSet<string> { ModuleNames.Photos, ModuleNames.Booking });
            var edge = new SampleEdge(context, platform, SampleContentTests.Templates, accessor, NullLogger<SampleEdge>.Instance, new PlacementResolver(context, Options.Create(new PhotoStorageSettings())));
            return new SampleContentService(context, platform, SampleContentTests.Catalog, new SiteContentReader(context, SampleContentTests.Templates, accessor), modules.Object, TimeProvider.System, edge,
                new SiteExtrasPublisher(context, platform, null, accessor, NullLogger<SiteExtrasPublisher>.Instance, SampleContentTests.Templates, edge), NullLogger<SampleContentService>.Instance);
        }

        private async Task<(int, int, int, int)> Counts(ElysianTenantInfo tenant)
        {
            var context = Context(tenant);
            return (await context.ProductSessions.IgnoreQueryFilters().CountAsync(s => !s.Product.IsDeleted), await context.Testimonials.IgnoreQueryFilters().CountAsync(t => !t.IsDeleted),
                await context.Posts.IgnoreQueryFilters().CountAsync(p => !p.IsDeleted), await context.TenantSettings.IgnoreQueryFilters().CountAsync());
        }

        [Fact]
        public async Task However_many_ask_at_once_a_site_gets_one_set_and_another_site_none()
        {
            if (Server == null) return;

            var added = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Task.Run(() => Service(TenantA).AddAsync(Ask, default))));

            Assert.Single(added, one => one);
            Assert.Equal((2, 2, 2, 1), await Counts(TenantA));
            // Below the application's own filter too
            Assert.Equal((0, 0, 0, 0), await Counts(TenantB));
        }

        [Fact]
        public async Task Taking_them_away_leaves_the_other_sites_and_they_can_be_added_again()
        {
            if (Server == null) return;

            await Service(TenantA).AddAsync(Ask, default);
            await Service(TenantB).AddAsync(Ask, default);
            var summary = await Service(TenantA).SummaryAsync(default);
            Assert.Equal(["session", "session", "testimonial", "testimonial", "post", "post"], summary.Items.Select(i => i.Kind).Where(k => k is "session" or "testimonial" or "post"));

            await Service(TenantA).RemoveAsync(null, true, default);

            Assert.Equal((0, 0, 0, 1), await Counts(TenantA));
            Assert.Equal((2, 2, 2, 1), await Counts(TenantB));
            Assert.Empty((await Service(TenantA).SummaryAsync(default)).Items);

            Assert.True(await Service(TenantA).AddAsync(Ask, default));
            Assert.Equal((2, 2, 2, 1), await Counts(TenantA));
        }
    }
}
