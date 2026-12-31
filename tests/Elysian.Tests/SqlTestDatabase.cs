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

            if (IsLocalDb)
            {
                RestoreMigrated();
                return;
            }
            Migrate(database);
        }

        private static bool IsLocalDb => new SqlConnectionStringBuilder(Server).DataSource.StartsWith("(localdb)", StringComparison.OrdinalIgnoreCase);

        private void Migrate(string name)
        {
            var builder = new DbContextOptionsBuilder<ElysianContext>()
                .UseSqlServer(new SqlConnectionStringBuilder(Server) { InitialCatalog = name }.ConnectionString)
                .AddInterceptors(new TenantSessionContextInterceptor(bypass: true), new AuditableEntityInterceptor(new ClaimsPrincipalAccessor(), clock));
            using var migrator = new ElysianContext(new FixedTenant(new ElysianTenantInfo()), builder.Options);
            migrator.Database.Migrate();
        }

        /// <summary>
        /// On a developer's machine the migrations run once for each build of Elysian, and every test's own
        /// database is restored from a backup of the result. Running over a hundred migrations for each test
        /// is most of the time these take. Any other server, CI's among them, migrates every database.
        /// </summary>
        private void RestoreMigrated()
        {
            var build = typeof(ElysianContext).Module.ModuleVersionId.ToString("N");
            var folder = Path.Combine(Path.GetTempPath(), "elysian-test-databases");
            var backup = Path.Combine(folder, $"{build}.bak");
            using (var one = new Mutex(false, $"elysian-test-database-{build}"))
            {
                try { one.WaitOne(); } catch (AbandonedMutexException) { }
                try
                {
                    if (!File.Exists(backup))
                    {
                        Directory.CreateDirectory(folder);
                        foreach (var old in Directory.EnumerateFiles(folder, "*.bak").Where(f => File.GetLastWriteTimeUtc(f) < DateTime.UtcNow.AddHours(-12)))
                        {
                            File.Delete(old);
                        }
                        var template = $"Elysian_Template_{Guid.NewGuid():N}";
                        try
                        {
                            Migrate(template);
                            // Written under another name first: a backup cut short is never taken for a whole one
                            Execute($"BACKUP DATABASE [{template}] TO DISK = N'{backup}.part' WITH INIT, FORMAT");
                            File.Move($"{backup}.part", backup, overwrite: true);
                        }
                        finally
                        {
                            Drop(template);
                        }
                    }
                }
                finally
                {
                    one.ReleaseMutex();
                }
            }

            var files = new List<string>();
            using (var connection = new SqlConnection(Server))
            {
                connection.Open();
                using var command = connection.CreateCommand();
                command.CommandText = $"RESTORE FILELISTONLY FROM DISK = N'{backup}'";
                using var reader = command.ExecuteReader();
                while (reader.Read())
                {
                    files.Add($"MOVE N'{reader.GetString(0)}' TO N'{Path.Combine(folder, $"{database}{(reader.GetString(2) == "L" ? "_log.ldf" : ".mdf")}")}'");
                }
            }
            Execute($"RESTORE DATABASE [{database}] FROM DISK = N'{backup}' WITH {string.Join(", ", files)}");
        }

        private static void Execute(string sql)
        {
            using var connection = new SqlConnection(Server);
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandTimeout = 120;
            command.CommandText = sql;
            command.ExecuteNonQuery();
        }

        private static void Drop(string name)
        {
            SqlConnection.ClearAllPools();
            Execute($"IF DB_ID(N'{name}') IS NOT NULL BEGIN ALTER DATABASE [{name}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{name}]; END");
        }

        public static bool Available => Server != null;

        public string ConnectionString => new SqlConnectionStringBuilder(Server) { InitialCatalog = database, ConnectTimeout = 60 }.ConnectionString;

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

            Drop(database);
        }

        private sealed class FixedTenant(ElysianTenantInfo tenant) : IMultiTenantContextAccessor<ElysianTenantInfo>, IMultiTenantContextAccessor
        {
            public IMultiTenantContext<ElysianTenantInfo> MultiTenantContext { get; } = new MultiTenantContext<ElysianTenantInfo>(tenant);

            IMultiTenantContext IMultiTenantContextAccessor.MultiTenantContext => (IMultiTenantContext)MultiTenantContext;
        }
    }
}
