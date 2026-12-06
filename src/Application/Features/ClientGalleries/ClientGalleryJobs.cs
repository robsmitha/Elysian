using System.Text.Json;
using System.Text.Json.Serialization;
using Elysian.Application.Features.ClientGalleries.Commands;
using Elysian.Application.Features.ClientGalleries.Models;
using Elysian.Application.Interfaces;
using Elysian.Domain.Constants;
using Elysian.Domain.Data;
using Elysian.Domain.Platforms;
using Elysian.Infrastructure.Context;
using Elysian.Infrastructure.Settings;
using Finbuckle.MultiTenant.Abstractions;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Elysian.Application.Features.ClientGalleries
{
    public static class ClientGalleryJobNames
    {
        /// <summary>Make a photo's display sizes from what was uploaded</summary>
        public const string Process = "process";

        /// <summary>Remove a deleted photo's files</summary>
        public const string DeleteMedia = "delete-media";

        /// <summary>Remove everything a deleted gallery kept</summary>
        public const string DeleteGallery = "delete-gallery";

        /// <summary>Write the gallery's head to the edge again, after a write that failed</summary>
        public const string PublishHead = "publish-head";

        /// <summary>Remove the covers a gallery no longer uses, once the edge has stopped pointing at them</summary>
        public const string DeleteCovers = "delete-covers";

        /// <summary>Write one part of a ZIP</summary>
        public const string ZipPart = "zip-part";

        /// <summary>Send the "your download is ready" emails that were waiting on a ZIP</summary>
        public const string ZipFinish = "zip-finish";

        /// <summary>Copy a photo into its new row, in this gallery or another, and for a move delete the one it came from</summary>
        public const string CopyMedia = "copy-media";

        /// <summary>Write a folder's shared page to the edge, or remove it when the folder is not shared</summary>
        public const string PublishFolder = "publish-folder";

        /// <summary>Draw one batch of a gallery's photos with its watermark, and switch it over once all have it</summary>
        public const string MarkGallery = "mark-gallery";

        /// <summary>Remove a gallery's watermarked files of versions it no longer shows or draws</summary>
        public const string DeleteMarks = "delete-marks";

        public static readonly IReadOnlyList<string> All = [Process, DeleteMedia, DeleteGallery, PublishHead, DeleteCovers, ZipPart, ZipFinish, CopyMedia, PublishFolder,
            MarkGallery, DeleteMarks];
    }

    /// <summary>
    /// The queue message. "tenant" is lowercase on the wire because the Functions queue trigger exposes a JSON
    /// message's properties as binding data, and hosts resolve the tenant from the one named "tenant".
    /// </summary>
    /// <param name="Job">One of <see cref="ClientGalleryJobNames"/></param>
    /// <param name="GalleryId">The gallery the job is about; for "copy-media" the gallery the copy goes to. Not written for "publish-folder", which names no gallery.</param>
    /// <param name="ArchiveId">The ZIP, for "zip-part" and "zip-finish"</param>
    /// <param name="Part">Which part to write, from 1, for "zip-part"</param>
    /// <param name="FolderId">The folder, for "publish-folder"</param>
    public record ClientGalleryJobMessage(
        [property: JsonPropertyName("tenant")] string Tenant,
        [property: JsonPropertyName("job")] string Job,
        [property: JsonPropertyName("galleryId"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] Guid GalleryId,
        [property: JsonPropertyName("mediaId"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Guid? MediaId = null,
        [property: JsonPropertyName("archiveId"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Guid? ArchiveId = null,
        [property: JsonPropertyName("part"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? Part = null,
        [property: JsonPropertyName("folderId"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Guid? FolderId = null)
    {
        public const string QueueName = "gallery-media";

        public string Serialize() => JsonSerializer.Serialize(this);

        /// <summary>A folder's page, which names no gallery</summary>
        public static ClientGalleryJobMessage ForFolder(string tenant, Guid folderId) => new(tenant, ClientGalleryJobNames.PublishFolder, Guid.Empty, FolderId: folderId);

        public static ClientGalleryJobMessage Deserialize(string body) =>
            JsonSerializer.Deserialize<ClientGalleryJobMessage>(body) is { Tenant.Length: > 0, Job.Length: > 0 } message
                && (message.GalleryId != Guid.Empty || (message.Job == ClientGalleryJobNames.PublishFolder && message.FolderId is Guid folder && folder != Guid.Empty))
                ? message
                : throw new InvalidOperationException("The client gallery job message has no tenant, job or gallery.");
    }

    /// <summary>
    /// Runs one queued job inside the tenant it was queued for. Sent by the host's queue trigger, which has
    /// set the tenant from the message, so it carries no [Authorize] and must never be reachable from a route.
    /// It is not held to the module either: work a site was promised (above all, removing deleted files) is
    /// finished even if the module was switched off in the meantime.
    ///
    /// Every job is safe to run twice, because a queue delivers at least once.
    /// </summary>
    [RequiresModule(null)]
    /// <param name="DequeueCount">
    /// How many times the queue has handed this message out, this time included, when the host knows. A ZIP
    /// part that fails on its last try (<see cref="RunClientGalleryJobCommandHandler.LastTry"/>) gives the ZIP up
    /// there and then, so the visitor's page says so; without it the night's tidying does, hours later.
    /// </param>
    public record RunClientGalleryJobCommand(ClientGalleryJobMessage Message, int? DequeueCount = null) : IRequest<string>;

    public class RunClientGalleryJobCommandHandler(ElysianContext context, ISender sender, IClientGalleryStorage storage,
        IMultiTenantContextAccessor<ElysianTenantInfo> multiTenantContextAccessor, ILogger<RunClientGalleryJobCommandHandler> logger,
        ClientGalleryCdn? cdn = null, IClientGalleryHeadPublisher? heads = null, ClientGalleryArchiveJobs? archives = null,
        IClientGalleryFolderPublisher? folders = null, ClientGalleryMarks? marks = null)
        : IRequestHandler<RunClientGalleryJobCommand, string>
    {
        /// <summary>The queue trigger's last delivery of a message before it goes to the poison queue (the Functions default)</summary>
        public const int LastTry = 5;

        public const string NoArchives = "Skipped: this host makes no ZIPs";

        public const string StillInUse = "Skipped: it has not been deleted";

        public const string NoMarks = "Skipped: this host draws no watermarks";

        /// <summary>
        /// The watermark versions a deleted photo may have files for: its own newest set, and the set its gallery
        /// shows, read from the rows as they were left (both may be deleted)
        /// </summary>
        private async Task<IReadOnlyList<int>> MarkedVersionsAsync(Guid galleryId, Guid mediaId, CancellationToken cancellationToken)
        {
            var tenantId = multiTenantContextAccessor.MultiTenantContext.TenantInfo!.Id!;
            var marked = await context.ClientGalleryMedia.IgnoreQueryFilters().AsNoTracking()
                .Where(m => EF.Property<string>(m, "TenantId") == tenantId && m.MediaId == mediaId && m.GalleryId == galleryId)
                .Select(m => m.MarkedVersion).FirstOrDefaultAsync(cancellationToken);
            var shown = await context.ClientGalleries.IgnoreQueryFilters().AsNoTracking()
                .Where(g => EF.Property<string>(g, "TenantId") == tenantId && g.GalleryId == galleryId)
                .Select(g => g.MarkVersion).FirstOrDefaultAsync(cancellationToken);
            return ClientGalleryMarks.InUse(marked, shown);
        }

        public async Task<string> Handle(RunClientGalleryJobCommand request, CancellationToken cancellationToken)
        {
            var message = request.Message;
            var tenant = multiTenantContextAccessor.MultiTenantContext.TenantInfo!.Identifier!;

            // The host sets the tenant from this same message; if the two ever differ, something is wrong
            // enough that nothing should be touched
            if (!string.Equals(message.Tenant, tenant, StringComparison.Ordinal))
            {
                throw new InvalidOperationException("A client gallery job was run outside the tenant it was queued for.");
            }

            switch (message.Job)
            {
                case ClientGalleryJobNames.Process when message.MediaId is Guid mediaId:
                    return await sender.Send(new ProcessClientGalleryMediaCommand(message.GalleryId, mediaId), cancellationToken);

                case ClientGalleryJobNames.CopyMedia when message.MediaId is Guid copyId:
                    return await sender.Send(new ProcessClientGalleryCopyCommand(message.GalleryId, copyId), cancellationToken);

                case ClientGalleryJobNames.DeleteMedia when message.MediaId is Guid mediaId:
                    // Only what the database no longer has: a stray message can't take a live photo's files
                    if (await context.ClientGalleryMedia.AnyAsync(m => m.MediaId == mediaId, cancellationToken))
                    {
                        logger.LogError("Refused to remove the files of photo {MediaId} of {Tenant}: it has not been deleted", mediaId, tenant);
                        return StillInUse;
                    }
                    var files = await RemoveAsync(ClientGalleryPaths.MediaFolder(tenant, message.GalleryId, mediaId), cancellationToken);

                    // Its watermarked sets live under the gallery: the one it has and the one the gallery shows
                    foreach (var version in await MarkedVersionsAsync(message.GalleryId, mediaId, cancellationToken))
                    {
                        await RemoveAsync(ClientGalleryPaths.MarkedMediaFolder(tenant, message.GalleryId, version, mediaId), cancellationToken);
                    }

                    // After the files: the photo's place in visitors' lists and what was written about it.
                    // Until now they were only left out of every answer and every count.
                    await RemoveProofingAsync(message.GalleryId, mediaId, cancellationToken);
                    return files;

                case ClientGalleryJobNames.DeleteGallery:
                    if (await context.ClientGalleries.AnyAsync(g => g.GalleryId == message.GalleryId, cancellationToken))
                    {
                        logger.LogError("Refused to remove the files of gallery {GalleryId} of {Tenant}: it has not been deleted", message.GalleryId, tenant);
                        return StillInUse;
                    }
                    // The people and the records go with the gallery: who visited, what they typed and
                    // downloaded, and every email written for it. Rows first, so a failure here is retried
                    // before the files (which can be found again from the folder name alone) are touched.
                    var rows = await RemoveRecordsAsync(message.GalleryId, cancellationToken);
                    logger.LogInformation("Removed {Count} records of gallery {GalleryId} of {Tenant}", rows, message.GalleryId, tenant);
                    return await RemoveAsync(ClientGalleryPaths.GalleryFolder(tenant, message.GalleryId), cancellationToken);

                case ClientGalleryJobNames.DeleteCovers:
                    return await RemoveUnusedCoversAsync(tenant, message.GalleryId, cancellationToken);

                case ClientGalleryJobNames.PublishHead:
                    if (heads == null)
                    {
                        return "Skipped: this host has no edge";
                    }
                    await heads.PublishAsync(message.GalleryId, cancellationToken);
                    return "Published";

                case ClientGalleryJobNames.ZipPart when message.ArchiveId is Guid archiveId && message.Part is int part:
                    if (archives == null)
                    {
                        return NoArchives;
                    }
                    try
                    {
                        return await archives.WritePartAsync(message.GalleryId, archiveId, part, cancellationToken);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException && request.DequeueCount >= LastTry)
                    {
                        // The last try: the ZIP is given up now, and the message still goes to the poison
                        // queue, where it will be seen
                        logger.LogError(ex, "Part {Part} of ZIP {ArchiveId} of {Tenant} failed on its last try", part, archiveId, tenant);
                        await archives.FailAsync(message.GalleryId, archiveId, CancellationToken.None);
                        throw;
                    }

                case ClientGalleryJobNames.ZipFinish when message.ArchiveId is Guid archiveId:
                    return archives == null ? NoArchives : await archives.FinishAsync(message.GalleryId, archiveId, cancellationToken);

                case ClientGalleryJobNames.PublishFolder when message.FolderId is Guid folderId:
                    if (folders == null)
                    {
                        return "Skipped: this host has no edge";
                    }
                    // What the database says now, so a second run, or a late one, leaves the edge agreeing with it
                    await folders.PublishAsync(folderId, cancellationToken);
                    return "Published";

                case ClientGalleryJobNames.MarkGallery:
                    return marks == null ? NoMarks : await marks.MarkGalleryAsync(message.GalleryId, cancellationToken);

                case ClientGalleryJobNames.DeleteMarks:
                    return marks == null ? NoMarks : await marks.DeleteMarksAsync(message.GalleryId, cancellationToken);

                default:
                    // Retrying won't make it a job; let it fall to the poison queue where it will be seen
                    throw new InvalidOperationException($"'{message.Job}' is not a client gallery job, or it names no photo or ZIP.");
            }
        }

        private async Task<string> RemoveAsync(string folder, CancellationToken cancellationToken)
        {
            var removed = await storage.DeleteFolderAsync(folder, cancellationToken);
            if (cdn != null)
            {
                await cdn.PurgeAsync(removed.Media, cancellationToken);
            }
            logger.LogInformation("Removed {Count} files under {Folder}", removed.Originals + removed.Media.Count, folder);
            return $"Removed {removed.Originals + removed.Media.Count} files";
        }

        /// <summary>
        /// Removes, for good, every row that hangs off a deleted gallery: contacts, visitors, downloads, gifts,
        /// ZIP records, emails, activity, daily counts, lists of favorites and comments. The gallery's own rows (and its sets and photos)
        /// stay marked deleted as before. The site's email wording is not a gallery's, and stays.
        ///
        /// Rows already marked deleted are removed too, which means reading past the filter that also keeps a
        /// site to its own rows, so every statement names the tenant itself.
        ///
        /// Files of ZIPs are not removed here: they go with the gallery's folder, in
        /// <see cref="IClientGalleryStorage.DeleteFolderAsync"/>.
        /// </summary>
        private async Task<int> RemoveRecordsAsync(Guid galleryId, CancellationToken cancellationToken)
        {
            var tenantId = multiTenantContextAccessor.MultiTenantContext.TenantInfo!.Id!;
            var removed = 0;

            // Emails first: they point at contacts, visitors and ZIPs by id
            removed += await RemoveAsync(context.ClientGalleryEmails, e => e.GalleryId == galleryId, tenantId, cancellationToken);
            removed += await RemoveAsync(context.ClientGalleryArchives, e => e.GalleryId == galleryId, tenantId, cancellationToken);
            removed += await RemoveAsync(context.ClientGalleryDownloads, e => e.GalleryId == galleryId, tenantId, cancellationToken);
            removed += await RemoveAsync(context.ClientGalleryDownloadGrants, e => e.GalleryId == galleryId, tenantId, cancellationToken);
            removed += await RemoveAsync(context.ClientGalleryActivities, e => e.GalleryId == galleryId, tenantId, cancellationToken);
            removed += await RemoveAsync(context.ClientGalleryDailyStats, e => e.GalleryId == galleryId, tenantId, cancellationToken);
            removed += await RemoveAsync(context.ClientGalleryContacts, e => e.GalleryId == galleryId, tenantId, cancellationToken);
            // What visitors chose and wrote goes before the visitors it belongs to
            removed += await RemoveAsync(context.ClientGalleryFavorites, e => e.GalleryId == galleryId, tenantId, cancellationToken);
            removed += await RemoveAsync(context.ClientGalleryFavoriteLists, e => e.GalleryId == galleryId, tenantId, cancellationToken);
            removed += await RemoveAsync(context.ClientGalleryComments, e => e.GalleryId == galleryId, tenantId, cancellationToken);
            removed += await RemoveAsync(context.ClientGalleryVisitors, e => e.GalleryId == galleryId, tenantId, cancellationToken);
            return removed;
        }

        /// <summary>
        /// Removes, for good, the favorites and comments of one deleted photo. Lists keep their other photos;
        /// a list's version is left alone, because the gallery's own content version already moved when the
        /// photo was deleted, and no ZIP made before that is handed out again.
        /// </summary>
        private async Task<int> RemoveProofingAsync(Guid galleryId, Guid mediaId, CancellationToken cancellationToken)
        {
            var tenantId = multiTenantContextAccessor.MultiTenantContext.TenantInfo!.Id!;
            return await RemoveAsync(context.ClientGalleryFavorites, e => e.GalleryId == galleryId && e.MediaId == mediaId, tenantId, cancellationToken)
                + await RemoveAsync(context.ClientGalleryComments, e => e.GalleryId == galleryId && e.MediaId == mediaId, tenantId, cancellationToken);
        }

        private async Task<int> RemoveAsync<T>(DbSet<T> set, System.Linq.Expressions.Expression<Func<T, bool>> ofGallery, string tenantId,
            CancellationToken cancellationToken) where T : class
        {
            var rows = set.IgnoreQueryFilters().Where(e => EF.Property<string>(e, "TenantId") == tenantId).Where(ofGallery);
            if (context.Database.IsRelational())
            {
                return await rows.ExecuteDeleteAsync(cancellationToken);
            }

            // The in-memory provider the tests use has no set-based delete
            var loaded = await rows.ToListAsync(cancellationToken);
            set.RemoveRange(loaded);
            await context.SaveChangesAsync(cancellationToken);
            return loaded.Count;
        }

        /// <summary>
        /// Every cover of the gallery except the one it shows now. For a gallery that is gone there is nothing
        /// to keep, and its own job removes the lot.
        /// </summary>
        private async Task<string> RemoveUnusedCoversAsync(string tenant, Guid galleryId, CancellationToken cancellationToken)
        {
            var gallery = await context.ClientGalleries.AsNoTracking().FirstOrDefaultAsync(g => g.GalleryId == galleryId, cancellationToken);
            if (gallery == null)
            {
                return "Skipped: the gallery is gone";
            }

            var all = await storage.ListMediaAsync(ClientGalleryPaths.CoverPrefix(tenant, galleryId), cancellationToken);
            var current = gallery.CoverMediaId == null ? null : $"{ClientGalleryPaths.CoverPrefix(tenant, galleryId)}{gallery.CoverVersion}-";
            var unused = all.Where(name => current == null || !name.StartsWith(current, StringComparison.Ordinal)).ToList();
            if (unused.Count > 0)
            {
                await storage.DeleteMediaAsync(unused, cancellationToken);
                if (cdn != null)
                {
                    await cdn.PurgeAsync(unused, cancellationToken);
                }
            }
            return $"Removed {unused.Count} covers";
        }
    }

    /// <summary>
    /// Drops deleted gallery images from the CDN. The edge keeps an image under its plain address for weeks,
    /// so removing the file alone would leave it loadable by anyone who still holds a signed link. A purge
    /// that fails never fails the delete: it is logged, and the edge's own lifetime is the backstop.
    /// </summary>
    public class ClientGalleryCdn(IClientGalleryMediaUrls urls, ILogger<ClientGalleryCdn> logger, ICdnPurger? purger = null)
    {
        /// <param name="blobNames">Names in the media container; each is purged at the address it was served from</param>
        public async Task PurgeAsync(IReadOnlyCollection<string> blobNames, CancellationToken cancellationToken)
        {
            if (blobNames.Count == 0 || purger is not { IsConfigured: true } || !urls.HasBaseUrl)
            {
                return;
            }

            try
            {
                await purger.PurgeAsync([.. blobNames.Select(urls.Address)], cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "Deleted {Count} gallery images, but could not purge them from the CDN", blobNames.Count);
            }
        }
    }

    /// <summary>
    /// Builds a gallery's head: what the edge draws its cover screen from
    /// </summary>
    public class ClientGalleryHeadBuilder(ElysianContext context, IClientGalleryMediaUrls urls, IOptions<ClientGallerySettings> settings,
        IMultiTenantContextAccessor<ElysianTenantInfo> multiTenantContextAccessor)
    {
        private string Tenant => multiTenantContextAccessor.MultiTenantContext.TenantInfo!.Identifier!;

        public static string StatusName(ClientGalleryStatus status) => status.ToString().ToLowerInvariant();

        public async Task<ClientGalleryHeadModel> BuildAsync(ClientGallery gallery, CancellationToken cancellationToken)
        {
            var covers = await CoversAsync([gallery], cancellationToken);
            return new ClientGalleryHeadModel(Tenant, gallery.Slug, gallery.GalleryId, gallery.HeadVersion, StatusName(gallery.Status), gallery.Title,
                gallery.EventDate, gallery.ExpiresAt?.UtcDateTime, gallery.Language, ClientGalleryAccess.RequiresCode(gallery),
                covers.GetValueOrDefault(gallery.GalleryId), ClientGalleryHeadDesignModel.From(gallery.Design), ClientGalleryAccess.RequiresEmail(gallery),
                gallery.Privacy.Shares);
        }

        /// <summary>
        /// The cover of each gallery that has one, by gallery id. Without an address for gallery images there
        /// is nothing to point at, so there are none.
        /// </summary>
        public async Task<IReadOnlyDictionary<Guid, ClientGalleryCoverModel>> CoversAsync(IReadOnlyCollection<ClientGallery> galleries, CancellationToken cancellationToken)
        {
            var covers = new Dictionary<Guid, ClientGalleryCoverModel>();
            var coverIds = galleries.Where(g => g.CoverMediaId != null).Select(g => g.CoverMediaId!.Value).ToList();
            if (coverIds.Count == 0 || !urls.HasBaseUrl)
            {
                return covers;
            }

            var media = await context.ClientGalleryMedia.AsNoTracking()
                .Where(m => coverIds.Contains(m.MediaId) && m.Status == ClientGalleryMediaStatus.Ready)
                .ToDictionaryAsync(m => m.MediaId, cancellationToken);

            foreach (var gallery in galleries)
            {
                if (gallery.CoverMediaId is Guid id && media.TryGetValue(id, out var photo) && photo.GalleryId == gallery.GalleryId
                    && photo is { Width: > 0, Height: > 0 })
                {
                    covers[gallery.GalleryId] = new ClientGalleryCoverModel(
                        urls.CoverBase(Tenant, gallery.GalleryId, gallery.CoverVersion),
                        CoverWidths(settings.Value, photo.Width.Value),
                        photo.Width.Value, photo.Height.Value, gallery.CoverFocusX, gallery.CoverFocusY, photo.Color);
                }
            }
            return covers;
        }

        /// <summary>
        /// The widths a cover exists at: the cover widths that the photo also has as a display size, since a
        /// cover is a copy of those and nothing else
        /// </summary>
        public static IReadOnlyList<int> CoverWidths(ClientGallerySettings settings, int photoWidth)
        {
            var displayed = ClientGalleryPaths.WidthsFor(settings.VariantWidths, photoWidth);
            return [.. ClientGalleryPaths.WidthsFor(settings.CoverWidths, photoWidth).Where(displayed.Contains)];
        }
    }

    /// <summary>
    /// Keeps the edge's copy of a gallery's head level after a change. A save never fails because the edge
    /// couldn't be written: the write is queued to be tried again, and until it lands the Worker asks this
    /// backend for the head instead.
    /// </summary>
    public class ClientGalleryHeads(ClientGalleryHeadBuilder builder, IMultiTenantContextAccessor<ElysianTenantInfo> multiTenantContextAccessor,
        ILogger<ClientGalleryHeads> logger, IClientGalleryQueue? queue = null, IClientGalleryHeadPublisher? publisher = null)
    {
        /// <summary>How long a failed write waits before it is tried again</summary>
        public static readonly TimeSpan RetryAfter = TimeSpan.FromMinutes(1);

        /// <summary>Long enough for a new head to have reached every edge location and page cache</summary>
        public static readonly TimeSpan CoverCleanupAfter = TimeSpan.FromMinutes(10);

        private string Tenant => multiTenantContextAccessor.MultiTenantContext.TenantInfo!.Identifier!;

        public static string StatusName(ClientGalleryStatus status) => ClientGalleryHeadBuilder.StatusName(status);

        public static IReadOnlyList<int> CoverWidths(ClientGallerySettings settings, int photoWidth) => ClientGalleryHeadBuilder.CoverWidths(settings, photoWidth);

        public Task<ClientGalleryHeadModel> BuildAsync(ClientGallery gallery, CancellationToken cancellationToken) => builder.BuildAsync(gallery, cancellationToken);

        public Task<IReadOnlyDictionary<Guid, ClientGalleryCoverModel>> CoversAsync(IReadOnlyCollection<ClientGallery> galleries, CancellationToken cancellationToken) =>
            builder.CoversAsync(galleries, cancellationToken);

        /// <summary>
        /// After a change is saved: makes the edge agree with it now, or queues that for a minute's time
        /// </summary>
        public async Task SyncAsync(ClientGallery gallery, CancellationToken cancellationToken)
        {
            // A gallery in a folder is on that folder's page, whatever the edge says about its own head
            await QueueFolderAsync(gallery.FolderId, cancellationToken);

            if (publisher == null)
            {
                return;
            }

            try
            {
                await publisher.PublishAsync(gallery.GalleryId, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "Could not write the head of gallery {GalleryId} of {Tenant} to the edge; queued to try again", gallery.GalleryId, Tenant);
                if (queue != null)
                {
                    await queue.EnqueueAsync(new ClientGalleryJobMessage(Tenant, ClientGalleryJobNames.PublishHead, gallery.GalleryId), RetryAfter, cancellationToken);
                }
            }
        }

        /// <summary>
        /// Before a change that takes a gallery off the public site, or moves it to a new address, is saved:
        /// stops the old address answering. If the edge can't be told, this throws and nothing is changed,
        /// so a gallery is never left drawn at the edge after the database says it is gone.
        /// </summary>
        public async Task RemoveAsync(string slug, CancellationToken cancellationToken)
        {
            if (publisher != null)
            {
                await publisher.RemoveAsync(Tenant, slug, cancellationToken);
            }
        }

        /// <summary>
        /// Queues the writing of a folder's shared page, after a change to the folder or to one of its galleries
        /// has been saved. The job writes what the database says when it runs, so it is queued after the save,
        /// and as often as it is wanted. One that can't be queued leaves the page as it was until the next
        /// change; the edge drops a closed gallery from it by itself.
        /// </summary>
        public async Task QueueFolderAsync(Guid? folderId, CancellationToken cancellationToken)
        {
            if (folderId is not Guid id || queue == null)
            {
                return;
            }
            try
            {
                await queue.EnqueueAsync(ClientGalleryJobMessage.ForFolder(Tenant, id), null, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "Could not queue the page of folder {FolderId} of {Tenant}; it is written at the next change", id, Tenant);
            }
        }

        public async Task QueueFoldersAsync(IEnumerable<Guid?> folderIds, CancellationToken cancellationToken)
        {
            foreach (var folderId in folderIds.Where(f => f != null).Distinct())
            {
                await QueueFolderAsync(folderId, cancellationToken);
            }
        }

        /// <summary>
        /// Queues the removal of covers the gallery no longer shows, late enough that nothing still points at them
        /// </summary>
        public async Task QueueCoverCleanupAsync(Guid galleryId, CancellationToken cancellationToken)
        {
            if (queue == null)
            {
                return;
            }
            try
            {
                await queue.EnqueueAsync(new ClientGalleryJobMessage(Tenant, ClientGalleryJobNames.DeleteCovers, galleryId), CoverCleanupAfter, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // A few small files left behind; they go with the gallery at the latest
                logger.LogWarning(ex, "Could not queue the removal of old covers of gallery {GalleryId} of {Tenant}", galleryId, Tenant);
            }
        }
    }

    public static class ClientGalleryQueueExtensions
    {
        /// <summary>
        /// Queues many messages a few at a time, so deleting a set of a thousand photos doesn't take a
        /// thousand round trips one after another
        /// </summary>
        public static async Task EnqueueManyAsync(this IClientGalleryQueue queue, IEnumerable<ClientGalleryJobMessage> messages, TimeSpan? delay,
            CancellationToken cancellationToken)
        {
            foreach (var batch in messages.Chunk(16))
            {
                await Task.WhenAll(batch.Select(message => queue.EnqueueAsync(message, delay, cancellationToken)));
            }
        }
    }
}
