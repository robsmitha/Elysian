using Elysian.Application.Features.ClientGalleries.Models;
using Elysian.Application.Interfaces;
using Elysian.Domain.Constants;
using Elysian.Domain.Data;
using Elysian.Infrastructure.Context;
using Finbuckle.MultiTenant.Abstractions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Elysian.Application.Features.ClientGalleries
{
    /// <summary>
    /// The background half of a ZIP: writing its parts, saying when it is ready, emailing whoever asked, and
    /// clearing it away. Everything here runs inside the tenant the work was queued for, finds a ZIP only
    /// together with its gallery, and is safe to run twice.
    /// </summary>
    public class ClientGalleryArchiveJobs(ElysianContext context, IClientGalleryStorage storage, ClientGalleryMailer mailer,
        IMultiTenantContextAccessor<ElysianTenantInfo> multiTenantContextAccessor, TimeProvider timeProvider, ILogger<ClientGalleryArchiveJobs> logger,
        IClientGalleryQueue? queue = null)
    {
        /// <summary>A ZIP still being made after this long is not going to finish</summary>
        public static readonly TimeSpan StuckAfter = TimeSpan.FromHours(2);

        /// <summary>A visitor who never gave an address and has not been back in this long is forgotten</summary>
        public static readonly TimeSpan ForgetVisitorsAfter = TimeSpan.FromDays(60);

        /// <summary>The most ZIPs cleared away in one night's run; the rest wait for the next</summary>
        public const int CleanUpBatch = 200;

        public const string Gone = "Skipped: the ZIP is gone";
        public const string GivenUp = "Skipped: the ZIP was given up";
        public const string ForOwner = "Nobody is emailed about a ZIP made for the photographer";

        /// <summary>What a visitor's page is told when a ZIP could not be made. Kept with the ZIP; never a technical reason.</summary>
        public const string CouldNotBeMade = "We could not put this download together. Please ask for it again.";

        public const string EmailNoDownload = "The download could not be made, so there was nothing to send.";
        public const string EmailExpired = "The download was deleted before this could be sent.";
        public const string EmailClosed = "The gallery was no longer open when the download was ready.";

        private string Tenant => multiTenantContextAccessor.MultiTenantContext.TenantInfo!.Identifier!;

        public static ClientGalleryArchiveModel ToModel(ClientGalleryArchive archive, string? emailTo = null) =>
            new(archive.ArchiveId, archive.Status, archive.Parts, archive.PartsDone, archive.Photos, archive.Bytes, emailTo, archive.ExpiresAt);

        /// <summary>
        /// Writes one part of a ZIP from the plan kept beside it, unless the part is already there. Then, in
        /// every case, counts the parts that really are in storage and says so on the ZIP: never "one more",
        /// which a second run would count twice. When the last part is there the ZIP is ready, and the
        /// emails waiting on it are queued.
        ///
        /// A part is written under its name only when all of it has arrived. A file that fails its checksum,
        /// or a host that stops, leaves no part behind, and the queue runs this again.
        /// </summary>
        public async Task<string> WritePartAsync(Guid galleryId, Guid archiveId, int part, CancellationToken cancellationToken)
        {
            var tenant = Tenant;
            var archive = await context.ClientGalleryArchives.FirstOrDefaultAsync(a => a.ArchiveId == archiveId && a.GalleryId == galleryId, cancellationToken);
            if (archive == null)
            {
                return Gone;
            }
            if (archive.Status == ClientGalleryArchiveStatuses.Failed)
            {
                return GivenUp;
            }
            if (part < 1 || part > archive.Parts)
            {
                throw new InvalidOperationException($"ZIP {archiveId} has {archive.Parts} parts; part {part} was asked for.");
            }

            var folder = ClientGalleryPaths.ArchiveFolder(tenant, galleryId, archiveId);
            var name = ClientGalleryPaths.ArchivePart(tenant, galleryId, archiveId, part);
            var inStorage = await storage.ListArchiveAsync(folder, cancellationToken);

            var outcome = "was already there";
            if (!inStorage.Any(b => b.Name == name))
            {
                var plan = await PlanAsync(tenant, archive, part, cancellationToken);

                await using (var upload = await storage.BeginArchiveUploadAsync(name, cancellationToken))
                {
                    var written = await ClientGalleryZip.WritePartAsync(upload, plan.Files,
                        (file, token) => storage.OpenForArchiveAsync(file.Container, file.Blob, token), cancellationToken);

                    // Only now does the part exist. Anything thrown above leaves nothing under its name.
                    await upload.CommitAsync(cancellationToken);

                    if (written.Skipped > 0)
                    {
                        logger.LogWarning("Part {Part} of ZIP {ArchiveId} of {Tenant} left out {Skipped} photos that are no longer in storage",
                            part, archiveId, tenant, written.Skipped);
                    }
                    outcome = $"written with {written.Files} photos";
                }
                inStorage = await storage.ListArchiveAsync(folder, cancellationToken);
            }

            var parts = inStorage.Where(b => ClientGalleryPaths.ArchivePartNumber(b.Name) is int n && n <= archive.Parts).ToList();
            await SetProgressAsync(archive, parts.Count, parts.Sum(b => b.Size), cancellationToken);

            if (archive.Status == ClientGalleryArchiveStatuses.Ready)
            {
                // Asked for by whichever part finds the ZIP ready, even one that only found it so: sending is
                // safe to ask for twice, and a message that was never queued would leave people waiting
                if (queue != null)
                {
                    await queue.EnqueueAsync(new ClientGalleryJobMessage(tenant, ClientGalleryJobNames.ZipFinish, galleryId, ArchiveId: archiveId), null, cancellationToken);
                }
                else
                {
                    await FinishAsync(galleryId, archiveId, cancellationToken);
                }
            }
            return $"Part {part} of {archive.Parts} {outcome}; {archive.PartsDone} done";
        }

        /// <summary>
        /// One part of a ZIP's plan, read from storage. Every file it names must be inside this gallery of
        /// this tenant, whatever the plan says.
        /// </summary>
        private async Task<ClientGalleryZipPart> PlanAsync(string tenant, ClientGalleryArchive archive, int part, CancellationToken cancellationToken)
        {
            var bytes = await storage.ReadArchiveFileAsync(ClientGalleryPaths.ArchiveManifest(tenant, archive.GalleryId, archive.ArchiveId), cancellationToken)
                ?? throw new InvalidOperationException($"ZIP {archive.ArchiveId} has no plan in storage.");
            var manifest = ClientGalleryZipManifest.FromBytes(bytes);
            var plan = manifest.ArchiveId == archive.ArchiveId ? manifest.Parts.FirstOrDefault(p => p.N == part) : null;
            if (plan?.Files == null)
            {
                throw new InvalidOperationException($"The plan of ZIP {archive.ArchiveId} has no part {part}.");
            }

            var inside = ClientGalleryPaths.GalleryFolder(tenant, archive.GalleryId);
            if (plan.Files.Any(f => f.Blob == null || !f.Blob.StartsWith(inside, StringComparison.Ordinal) || f.Blob.Contains("..", StringComparison.Ordinal)
                || f.Container is not (ClientGalleryZip.Originals or ClientGalleryZip.Media) || string.IsNullOrEmpty(f.Name)))
            {
                throw new InvalidOperationException($"The plan of ZIP {archive.ArchiveId} names a file outside its gallery.");
            }
            return plan;
        }

        /// <summary>
        /// Says how far a ZIP has got. Parts finish at the same moment on different instances, each having
        /// counted storage a little earlier or later than the others, so the database is told "at least this
        /// many", never "this many": a slower writer with an older count can't take the number back down.
        /// </summary>
        private async Task SetProgressAsync(ClientGalleryArchive archive, int done, long bytes, CancellationToken cancellationToken)
        {
            var now = timeProvider.GetUtcNow();
            if (!context.Database.IsRelational())
            {
                // The in-memory database tests run on has no conditional update; nothing is concurrent there
                if (done > archive.PartsDone)
                {
                    archive.PartsDone = done;
                    archive.Bytes = bytes;
                }
                if (done >= archive.Parts && archive.Status == ClientGalleryArchiveStatuses.Building)
                {
                    archive.Status = ClientGalleryArchiveStatuses.Ready;
                    archive.ReadyAt = now;
                }
                await context.SaveChangesAsync(cancellationToken);
                return;
            }

            var id = archive.ArchiveId;
            await context.ClientGalleryArchives.Where(a => a.ArchiveId == id && a.PartsDone < done).ExecuteUpdateAsync(set => set
                .SetProperty(a => a.PartsDone, done)
                .SetProperty(a => a.Bytes, bytes), cancellationToken);
            if (done >= archive.Parts)
            {
                await context.ClientGalleryArchives.Where(a => a.ArchiveId == id && a.Status == ClientGalleryArchiveStatuses.Building).ExecuteUpdateAsync(set => set
                    .SetProperty(a => a.Status, ClientGalleryArchiveStatuses.Ready)
                    .SetProperty(a => a.ReadyAt, now), cancellationToken);
            }
            await context.Entry(archive).ReloadAsync(cancellationToken);
        }

        /// <summary>
        /// Sends the "your download is ready" emails that were waiting on a ZIP. Each row is taken before it
        /// is sent, so two runs send one email. A ZIP that is still being made leaves them waiting; one that
        /// failed, or is gone, closes them without sending.
        /// </summary>
        public async Task<string> FinishAsync(Guid galleryId, Guid archiveId, CancellationToken cancellationToken)
        {
            var now = timeProvider.GetUtcNow();
            var archive = await context.ClientGalleryArchives.AsNoTracking().FirstOrDefaultAsync(a => a.ArchiveId == archiveId && a.GalleryId == galleryId, cancellationToken);
            if (archive?.Status == ClientGalleryArchiveStatuses.Building)
            {
                return "Skipped: the ZIP is not ready";
            }
            if (archive?.ForOwner == true)
            {
                // The admin app shows its progress; an emailed link would hand a visitor photos they may not be given
                return ForOwner;
            }

            var waiting = await context.ClientGalleryEmails
                .Where(e => e.GalleryId == galleryId && e.ArchiveId == archiveId && e.Kind == ClientGalleryEmailKinds.DownloadReady
                    && e.Status == ClientGalleryEmailStatuses.Waiting)
                .OrderBy(e => e.CreatedAt)
                .ToListAsync(cancellationToken);
            if (waiting.Count == 0)
            {
                return "Nobody was waiting";
            }

            var gallery = await context.ClientGalleries.AsNoTracking().FirstOrDefaultAsync(g => g.GalleryId == galleryId, cancellationToken);
            var visitorIds = waiting.Where(e => e.VisitorId != null).Select(e => e.VisitorId!.Value).ToList();
            var names = await context.ClientGalleryVisitors.AsNoTracking()
                .Where(v => v.GalleryId == galleryId && visitorIds.Contains(v.VisitorId))
                .ToDictionaryAsync(v => v.VisitorId, v => v.Name, cancellationToken);

            var sent = 0;
            foreach (var row in waiting)
            {
                if (!await mailer.ClaimAsync(row, ClientGalleryEmailStatuses.Waiting, cancellationToken))
                {
                    continue;
                }

                if (archive == null || archive.ExpiresAt <= now)
                {
                    await mailer.CloseAsync(row, ClientGalleryEmailStatuses.Failed, null, EmailExpired, cancellationToken);
                }
                else if (archive.Status != ClientGalleryArchiveStatuses.Ready)
                {
                    await mailer.CloseAsync(row, ClientGalleryEmailStatuses.Failed, null, EmailNoDownload, cancellationToken);
                }
                else if (gallery == null || gallery.Status != ClientGalleryStatus.Published || ClientGalleryAccess.IsExpired(gallery, now))
                {
                    await mailer.CloseAsync(row, ClientGalleryEmailStatuses.Cancelled, null, EmailClosed, cancellationToken);
                }
                else
                {
                    if (sent > 0)
                    {
                        await mailer.Wait(ClientGalleryMailer.Pace, cancellationToken);
                    }
                    var name = row.VisitorId is Guid visitorId ? names.GetValueOrDefault(visitorId) ?? row.ToName : row.ToName;
                    var result = await mailer.SendDownloadReadyAsync(row, gallery, archive, name, cancellationToken);
                    sent += result.Sent ? 1 : 0;
                }
            }
            return $"Sent {sent} of {waiting.Count}";
        }

        /// <summary>
        /// Sends every waiting "your download is ready" email whose ZIP is no longer being made: the catch-up
        /// for a queue message that never arrived
        /// </summary>
        /// <returns>How many ZIPs were looked at</returns>
        public async Task<int> SendWaitingAsync(CancellationToken cancellationToken)
        {
            var waiting = await context.ClientGalleryEmails.AsNoTracking()
                .Where(e => e.Kind == ClientGalleryEmailKinds.DownloadReady && e.Status == ClientGalleryEmailStatuses.Waiting && e.GalleryId != null && e.ArchiveId != null)
                .Select(e => new { GalleryId = e.GalleryId!.Value, ArchiveId = e.ArchiveId!.Value })
                .Distinct()
                .Take(50)
                .ToListAsync(cancellationToken);
            if (waiting.Count == 0)
            {
                return 0;
            }

            var ids = waiting.Select(w => w.ArchiveId).ToList();
            var building = await context.ClientGalleryArchives.AsNoTracking()
                .Where(a => ids.Contains(a.ArchiveId) && a.Status == ClientGalleryArchiveStatuses.Building)
                .Select(a => a.ArchiveId)
                .ToListAsync(cancellationToken);

            var looked = 0;
            foreach (var item in waiting.Where(w => !building.Contains(w.ArchiveId)))
            {
                await FinishAsync(item.GalleryId, item.ArchiveId, cancellationToken);
                looked++;
            }
            return looked;
        }

        /// <summary>
        /// Gives a ZIP up: it is marked failed with a plain message for the visitor's page, and the emails
        /// waiting on it are closed. A failed ZIP is never reused, so asking again starts a new one.
        /// A ZIP that is already ready, or gone, is left alone.
        /// </summary>
        public async Task<bool> FailAsync(Guid galleryId, Guid archiveId, CancellationToken cancellationToken)
        {
            var archive = await context.ClientGalleryArchives.FirstOrDefaultAsync(a => a.ArchiveId == archiveId && a.GalleryId == galleryId, cancellationToken);
            if (archive == null || archive.Status != ClientGalleryArchiveStatuses.Building)
            {
                return false;
            }

            if (context.Database.IsRelational())
            {
                // Only while it is still being made: a last part that lands at this moment wins
                var failed = await context.ClientGalleryArchives
                    .Where(a => a.ArchiveId == archiveId && a.Status == ClientGalleryArchiveStatuses.Building)
                    .ExecuteUpdateAsync(set => set
                        .SetProperty(a => a.Status, ClientGalleryArchiveStatuses.Failed)
                        .SetProperty(a => a.Error, CouldNotBeMade), cancellationToken);
                await context.Entry(archive).ReloadAsync(cancellationToken);
                if (failed == 0)
                {
                    return false;
                }
            }
            else
            {
                archive.Status = ClientGalleryArchiveStatuses.Failed;
                archive.Error = CouldNotBeMade;
                await context.SaveChangesAsync(cancellationToken);
            }

            logger.LogError("ZIP {ArchiveId} of gallery {GalleryId} of {Tenant} was given up with {Done} of {Parts} parts written",
                archiveId, galleryId, Tenant, archive.PartsDone, archive.Parts);
            await FinishAsync(galleryId, archiveId, cancellationToken);
            return true;
        }

        /// <summary>
        /// The night's tidying for the current site: ZIPs past their time are deleted, files first and then
        /// the record; ZIPs that have been "being made" for hours are given up; and visitors who never gave
        /// an address and have not been back for two months are forgotten.
        /// </summary>
        public async Task<string> CleanUpAsync(CancellationToken cancellationToken)
        {
            var tenant = Tenant;
            var now = timeProvider.GetUtcNow();

            var expired = await context.ClientGalleryArchives
                .Where(a => a.ExpiresAt <= now)
                .OrderBy(a => a.ExpiresAt)
                .Take(CleanUpBatch)
                .ToListAsync(cancellationToken);
            foreach (var archive in expired)
            {
                // Files first: a record with no files is a small untruth, files with no record are never found again
                await storage.DeleteArchiveFolderAsync(ClientGalleryPaths.ArchiveFolder(tenant, archive.GalleryId, archive.ArchiveId), cancellationToken);
                context.ClientGalleryArchives.Remove(archive);
                await context.SaveChangesAsync(cancellationToken);
                await FinishAsync(archive.GalleryId, archive.ArchiveId, cancellationToken);
            }

            var stuckBefore = now - StuckAfter;
            var stuck = await context.ClientGalleryArchives.AsNoTracking()
                .Where(a => a.Status == ClientGalleryArchiveStatuses.Building && a.CreatedAt <= stuckBefore)
                .Select(a => new { a.GalleryId, a.ArchiveId })
                .Take(CleanUpBatch)
                .ToListAsync(cancellationToken);
            var givenUp = 0;
            foreach (var archive in stuck)
            {
                givenUp += await FailAsync(archive.GalleryId, archive.ArchiveId, cancellationToken) ? 1 : 0;
            }

            var notSeenSince = now - ForgetVisitorsAfter;
            var strangers = context.ClientGalleryVisitors.Where(v => v.Email == null && v.LastSeenAt < notSeenSince);
            int forgotten;
            if (context.Database.IsRelational())
            {
                forgotten = await strangers.ExecuteDeleteAsync(cancellationToken);
            }
            else
            {
                var rows = await strangers.ToListAsync(cancellationToken);
                context.ClientGalleryVisitors.RemoveRange(rows);
                await context.SaveChangesAsync(cancellationToken);
                forgotten = rows.Count;
            }

            return $"Deleted {expired.Count} ZIPs, gave up {givenUp}, forgot {forgotten} visitors";
        }
    }
}
