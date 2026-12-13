using System.Reflection;
using Elysian.Domain.Data;
using Elysian.Infrastructure.Context;
using Elysian.Infrastructure.Identity;
using Finbuckle.MultiTenant;
using Finbuckle.MultiTenant.Abstractions;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace Elysian.Tests.Financial
{
    /// <summary>
    /// Every payday test again, on a real SQL Server with every migration applied and strict row-level security on. Runs only
    /// when ELYSIAN_TEST_SQL names a server; the database is its own and is dropped afterwards.
    /// </summary>
    public sealed class PaydaySqlTests : IDisposable
    {
        private static readonly string? Server = Environment.GetEnvironmentVariable("ELYSIAN_TEST_SQL");
        private static readonly ElysianTenantInfo Tenant = new() { Id = "tenant-a", Identifier = "a", Name = "A" };
        private static readonly ElysianTenantInfo Other = new() { Id = "tenant-b", Identifier = "b", Name = "B" };

        private readonly string database = $"Elysian_PaydayTest_{Guid.NewGuid():N}";

        private string ConnectionString => new SqlConnectionStringBuilder(Server) { InitialCatalog = database }.ConnectionString;

        private sealed class FixedTenantAccessor(ElysianTenantInfo tenant) : IMultiTenantContextAccessor<ElysianTenantInfo>, IMultiTenantContextAccessor
        {
            public IMultiTenantContext<ElysianTenantInfo> MultiTenantContext { get; } = new MultiTenantContext<ElysianTenantInfo>(tenant);

            IMultiTenantContext IMultiTenantContextAccessor.MultiTenantContext => (IMultiTenantContext)MultiTenantContext;
        }

        private ElysianContext NewContext(ElysianTenantInfo tenant, bool bypass = false) =>
            new(new FixedTenantAccessor(tenant), new DbContextOptionsBuilder<ElysianContext>()
                .UseSqlServer(ConnectionString)
                .AddInterceptors(new TenantSessionContextInterceptor(bypass), new AuditableEntityInterceptor(new ClaimsPrincipalAccessor(), TimeProvider.System))
                .Options);

        /// <summary>One test's world. Not public, so the runner doesn't find its tests a second time.</summary>
        private sealed class World(ElysianContext context) : PaydayServiceTests(context)
        {
            public override void Dispose()
            {
                base.Dispose();
                Context.Dispose();
            }
        }

        [Fact]
        public async Task Every_payday_test_passes_on_a_real_database()
        {
            if (Server == null) return;
            using (var migrator = NewContext(new ElysianTenantInfo(), bypass: true)) migrator.Database.Migrate();

            var failures = new List<string>();
            var tests = typeof(PaydayServiceTests).GetMethods().Where(m => m.GetCustomAttribute<FactAttribute>() != null).ToList();
            Assert.NotEmpty(tests);
            foreach (var test in tests)
            {
                var context = NewContext(Tenant);
                // Everything a test writes is undone, so each starts empty
                using var transaction = context.Database.BeginTransaction();
                using var world = new World(context);
                try
                {
                    await (Task)test.Invoke(world, null)!;
                }
                catch (Exception e)
                {
                    failures.Add($"{test.Name}: {(e is TargetInvocationException t ? t.InnerException : e)}");
                }
                transaction.Rollback();
            }
            Assert.True(failures.Count == 0, string.Join("\n\n", failures));

            // Another site sees none of it, even when it asks past the model's own filter
            using (var mine = NewContext(Tenant))
            {
                mine.PaydaySettings.Add(new() { UserId = "someone", StartDate = new DateOnly(2027, 1, 1), Cushion = 1000 });
                await mine.SaveChangesAsync();
                Assert.Equal(1, await mine.PaydaySettings.IgnoreQueryFilters().CountAsync());
            }
            using var theirs = NewContext(Other);
            Assert.Equal(0, await theirs.PaydaySettings.IgnoreQueryFilters().CountAsync());
        }

        public void Dispose()
        {
            if (Server == null) return;
            SqlConnection.ClearAllPools();
            using var connection = new SqlConnection(Server);
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = $"IF DB_ID(N'{database}') IS NOT NULL BEGIN ALTER DATABASE [{database}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{database}]; END";
            command.ExecuteNonQuery();
        }
    }
}
