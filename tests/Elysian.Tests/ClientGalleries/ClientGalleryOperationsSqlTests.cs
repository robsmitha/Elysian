using System.Collections.Concurrent;
using Elysian.Application.Features.ClientGalleries.Models;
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
    /// Phase 5's operations against a real SQL Server: the migration and what it leaves existing galleries
    /// as, the index that lets one reminder in for each contact and closing date, reminders written and sent
    /// by runs at the same moment, and row-level security on the presets table. None of these exist in the
    /// in-memory provider. Set ELYSIAN_TEST_SQL to a server-level connection string (no database), as for
    /// ClientGalleryDeliverySqlTests; each run creates and drops its own database. Without the variable these
    /// tests pass without doing anything.
    /// </summary>
    public sealed class ClientGalleryOperationsSqlTests : IDisposable
    {
        private static readonly string? Server = Environment.GetEnvironmentVariable("ELYSIAN_TEST_SQL");

        private static readonly ElysianTenantInfo TenantA = new() { Id = "tenant-a", Identifier = "a", Name = "A" };
        private static readonly ElysianTenantInfo TenantB = new() { Id = "tenant-b", Identifier = "b", Name = "B" };

        private readonly string database = $"Elysian_OperationsTest_{Guid.NewGuid():N}";
        private readonly ConcurrentBag<ElysianContext> contexts = [];
        private readonly GalleryWorld world = new();

        private string ConnectionString => new SqlConnectionStringBuilder(Server) { InitialCatalog = database }.ConnectionString;

        public ClientGalleryOperationsSqlTests()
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
            public IMultiTenantContext<ElysianTenantInfo> MultiTenantContext { get; } = new MultiTenantContext<ElysianTenantInfo> { TenantInfo = tenant };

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

        /// <summary>A request of its own: a new context, as each request has</summary>
        private GalleryKit Kit(ElysianTenantInfo tenant) => new(Context(tenant), new FixedTenantAccessor(tenant), world);

        private int Scalar(string sql, string? tenant)
        {
            using var connection = new SqlConnection(ConnectionString);
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "EXEC sp_set_session_context N'TenantId', @tenant; EXEC sp_set_session_context N'TenantBypass', NULL; " + sql;
            command.Parameters.AddWithValue("@tenant", (object?)tenant ?? DBNull.Value);
            return (int)command.ExecuteScalar()!;
        }

        /// <summary>A published gallery that closes in 90 days, with this many contacts</summary>
        private async Task<(ClientGalleryDetailModel Gallery, List<ClientGalleryContactModel> Contacts)> Closing(ElysianTenantInfo tenant, int contacts)
        {
            var (gallery, _) = await Kit(tenant).Published();
            var added = new List<ClientGalleryContactModel>();
            for (var i = 1; i <= contacts; i++)
            {
                added.Add(await Kit(tenant).AddContact(gallery.Id, $"Person {i}", $"person{i}@example.com"));
            }
            return (gallery, added);
        }

        // ---- The migration

        [Fact]
        public async Task A_gallery_from_before_is_unstarred_and_reminds_nobody_and_its_photos_replace_nothing()
        {
            if (Server == null) return;

            var (gallery, photo) = await Kit(TenantA).Published();
            // What the migration gives a row that was already there: each new column's default
            await Kit(TenantA).Context.Database.ExecuteSqlRawAsync(
                "UPDATE [ClientGallery] SET [IsStarred] = DEFAULT, [Reminder] = DEFAULT WHERE [GalleryId] = {0}", gallery.Id);

            var read = await Kit(TenantA).Context.ClientGalleries.AsNoTracking().SingleAsync(g => g.GalleryId == gallery.Id);
            Assert.False(read.IsStarred);
            Assert.Equal(ClientGalleryReminder.Off, read.Reminder);
            Assert.Null((await Kit(TenantA).Context.ClientGalleryMedia.AsNoTracking().SingleAsync(m => m.MediaId == photo.MediaId)).ReplacesMediaId);
            Assert.Equal(0, Scalar("SELECT COUNT(*) FROM [ClientGalleryEmail] WHERE [ReminderFor] IS NOT NULL", "tenant-a"));
        }

        [Fact]
        public async Task Presets_are_kept_to_their_own_site_by_the_database()
        {
            if (Server == null) return;

            var a = Kit(TenantA);
            a.Context.ClientGalleryPresets.Add(new ClientGalleryPreset { PresetId = Guid.NewGuid(), Name = "Weddings" });
            await a.Context.SaveChangesAsync();

            Assert.Equal(1, Scalar("SELECT COUNT(*) FROM [ClientGalleryPreset]", "tenant-a"));
            Assert.Equal(0, Scalar("SELECT COUNT(*) FROM [ClientGalleryPreset]", "tenant-b"));
            // Strict: a connection that names no site sees nothing
            Assert.Equal(0, Scalar("SELECT COUNT(*) FROM [ClientGalleryPreset]", null));

            var b = Kit(TenantB);
            Assert.Equal(0, await b.Context.ClientGalleryPresets.IgnoreQueryFilters().CountAsync());
            Assert.Equal(0, await b.Context.Database.ExecuteSqlRawAsync("UPDATE [ClientGalleryPreset] SET [Name] = 'taken'"));
            var planted = await Assert.ThrowsAsync<SqlException>(() => b.Context.Database.ExecuteSqlRawAsync(
                "INSERT INTO [ClientGalleryPreset] ([PresetId], [Name], [IsDefault], [Design], [Privacy], [Downloads], [Favorites], [Reminder], [Language], [AccessCode], [SetNames], " +
                "[TenantId], [CreatedByUserId], [CreatedAt], [ModifiedByUserId], [ModifiedAt], [IsDeleted]) " +
                $"VALUES ('{Guid.NewGuid()}', 'Planted', 0, 'x', 'x', 'x', 'x', 'x', 'en', 1, 'x', 'tenant-a', 'x', SYSDATETIMEOFFSET(), 'x', SYSDATETIMEOFFSET(), 0)"));
            Assert.Contains("block predicate", planted.Message, StringComparison.OrdinalIgnoreCase);
        }

        // ---- Reminders

        [Fact]
        public async Task The_database_lets_in_one_reminder_for_each_contact_and_closing_date()
        {
            if (Server == null) return;

            var (gallery, contacts) = await Closing(TenantA, 1);
            ClientGalleryEmail Row(DateTimeOffset? closes, string kind = ClientGalleryEmailKinds.Reminder) => new()
            {
                EmailId = Guid.NewGuid(), GalleryId = gallery.Id, ContactId = contacts[0].Id, Kind = kind, ToEmail = "person1@example.com",
                Subject = "x", Status = ClientGalleryEmailStatuses.Cancelled, ReminderFor = closes,
            };

            var a = Kit(TenantA);
            a.Context.ClientGalleryEmails.Add(Row(gallery.ExpiresAt));
            await a.Context.SaveChangesAsync();

            // The same contact and date again is refused, whatever became of the first
            var again = Kit(TenantA);
            again.Context.ClientGalleryEmails.Add(Row(gallery.ExpiresAt));
            var refused = await Assert.ThrowsAsync<DbUpdateException>(() => again.Context.SaveChangesAsync());
            Assert.Contains(((SqlException)refused.InnerException!).Number, new[] { 2601, 2627 });

            // Another date is another reminder, and the index holds nothing but reminders
            var other = Kit(TenantA);
            other.Context.ClientGalleryEmails.Add(Row(gallery.ExpiresAt!.Value.AddDays(1)));
            other.Context.ClientGalleryEmails.Add(Row(null, ClientGalleryEmailKinds.Invitation));
            other.Context.ClientGalleryEmails.Add(Row(null, ClientGalleryEmailKinds.Invitation));
            await other.Context.SaveChangesAsync();
            Assert.Equal(4, Scalar("SELECT COUNT(*) FROM [ClientGalleryEmail]", "tenant-a"));
        }

        [Fact]
        public async Task Reminder_runs_at_the_same_moment_write_one_row_for_each_contact()
        {
            if (Server == null) return;

            var (gallery, _) = await Closing(TenantA, 6);
            var (theirs, _) = await Closing(TenantB, 2);
            world.Clock.Now = gallery.ExpiresAt!.Value.AddDays(-7).AddMinutes(1);

            // The timer's message delivered five times at once, on as many instances
            var said = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => Task.Run(() => Kit(TenantA).Reminders())));

            Assert.Equal(6, Scalar("SELECT COUNT(*) FROM [ClientGalleryEmail] WHERE [Kind] = 'reminder' AND [Status] = 'scheduled'", "tenant-a"));
            Assert.Equal(6, said.Sum(s => int.Parse(s.Split(' ')[1])));
            Assert.Equal(0, Scalar("SELECT COUNT(*) FROM [ClientGalleryEmail]", "tenant-b"));

            // Their run writes theirs, and only theirs
            await Kit(TenantB).Reminders();
            Assert.Equal(2, Scalar($"SELECT COUNT(*) FROM [ClientGalleryEmail] WHERE [GalleryId] = '{theirs.Id}'", "tenant-b"));
            Assert.Equal(6, Scalar("SELECT COUNT(*) FROM [ClientGalleryEmail]", "tenant-a"));
        }

        [Fact]
        public async Task A_reminder_taken_by_two_mail_runs_at_once_is_sent_once()
        {
            if (Server == null) return;

            var (gallery, _) = await Closing(TenantA, 4);
            world.Clock.Now = gallery.ExpiresAt!.Value.AddDays(-7).AddMinutes(1);
            await Kit(TenantA).Reminders();

            var said = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Task.Run(() => Kit(TenantA).MailJob())));

            Assert.Equal(4, world.Email.Sent.Count);
            Assert.Equal(4, world.Email.Sent.Select(e => e.To).Distinct().Count());
            Assert.Equal(4, said.Sum(s => int.Parse(s.Split(' ')[1].TrimEnd(','))));
            Assert.Equal(4, Scalar("SELECT COUNT(*) FROM [ClientGalleryEmail] WHERE [Kind] = 'reminder' AND [Status] = 'sent'", "tenant-a"));
            // One line in the feed for each run that sent any
            Assert.Equal(said.Count(s => !s.StartsWith("Sent 0,")),
                Scalar("SELECT COUNT(*) FROM [ClientGalleryActivity] WHERE [Kind] = 'reminded'", "tenant-a"));
        }

        // ---- Presets

        [Fact]
        public async Task The_database_holds_one_default_preset_a_site_and_a_deleted_one_is_not_it()
        {
            if (Server == null) return;

            var first = await Kit(TenantA).CreatePreset("First", isDefault: true);
            var planted = Kit(TenantA);
            planted.Context.ClientGalleryPresets.Add(new ClientGalleryPreset { PresetId = Guid.NewGuid(), Name = "Second", IsDefault = true });
            var refused = await Assert.ThrowsAsync<DbUpdateException>(() => planted.Context.SaveChangesAsync());
            Assert.Contains(((SqlException)refused.InnerException!).Number, new[] { 2601, 2627 });

            // Each site has its own; a deleted default is no default
            await Kit(TenantB).CreatePreset("Theirs", isDefault: true);
            await Kit(TenantA).DeletePreset(first.Id);
            await Kit(TenantA).CreatePreset("Third", isDefault: true);
            Assert.Equal(1, Scalar("SELECT COUNT(*) FROM [ClientGalleryPreset] WHERE [IsDefault] = 1 AND [IsDeleted] = 0", "tenant-a"));
            Assert.Equal(1, Scalar("SELECT COUNT(*) FROM [ClientGalleryPreset] WHERE [IsDefault] = 1", "tenant-b"));
        }

        [Fact]
        public async Task Presets_made_the_default_at_the_same_moment_leave_one_default()
        {
            if (Server == null) return;

            var presets = new List<Guid>();
            for (var i = 0; i < 6; i++)
            {
                presets.Add((await Kit(TenantA).CreatePreset($"Preset {i}")).Id);
            }
            var theirs = await Kit(TenantB).CreatePreset("Theirs", isDefault: true);

            for (var round = 0; round < 3; round++)
            {
                // Each made the default by its own request, all at once; a request that keeps colliding is told to try again
                var outcomes = await Task.WhenAll(presets.Select(id => Task.Run(async () =>
                {
                    try
                    {
                        return (await Kit(TenantA).PresetDefault(id)).IsDefault;
                    }
                    catch (Elysian.Application.Exceptions.ConflictException)
                    {
                        return false;
                    }
                })));

                Assert.Contains(true, outcomes);
                Assert.Equal(1, Scalar("SELECT COUNT(*) FROM [ClientGalleryPreset] WHERE [IsDefault] = 1 AND [IsDeleted] = 0", "tenant-a"));

                // New ones made the default at once, too
                await Task.WhenAll(Enumerable.Range(0, 3).Select(i => Task.Run(async () =>
                {
                    try
                    {
                        await Kit(TenantA).CreatePreset($"Round {round} new {i}", isDefault: true);
                    }
                    catch (Elysian.Application.Exceptions.ConflictException)
                    {
                    }
                })));
                Assert.Equal(1, Scalar("SELECT COUNT(*) FROM [ClientGalleryPreset] WHERE [IsDefault] = 1 AND [IsDeleted] = 0", "tenant-a"));
            }

            // Another site's default was never touched
            Assert.Equal(theirs.Id, Assert.Single((await Kit(TenantB).Presets()).Presets, p => p.IsDefault).Id);
        }
    }
}
