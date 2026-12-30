using System.Collections.Concurrent;
using System.Data.Common;
using Elysian.Application.Features.ClientGalleries.Models;
using Elysian.Domain.Constants;
using Elysian.Domain.Data;
using Elysian.Infrastructure.Context;
using Elysian.Infrastructure.Identity;
using Finbuckle.MultiTenant;
using Finbuckle.MultiTenant.Abstractions;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using SixLabors.ImageSharp;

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
            public IMultiTenantContext<ElysianTenantInfo> MultiTenantContext { get; } = new MultiTenantContext<ElysianTenantInfo>(tenant);

            IMultiTenantContext IMultiTenantContextAccessor.MultiTenantContext => (IMultiTenantContext)MultiTenantContext;
        }

        private ElysianContext Context(ElysianTenantInfo tenant, bool bypass = false, params IInterceptor[] also)
        {
            var builder = new DbContextOptionsBuilder<ElysianContext>()
                .UseSqlServer(ConnectionString)
                .AddInterceptors(new TenantSessionContextInterceptor(bypass), new AuditableEntityInterceptor(new ClaimsPrincipalAccessor(), world.Clock))
                .AddInterceptors(also);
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

        // ---- Replacing a photo

        private static byte[] Jpeg()
        {
            using var image = new SixLabors.ImageSharp.Image<SixLabors.ImageSharp.PixelFormats.Rgb24>(900, 600);
            using var stream = new MemoryStream();
            image.Save(stream, new SixLabors.ImageSharp.Formats.Jpeg.JpegEncoder());
            return stream.ToArray();
        }

        /// <summary>A published gallery's photo with a replacement uploaded and waiting to be processed</summary>
        private async Task<(Guid Gallery, Guid Old, Guid New)> Replacement(ElysianTenantInfo tenant)
        {
            var (gallery, photo) = await Kit(tenant).Published();
            var file = Jpeg();
            var upload = Assert.Single((await Kit(tenant).Replace(gallery.Id,
                new Elysian.Application.Features.ClientGalleries.Commands.ClientGalleryReplaceFile(photo.MediaId, "DSC_0042-edit.jpg", file.LongLength))).Uploads);
            var blob = await Kit(tenant).Context.ClientGalleryMedia.AsNoTracking().Where(m => m.MediaId == upload.MediaId).Select(m => m.OriginalBlobName).SingleAsync();
            lock (world.Storage.Originals)
            {
                world.Storage.Originals[blob] = file;
            }
            return (gallery.Id, photo.MediaId, upload.MediaId);
        }

        /// <summary>The photos a gallery shows, as the database has them: live, ready, and not a replacement</summary>
        private int Live(Guid gallery, Guid media, string tenant) => Scalar(
            $"SELECT COUNT(*) FROM [ClientGalleryMedia] WHERE [GalleryId] = '{gallery}' AND [MediaId] = '{media}' AND [IsDeleted] = 0 AND [Status] = 'Ready' AND [ReplacesMediaId] IS NULL", tenant);

        [Fact]
        public async Task A_replacement_processed_by_several_runs_at_once_is_swapped_in_once()
        {
            if (Server == null) return;

            var (gallery, old, replacement) = await Replacement(TenantA);
            var (theirs, theirOld, _) = await Replacement(TenantB);
            var before = await Kit(TenantA).Context.ClientGalleries.AsNoTracking().SingleAsync(g => g.GalleryId == gallery);
            var oldBytes = await Kit(TenantA).Context.ClientGalleryMedia.AsNoTracking().Where(m => m.MediaId == old).Select(m => m.OriginalSize + m.DerivedSize).SingleAsync();

            // The queue's message delivered four times at once, on as many instances
            var said = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Task.Run(() => Kit(TenantA).Process(gallery, replacement))));

            Assert.Equal(1, said.Count(s => s == Elysian.Application.Features.ClientGalleries.Commands.ProcessClientGalleryMediaCommandHandler.Swapped));
            Assert.All(said.Where(s => s != Elysian.Application.Features.ClientGalleries.Commands.ProcessClientGalleryMediaCommandHandler.Swapped),
                s => Assert.Equal(Elysian.Application.Features.ClientGalleries.Commands.ProcessClientGalleryMediaCommandHandler.AlreadyDone, s));
            Assert.Equal(1, Live(gallery, replacement, "tenant-a"));
            Assert.Equal(0, Live(gallery, old, "tenant-a"));

            var after = await Kit(TenantA).Context.ClientGalleries.AsNoTracking().SingleAsync(g => g.GalleryId == gallery);
            var newBytes = await Kit(TenantA).Context.ClientGalleryMedia.AsNoTracking().Where(m => m.MediaId == replacement).Select(m => m.OriginalSize + m.DerivedSize).SingleAsync();
            Assert.Equal(before.StoredBytes - oldBytes + newBytes, after.StoredBytes);
            Assert.Equal(before.ContentVersion + 1, after.ContentVersion);

            // Their photo and its replacement were never touched
            Assert.Equal(1, Live(theirs, theirOld, "tenant-b"));
            Assert.Equal(1, Scalar("SELECT COUNT(*) FROM [ClientGalleryMedia] WHERE [ReplacesMediaId] IS NOT NULL AND [IsDeleted] = 0", "tenant-b"));
        }

        [Fact]
        public async Task A_swap_racing_a_delete_of_the_old_photo_leaves_the_new_photo_or_nothing_and_never_both()
        {
            if (Server == null) return;

            for (var round = 0; round < 6; round++)
            {
                var (gallery, old, replacement) = await Replacement(TenantA);

                var swap = Task.Run(() => Kit(TenantA).Process(gallery, replacement));
                var delete = Task.Run(async () =>
                {
                    try
                    {
                        await Kit(TenantA).DeleteMedia(gallery, old);
                    }
                    catch (Elysian.Application.Exceptions.NotFoundException)
                    {
                        // The swap got there first: the photo the delete named is no longer in the gallery
                    }
                });
                await Task.WhenAll(swap, delete);

                // Either the new photo took the old one's place, or the delete won and the replacement went with it
                Assert.Equal(0, Live(gallery, old, "tenant-a"));
                var newLive = Live(gallery, replacement, "tenant-a");
                var newDropped = Scalar($"SELECT COUNT(*) FROM [ClientGalleryMedia] WHERE [MediaId] = '{replacement}' AND [IsDeleted] = 1", "tenant-a");
                Assert.Equal(1, newLive + newDropped);
                Assert.Equal(swap.Result == Elysian.Application.Features.ClientGalleries.Commands.ProcessClientGalleryMediaCommandHandler.Swapped, newLive == 1);
                Assert.Equal(0, Scalar($"SELECT COUNT(*) FROM [ClientGalleryMedia] WHERE [GalleryId] = '{gallery}' AND [ReplacesMediaId] IS NOT NULL AND [IsDeleted] = 0", "tenant-a"));
            }
        }

        [Fact]
        public async Task A_second_replace_racing_the_swap_never_loses_the_photo()
        {
            if (Server == null) return;

            for (var round = 0; round < 6; round++)
            {
                var (gallery, old, replacement) = await Replacement(TenantA);

                var swap = Task.Run(() => Kit(TenantA).Process(gallery, replacement));
                var again = Task.Run(async () =>
                {
                    try
                    {
                        await Kit(TenantA).Replace(gallery, new Elysian.Application.Features.ClientGalleries.Commands.ClientGalleryReplaceFile(old, "second.jpg", 1000));
                    }
                    catch (Elysian.Application.Exceptions.NotFoundException)
                    {
                        // The swap got there first: the photo named has been replaced
                    }
                });
                await Task.WhenAll(swap, again);

                // One photo is shown in that place, whichever won: the old one, or the first replacement
                Assert.Equal(1, Live(gallery, old, "tenant-a") + Live(gallery, replacement, "tenant-a"));
                Assert.Equal(swap.Result == Elysian.Application.Features.ClientGalleries.Commands.ProcessClientGalleryMediaCommandHandler.Swapped,
                    Live(gallery, replacement, "tenant-a") == 1);
            }
        }

        // ---- Cut B: folders and bulk

        [Fact]
        public async Task Two_bulk_deletes_of_the_same_galleries_at_once_delete_each_and_touch_nothing_of_another_site()
        {
            if (Server == null) return;

            for (var round = 0; round < 4; round++)
            {
                var ids = new List<Guid>();
                for (var i = 0; i < 4; i++)
                {
                    ids.Add((await Kit(TenantA).Published(title: $"Gallery {i}")).Gallery.Id);
                }
                var (theirs, _) = await Kit(TenantB).Published(title: "Theirs");

                var outcomes = await Task.WhenAll(Enumerable.Range(0, 2).Select(_ => Task.Run(async () =>
                {
                    try
                    {
                        return (await Kit(TenantA).BulkDelete(ids)).Changed;
                    }
                    catch (Elysian.Application.Exceptions.NotFoundException)
                    {
                        // The other got to some of them first: the ids are checked all or nothing
                        return -1;
                    }
                })));

                Assert.Contains(outcomes, o => o > 0);
                foreach (var id in ids)
                {
                    Assert.Equal(0, Scalar($"SELECT COUNT(*) FROM [ClientGallery] WHERE [GalleryId] = '{id}' AND [IsDeleted] = 0", "tenant-a"));
                    Assert.Equal(0, Scalar($"SELECT COUNT(*) FROM [ClientGalleryMedia] WHERE [GalleryId] = '{id}' AND [IsDeleted] = 0", "tenant-a"));
                    Assert.Contains(world.Queue.Of(Elysian.Application.Features.ClientGalleries.ClientGalleryJobNames.DeleteGallery), m => m.GalleryId == id && m.Tenant == "a");
                }
                Assert.Equal(1, Scalar($"SELECT COUNT(*) FROM [ClientGallery] WHERE [GalleryId] = '{theirs.Id}' AND [IsDeleted] = 0", "tenant-b"));
                Assert.Equal(1, Scalar($"SELECT COUNT(*) FROM [ClientGalleryMedia] WHERE [GalleryId] = '{theirs.Id}' AND [IsDeleted] = 0", "tenant-b"));
            }
        }

        [Fact]
        public async Task A_bulk_naming_a_gallery_of_another_site_is_refused_whole_by_the_database_too()
        {
            if (Server == null) return;

            var (mine, _) = await Kit(TenantA).Published(title: "Mine");
            var (theirs, _) = await Kit(TenantB).Published(title: "Theirs");

            await Assert.ThrowsAsync<Elysian.Application.Exceptions.NotFoundException>(() => Kit(TenantA).BulkDelete([mine.Id, theirs.Id]));
            await Assert.ThrowsAsync<Elysian.Application.Exceptions.NotFoundException>(() => Kit(TenantA).Bulk([mine.Id, theirs.Id], "star", starred: true));

            Assert.Equal(1, Scalar($"SELECT COUNT(*) FROM [ClientGallery] WHERE [GalleryId] = '{mine.Id}' AND [IsDeleted] = 0 AND [IsStarred] = 0", "tenant-a"));
            Assert.Equal(1, Scalar($"SELECT COUNT(*) FROM [ClientGallery] WHERE [GalleryId] = '{theirs.Id}' AND [IsDeleted] = 0 AND [IsStarred] = 0", "tenant-b"));
        }

        [Fact]
        public async Task Folders_are_kept_apart_by_the_database_and_deleting_one_leaves_its_galleries_in_none()
        {
            if (Server == null) return;

            var folder = await Kit(TenantA).CreateFolder("Weddings");
            var (gallery, _) = await Kit(TenantA).Published();
            await Kit(TenantA).Bulk([gallery.Id], "folder", folderId: folder.Id);
            await Kit(TenantB).CreateFolder("Theirs");

            // Row-level security alone, under another tenant's session
            Assert.Equal(1, Scalar("SELECT COUNT(*) FROM [ClientGalleryFolder]", "tenant-a"));
            Assert.Equal(1, Scalar("SELECT COUNT(*) FROM [ClientGalleryFolder]", "tenant-b"));
            Assert.Equal(0, Scalar($"SELECT COUNT(*) FROM [ClientGalleryFolder] WHERE [FolderId] = '{folder.Id}'", "tenant-b"));
            Assert.Equal(1, Scalar($"SELECT COUNT(*) FROM [ClientGallery] WHERE [FolderId] = '{folder.Id}'", "tenant-a"));

            var slug = await Kit(TenantA).Context.ClientGalleryFolders.Where(f => f.FolderId == folder.Id).Select(f => f.Slug).SingleAsync();
            await Assert.ThrowsAsync<Elysian.Application.Exceptions.NotFoundException>(() => Kit(TenantB).DeleteFolder(folder.Id));
            Assert.True(await Kit(TenantA).DeleteFolder(folder.Id));
            Assert.Equal(0, Scalar($"SELECT COUNT(*) FROM [ClientGallery] WHERE [FolderId] = '{folder.Id}'", "tenant-a"));
            Assert.Equal(0, Scalar("SELECT COUNT(*) FROM [ClientGalleryFolder] WHERE [IsDeleted] = 0", "tenant-a"));

            // Its slug is free again for a new folder: the unique index skips deleted rows
            var again = Kit(TenantA);
            again.Context.ClientGalleryFolders.Add(new ClientGalleryFolder { FolderId = Guid.NewGuid(), Name = "Again", Slug = slug });
            await again.Context.SaveChangesAsync();
        }

        // ---- Cut B: move and copy

        /// <summary>A published gallery with one ready photo, another gallery, and the copy (or move) of the photo saved but not made</summary>
        private async Task<(Guid From, Guid Photo, Guid To, Guid Copy)> Copying(ElysianTenantInfo tenant, bool move)
        {
            var (from, photo) = await Kit(tenant).Published(title: "From");
            var to = await Kit(tenant).Create("To");
            await Kit(tenant).Copy(from.Id, to.Id, to.Sets[0].Id, move, photo.MediaId);
            var copy = await Kit(tenant).Context.ClientGalleryMedia.AsNoTracking().Where(m => m.GalleryId == to.Id).Select(m => m.MediaId).SingleAsync();
            return (from.Id, photo.MediaId, to.Id, copy);
        }

        private long Stored(Guid gallery, string tenant) =>
            Scalar($"SELECT CAST([StoredBytes] AS int) FROM [ClientGallery] WHERE [GalleryId] = '{gallery}'", tenant);

        [Fact]
        public async Task A_move_delivered_several_times_at_once_is_made_once()
        {
            if (Server == null) return;

            var (from, photo, to, copy) = await Copying(TenantA, move: true);
            var (theirFrom, theirPhoto, _, _) = await Copying(TenantB, move: true);
            var before = (Stored(from, "tenant-a"), Stored(to, "tenant-a"));
            var bytes = await Kit(TenantA).Context.ClientGalleryMedia.AsNoTracking().Where(m => m.MediaId == photo)
                .Select(m => m.OriginalSize + m.DerivedSize).SingleAsync();

            var said = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Task.Run(() => Kit(TenantA).CopyJob(to, copy))));

            Assert.Equal(1, said.Count(s => s == Elysian.Application.Features.ClientGalleries.Commands.ProcessClientGalleryCopyCommandHandler.Moved));
            Assert.All(said.Where(s => s != Elysian.Application.Features.ClientGalleries.Commands.ProcessClientGalleryCopyCommandHandler.Moved),
                s => Assert.Equal(Elysian.Application.Features.ClientGalleries.Commands.ProcessClientGalleryCopyCommandHandler.AlreadyDone, s));
            Assert.Equal(1, Live(to, copy, "tenant-a"));
            Assert.Equal(0, Live(from, photo, "tenant-a"));
            Assert.Equal(before.Item1 - bytes, Stored(from, "tenant-a"));
            Assert.Equal(before.Item2 + bytes, Stored(to, "tenant-a"));

            // The other site's photo and its own copy were never touched
            Assert.Equal(1, Live(theirFrom, theirPhoto, "tenant-b"));
            Assert.Equal(1, Scalar("SELECT COUNT(*) FROM [ClientGalleryMedia] WHERE [CopyOfMediaId] IS NOT NULL AND [Status] = 'Processing'", "tenant-b"));
        }

        /// <summary>Does something once, just before a request reads photos for the second time</summary>
        private sealed class BeforeTheSecondPhotoRead(Func<Task> act) : DbCommandInterceptor
        {
            private int reads;

            public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData,
                InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
            {
                if (command.CommandText.Contains("FROM [ClientGalleryMedia]") && ++reads == 2)
                {
                    await act();
                }
                return result;
            }
        }

        [Fact]
        public async Task A_second_delivery_that_finds_the_source_already_moved_says_so_and_leaves_the_photo_alone()
        {
            if (Server == null) return;

            var (from, photo, to, copy) = await Copying(TenantA, move: true);

            // It reads the copy, not yet made; the first delivery makes the whole move; then it looks for the source
            string? first = null;
            var late = new GalleryKit(Context(TenantA, also: new BeforeTheSecondPhotoRead(async () => first = await Kit(TenantA).CopyJob(to, copy))),
                new FixedTenantAccessor(TenantA), world);
            var second = await late.CopyJob(to, copy);

            Assert.Equal(Elysian.Application.Features.ClientGalleries.Commands.ProcessClientGalleryCopyCommandHandler.Moved, first);
            Assert.Equal(Elysian.Application.Features.ClientGalleries.Commands.ProcessClientGalleryCopyCommandHandler.AlreadyDone, second);
            Assert.Equal(1, Live(to, copy, "tenant-a"));
            Assert.Equal(0, Live(from, photo, "tenant-a"));
        }

        [Fact]
        public async Task A_move_racing_a_delete_of_its_source_never_leaves_two_photos_or_loses_the_copy_it_made()
        {
            if (Server == null) return;

            for (var round = 0; round < 6; round++)
            {
                var (from, photo, to, copy) = await Copying(TenantA, move: true);

                var job = Task.Run(() => Kit(TenantA).CopyJob(to, copy));
                var delete = Task.Run(() => Kit(TenantA).DeleteMedia(from, photo));
                await Task.WhenAll(job, delete);

                // The source is gone either way; the copy is a photo, or failed because its source went first
                Assert.Equal(0, Live(from, photo, "tenant-a"));
                var copyLive = Live(to, copy, "tenant-a");
                var copyFailed = Scalar($"SELECT COUNT(*) FROM [ClientGalleryMedia] WHERE [MediaId] = '{copy}' AND [Status] = 'Failed' AND [IsDeleted] = 0", "tenant-a");
                Assert.Equal(1, copyLive + copyFailed);
                Assert.Equal(job.Result.StartsWith("Failed"), copyFailed == 1);
            }
        }

        [Fact]
        public async Task A_copy_to_a_gallery_of_another_site_is_refused_by_the_database_too()
        {
            if (Server == null) return;

            var (from, photo) = await Kit(TenantA).Published(title: "Mine");
            var theirs = await Kit(TenantB).Create("Theirs");

            await Assert.ThrowsAsync<Elysian.Application.Exceptions.NotFoundException>(
                () => Kit(TenantA).Copy(from.Id, theirs.Id, theirs.Sets[0].Id, true, photo.MediaId));
            await Assert.ThrowsAsync<Elysian.Application.Exceptions.NotFoundException>(
                () => Kit(TenantB).Copy(theirs.Id, theirs.Id, theirs.Sets[0].Id, false, photo.MediaId));

            Assert.Equal(0, Scalar("SELECT COUNT(*) FROM [ClientGalleryMedia] WHERE [CopyOfMediaId] IS NOT NULL", "tenant-a"));
            Assert.Equal(0, Scalar("SELECT COUNT(*) FROM [ClientGalleryMedia]", "tenant-b"));
        }

        // ---- Cut B: activity, figures and files across the site

        [Fact]
        public async Task The_sites_feed_figures_and_files_are_read_by_the_database_with_only_its_own_live_galleries()
        {
            if (Server == null) return;

            var mine = await Kit(TenantA).Create("Mine");
            var gone = await Kit(TenantA).Create("Gone");
            var theirs = await Kit(TenantB).Create("Theirs");
            await Kit(TenantA).AddActivity(mine.Id, ClientGalleryActivityKinds.Registered, "ann@example.com");
            await Kit(TenantA).AddActivity(gone.Id, ClientGalleryActivityKinds.Invited, "gone@example.com");
            await Kit(TenantB).AddActivity(theirs.Id, ClientGalleryActivityKinds.Invited, "them@example.com");
            await Kit(TenantA).Delete(gone.Id);

            var feed = await Kit(TenantA).SiteActivity(kinds: "registered,invited");
            Assert.Equal([(mine.Id, "Mine")], feed.Items.Select(i => (i.GalleryId, i.GalleryTitle)));
            Assert.Equal([theirs.Id], (await Kit(TenantB).SiteActivity()).Items.Select(i => i.GalleryId));
            Assert.Equal(30, (await Kit(TenantA).SiteStats()).Days.Count);

            var activity = System.Text.Encoding.UTF8.GetString((await Kit(TenantA).SiteActivityExport()).Content);
            Assert.Contains("ann@example.com", activity);
            Assert.DoesNotContain("gone@example.com", activity);
            Assert.DoesNotContain("them@example.com", activity);
            var galleries = System.Text.Encoding.UTF8.GetString((await Kit(TenantA).GalleriesExport()).Content);
            Assert.Contains("Mine", galleries);
            Assert.DoesNotContain("Theirs", galleries);

            await Assert.ThrowsAsync<Elysian.Application.Exceptions.NotFoundException>(() => Kit(TenantB).ActivityExport(mine.Id));
            await Assert.ThrowsAsync<Elysian.Application.Exceptions.NotFoundException>(() => Kit(TenantB).ListsExport(mine.Id));
        }
    }
}
