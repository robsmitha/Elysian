using Elysian.Application.Exceptions;
using Elysian.Application.Features.Business;
using Elysian.Domain.Data;
using Elysian.Domain.Platforms;
using Elysian.Infrastructure.Context;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace Elysian.Tests.Business
{
    /// <summary>
    /// A business's locations against a real SQL Server: the database's own policy keeps one site's locations
    /// from another, below the application's filter, and a connection that declared no site sees none (the
    /// table is strict from its first migration). Without ELYSIAN_TEST_SQL these pass without doing anything.
    /// </summary>
    public sealed class BusinessLocationSqlTests : IDisposable
    {
        private static readonly ElysianTenantInfo TenantA = new() { Id = "tenant-a", Identifier = "a", Name = "A", Platform = PlatformNames.Shop, Runtime = RuntimeNames.Cloud };
        private static readonly ElysianTenantInfo TenantB = TenantA with { Id = "tenant-b", Identifier = "b", Name = "B" };

        private readonly SqlTestDatabase sql = new("BusinessTest");

        public void Dispose() => sql.Dispose();

        private Task<BusinessLocationModel> Add(ElysianTenantInfo tenant, string name)
        {
            var context = sql.Context(tenant);
            return new CreateBusinessLocationCommandHandler(context, new BusinessLocationReader(context, TimeProvider.System)).Handle(new CreateBusinessLocationCommand(name), default);
        }

        [Fact]
        public async Task One_sites_locations_are_invisible_to_another_and_to_a_connection_that_names_no_site()
        {
            if (!SqlTestDatabase.Available) return;

            var mine = await Add(TenantA, "Main Street");
            await Add(TenantA, "Harbor");
            var theirs = await Add(TenantB, "Main Street");

            // The same name gives the same address on two sites: a slug is unique within a site only
            Assert.Equal(mine.Slug, theirs.Slug);

            // Through the application, each site reads its own
            var a = sql.Context(TenantA);
            var listA = await new GetBusinessLocationsQueryHandler(new BusinessLocationReader(a, TimeProvider.System)).Handle(new GetBusinessLocationsQuery(), default);
            Assert.Equal(["Main Street", "Harbor"], listA.Items.Select(l => l.Name));
            var b = sql.Context(TenantB);
            await Assert.ThrowsAsync<NotFoundException>(() =>
                new GetBusinessLocationQueryHandler(b, new BusinessLocationReader(b, TimeProvider.System)).Handle(new GetBusinessLocationQuery(mine.Id), default));

            // Below the application's filter, the database says the same
            Assert.Equal(2, await a.BusinessLocations.IgnoreQueryFilters().CountAsync());
            Assert.Equal(1, await b.BusinessLocations.IgnoreQueryFilters().CountAsync());
            Assert.Equal(2, sql.Scalar("SELECT COUNT(*) FROM [BusinessLocation]", "tenant-a"));
            Assert.Equal(1, sql.Scalar("SELECT COUNT(*) FROM [BusinessLocation]", "tenant-b"));
            // Strict: with no site declared there is nothing to see, where an older table would show everything
            Assert.Equal(0, sql.Scalar("SELECT COUNT(*) FROM [BusinessLocation]", null));
            Assert.Equal(0, await sql.Context(new ElysianTenantInfo()).BusinessLocations.IgnoreQueryFilters().CountAsync());

            // One site cannot change or remove another's row by its id, in plain SQL, as itself
            Assert.Equal(0, sql.Scalar($"UPDATE [BusinessLocation] SET [Name] = N'Taken' WHERE [BusinessLocationId] = '{mine.Id}'; SELECT @@ROWCOUNT", "tenant-b"));
            Assert.Equal(0, sql.Scalar($"DELETE FROM [BusinessLocation] WHERE [BusinessLocationId] = '{mine.Id}'; SELECT @@ROWCOUNT", "tenant-b"));
            // Nor write a row that claims to be the other's (one with an address of its own, so only the policy can refuse it)
            var elsewhere = await Add(TenantB, "Elsewhere");
            var refused = Assert.Throws<SqlException>(() => sql.Scalar(
                $"UPDATE [BusinessLocation] SET [TenantId] = N'tenant-a' WHERE [BusinessLocationId] = '{elsewhere.Id}'; SELECT @@ROWCOUNT", "tenant-b"));
            Assert.Contains("block predicate", refused.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Equal("Main Street", (await sql.Context(TenantA).BusinessLocations.SingleAsync(l => l.BusinessLocationId == mine.Id)).Name);
        }

        [Fact]
        public async Task Two_locations_of_one_site_cannot_share_an_address_and_a_removed_ones_can_be_used_again()
        {
            if (!SqlTestDatabase.Available) return;

            var first = await Add(TenantA, "Main Street");
            var second = await Add(TenantA, "Main Street");
            Assert.NotEqual(first.Slug, second.Slug);

            // The index, not only the handler's own look, holds the line
            var context = sql.Context(TenantA);
            var row = await context.BusinessLocations.SingleAsync(l => l.BusinessLocationId == second.Id);
            row.Slug = first.Slug;
            await Assert.ThrowsAsync<DbUpdateException>(() => context.SaveChangesAsync());

            // Removed, its address is free again
            var again = sql.Context(TenantA);
            var gone = await again.BusinessLocations.SingleAsync(l => l.BusinessLocationId == second.Id);
            gone.IsHidden = true;
            await again.SaveChangesAsync();
            await new DeleteBusinessLocationCommandHandler(again, new BusinessLocationReader(again, TimeProvider.System), []).Handle(new DeleteBusinessLocationCommand(second.Id), default);
            var third = await Add(TenantA, "Main Street");
            Assert.Equal(second.Slug, third.Slug);
        }
    }
}
