using System.Collections.Concurrent;
using Elysian.Domain.Data;
using Elysian.Infrastructure.Context;
using Elysian.Infrastructure.Identity;
using Finbuckle.MultiTenant;
using Finbuckle.MultiTenant.Abstractions;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace Elysian.Tests
{
    /// <summary>
    /// A database of its own on a real SQL Server, for what EF's in-memory one cannot prove: row-level
    /// security below the application's filter, a unique index, and two requests arriving at the same moment.
    /// Set ELYSIAN_TEST_SQL to a server-level connection string (no database); each test class creates and
    /// drops its own. Without the variable <see cref="Available"/> is false and a test returns at once, so a
    /// developer with no server is not held up (CI has one: Platforms/SqlTestsRunTests.cs).
    /// <para>Migrated as <c>dotnet ef database update</c> runs: with no tenant, and the bypass. Every other
    /// context is one request's: a tenant, and no bypass, so the security policy is in force as it is live.</para>
    /// </summary>
    public sealed class SqlTestDatabase : IDisposable
    {
        public static readonly string? Server = Environment.GetEnvironmentVariable("ELYSIAN_TEST_SQL");

        private readonly string database;
        private readonly TimeProvider clock;
        private readonly ConcurrentBag<ElysianContext> contexts = [];

        public SqlTestDatabase(string name, TimeProvider? clock = null)
        {
            database = $"Elysian_{name}_{Guid.NewGuid():N}";
            this.clock = clock ?? TimeProvider.System;
            if (Server == null)
            {
                return;
            }

            using var migrator = Context(new ElysianTenantInfo(), bypass: true);
            migrator.Database.Migrate();
        }

        public static bool Available => Server != null;

        public string ConnectionString => new SqlConnectionStringBuilder(Server) { InitialCatalog = database }.ConnectionString;

        /// <summary>One request's context: its own connection, so two of them really are at the same time</summary>
        public ElysianContext Context(ElysianTenantInfo tenant, bool bypass = false)
        {
            var builder = new DbContextOptionsBuilder<ElysianContext>()
                .UseSqlServer(ConnectionString)
                .AddInterceptors(new TenantSessionContextInterceptor(bypass), new AuditableEntityInterceptor(new ClaimsPrincipalAccessor(), clock));
            var context = new ElysianContext(new FixedTenant(tenant), builder.Options);
            contexts.Add(context);
            return context;
        }

        public static IMultiTenantContextAccessor<ElysianTenantInfo> Accessor(ElysianTenantInfo tenant) => new FixedTenant(tenant);

        /// <summary>
        /// One number, read by plain SQL as a request for the tenant named: the application's own filter is
        /// not in the way, so what comes back is what the database's policy lets that tenant see. With no
        /// tenant, what a connection that declared none sees.
        /// </summary>
        public int Scalar(string sql, string? tenantId)
        {
            using var connection = new SqlConnection(ConnectionString);
            connection.Open();
            if (tenantId != null)
            {
                using var declare = connection.CreateCommand();
                declare.CommandText = $"EXEC sp_set_session_context @key = N'{RowLevelSecurity.TenantIdKey}', @value = @tenant";
                declare.Parameters.AddWithValue("@tenant", tenantId);
                declare.ExecuteNonQuery();
            }
            using var command = connection.CreateCommand();
            command.CommandText = sql;
            return Convert.ToInt32(command.ExecuteScalar());
        }

        public void Dispose()
        {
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

        private sealed class FixedTenant(ElysianTenantInfo tenant) : IMultiTenantContextAccessor<ElysianTenantInfo>, IMultiTenantContextAccessor
        {
            public IMultiTenantContext<ElysianTenantInfo> MultiTenantContext { get; } = new MultiTenantContext<ElysianTenantInfo>(tenant);

            IMultiTenantContext IMultiTenantContextAccessor.MultiTenantContext => (IMultiTenantContext)MultiTenantContext;
        }
    }
}
