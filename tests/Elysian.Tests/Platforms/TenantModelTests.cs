using Elysian.Domain.Data;
using Elysian.Infrastructure.Context;
using Finbuckle.MultiTenant.Abstractions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Elysian.Tests.Platforms
{
    /// <summary>
    /// What the tenant tables rely on from Finbuckle and EF Core, held in place. Finbuckle 10 stopped setting the
    /// TenantId width and began naming its tenant filter, and neither change shows up in the in-memory tests on
    /// its own: a wider column only appears as a migration, and a filter clash only when the model is built.
    /// </summary>
    public class TenantModelTests
    {
        [Fact]
        public void Every_tenant_tables_TenantId_stays_64_characters_wide()
        {
            using var host = new TestHost();
            var tenantTables = host.Context.Model.GetEntityTypes().Where(e => e.IsMultiTenant()).ToList();
            Assert.NotEmpty(tenantTables);

            var wrong = tenantTables
                .Where(e => e.FindProperty("TenantId")?.GetMaxLength() != ElysianContext.TenantIdMaxLength)
                .Select(e => e.DisplayName())
                .ToList();
            Assert.True(wrong.Count == 0,
                $"TenantId must stay {ElysianContext.TenantIdMaxLength} characters, the width the row-level-security predicates are bound to: {string.Join(", ", wrong)}");
        }

        [Fact]
        public void The_model_has_no_change_that_lacks_a_migration()
        {
            // The design-time factory is SQL Server's model, which is what migrations are made from; nothing connects
            using var context = new ElysianContextFactory().CreateDbContext([]);

            Assert.False(context.Database.HasPendingModelChanges(),
                "The model differs from the last migration. Add one with dotnet ef migrations add, and read it before keeping it.");
        }

        [Fact]
        public async Task The_tenant_store_answers_nothing_for_a_tenant_it_does_not_have()
        {
            // The store the hosts register, because the edge gate and invites treat "nothing" as "refuse"
            var services = new ServiceCollection();
            services.AddDbContext<TenantContext>(options => options.UseInMemoryDatabase(Guid.NewGuid().ToString()));
            services.AddMultiTenant<ElysianTenantInfo>().WithEFCoreStore<TenantContext, ElysianTenantInfo>();
            await using var provider = services.BuildServiceProvider();
            using var scope = provider.CreateScope();
            var store = scope.ServiceProvider.GetRequiredService<IMultiTenantStore<ElysianTenantInfo>>();

            await store.AddAsync(new ElysianTenantInfo { Id = "tenant-a", Identifier = "a", Name = "A" });

            Assert.Equal("tenant-a", (await store.GetByIdentifierAsync("a"))?.Id);
            Assert.Equal("a", (await store.GetAsync("tenant-a"))?.Identifier);
            Assert.Null(await store.GetByIdentifierAsync("nobody"));
            Assert.Null(await store.GetAsync("no-such-tenant"));
        }

        [Fact]
        public async Task Seeing_deleted_rows_still_shows_only_this_sites_own()
        {
            using var host = new TestHost();
            var (theirs, _) = host.AsTenant(new ElysianTenantInfo { Id = "tenant-2", Identifier = "other", Name = "Other" });
            theirs.TenantSettings.AddRange(
                new TenantSetting { Section = "Theirs", Json = "{}" },
                new TenantSetting { Section = "TheirsDeleted", Json = "{}", IsDeleted = true });
            await theirs.SaveChangesAsync();
            host.Context.TenantSettings.AddRange(
                new TenantSetting { Section = "Mine", Json = "{}" },
                new TenantSetting { Section = "MineDeleted", Json = "{}", IsDeleted = true });
            await host.Context.SaveChangesAsync();

            Assert.Equal(["Mine"], await host.Context.TenantSettings.Select(s => s.Section).ToListAsync());

            // Lifting only the soft-delete filter keeps the tenant filter
            var withDeleted = await host.Context.TenantSettings
                .IgnoreQueryFilters([Elysian.Infrastructure.Context.Extensions.SoftDeleteFilter])
                .Select(s => s.Section)
                .ToListAsync();
            Assert.Equal(["Mine", "MineDeleted"], withDeleted.Order());
        }
    }
}
