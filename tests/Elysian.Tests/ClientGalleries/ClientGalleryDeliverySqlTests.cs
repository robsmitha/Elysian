using Elysian.Application.Features.ClientGalleries;
using Elysian.Domain.Constants;
using Elysian.Domain.Data;
using Elysian.Infrastructure.Context;
using Elysian.Infrastructure.Identity;
using Finbuckle.MultiTenant;
using Finbuckle.MultiTenant.Abstractions;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace Elysian.Tests.ClientGalleries
{
    /// <summary>
    /// Delivery against a real SQL Server: the migration, the indexes that keep one row per address, the
    /// "add one" that counts views, the set-based delete, and row-level security on the new tables. None of
    /// these exist in the in-memory provider. Set ELYSIAN_TEST_SQL to a server-level connection string (no
    /// database), as for RowLevelSecuritySqlTests; each run creates and drops its own database. Without the
    /// variable these tests pass without doing anything.
    /// </summary>
    public sealed class ClientGalleryDeliverySqlTests : IDisposable
    {
        private static readonly string? Server = Environment.GetEnvironmentVariable("ELYSIAN_TEST_SQL");

        private static readonly ElysianTenantInfo TenantA = new() { Id = "tenant-a", Identifier = "a", Name = "A" };
        private static readonly ElysianTenantInfo TenantB = new() { Id = "tenant-b", Identifier = "b", Name = "B" };

        private static readonly string[] Tables =
        [
            "ClientGalleryContact", "ClientGalleryVisitor", "ClientGalleryDownload", "ClientGalleryDownloadGrant", "ClientGalleryArchive",
            "ClientGalleryEmail", "ClientGalleryActivity", "ClientGalleryDailyStat",
        ];

        private readonly string database = $"Elysian_DeliveryTest_{Guid.NewGuid():N}";
        private readonly List<ElysianContext> contexts = [];
        private readonly GalleryWorld world = new();

        private string ConnectionString => new SqlConnectionStringBuilder(Server) { InitialCatalog = database }.ConnectionString;

        public ClientGalleryDeliverySqlTests()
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
            contexts.ForEach(c => c.Dispose());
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
            public IMultiTenantContext<ElysianTenantInfo> MultiTenantContext { get; } = new MultiTenantContext<ElysianTenantInfo> { TenantInfo = tenant };

            IMultiTenantContext IMultiTenantContextAccessor.MultiTenantContext => (IMultiTenantContext)MultiTenantContext;
        }

        private ElysianContext Context(ElysianTenantInfo tenant, bool bypass = false)
        {
            var options = new DbContextOptionsBuilder<ElysianContext>()
                .UseSqlServer(ConnectionString)
                .AddInterceptors(new TenantSessionContextInterceptor(bypass), new AuditableEntityInterceptor(new ClaimsPrincipalAccessor(), world.Clock))
                .Options;
            var context = new ElysianContext(new FixedTenantAccessor(tenant), options);
            contexts.Add(context);
            return context;
        }

        /// <summary>A request of its own: a new context, as each request has</summary>
        private GalleryKit Kit(ElysianTenantInfo tenant) => new(Context(tenant), new FixedTenantAccessor(tenant), world);

        private int Scalar(string sql, string? declare)
        {
            using var connection = new SqlConnection(ConnectionString);
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "EXEC sp_set_session_context N'TenantId', @tenant; EXEC sp_set_session_context N'TenantBypass', NULL; " + sql;
            command.Parameters.AddWithValue("@tenant", (object?)declare ?? DBNull.Value);
            return (int)command.ExecuteScalar()!;
        }

        [Fact]
        public async Task Delivery_works_on_a_real_database_and_keeps_each_site_to_its_own_rows()
        {
            if (Server == null) return;

            var a = Kit(TenantA);
            var (gallery, photo) = await a.Published(d => d with { RequirePin = false, Limit = 2 });

            // A gallery made before delivery reads as "downloads off": the columns' own defaults
            var defaults = a.Context.Database.SqlQueryRaw<string>(
                "SELECT COLUMN_NAME + '=' + COLUMN_DEFAULT AS [Value] FROM INFORMATION_SCHEMA.COLUMNS WHERE TABLE_NAME = 'ClientGallery' AND COLUMN_NAME IN ('Downloads', 'Privacy', 'WrongPinCount')")
                .ToList();
            Assert.Equal(["Downloads=(N'{}')", "Privacy=(N'{}')", "WrongPinCount=((0))"], defaults.Select(d => d.Replace("=(0)", "=((0))").Replace("(((0)))", "((0))")).Order());
            Assert.True((await Kit(TenantA).Get(gallery.Id)).Downloads.Enabled);

            // ---- A visitor's whole path
            var contact = await a.AddContact(gallery.Id, "Jo Smith", "jo@example.com");
            var me = await a.Me(gallery.Slug);
            await Kit(TenantA).Me(gallery.Slug, me.Token);
            Assert.False((await Kit(TenantA).Enter(gallery.Slug, null, me.Token)).Token == null);
            var jo = await Kit(TenantA).Register(gallery.Slug, "jo@example.com", "Jo", me.Token);
            await Kit(TenantA).ContactCode(gallery.Slug, "jo@example.com", jo.Token);
            var verified = await Kit(TenantA).ContactVerify(gallery.Slug, "jo@example.com", world.Email.LastCode, jo.Token);
            Assert.True(verified.Verified);
            Assert.Equal(1, (await Kit(TenantA).Download(gallery.Slug, photo.MediaId, token: verified.Token)).Link!.Left);
            Assert.Equal(1, (await Kit(TenantA).Download(gallery.Slug, photo.MediaId, "web", verified.Token)).Link!.Left);
            var gift = await Kit(TenantA).Gift(gallery.Id, "jo@example.com", 3, "Thanks");
            Assert.Equal(4, gift.Left);
            var told = (await Kit(TenantA).Me(gallery.Slug, verified.Token)).Me!;
            Assert.Equal(("jo@example.com", true, 1, 4), (told.Visitor.Email, told.Visitor.Contact, told.Downloads.Used, told.Downloads.Left));

            // ---- What the photographer reads
            var reader = Kit(TenantA);
            var listed = Assert.Single((await reader.Contacts(gallery.Id)).Contacts);
            Assert.Equal((contact.Id, world.Clock.Now), (listed.Id, listed.VerifiedAt));
            var visitor = Assert.Single((await reader.VisitorList(gallery.Id)).Visitors);
            Assert.Equal(("jo@example.com", true, 1, 3, 4), (visitor.Email, visitor.Contact, visitor.Downloaded, visitor.Gifted, visitor.Left));
            Assert.Contains("jo@example.com,Jo,Yes,", System.Text.Encoding.UTF8.GetString((await reader.VisitorExport(gallery.Id)).Content));
            Assert.Single((await reader.Grants(gallery.Id)).Grants);
            var log = await reader.DownloadLog(gallery.Id, take: 1);
            Assert.Equal(("web", true), (log.Downloads.Single().Size, log.Next != null));
            Assert.Equal("original", (await reader.DownloadLog(gallery.Id, log.Next)).Downloads.Single().Size);
            Assert.Equal(["gift", "downloaded", "verified", "registered"], (await reader.Activity(gallery.Id)).Items.Select(i => i.Kind));
            var stats = await reader.Stats(gallery.Id, 2);
            Assert.Equal(new Application.Features.ClientGalleries.Models.ClientGalleryStatsTotalsModel(3, 1, 2, 1), stats.Totals);
            Assert.Equal(1, (await reader.Mailer.QuotaAsync()).SentToday);

            // ---- Views arriving at the same moment all count, on one row for the day
            world.Clock.Now = world.Clock.Now.AddDays(1);
            await Task.WhenAll(Enumerable.Range(0, 8).Select(i => Kit(TenantA).Me(gallery.Slug, address: $"198.51.100.{i}")));
            var day = Kit(TenantA).Context.ClientGalleryDailyStats.Single(s => s.Day == ClientGalleryVisitors.Day(world.Clock.Now));
            Assert.Equal((8, 8), (day.Views, day.Visitors));

            // ---- One live row per address, enforced by the database
            var twice = Kit(TenantA).Context;
            twice.ClientGalleryContacts.Add(new ClientGalleryContact { ContactId = Guid.NewGuid(), GalleryId = gallery.Id, Name = "Jo Again", Email = "jo@example.com", Role = "client" });
            await Assert.ThrowsAsync<DbUpdateException>(() => twice.SaveChangesAsync());
            var same = Kit(TenantA).Context;
            same.ClientGalleryVisitors.Add(new ClientGalleryVisitor { VisitorId = Guid.NewGuid(), GalleryId = gallery.Id, Email = "jo@example.com", FirstSeenAt = world.Clock.Now, LastSeenAt = world.Clock.Now });
            await Assert.ThrowsAsync<DbUpdateException>(() => same.SaveChangesAsync());
            // A removed contact's address can be added again
            await Kit(TenantA).DeleteContact(gallery.Id, contact.Id);
            Assert.Equal("jo@example.com", (await Kit(TenantA).AddContact(gallery.Id, "Jo Smith", "jo@example.com")).Email);

            // ---- The other site: nothing through the application, and nothing past it either
            var b = Kit(TenantB);
            foreach (var table in Tables)
            {
                Assert.True(Scalar($"SELECT COUNT(*) FROM [{table}]", "tenant-a") > 0 || table == "ClientGalleryArchive", $"{table} has no rows to guard");
                Assert.Equal(0, Scalar($"SELECT COUNT(*) FROM [{table}]", "tenant-b"));
                // Strict: a connection that declared no tenant sees nothing at all
                Assert.Equal(0, Scalar($"SELECT COUNT(*) FROM [{table}]", null));
            }
            Assert.Equal(0, await b.Context.ClientGalleryContacts.IgnoreQueryFilters().CountAsync());
            Assert.Equal(0, await b.Context.ClientGalleryVisitors.IgnoreQueryFilters().CountAsync());
            Assert.Equal(0, await b.Context.Database.ExecuteSqlRawAsync("UPDATE [ClientGalleryVisitor] SET [Name] = 'taken'"));
            Assert.Equal(0, await b.Context.Database.ExecuteSqlRawAsync("DELETE FROM [ClientGalleryDownloadGrant]"));
            var planted = await Assert.ThrowsAsync<SqlException>(() => b.Context.Database.ExecuteSqlRawAsync(
                "INSERT INTO [ClientGalleryDownloadGrant] ([GrantId], [GalleryId], [Email], [Count], [Source], [TenantId], [CreatedByUserId], [CreatedAt], [ModifiedByUserId], [ModifiedAt], [IsDeleted]) " +
                $"VALUES (NEWID(), '{gallery.Id}', 'jo@example.com', 9999, 'gift', 'tenant-a', 'x', SYSDATETIMEOFFSET(), 'x', SYSDATETIMEOFFSET(), 0)"));
            Assert.Contains("block predicate", planted.Message, StringComparison.OrdinalIgnoreCase);

            // ---- Deleting the gallery takes its records, and only when its own site's job runs
            await Kit(TenantA).Delete(gallery.Id);
            var message = new ClientGalleryJobMessage("b", ClientGalleryJobNames.DeleteGallery, gallery.Id);
            await Kit(TenantB).Run(message);
            Assert.True(Scalar("SELECT COUNT(*) FROM [ClientGalleryVisitor]", "tenant-a") > 0);

            await Kit(TenantA).Run(message with { Tenant = "a" });
            foreach (var table in Tables)
            {
                Assert.Equal(0, Scalar($"SELECT COUNT(*) FROM [{table}]", "tenant-a"));
            }
        }
    }
}
