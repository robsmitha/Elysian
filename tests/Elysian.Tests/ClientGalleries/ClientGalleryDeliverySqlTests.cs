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
        [Fact]
        public async Task Email_and_ZIPs_work_on_a_real_database_and_keep_each_site_to_its_own_rows()
        {
            if (Server == null) return;

            foreach (var (tenant, hostName) in new[] { (TenantA, "a.framenice.com"), (TenantB, "b.framenice.com") })
            {
                var setup = Context(tenant);
                setup.TenantDomains.Add(new TenantDomain { Host = hostName, Kind = "subdomain", Status = "active", IsPrimary = true });
                await setup.SaveChangesAsync();
            }
            world.Settings.ArchivePartMaxFiles = 1;
            world.Settings.MaxArchivesBuilding = 10;
            var (gallery, _) = await Kit(TenantA).Published(d => d with { RequirePin = false });
            await Kit(TenantA).AddReadyPhoto(gallery.Id, gallery.Sets[0].Id, "second.jpg");
            await Kit(TenantA).AddReadyPhoto(gallery.Id, gallery.Sets[0].Id, "third.jpg");
            var contacts = new List<Guid>();
            for (var i = 1; i <= 4; i++)
            {
                contacts.Add((await Kit(TenantA).AddContact(gallery.Id, $"Person {i}", $"person{i}@example.com")).Id);
            }

            // ---- The site's wording: one row per kind, and a reset really frees its place
            await Kit(TenantA).SaveTemplate("invitation", "Ours: {{gallery_title}}", "Hi {{client_name}}");
            await Kit(TenantA).SaveTemplate("invitation", "Ours again: {{gallery_title}}", "Hi {{client_name}}");
            await Kit(TenantA).ResetTemplate("invitation");
            Assert.True((await Kit(TenantA).Templates()).Templates[0].IsDefault);
            await Kit(TenantA).SaveTemplate("invitation", "Ours: {{gallery_title}}", "Hi {{client_name}}");
            Assert.Equal(1, Scalar("SELECT COUNT(*) FROM [ClientGalleryEmailTemplate]", "tenant-a"));
            // The other site may have wording for the same kind
            await Kit(TenantB).SaveTemplate("invitation", "Theirs: {{gallery_title}}", "Hello");
            Assert.Equal("Ours: {{gallery_title}}", (await Kit(TenantA).Templates()).Templates[0].Subject);

            // ---- Invitations for later, one cancelled; two runs of the job at the same moment send each one once
            var due = world.Clock.Now.AddHours(1);
            var scheduled = (await Kit(TenantA).Invite(gallery.Id, contacts, sendAt: due)).Emails!;
            Assert.Equal("cancelled", (await Kit(TenantA).CancelEmail(gallery.Id, scheduled[3].Id)).Status);
            await Assert.ThrowsAsync<Application.Exceptions.ConflictException>(() => Kit(TenantA).CancelEmail(gallery.Id, scheduled[3].Id));

            var first = await Kit(TenantA).EmailLog(gallery.Id, take: 3);
            var rest = await Kit(TenantA).EmailLog(gallery.Id, first.Next);
            Assert.Equal((3, 1, null), (first.Emails.Count, rest.Emails.Count, rest.Next));
            Assert.Equal(4, first.Emails.Concat(rest.Emails).Select(e => e.Id).Distinct().Count());

            world.Clock.Now = due;
            await Task.WhenAll(Kit(TenantA).MailJob(), Kit(TenantA).MailJob(), Kit(TenantB).MailJob());

            Assert.Equal(["person1@example.com", "person2@example.com", "person3@example.com"], world.Email.Sent.Select(e => e.To).Order());
            Assert.All(world.Email.Sent, e => Assert.Equal("Ours: Smith Wedding", e.Subject));
            Assert.All(world.Email.Sent, e => Assert.Contains("https://a.framenice.com/g/", e.TextBody));
            Assert.Equal(3, Scalar("SELECT COUNT(*) FROM [ClientGalleryEmail] WHERE [Status] = 'sent' AND [Attempts] = 1", "tenant-a"));
            Assert.Equal(new Application.Interfaces.ClientGalleryMailQuota(30, 3, 27, 22, new DateTimeOffset(2026, 12, 5, 0, 0, 0, TimeSpan.Zero)), await Kit(TenantA).MailQuota());
            Assert.Equal(0, (await Kit(TenantB).MailQuota()).SentToday);
            Assert.Equal("Sent 0, waiting 0, cancelled 0, failed 0, download-ready 0", await Kit(TenantA).MailJob());

            // ---- A ZIP: asked for, its parts written by separate runs, counted from storage
            var jo = (await Kit(TenantA).Register(gallery.Slug, "jo@example.com", "Jo")).Token!;
            var asked = (await Kit(TenantA).Archive(gallery.Slug, token: jo)).Archive!;
            Assert.Equal(("building", 3), (asked.Status, asked.Parts));
            Assert.Equal(asked.ArchiveId, (await Kit(TenantA).Archive(gallery.Slug, token: jo)).Archive!.ArchiveId);
            var parts = world.Queue.Of("zip-part");

            await Kit(TenantA).Run(parts[2]);
            await Kit(TenantA).Run(parts[2]);
            await Kit(TenantA).Run(parts[0]);
            Assert.Equal(2, Scalar($"SELECT [PartsDone] FROM [ClientGalleryArchive] WHERE [ArchiveId] = '{asked.ArchiveId}'", "tenant-a"));
            Assert.Equal("building", (await Kit(TenantA).ArchiveStatus(gallery.Slug, asked.ArchiveId, jo)).Archive!.Status);
            Assert.Equal("building", (await Kit(TenantA).ArchiveLinks(gallery.Slug, asked.ArchiveId, token: jo)).Status);
            await Kit(TenantA).Run(parts[1]);
            await Kit(TenantA).Run(parts[1]);

            var ready = (await Kit(TenantA).ArchiveStatus(gallery.Slug, asked.ArchiveId, jo)).Archive!;
            Assert.Equal(("ready", 3, 3), (ready.Status, ready.Parts, ready.PartsDone));
            Assert.True(ready.Bytes > 15000);
            Assert.Equal(3, world.Storage.ArchiveUploads);

            // Two finishes at the same moment: one email
            var finish = world.Queue.Of("zip-finish")[0];
            world.Email.Sent.Clear();
            await Task.WhenAll(Kit(TenantA).Run(finish), Kit(TenantA).Run(finish), Kit(TenantA).MailJob());
            var email = Assert.Single(world.Email.Sent);
            Assert.Equal("jo@example.com", email.To);
            var link = System.Text.RegularExpressions.Regex.Match(email.TextBody, @"#archive=([0-9a-f-]{36})\.([A-Za-z0-9_-]+\.[A-Za-z0-9_-]+)");
            Assert.Equal(asked.ArchiveId, Guid.Parse(link.Groups[1].Value));

            // The links, by the cookie and by the email; the download is written once for the visitor
            Assert.Equal(3, (await Kit(TenantA).ArchiveLinks(gallery.Slug, asked.ArchiveId, token: jo)).Links!.Parts.Count);
            Assert.Equal(3, (await Kit(TenantA).ArchiveLinks(gallery.Slug, asked.ArchiveId, link.Groups[2].Value)).Links!.Parts.Count);
            Assert.Equal(1, Scalar("SELECT COUNT(*) FROM [ClientGalleryDownload] WHERE [ArchiveId] IS NOT NULL", "tenant-a"));

            // ---- The other site: nothing through the application
            var b = Kit(TenantB);
            var refused = new Func<Task>[]
            {
                () => Kit(TenantB).Invite(gallery.Id, [contacts[0]]),
                () => Kit(TenantB).CancelEmail(gallery.Id, scheduled[0].Id),
                () => Kit(TenantB).EmailLog(gallery.Id),
                () => Kit(TenantB).Preview("invitation", galleryId: gallery.Id),
                () => Kit(TenantB).Archive(gallery.Slug, token: jo),
                () => Kit(TenantB).ArchiveStatus(gallery.Slug, asked.ArchiveId, jo),
                () => Kit(TenantB).ArchiveLinks(gallery.Slug, asked.ArchiveId, token: jo),
                () => Kit(TenantB).ArchiveLinks(gallery.Slug, asked.ArchiveId, link.Groups[2].Value),
            };
            foreach (var request in refused)
            {
                await Assert.ThrowsAsync<Application.Exceptions.NotFoundException>(request);
            }
            // A gallery of their own at the same address opens nothing of the first site's either
            var (theirs, _) = await Kit(TenantB).Published(d => d with { RequirePin = false });
            await Kit(TenantB).Update(await Kit(TenantB).Current(theirs.Id) with { Slug = gallery.Slug });
            await Assert.ThrowsAsync<Application.Exceptions.NotFoundException>(() => Kit(TenantB).ArchiveLinks(gallery.Slug, asked.ArchiveId, link.Groups[2].Value));
            await Assert.ThrowsAsync<Application.Exceptions.NotFoundException>(() => Kit(TenantB).ArchiveStatus(gallery.Slug, asked.ArchiveId));
            await Assert.ThrowsAsync<Application.Exceptions.NotFoundException>(() => Kit(TenantB).Invite(theirs.Id, [contacts[0]]));
            await Assert.ThrowsAsync<Application.Exceptions.NotFoundException>(() => Kit(TenantB).CancelEmail(theirs.Id, scheduled[0].Id));
            Assert.Equal(ClientGalleryArchiveJobs.Gone, await Kit(TenantB).Run(new ClientGalleryJobMessage("b", "zip-part", gallery.Id, ArchiveId: asked.ArchiveId, Part: 1)));
            Assert.Equal("Nobody was waiting", await Kit(TenantB).Run(new ClientGalleryJobMessage("b", "zip-finish", gallery.Id, ArchiveId: asked.ArchiveId)));

            // ---- And nothing past it: the database itself keeps the rows apart
            foreach (var table in new[] { "ClientGalleryEmail", "ClientGalleryArchive", "ClientGalleryEmailTemplate" })
            {
                Assert.True(Scalar($"SELECT COUNT(*) FROM [{table}]", "tenant-a") > 0, $"{table} has no rows to guard");
                Assert.Equal(table == "ClientGalleryEmailTemplate" ? 1 : 0, Scalar($"SELECT COUNT(*) FROM [{table}]", "tenant-b"));
                Assert.Equal(0, Scalar($"SELECT COUNT(*) FROM [{table}]", null));
            }
            Assert.Equal(0, await b.Context.ClientGalleryArchives.IgnoreQueryFilters().CountAsync());
            Assert.Equal(0, await b.Context.ClientGalleryEmails.IgnoreQueryFilters().CountAsync());
            Assert.Equal(1, await b.Context.ClientGalleryEmailTemplates.IgnoreQueryFilters().CountAsync());
            Assert.Equal(0, await b.Context.Database.ExecuteSqlRawAsync("UPDATE [ClientGalleryEmail] SET [Status] = 'cancelled'"));
            Assert.Equal(0, await b.Context.Database.ExecuteSqlRawAsync("UPDATE [ClientGalleryArchive] SET [Status] = 'failed'"));
            Assert.Equal(0, await b.Context.Database.ExecuteSqlRawAsync("DELETE FROM [ClientGalleryArchive]"));
            Assert.Equal(1, await b.Context.Database.ExecuteSqlRawAsync("UPDATE [ClientGalleryEmailTemplate] SET [Subject] = 'Theirs still'"));
            Assert.Equal("Ours: {{gallery_title}}", (await Kit(TenantA).Templates()).Templates[0].Subject);

            // ---- The night: a ZIP that never finished is given up, one past its time is deleted, strangers are forgotten
            var stuck = (await Kit(TenantA).Archive(gallery.Slug, size: "web", token: jo)).Archive!;
            await Kit(TenantA).Me(gallery.Slug, address: "198.51.100.77");
            Assert.Equal("Deleted 0 ZIPs, gave up 0, forgot 0 visitors", await Kit(TenantA).Nightly());

            world.Clock.Now = world.Clock.Now.AddHours(3);
            Assert.Equal("Deleted 0 ZIPs, gave up 0, forgot 0 visitors", await Kit(TenantB).Nightly());
            Assert.Equal("Deleted 0 ZIPs, gave up 1, forgot 0 visitors", await Kit(TenantA).Nightly());
            Assert.Equal("failed", (await Kit(TenantA).ArchiveStatus(gallery.Slug, stuck.ArchiveId, jo)).Archive!.Status);
            Assert.Equal(1, Scalar($"SELECT COUNT(*) FROM [ClientGalleryEmail] WHERE [ArchiveId] = '{stuck.ArchiveId}' AND [Status] = 'failed'", "tenant-a"));
            // A part of it that arrives late writes nothing
            Assert.Equal(ClientGalleryArchiveJobs.GivenUp, await Kit(TenantA).Run(world.Queue.Of("zip-part").Last()));

            world.Clock.Now = world.Clock.Now.AddDays(61);
            Assert.Equal("Deleted 0 ZIPs, gave up 0, forgot 0 visitors", await Kit(TenantB).Nightly());
            Assert.Equal("Deleted 2 ZIPs, gave up 0, forgot 1 visitors", await Kit(TenantA).Nightly());
            Assert.Equal(0, Scalar("SELECT COUNT(*) FROM [ClientGalleryArchive]", "tenant-a"));
            Assert.Equal(1, Scalar("SELECT COUNT(*) FROM [ClientGalleryVisitor]", "tenant-a"));
            Assert.Empty(world.Storage.Archives);
            Assert.Equal("Deleted 0 ZIPs, gave up 0, forgot 0 visitors", await Kit(TenantA).Nightly());
        }
    }
}
