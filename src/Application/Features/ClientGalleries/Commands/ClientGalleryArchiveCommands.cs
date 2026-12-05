using Elysian.Application.Exceptions;
using Elysian.Application.Features.ClientGalleries.Models;
using Elysian.Application.Features.ClientGalleries.Queries;
using Elysian.Application.Interfaces;
using Elysian.Domain.Constants;
using Elysian.Domain.Data;
using Elysian.Infrastructure.Context;
using Elysian.Infrastructure.Settings;
using FluentValidation;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Elysian.Application.Features.ClientGalleries.Commands
{
    // The public requests for the ZIP of a set or a whole gallery. Like every other public request, each
    // finds its gallery by slug inside the tenant the edge resolved and takes no gallery id; a ZIP is only
    // ever found together with that gallery; each asks ClientGalleryAccess; and its validator checks shape
    // and length only, never the database. None of them prints itself: a visitor's token and the token of
    // an emailed link stay out of request logging.

    public static class ClientGalleryArchiveRules
    {
        public const string NoArchive = "There is no download at this address.";
        public const string Expired = "This download has expired. Open the gallery to ask for it again.";
        public const string Busy = "busy";

        internal static void Size<T>(IRuleBuilder<T, string?> rule) => rule
            .Must(size => size != null && ClientGalleryDownloadSizes.All.Contains(size))
            .WithMessage("Choose the original files or the web size.");

        /// <summary>
        /// A ZIP of this gallery that can still be handed out, or null. Found by its id and its gallery
        /// together, through the tenant's own context: another gallery's, or another site's, is not found.
        /// </summary>
        internal static Task<ClientGalleryArchive?> FindArchiveAsync(this ElysianContext context, Guid galleryId, Guid archiveId, CancellationToken cancellationToken) =>
            context.ClientGalleryArchives.AsNoTracking().FirstOrDefaultAsync(a => a.ArchiveId == archiveId && a.GalleryId == galleryId, cancellationToken);

        /// <summary>The sets a visitor is listed, in their order</summary>
        internal static Task<List<ClientGallerySet>> PublicSetsAsync(this ElysianContext context, Guid galleryId, CancellationToken cancellationToken) =>
            context.ClientGallerySets.AsNoTracking()
                .Where(s => s.GalleryId == galleryId && s.Visibility == ClientGallerySetVisibility.Public)
                .OrderBy(s => s.SortOrder).ThenBy(s => s.CreatedAt)
                .ToListAsync(cancellationToken);
    }

    /// <summary>
    /// A visitor asks for the ZIP of a set or of the whole gallery, as uploaded or at web size. A ZIP is made
    /// in the background, in parts, and the visitor is emailed a link when it is ready; the page shows how
    /// far it has got meanwhile. A ZIP of the same photos that is already made, or being made, is the answer
    /// rather than a second one.
    /// </summary>
    /// <param name="Scope">"gallery" or "set"</param>
    /// <param name="SetId">The set, when the scope is "set"</param>
    /// <param name="Size">"original" or "web"</param>
    public record RequestClientGalleryArchiveCommand(string Slug, string? Scope, Guid? SetId, string? Size, string? Token = null) : IRequest<ClientGalleryArchiveResult>
    {
        public override string ToString() => nameof(RequestClientGalleryArchiveCommand);
    }

    public class RequestClientGalleryArchiveCommandValidator : AbstractValidator<RequestClientGalleryArchiveCommand>
    {
        public RequestClientGalleryArchiveCommandValidator()
        {
            ClientGalleryPublic.Slug(RuleFor(v => v.Slug));
            ClientGalleryPublic.Token(RuleFor(v => v.Token));
            ClientGalleryArchiveRules.Size(RuleFor(v => v.Size));
            RuleFor(v => v.Scope)
                .Must(scope => scope is ClientGalleryArchiveScopes.Gallery or ClientGalleryArchiveScopes.Set)
                .WithMessage("Choose the whole gallery or one set.");
            RuleFor(v => v.SetId)
                .Must((v, setId) => v.Scope != ClientGalleryArchiveScopes.Set || (setId != null && setId != Guid.Empty))
                .WithMessage("Choose a set to download.");
        }
    }

    public class RequestClientGalleryArchiveCommandHandler(ElysianContext context, ClientGalleryVisitors visitors, ClientGalleryMailer mailer,
        IClientGalleryStorage storage, IClientGalleryQueue queue, IOptions<ClientGallerySettings> settings, ILogger<RequestClientGalleryArchiveCommandHandler> logger)
        : IRequestHandler<RequestClientGalleryArchiveCommand, ClientGalleryArchiveResult>
    {
        /// <summary>How long a page that was told "busy" should wait before asking again</summary>
        public static readonly TimeSpan BusyFor = TimeSpan.FromMinutes(2);

        public async Task<ClientGalleryArchiveResult> Handle(RequestClientGalleryArchiveCommand request, CancellationToken cancellationToken)
        {
            var visit = await visitors.OpenAsync(request.Slug, request.Token, tracked: false, cancellationToken);
            if (!visit.Decision.CanView)
            {
                return new ClientGalleryArchiveResult(null, Requires: visit.Requires);
            }
            var (gallery, now, tenant) = (visit.Gallery, visit.Now, visit.Tenant);
            var (scope, size) = (request.Scope!, request.Size!);
            var isWeb = size == ClientGalleryDownloadSizes.Web;

            // Exactly what the photo list shows: public sets, and in them photos that are ready, not hidden,
            // not private to the client. A whole-gallery ZIP leaves out the sets that can't be downloaded.
            var sets = await context.PublicSetsAsync(gallery.GalleryId, cancellationToken);
            ClientGallerySet? set = null;
            if (scope == ClientGalleryArchiveScopes.Set)
            {
                set = sets.FirstOrDefault(s => s.SetId == request.SetId) ?? throw new NotFoundException(ClientGalleryLookups.NoSet);
            }
            var chosen = set != null ? [set] : sets.Where(s => s.CanDownload).ToList();
            var chosenIds = chosen.Select(s => s.SetId).ToList();
            var order = sets.Select((s, i) => (s.SetId, i)).ToDictionary(x => x.SetId, x => x.i);

            var photos = (await context.ClientGalleryMedia.AsNoTracking()
                    .Where(m => m.GalleryId == gallery.GalleryId && chosenIds.Contains(m.SetId)
                        && m.Status == ClientGalleryMediaStatus.Ready && !m.IsHidden && !m.IsClientPrivate)
                    .Select(m => new { m.MediaId, m.SetId, m.SortOrder, m.CreatedAt, m.OriginalFileName, m.OriginalBlobName, m.OriginalSize, m.OriginalCrc32, m.Version, m.CapturedAt })
                    .ToListAsync(cancellationToken))
                .OrderBy(m => order[m.SetId]).ThenBy(m => m.SortOrder).ThenBy(m => m.CreatedAt)
                .ToList();

            var visitor = await visitors.FindAsync(visit, cancellationToken);
            var decision = ClientGalleryVisitors.Backed(visit.Decision, visitor);
            var grants = decision.Visitor?.Grants ?? ClientGalleryGrants.None;
            var email = grants.HasFlag(ClientGalleryGrants.Email) ? visitor?.Email : null;
            var isContact = grants.HasFlag(ClientGalleryGrants.Contact) && await visitors.IsContactAsync(gallery.GalleryId, email, cancellationToken);

            var allowed = ClientGalleryAccess.Download(gallery, set != null ? [set] : sets, decision, isContact, scope, size, used: 0, granted: 0, photos: photos.Count);
            if (!allowed.Allowed)
            {
                return new ClientGalleryArchiveResult(null, allowed.Reason);
            }
            if (photos.Count == 0 || visitor == null || email == null)
            {
                // A set with nothing in it to give
                return new ClientGalleryArchiveResult(null, ClientGalleryDownloadReasons.Off);
            }

            // The same photos, in the same order, under the same names: the ZIP that is there is the answer.
            // One that has been "being made" for hours is not going to finish, and is passed over.
            var setId = set?.SetId;
            var stuckBefore = now - ClientGalleryArchiveJobs.StuckAfter;
            var made = await context.ClientGalleryArchives
                .Where(a => a.GalleryId == gallery.GalleryId && a.Scope == scope && a.SetId == setId && a.Size == size
                    && a.ContentVersion == gallery.ContentVersion && a.ExpiresAt > now
                    && (a.Status == ClientGalleryArchiveStatuses.Ready || a.Status == ClientGalleryArchiveStatuses.Building))
                .OrderByDescending(a => a.CreatedAt)
                .ToListAsync(cancellationToken);
            var archive = made.FirstOrDefault(a => a.Status == ClientGalleryArchiveStatuses.Ready) ?? made.FirstOrDefault(a => a.CreatedAt > stuckBefore);

            var wording = await mailer.WordingAsync(ClientGalleryEmailKinds.DownloadReady, cancellationToken);
            if (archive != null)
            {
                if (archive.Status != ClientGalleryArchiveStatuses.Ready && await WaitsAsync(archive, visitor, email, wording, now, cancellationToken))
                {
                    await context.SaveChangesAsync(cancellationToken);
                }
                return new ClientGalleryArchiveResult(ClientGalleryArchiveJobs.ToModel(archive, email));
            }

            var building = await context.ClientGalleryArchives.CountAsync(a => a.GalleryId == gallery.GalleryId
                && a.Status == ClientGalleryArchiveStatuses.Building && a.CreatedAt > stuckBefore, cancellationToken);
            if (building >= Math.Max(1, settings.Value.MaxArchivesBuilding))
            {
                return new ClientGalleryArchiveResult(null, ClientGalleryArchiveRules.Busy, RetryAt: now + BusyFor);
            }

            // The plan: every photo with its name in the ZIP, cut into parts. Each part is later written from
            // this alone, so a part written again is the same part whatever has changed since.
            var folders = set == null && photos.Select(p => p.SetId).Distinct().Count() > 1;
            var names = chosen.ToDictionary(s => s.SetId, s => s.Name);
            var files = ClientGalleryZip.Name([.. photos.Select(p => new ClientGalleryZipSource(p.MediaId, folders ? names[p.SetId] : null, p.SetId, p.OriginalFileName,
                isWeb ? ClientGalleryZip.Media : ClientGalleryZip.Originals,
                isWeb ? ClientGalleryPaths.WebJpeg(tenant, gallery.GalleryId, p.MediaId, p.Version) : p.OriginalBlobName,
                isWeb ? 0 : p.OriginalSize, isWeb ? null : p.OriginalCrc32, p.CapturedAt ?? p.CreatedAt))], isWeb ? ".jpg" : null);
            var parts = ClientGalleryZip.Plan(files, settings.Value.ArchivePartMaxBytes, settings.Value.ArchivePartMaxFiles);

            archive = new ClientGalleryArchive
            {
                ArchiveId = Guid.NewGuid(),
                GalleryId = gallery.GalleryId,
                Scope = scope,
                SetId = setId,
                Size = size,
                ContentVersion = gallery.ContentVersion,
                Status = ClientGalleryArchiveStatuses.Building,
                Parts = parts.Count,
                Photos = files.Count,
                FileName = ClientGalleryZip.ArchiveName(gallery.Title, set?.Name, size),
                RequestedByVisitorId = visitor.VisitorId,
                ExpiresAt = now.AddDays(Math.Max(1, settings.Value.ArchiveDays)),
            };

            // The plan, then the record, then the work: whatever stops, nothing is queued for a ZIP that
            // has no record, and no record is left "being made" with nobody making it
            await storage.WriteArchiveFileAsync(ClientGalleryPaths.ArchiveManifest(tenant, gallery.GalleryId, archive.ArchiveId),
                new ClientGalleryZipManifest(archive.ArchiveId, size, parts).ToBytes(), "application/json", cancellationToken);

            context.ClientGalleryArchives.Add(archive);
            await WaitsAsync(archive, visitor, email, wording, now, cancellationToken);
            await context.SaveChangesAsync(cancellationToken);

            try
            {
                foreach (var part in parts)
                {
                    await queue.EnqueueAsync(new ClientGalleryJobMessage(tenant, ClientGalleryJobNames.ZipPart, gallery.GalleryId,
                        ArchiveId: archive.ArchiveId, Part: part.N), null, cancellationToken);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "Could not queue the parts of ZIP {ArchiveId} of gallery {GalleryId} of {Tenant}", archive.ArchiveId, gallery.GalleryId, tenant);
                archive.Status = ClientGalleryArchiveStatuses.Failed;
                archive.Error = ClientGalleryArchiveJobs.CouldNotBeMade;
                foreach (var waiting in context.ClientGalleryEmails.Local.Where(e => e.ArchiveId == archive.ArchiveId))
                {
                    waiting.Status = ClientGalleryEmailStatuses.Failed;
                    waiting.Error = ClientGalleryArchiveJobs.EmailNoDownload;
                }
                await context.SaveChangesAsync(CancellationToken.None);
                throw;
            }

            return new ClientGalleryArchiveResult(ClientGalleryArchiveJobs.ToModel(archive, email));
        }

        /// <summary>
        /// Notes that this visitor is waiting on this ZIP: one "your download is ready" email per visitor and
        /// ZIP, kept as written until it is sent, and one line in the photographer's feed. Tracked, not saved.
        /// </summary>
        /// <returns>False when they were waiting already</returns>
        private async Task<bool> WaitsAsync(ClientGalleryArchive archive, ClientGalleryVisitor visitor, string email, ClientGalleryEmailWording wording,
            DateTimeOffset now, CancellationToken cancellationToken)
        {
            if (await context.ClientGalleryEmails.AnyAsync(e => e.ArchiveId == archive.ArchiveId && e.VisitorId == visitor.VisitorId
                && e.Kind == ClientGalleryEmailKinds.DownloadReady, cancellationToken))
            {
                return false;
            }

            context.ClientGalleryEmails.Add(new ClientGalleryEmail
            {
                EmailId = Guid.NewGuid(),
                GalleryId = archive.GalleryId,
                Kind = ClientGalleryEmailKinds.DownloadReady,
                ToEmail = email,
                ToName = string.IsNullOrWhiteSpace(visitor.Name) ? null : visitor.Name.Trim(),
                VisitorId = visitor.VisitorId,
                ArchiveId = archive.ArchiveId,
                Subject = wording.Subject,
                Message = wording.Message,
                Status = ClientGalleryEmailStatuses.Waiting,
            });
            visitors.AddActivity(archive.GalleryId, ClientGalleryActivityKinds.ZipRequested, visitor.VisitorId, email,
                new { kind = archive.Scope, size = archive.Size, photos = archive.Photos }, now);
            return true;
        }
    }

    /// <summary>
    /// How a ZIP is coming along, for the page that is waiting on it
    /// </summary>
    public record GetClientGalleryArchiveQuery(string Slug, Guid ArchiveId, string? Token = null) : IRequest<ClientGalleryArchiveResult>
    {
        public override string ToString() => nameof(GetClientGalleryArchiveQuery);
    }

    public class GetClientGalleryArchiveQueryValidator : AbstractValidator<GetClientGalleryArchiveQuery>
    {
        public GetClientGalleryArchiveQueryValidator()
        {
            ClientGalleryPublic.Slug(RuleFor(v => v.Slug));
            ClientGalleryPublic.Token(RuleFor(v => v.Token));
            RuleFor(v => v.ArchiveId).NotEmpty().WithMessage("That is not a download's address.");
        }
    }

    public class GetClientGalleryArchiveQueryHandler(ElysianContext context, ClientGalleryVisitors visitors)
        : IRequestHandler<GetClientGalleryArchiveQuery, ClientGalleryArchiveResult>
    {
        public async Task<ClientGalleryArchiveResult> Handle(GetClientGalleryArchiveQuery request, CancellationToken cancellationToken)
        {
            var visit = await visitors.OpenAsync(request.Slug, request.Token, tracked: false, cancellationToken);
            if (!visit.Decision.CanView)
            {
                return new ClientGalleryArchiveResult(null, Requires: visit.Requires);
            }

            var archive = await context.FindArchiveAsync(visit.Gallery.GalleryId, request.ArchiveId, cancellationToken);
            if (archive == null || archive.ExpiresAt <= visit.Now)
            {
                throw new NotFoundException(ClientGalleryArchiveRules.NoArchive);
            }
            return new ClientGalleryArchiveResult(ClientGalleryArchiveJobs.ToModel(archive));
        }
    }

    /// <summary>
    /// A visitor asks for the links to a finished ZIP: one per part, each reading that one file for a day and
    /// answering as an attachment. Links are only ever made here, at the moment they are asked for.
    ///
    /// Two ways in. From the page that asked for the ZIP, the visitor's own token must still allow that
    /// download now. From the emailed link, its token stands in for the cookie, the access code and the PIN,
    /// which is what lets someone ask on a phone and download on a computer; the gallery must still be open
    /// and still offer that download.
    /// </summary>
    /// <param name="LinkToken">The token from an emailed link, when that is how the visitor came</param>
    /// <param name="Token">The visitor's own token, from the gallery's cookie</param>
    public record RequestClientGalleryArchiveLinksCommand(string Slug, Guid ArchiveId, string? LinkToken = null, string? Token = null)
        : IRequest<ClientGalleryArchiveLinksResult>
    {
        public override string ToString() => nameof(RequestClientGalleryArchiveLinksCommand);
    }

    public class RequestClientGalleryArchiveLinksCommandValidator : AbstractValidator<RequestClientGalleryArchiveLinksCommand>
    {
        public RequestClientGalleryArchiveLinksCommandValidator()
        {
            ClientGalleryPublic.Slug(RuleFor(v => v.Slug));
            ClientGalleryPublic.Token(RuleFor(v => v.Token));
            RuleFor(v => v.LinkToken).MaximumLength(512).WithMessage("That is not a download link.");
            RuleFor(v => v.ArchiveId).NotEmpty().WithMessage("That is not a download's address.");
        }
    }

    public class RequestClientGalleryArchiveLinksCommandHandler(ElysianContext context, ClientGalleryVisitors visitors, IClientGalleryStorage storage,
        IClientGalleryHashes hashes, IOptions<ClientGallerySettings> settings)
        : IRequestHandler<RequestClientGalleryArchiveLinksCommand, ClientGalleryArchiveLinksResult>
    {
        public async Task<ClientGalleryArchiveLinksResult> Handle(RequestClientGalleryArchiveLinksCommand request, CancellationToken cancellationToken)
        {
            // Not found or closed is thrown here, whichever way the visitor came
            var byLink = !string.IsNullOrEmpty(request.LinkToken);
            var visit = await visitors.OpenAsync(request.Slug, byLink ? null : request.Token, tracked: false, cancellationToken);
            var (gallery, now, tenant) = (visit.Gallery, visit.Now, visit.Tenant);

            ClientGalleryDecision decision;
            Guid? visitorId;
            if (byLink)
            {
                // Signed for this gallery of this tenant: a link made for any other reads as nothing at all
                var claims = hashes.ReadArchiveLink(tenant, gallery.GalleryId, request.LinkToken);
                if (claims == null || claims.ArchiveId != request.ArchiveId)
                {
                    throw new NotFoundException(ClientGalleryArchiveRules.NoArchive);
                }
                // It stops working at its time, and when the gallery's code or PIN changes
                if (claims.ExpiresAt <= now || claims.AccessVersion != gallery.AccessVersion)
                {
                    throw new GoneException(ClientGalleryArchiveRules.Expired);
                }

                // The link is the proof of everything a visitor types; what is checked afresh is whatever
                // the photographer may have changed since: downloads, the set, the contact list
                visitorId = claims.VisitorId;
                decision = new ClientGalleryDecision(ClientGalleryAvailability.Open, [], new ClientGalleryVisitorClaims(tenant, gallery.GalleryId, gallery.AccessVersion,
                    claims.VisitorId, ClientGalleryGrants.Code | ClientGalleryGrants.Email | ClientGalleryGrants.Contact | ClientGalleryGrants.Pin, claims.ExpiresAt));
            }
            else
            {
                if (!visit.Decision.CanView)
                {
                    return new ClientGalleryArchiveLinksResult(null, Requires: visit.Requires);
                }
                visitorId = visit.Decision.Visitor?.VisitorId;
                decision = visit.Decision;
            }

            var archive = await context.FindArchiveAsync(gallery.GalleryId, request.ArchiveId, cancellationToken)
                ?? throw new NotFoundException(ClientGalleryArchiveRules.NoArchive);

            var visitor = visitorId is Guid id
                ? await context.ClientGalleryVisitors.AsNoTracking().FirstOrDefaultAsync(v => v.VisitorId == id && v.GalleryId == gallery.GalleryId, cancellationToken)
                : null;
            decision = ClientGalleryVisitors.Backed(decision, visitor);
            var grants = decision.Visitor?.Grants ?? ClientGalleryGrants.None;
            var email = grants.HasFlag(ClientGalleryGrants.Email) ? visitor?.Email : null;
            var isContact = grants.HasFlag(ClientGalleryGrants.Contact) && await visitors.IsContactAsync(gallery.GalleryId, email, cancellationToken);

            var sets = await context.PublicSetsAsync(gallery.GalleryId, cancellationToken);
            IReadOnlyCollection<ClientGallerySet> asked = archive.Scope == ClientGalleryArchiveScopes.Set ? [.. sets.Where(s => s.SetId == archive.SetId)] : sets;
            var kind = archive.Scope == ClientGalleryArchiveScopes.Set ? ClientGalleryDownloadKinds.Set : ClientGalleryDownloadKinds.Gallery;
            var allowed = ClientGalleryAccess.Download(gallery, asked, decision, isContact, kind, archive.Size, used: 0, granted: 0, photos: archive.Photos);
            if (!allowed.Allowed)
            {
                return new ClientGalleryArchiveLinksResult(null, allowed.Reason);
            }

            // Past its time, or made before the gallery's photos, order, names or download settings changed:
            // it must not be handed out again. Asking afresh makes a new one.
            if (archive.ExpiresAt <= now || archive.ContentVersion != gallery.ContentVersion || asked.Count == 0)
            {
                throw new GoneException(ClientGalleryArchiveRules.Expired);
            }
            if (archive.Status != ClientGalleryArchiveStatuses.Ready)
            {
                return new ClientGalleryArchiveLinksResult(null, Status: archive.Status);
            }

            var files = (await storage.ListArchiveAsync(ClientGalleryPaths.ArchiveFolder(tenant, gallery.GalleryId, archive.ArchiveId), cancellationToken))
                .Select(b => (Blob: b, N: ClientGalleryPaths.ArchivePartNumber(b.Name)))
                .Where(b => b.N is int n && n <= archive.Parts)
                .OrderBy(b => b.N)
                .ToList();
            if (files.Count != archive.Parts)
            {
                // The record says ready and storage disagrees: the files were cleared away
                throw new GoneException(ClientGalleryArchiveRules.Expired);
            }

            var lifetime = TimeSpan.FromHours(Math.Max(1, settings.Value.ArchiveLinkLifetimeHours));
            var parts = new List<ClientGalleryArchivePartModel>();
            foreach (var (blob, n) in files)
            {
                var fileName = ClientGalleryZip.PartFileName(archive.FileName, n!.Value, archive.Parts);
                var url = await storage.CreateArchiveDownloadUriAsync(blob.Name, lifetime, fileName, cancellationToken);
                parts.Add(new ClientGalleryArchivePartModel(n.Value, url.ToString(), fileName, blob.Size));
            }

            // Written when links are issued, which is the last thing this backend sees of a download; once
            // per visitor and ZIP, however many times the links are asked for
            if (!await context.ClientGalleryDownloads.AnyAsync(d => d.GalleryId == gallery.GalleryId && d.ArchiveId == archive.ArchiveId && d.VisitorId == visitorId,
                cancellationToken))
            {
                context.ClientGalleryDownloads.Add(new ClientGalleryDownload
                {
                    GalleryId = gallery.GalleryId,
                    VisitorId = visitorId,
                    Email = email,
                    Kind = kind,
                    Size = archive.Size,
                    SetId = archive.SetId,
                    ArchiveId = archive.ArchiveId,
                    FileName = ClientGalleryZip.PartFileName(archive.FileName, 1, 1),
                    Photos = archive.Photos,
                    Bytes = archive.Bytes,
                    At = now,
                });
                visitors.AddActivity(gallery.GalleryId, ClientGalleryActivityKinds.Downloaded, visitorId, email,
                    new { kind, size = archive.Size, photos = archive.Photos }, now);
                await context.SaveChangesAsync(cancellationToken);
            }

            return new ClientGalleryArchiveLinksResult(new ClientGalleryArchiveLinksModel(parts, now + lifetime));
        }
    }

    /// <summary>
    /// The night's tidying of client galleries for the current site: expired ZIPs are deleted, ZIPs that never
    /// finished are given up, and visitors who never gave an address and have not been back are forgotten.
    /// Run once a night for each site with the module (<see cref="Platform.TenantJobCatalog.DeliveryNightly"/>).
    /// Safe to run twice, and does nothing for a site with no galleries.
    /// </summary>
    public record RunClientGalleryNightlyCommand : IRequest<string>;

    public class RunClientGalleryNightlyCommandHandler(ClientGalleryArchiveJobs archives) : IRequestHandler<RunClientGalleryNightlyCommand, string>
    {
        public Task<string> Handle(RunClientGalleryNightlyCommand request, CancellationToken cancellationToken) => archives.CleanUpAsync(cancellationToken);
    }
}
