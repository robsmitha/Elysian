using System.Collections.Concurrent;
using Elysian.Application.Exceptions;
using Elysian.Application.Features.ClientGalleries;
using Elysian.Application.Features.ClientGalleries.Commands;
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
    /// Phase 6's watermark against a real SQL Server: what the migration leaves existing galleries as,
    /// row-level security and the unique version on the watermark table, saves at the same moment, and the
    /// gallery's lock when drawing jobs and new photos run at once. None of these exist in the in-memory
    /// provider. Set ELYSIAN_TEST_SQL to a server-level connection string (no database), as for
    /// ClientGalleryOperationsSqlTests; each run creates and drops its own database. Without the variable
    /// these tests pass without doing anything.
    /// </summary>
    public sealed class ClientGalleryWatermarkSqlTests : IDisposable
    {
        private static readonly string? Server = Environment.GetEnvironmentVariable("ELYSIAN_TEST_SQL");

        private static readonly ElysianTenantInfo TenantA = new() { Id = "tenant-a", Identifier = "a", Name = "A" };
        private static readonly ElysianTenantInfo TenantB = new() { Id = "tenant-b", Identifier = "b", Name = "B" };

        private readonly string database = $"Elysian_WatermarkTest_{Guid.NewGuid():N}";
        private readonly ConcurrentBag<ElysianContext> contexts = [];
        private readonly GalleryWorld world = new();

        private string ConnectionString => new SqlConnectionStringBuilder(Server) { InitialCatalog = database }.ConnectionString;

        public ClientGalleryWatermarkSqlTests()
        {
            if (Server == null)
            {
                return;
            }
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

        private long Long(string sql, string? tenant)
        {
            using var connection = new SqlConnection(ConnectionString);
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "EXEC sp_set_session_context N'TenantId', @tenant; EXEC sp_set_session_context N'TenantBypass', NULL; " + sql;
            command.Parameters.AddWithValue("@tenant", (object?)tenant ?? DBNull.Value);
            return Convert.ToInt64(command.ExecuteScalar() ?? 0L);
        }

        private static byte[] Jpeg()
        {
            using var image = new SixLabors.ImageSharp.Image<SixLabors.ImageSharp.PixelFormats.Rgb24>(600, 400);
            using var stream = new MemoryStream();
            image.Save(stream, new SixLabors.ImageSharp.Formats.Jpeg.JpegEncoder());
            return stream.ToArray();
        }

        private static SaveClientGalleryWatermarkCommand Logo(int baseVersion) =>
            new(baseVersion, "logo", null, null, ClientGalleryWatermarkDrawingTests.Logo(), "bottom-right", 20, 60);

        /// <summary>A published gallery with this many ready photos whose originals can be drawn on</summary>
        private async Task<Guid> Open(ElysianTenantInfo tenant, int photos)
        {
            var (gallery, first) = await Kit(tenant).Published();
            var all = new List<Guid> { first.MediaId };
            for (var i = 2; i <= photos; i++)
            {
                all.Add((await Kit(tenant).AddReadyPhoto(gallery.Id, gallery.Sets[0].Id, $"DSC_{i:0000}.jpg")).MediaId);
            }
            var names = await Kit(tenant).Context.ClientGalleryMedia.AsNoTracking().Where(m => all.Contains(m.MediaId)).Select(m => m.OriginalBlobName).ToListAsync();
            lock (world.Storage.Originals)
            {
                names.ForEach(name => world.Storage.Originals[name] = Jpeg());
            }
            return gallery.Id;
        }

        private async Task SwitchOn(ElysianTenantInfo tenant, Guid galleryId)
        {
            var current = await Kit(tenant).Current(galleryId);
            await Kit(tenant).Update(current with { Privacy = current.Privacy! with { Watermark = true } });
        }

        private List<ClientGalleryJobMessage> Queued(string tenant, string job)
        {
            lock (world.Queue.Sent)
            {
                return [.. world.Queue.Sent.Select(s => s.Message).Where(m => m.Tenant == tenant && m.Job == job)];
            }
        }

        /// <summary>What the gallery's total should be: every live ready photo's files, marked ones included</summary>
        private long Counted(Guid galleryId, string tenant) => Long(
            $"SELECT COALESCE(SUM([OriginalSize] + [DerivedSize] + [MarkedSize]), 0) FROM [ClientGalleryMedia] WHERE [GalleryId] = '{galleryId}' AND [IsDeleted] = 0 AND [Status] = 'Ready'", tenant);

        private long Stored(Guid galleryId, string tenant) => Long($"SELECT [StoredBytes] FROM [ClientGallery] WHERE [GalleryId] = '{galleryId}'", tenant);

        // ---- The migration and the table

        [Fact]
        public async Task A_gallery_from_before_shows_no_watermark_and_counts_no_marked_bytes()
        {
            if (Server == null) return;

            var gallery = await Open(TenantA, 1);

            var detail = await Kit(TenantA).Get(gallery);
            Assert.Equal((false, false, "off"), (detail.Privacy.Watermark, detail.Downloads.Watermark, detail.Watermark!.State));
            Assert.Equal(0, Long($"SELECT COUNT(*) FROM [ClientGallery] WHERE [MarkVersion] IS NOT NULL OR [MarkQueuedAt] IS NOT NULL", "tenant-a"));
            Assert.Equal(0, Long($"SELECT COUNT(*) FROM [ClientGalleryMedia] WHERE [MarkedVersion] IS NOT NULL OR [MarkedSize] <> 0", "tenant-a"));
        }

        [Fact]
        public async Task Watermarks_are_kept_to_their_own_site_by_the_database_and_each_site_counts_its_own_versions()
        {
            if (Server == null) return;

            await Kit(TenantA).SaveWatermark(Logo(0));
            await Kit(TenantA).SaveWatermark(Logo(1));
            await Kit(TenantB).SaveWatermark(Logo(0));

            Assert.Equal(2, Long("SELECT COUNT(*) FROM [ClientGalleryWatermark]", "tenant-a"));
            Assert.Equal(1, Long("SELECT COUNT(*) FROM [ClientGalleryWatermark]", "tenant-b"));
            Assert.Equal(0, Long("SELECT COUNT(*) FROM [ClientGalleryWatermark]", null));
            Assert.Equal(1, (await Kit(TenantB).Watermark()).Watermark!.Version);
            await Assert.ThrowsAsync<NotFoundException>(() => Kit(TenantB).WatermarkImage(2));
            Assert.NotEmpty(await Kit(TenantA).WatermarkImage(2));
        }

        [Fact]
        public async Task Saves_made_from_the_same_version_at_the_same_moment_keep_one_and_tell_the_others()
        {
            if (Server == null) return;

            var outcomes = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Task.Run(async () =>
            {
                try
                {
                    await Kit(TenantA).SaveWatermark(Logo(0));
                    return "saved";
                }
                catch (ConflictException ex)
                {
                    return ex.Message;
                }
            })));

            Assert.Equal(1, outcomes.Count(o => o == "saved"));
            Assert.All(outcomes.Where(o => o != "saved"), o => Assert.Equal(ClientGalleryWatermarkRules.Changed, o));
            Assert.Equal(1, Long("SELECT COUNT(*) FROM [ClientGalleryWatermark]", "tenant-a"));
        }

        // ---- The gallery's lock

        [Fact]
        public async Task A_drawing_job_delivered_several_times_at_once_switches_over_once_and_counts_each_photo_once()
        {
            if (Server == null) return;

            await Kit(TenantA).SaveWatermark(Logo(0));
            var gallery = await Open(TenantA, 3);
            var theirs = await Open(TenantB, 1);
            await SwitchOn(TenantA, gallery);
            var before = await Kit(TenantA).Context.ClientGalleries.AsNoTracking().SingleAsync(g => g.GalleryId == gallery);
            var message = Queued("a", ClientGalleryJobNames.MarkGallery).Single();

            await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Task.Run(() => Kit(TenantA).Run(message))));
            // Whatever is left over, run as the queue would
            for (var i = 0; i < 10 && Long($"SELECT COUNT(*) FROM [ClientGallery] WHERE [GalleryId] = '{gallery}' AND [MarkVersion] = 1", "tenant-a") == 0; i++)
            {
                await Kit(TenantA).Run(message);
            }

            var after = await Kit(TenantA).Context.ClientGalleries.AsNoTracking().SingleAsync(g => g.GalleryId == gallery);
            Assert.Equal(1, after.MarkVersion);
            Assert.Equal(before.ContentVersion + 1, after.ContentVersion);
            Assert.Equal(Counted(gallery, "tenant-a"), Stored(gallery, "tenant-a"));
            Assert.Equal(3, Long($"SELECT COUNT(*) FROM [ClientGalleryMedia] WHERE [GalleryId] = '{gallery}' AND [MarkedVersion] = 1 AND [MarkedSize] > 0", "tenant-a"));

            // Their gallery was never touched
            Assert.Equal(0, Long($"SELECT COUNT(*) FROM [ClientGalleryMedia] WHERE [GalleryId] = '{theirs}' AND [MarkedVersion] IS NOT NULL", "tenant-b"));
            Assert.DoesNotContain(world.Storage.Media.Keys, k => k.StartsWith(ClientGalleryPaths.MarkPrefix("b", theirs)));
        }

        [Fact]
        public async Task New_photos_processed_while_the_gallery_switches_over_are_never_shown_without_the_set_it_shows()
        {
            if (Server == null) return;

            await Kit(TenantA).SaveWatermark(Logo(0));
            var gallery = await Open(TenantA, 3);
            var set = (await Kit(TenantA).Get(gallery)).Sets[0].Id;
            var uploads = new List<Guid>();
            for (var i = 0; i < 3; i++)
            {
                var upload = (await Kit(TenantA).Uploads(gallery, set, new ClientGalleryUploadFile($"new-{i}.jpg", 9000))).Uploads.Single();
                var blob = await Kit(TenantA).Context.ClientGalleryMedia.AsNoTracking().Where(m => m.MediaId == upload.MediaId).Select(m => m.OriginalBlobName).SingleAsync();
                lock (world.Storage.Originals)
                {
                    world.Storage.Originals[blob] = Jpeg();
                }
                await Kit(TenantA).Finished(gallery, upload.MediaId);
                uploads.Add(upload.MediaId);
            }
            await SwitchOn(TenantA, gallery);
            var message = Queued("a", ClientGalleryJobNames.MarkGallery).Single();

            // The drawing and the new photos at once
            await Task.WhenAll(uploads.Select(id => Task.Run(() => Kit(TenantA).Process(gallery, id)))
                .Append(Task.Run(() => Kit(TenantA).Run(message)))
                .Append(Task.Run(() => Kit(TenantA).Run(message))));
            for (var i = 0; i < 10 && Long($"SELECT COUNT(*) FROM [ClientGallery] WHERE [GalleryId] = '{gallery}' AND [MarkVersion] = 1", "tenant-a") == 0; i++)
            {
                await Kit(TenantA).Run(message);
            }

            Assert.Equal(1, Long($"SELECT COUNT(*) FROM [ClientGallery] WHERE [GalleryId] = '{gallery}' AND [MarkVersion] = 1", "tenant-a"));
            Assert.Equal(6, Long($"SELECT COUNT(*) FROM [ClientGalleryMedia] WHERE [GalleryId] = '{gallery}' AND [Status] = 'Ready' AND [IsDeleted] = 0", "tenant-a"));
            // Every photo shown has the set the gallery shows
            Assert.Equal(0, Long($"SELECT COUNT(*) FROM [ClientGalleryMedia] WHERE [GalleryId] = '{gallery}' AND [Status] = 'Ready' AND [IsDeleted] = 0 AND ([MarkedVersion] IS NULL OR [MarkedVersion] <> 1)", "tenant-a"));
            Assert.Equal(Counted(gallery, "tenant-a"), Stored(gallery, "tenant-a"));
        }
    }
}
