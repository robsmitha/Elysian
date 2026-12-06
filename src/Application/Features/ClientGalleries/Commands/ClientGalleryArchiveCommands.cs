using System.Text.Json;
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

        /// <summary>The sets an audience is listed, in their order</summary>
        internal static Task<List<ClientGallerySet>> ListedSetsAsync(this ElysianContext context, Guid galleryId, ClientGalleryAudience audience,
            CancellationToken cancellationToken) =>
            context.ListedSets(galleryId, audience).AsNoTracking()
                .OrderBy(s => s.SortOrder).ThenBy(s => s.CreatedAt)
                .ToListAsync(cancellationToken);

        /// <summary>
        /// Whether a ZIP was made for this audience. Every ZIP made before audiences existed was made from
        /// what a guest is listed, and reads as a guest's.
        /// </summary>
        internal static bool IsFor(this ClientGalleryArchive archive, ClientGalleryAudience audience) =>
            ClientGalleryAudiences.Parse(archive.Audience) == audience;

        /// <summary>
        /// A list of favorites of this gallery that belongs to this visitor, or null. Another visitor's list,
        /// another gallery's and one that does not exist are the same answer.
        /// </summary>
        internal static async Task<ClientGalleryFavoriteList?> FindVisitorListAsync(this ElysianContext context, Guid galleryId, Guid? listId, Guid? visitorId,
            CancellationToken cancellationToken) =>
            listId is Guid list && visitorId is Guid visitor
                ? await context.ClientGalleryFavoriteLists.AsNoTracking()
                    .FirstOrDefaultAsync(l => l.ListId == list && l.GalleryId == galleryId && l.VisitorId == visitor, cancellationToken)
                : null;
    }

    /// <summary>A photo as a ZIP's plan needs it</summary>
    public sealed record ClientGalleryArchivePhoto(Guid MediaId, Guid SetId, int SortOrder, DateTimeOffset CreatedAt, string OriginalFileName, string OriginalBlobName,
        long OriginalSize, long? OriginalCrc32, int Version, DateTimeOffset? CapturedAt);

    /// <summary>
    /// What asking for a ZIP is made of, whoever asks: the visitor on the gallery page, or the photographer in
    /// the admin app for a list of favorites. Finding one that is already there, the limit on how many are
    /// made at once, the plan and the record and the queued work, and the links to a finished one.
    ///
    /// A ZIP made for the photographer (<see cref="ClientGalleryArchive.ForOwner"/>) holds every photo of a
    /// list whatever the download settings say, so it and a visitor's are never found for each other.
    /// </summary>
    public static class ClientGalleryArchiveMaking
    {
        public static IQueryable<ClientGalleryArchivePhoto> ForArchive(this IQueryable<ClientGalleryMedia> media) =>
            media.Select(m => new ClientGalleryArchivePhoto(m.MediaId, m.SetId, m.SortOrder, m.CreatedAt, m.OriginalFileName, m.OriginalBlobName, m.OriginalSize,
                m.OriginalCrc32, m.Version, m.CapturedAt));

        /// <summary>
        /// The ZIP of the same photos, in the same order, under the same names, that is already made or being
        /// made; or null. One that has been "being made" for hours is not going to finish, and is passed over.
        /// For a list the photos are the same only while the list's own version has not moved. A guest's ZIP
        /// and a contact's hold different photos, so neither is ever found for the other.
        /// </summary>
        public static async Task<ClientGalleryArchive?> FindMadeAsync(ElysianContext context, ClientGallery gallery, string scope, Guid? setId,
            ClientGalleryFavoriteList? list, string size, bool forOwner, ClientGalleryAudience audience, DateTimeOffset now, CancellationToken cancellationToken)
        {
            var (galleryId, contentVersion) = (gallery.GalleryId, gallery.ContentVersion);
            var (listId, listVersion) = (list?.ListId, list?.Version);
            var audienceName = audience.Name();
            var made = await context.ClientGalleryArchives
                .Where(a => a.GalleryId == galleryId && a.Scope == scope && a.SetId == setId && a.ListId == listId && a.ListVersion == listVersion
                    && a.Size == size && a.ForOwner == forOwner && a.Audience == audienceName && a.ContentVersion == contentVersion && a.ExpiresAt > now
                    && (a.Status == ClientGalleryArchiveStatuses.Ready || a.Status == ClientGalleryArchiveStatuses.Building))
                .OrderByDescending(a => a.CreatedAt)
                .ToListAsync(cancellationToken);
            var stuckBefore = now - ClientGalleryArchiveJobs.StuckAfter;
            return made.FirstOrDefault(a => a.Status == ClientGalleryArchiveStatuses.Ready) ?? made.FirstOrDefault(a => a.CreatedAt > stuckBefore);
        }

        /// <summary>Whether the gallery has as many ZIPs being made as it may, the photographer's counted with the visitors'</summary>
        public static async Task<bool> IsBusyAsync(ElysianContext context, Guid galleryId, ClientGallerySettings settings, DateTimeOffset now, CancellationToken cancellationToken)
        {
            var stuckBefore = now - ClientGalleryArchiveJobs.StuckAfter;
            var building = await context.ClientGalleryArchives.CountAsync(a => a.GalleryId == galleryId
                && a.Status == ClientGalleryArchiveStatuses.Building && a.CreatedAt > stuckBefore, cancellationToken);
            return building >= Math.Max(1, settings.MaxArchivesBuilding);
        }

        /// <summary>
        /// Plans a ZIP of these photos in this order, writes its record and queues its parts. The plan, then
        /// the record, then the work: whatever stops, nothing is queued for a ZIP that has no record, and no
        /// record is left "being made" with nobody making it.
        /// </summary>
        /// <param name="folders">The name of each set, when the ZIP has a folder per set; null for none</param>
        /// <param name="set">The set, for the ZIP of one</param>
        /// <param name="list">The list, for the ZIP of one</param>
        /// <param name="audience">Who the photos were chosen as listed to; the photographer's are written as a guest's, and are never a visitor's anyway</param>
        /// <param name="visitorId">Who asked; null for the photographer</param>
        /// <param name="beforeSave">Tracks whatever must be saved together with the record</param>
        public static async Task<ClientGalleryArchive> CreateAsync(ElysianContext context, IClientGalleryStorage storage, IClientGalleryQueue queue,
            ClientGallerySettings settings, ILogger logger, string tenant, ClientGallery gallery, string scope, string size,
            IReadOnlyList<ClientGalleryArchivePhoto> photos, IReadOnlyDictionary<Guid, string>? folders, ClientGallerySet? set, ClientGalleryFavoriteList? list,
            bool forOwner, ClientGalleryAudience audience, Guid? visitorId, DateTimeOffset now, Func<ClientGalleryArchive, Task>? beforeSave,
            CancellationToken cancellationToken)
        {
            var isWeb = size == ClientGalleryDownloadSizes.Web;

            // Every photo with its name in the ZIP, cut into parts. Each part is later written from this
            // alone, so a part written again is the same part whatever has changed since.
            var files = ClientGalleryZip.Name([.. photos.Select(p => new ClientGalleryZipSource(p.MediaId, folders?.GetValueOrDefault(p.SetId), p.SetId, p.OriginalFileName,
                isWeb ? ClientGalleryZip.Media : ClientGalleryZip.Originals,
                isWeb ? (forOwner ? ClientGalleryPaths.WebJpeg(tenant, gallery.GalleryId, p.MediaId, p.Version) : ClientGalleryMarks.WebJpeg(tenant, gallery, p.MediaId, p.Version))
                    : p.OriginalBlobName,
                isWeb ? 0 : p.OriginalSize, isWeb ? null : p.OriginalCrc32, p.CapturedAt ?? p.CreatedAt))], isWeb ? ".jpg" : null);
            var parts = ClientGalleryZip.Plan(files, settings.ArchivePartMaxBytes, settings.ArchivePartMaxFiles);

            var archive = new ClientGalleryArchive
            {
                ArchiveId = Guid.NewGuid(),
                GalleryId = gallery.GalleryId,
                Scope = scope,
                SetId = set?.SetId,
                ListId = list?.ListId,
                ListVersion = list?.Version,
                ForOwner = forOwner,
                Audience = audience.Name(),
                Size = size,
                ContentVersion = gallery.ContentVersion,
                Status = ClientGalleryArchiveStatuses.Building,
                Parts = parts.Count,
                Photos = files.Count,
                FileName = list != null
                    ? ClientGalleryZip.ArchiveName(gallery.Title, list.Name, size, unnamed: "List")
                    : ClientGalleryZip.ArchiveName(gallery.Title, set?.Name, size),
                RequestedByVisitorId = visitorId,
                ExpiresAt = now.AddDays(Math.Max(1, settings.ArchiveDays)),
            };

            await storage.WriteArchiveFileAsync(ClientGalleryPaths.ArchiveManifest(tenant, gallery.GalleryId, archive.ArchiveId),
                new ClientGalleryZipManifest(archive.ArchiveId, size, parts).ToBytes(), "application/json", cancellationToken);

            context.ClientGalleryArchives.Add(archive);
            if (beforeSave != null)
            {
                await beforeSave(archive);
            }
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

            return archive;
        }

        /// <summary>
        /// The links to a finished ZIP: one per part, each reading that one file for a day and answering as an
        /// attachment. Links are only ever made at the moment they are asked for.
        /// </summary>
        /// <exception cref="GoneException">The record says ready and storage disagrees: the files were cleared away</exception>
        public static async Task<ClientGalleryArchiveLinksModel> LinksAsync(IClientGalleryStorage storage, ClientGallerySettings settings, string tenant,
            ClientGalleryArchive archive, DateTimeOffset now, CancellationToken cancellationToken)
        {
            var files = (await storage.ListArchiveAsync(ClientGalleryPaths.ArchiveFolder(tenant, archive.GalleryId, archive.ArchiveId), cancellationToken))
                .Select(b => (Blob: b, N: ClientGalleryPaths.ArchivePartNumber(b.Name)))
                .Where(b => b.N is int n && n <= archive.Parts)
                .OrderBy(b => b.N)
                .ToList();
            if (files.Count != archive.Parts)
            {
                throw new GoneException(ClientGalleryArchiveRules.Expired);
            }

            var lifetime = TimeSpan.FromHours(Math.Max(1, settings.ArchiveLinkLifetimeHours));
            var parts = new List<ClientGalleryArchivePartModel>();
            foreach (var (blob, n) in files)
            {
                var fileName = ClientGalleryZip.PartFileName(archive.FileName, n!.Value, archive.Parts);
                var url = await storage.CreateArchiveDownloadUriAsync(blob.Name, lifetime, fileName, cancellationToken);
                parts.Add(new ClientGalleryArchivePartModel(n.Value, url.ToString(), fileName, blob.Size));
            }
            return new ClientGalleryArchiveLinksModel(parts, now + lifetime);
        }
    }

    /// <summary>
    /// A visitor asks for the ZIP of a set, of the whole gallery or of one of their own lists of favorites, as
    /// uploaded or at web size. A ZIP is made in the background, in parts, and the visitor is emailed a link
    /// when it is ready; the page shows how far it has got meanwhile. A ZIP of the same photos that is already
    /// made, or being made, is the answer rather than a second one.
    ///
    /// The ZIP of a list holds the list's photos that this visitor is listed now, in the gallery's order, with
    /// no folders. It follows the gallery's download settings as a set's does, and like the gallery's it
    /// leaves out photos in sets that can't be downloaded. A list that is not this visitor's is not found.
    /// </summary>
    /// <param name="Scope">"gallery", "set" or "list"</param>
    /// <param name="SetId">The set, when the scope is "set"</param>
    /// <param name="Size">"original" or "web"</param>
    /// <param name="ListId">The visitor's own list, when the scope is "list"</param>
    public record RequestClientGalleryArchiveCommand(string Slug, string? Scope, Guid? SetId, string? Size, string? Token = null, Guid? ListId = null)
        : IRequest<ClientGalleryArchiveResult>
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
                .Must(scope => scope is ClientGalleryArchiveScopes.Gallery or ClientGalleryArchiveScopes.Set or ClientGalleryArchiveScopes.List)
                .WithMessage("Choose the whole gallery, one set or one of your lists.");
            RuleFor(v => v.SetId)
                .Must((v, setId) => v.Scope != ClientGalleryArchiveScopes.Set || (setId != null && setId != Guid.Empty))
                .WithMessage("Choose a set to download.");
            RuleFor(v => v.ListId)
                .Must((v, listId) => v.Scope != ClientGalleryArchiveScopes.List || (listId != null && listId != Guid.Empty))
                .WithMessage("Choose a list to download.");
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
            var galleryId = gallery.GalleryId;

            // Who is asking decides what the ZIP may hold: this request's own token, never whose row it is on
            var visitor = await visitors.FindAsync(visit, cancellationToken);
            var (decision, isContact, audience) = await visitors.AudienceAsync(visit, visitor, cancellationToken);
            var grants = decision.Visitor?.Grants ?? ClientGalleryGrants.None;
            var email = grants.HasFlag(ClientGalleryGrants.Email) ? visitor?.Email : null;

            // Exactly what the photo list shows this caller. A whole-gallery ZIP leaves out the sets that
            // can't be downloaded, and so does the ZIP of a list. A set this caller is not listed is the
            // same "not found" as one that never existed.
            var sets = await context.ListedSetsAsync(galleryId, audience, cancellationToken);
            ClientGallerySet? set = null;
            if (scope == ClientGalleryArchiveScopes.Set)
            {
                set = sets.FirstOrDefault(s => s.SetId == request.SetId) ?? throw new NotFoundException(ClientGalleryLookups.NoSet);
            }

            // A list is the visitor's own, read as favorites are read: the switch, the contact list and an
            // email address first, then the list together with the gallery and the visitor it belongs to
            ClientGalleryFavoriteList? list = null;
            if (scope == ClientGalleryArchiveScopes.List)
            {
                var read = ClientGalleryAccess.ProofingGate(gallery, decision, isContact, ClientGalleryProofingActions.Read);
                if (!read.Allowed)
                {
                    return new ClientGalleryArchiveResult(null, read.Reason);
                }
                list = await context.FindVisitorListAsync(galleryId, request.ListId, visitor?.VisitorId, cancellationToken)
                    ?? throw new NotFoundException(ClientGalleryProofing.NoList);
            }

            var chosen = set != null ? [set] : sets.Where(s => s.CanDownload).ToList();
            var chosenIds = chosen.Select(s => s.SetId).ToList();
            var order = sets.Select((s, i) => (s.SetId, i)).ToDictionary(x => x.SetId, x => x.i);

            var media = context.ListedMedia(galleryId, audience).AsNoTracking().Where(m => chosenIds.Contains(m.SetId));
            if (list != null)
            {
                var listId = list.ListId;
                var favorites = context.ClientGalleryFavorites.Where(f => f.ListId == listId && f.GalleryId == galleryId);
                media = media.Where(m => favorites.Any(f => f.MediaId == m.MediaId));
            }
            var photos = (await media.ForArchive().ToListAsync(cancellationToken))
                .OrderBy(m => order[m.SetId]).ThenBy(m => m.SortOrder).ThenBy(m => m.CreatedAt)
                .ToList();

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
            // Never one made for the photographer, which holds photos a visitor may not be given, and never
            // one made for the other audience.
            var archive = await ClientGalleryArchiveMaking.FindMadeAsync(context, gallery, scope, set?.SetId, list, size, forOwner: false, audience, now,
                cancellationToken);

            var wording = await mailer.WordingAsync(ClientGalleryEmailKinds.DownloadReady, cancellationToken);
            if (archive != null)
            {
                if (archive.Status != ClientGalleryArchiveStatuses.Ready && await WaitsAsync(archive, visitor, email, wording, now, cancellationToken))
                {
                    await context.SaveChangesAsync(cancellationToken);
                }
                return new ClientGalleryArchiveResult(ClientGalleryArchiveJobs.ToModel(archive, email));
            }

            if (await ClientGalleryArchiveMaking.IsBusyAsync(context, galleryId, settings.Value, now, cancellationToken))
            {
                return new ClientGalleryArchiveResult(null, ClientGalleryArchiveRules.Busy, RetryAt: now + BusyFor);
            }

            // A folder per set for a gallery of several; a set's ZIP and a list's have none
            var folders = set == null && list == null && photos.Select(p => p.SetId).Distinct().Count() > 1
                ? chosen.ToDictionary(s => s.SetId, s => s.Name)
                : null;
            archive = await ClientGalleryArchiveMaking.CreateAsync(context, storage, queue, settings.Value, logger, tenant, gallery, scope, size, photos, folders,
                set, list, forOwner: false, audience, visitor.VisitorId, now, made => WaitsAsync(made, visitor, email, wording, now, cancellationToken), cancellationToken);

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

            // One made for the photographer is never a visitor's to see, whatever its id; nor is one made for
            // an audience this caller is not now. A guest asking after a contact's is told what any unknown
            // id is told; so is a contact who has since been taken off the list.
            var gallery = visit.Gallery;
            var archive = await context.FindArchiveAsync(gallery.GalleryId, request.ArchiveId, cancellationToken);
            if (archive == null || archive.ForOwner || archive.ExpiresAt <= visit.Now
                || !archive.IsFor(await visitors.AudienceAsync(visit, cancellationToken)))
            {
                throw new NotFoundException(ClientGalleryArchiveRules.NoArchive);
            }

            if (archive.Scope == ClientGalleryArchiveScopes.List)
            {
                // The ZIP of a list is its visitor's alone: anyone else's is the same answer as none
                var list = await context.FindVisitorListAsync(gallery.GalleryId, archive.ListId, visit.Decision.Visitor?.VisitorId, cancellationToken)
                    ?? throw new NotFoundException(ClientGalleryArchiveRules.NoArchive);
                if (list.Version != archive.ListVersion || archive.ContentVersion != gallery.ContentVersion)
                {
                    throw new GoneException(ClientGalleryArchiveRules.Expired);
                }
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
        private static readonly JsonSerializerOptions DetailJson = new(JsonSerializerDefaults.Web);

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
            if (archive.ForOwner)
            {
                // Made for the photographer, with photos a visitor may not be given: never a visitor's, whatever its id
                throw new NotFoundException(ClientGalleryArchiveRules.NoArchive);
            }

            // The ZIP of a list is its visitor's alone, by the cookie or by the emailed link made for them:
            // anyone else's is the same answer as none
            ClientGalleryFavoriteList? list = null;
            if (archive.Scope == ClientGalleryArchiveScopes.List)
            {
                list = await context.FindVisitorListAsync(gallery.GalleryId, archive.ListId, visitorId, cancellationToken)
                    ?? throw new NotFoundException(ClientGalleryArchiveRules.NoArchive);
            }

            var visitor = visitorId is Guid id
                ? await context.ClientGalleryVisitors.AsNoTracking().FirstOrDefaultAsync(v => v.VisitorId == id && v.GalleryId == gallery.GalleryId, cancellationToken)
                : null;
            decision = ClientGalleryVisitors.Backed(decision, visitor);
            var grants = decision.Visitor?.Grants ?? ClientGalleryGrants.None;
            var email = grants.HasFlag(ClientGalleryGrants.Email) ? visitor?.Email : null;
            var isContact = grants.HasFlag(ClientGalleryGrants.Contact) && await visitors.IsContactAsync(gallery.GalleryId, email, cancellationToken);

            // A ZIP made for a contact holds what only contacts are listed. By the cookie it is found only by
            // someone who is a contact now; anyone else is told what an unknown id is told. By the emailed
            // link, which was made for a proven contact, the address must still be on the contact list. A
            // guest's ZIP holds nothing a contact is not also listed, so its emailed link works for either.
            var audience = ClientGalleryAccess.Audience(decision, isContact);
            var made = ClientGalleryAudiences.Parse(archive.Audience);
            if (byLink && made == ClientGalleryAudience.Contact && audience != ClientGalleryAudience.Contact)
            {
                return new ClientGalleryArchiveLinksResult(null, ClientGalleryDownloadReasons.Contact);
            }
            if (!byLink && made != audience)
            {
                throw new NotFoundException(ClientGalleryArchiveRules.NoArchive);
            }

            if (list != null)
            {
                // Favorites switched off since, or the visitor no longer on the contact list they must be on
                var read = ClientGalleryAccess.ProofingGate(gallery, decision, isContact, ClientGalleryProofingActions.Read);
                if (!read.Allowed)
                {
                    return new ClientGalleryArchiveLinksResult(null, read.Reason);
                }
            }

            // The sets the ZIP was made from, as they are listed to its audience now
            var sets = await context.ListedSetsAsync(gallery.GalleryId, made, cancellationToken);
            IReadOnlyCollection<ClientGallerySet> asked = archive.Scope == ClientGalleryArchiveScopes.Set ? [.. sets.Where(s => s.SetId == archive.SetId)] : sets;
            var kind = archive.Scope switch
            {
                ClientGalleryArchiveScopes.Set => ClientGalleryDownloadKinds.Set,
                ClientGalleryArchiveScopes.List => ClientGalleryDownloadKinds.List,
                _ => ClientGalleryDownloadKinds.Gallery,
            };
            var allowed = ClientGalleryAccess.Download(gallery, asked, decision, isContact, kind, archive.Size, used: 0, granted: 0, photos: archive.Photos);
            if (!allowed.Allowed)
            {
                return new ClientGalleryArchiveLinksResult(null, allowed.Reason);
            }

            // Past its time, or made before the gallery's photos, order, names or download settings changed,
            // or before the list's own photos did: it must not be handed out again. Asking afresh makes a new one.
            if (archive.ExpiresAt <= now || archive.ContentVersion != gallery.ContentVersion || asked.Count == 0
                || (list != null && list.Version != archive.ListVersion))
            {
                throw new GoneException(ClientGalleryArchiveRules.Expired);
            }
            if (archive.Status != ClientGalleryArchiveStatuses.Ready)
            {
                return new ClientGalleryArchiveLinksResult(null, Status: archive.Status);
            }

            var links = await ClientGalleryArchiveMaking.LinksAsync(storage, settings.Value, tenant, archive, now, cancellationToken);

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
                // A set's ZIP says which set, for the day's summary to the photographer; cut short, since a
                // name in another alphabet takes six characters a letter once it is written as JSON
                var setName = kind == ClientGalleryDownloadKinds.Set ? asked.FirstOrDefault()?.Name : null;
                object Detail(string? set) => set == null
                    ? new { kind, size = archive.Size, photos = archive.Photos }
                    : new { kind, size = archive.Size, photos = archive.Photos, set };
                while (setName is { Length: > 0 } && JsonSerializer.Serialize(Detail(setName), DetailJson).Length > ClientGalleryProofing.MaxDetailLength)
                {
                    var cut = Math.Max(0, setName.Length - 8);
                    setName = setName[..(cut > 0 && char.IsHighSurrogate(setName[cut - 1]) ? cut - 1 : cut)];
                }
                visitors.AddActivity(gallery.GalleryId, ClientGalleryActivityKinds.Downloaded, visitorId, email, Detail(setName), now);
                await context.SaveChangesAsync(cancellationToken);
            }

            return new ClientGalleryArchiveLinksResult(links);
        }
    }

    /// <summary>
    /// The night's tidying of client galleries for the current site: expired ZIPs are deleted, ZIPs that never
    /// finished are given up, and visitors who never gave an address and have not been back are forgotten.
    /// Run once a night for each site with the module (<see cref="Platform.TenantJobCatalog.DeliveryNightly"/>).
    /// Safe to run twice, and does nothing for a site with no galleries.
    /// </summary>
    public record RunClientGalleryNightlyCommand : IRequest<string>;

    public class RunClientGalleryNightlyCommandHandler(ClientGalleryArchiveJobs archives, ClientGalleryMarks? marks = null) : IRequestHandler<RunClientGalleryNightlyCommand, string>
    {
        public async Task<string> Handle(RunClientGalleryNightlyCommand request, CancellationToken cancellationToken)
        {
            var done = await archives.CleanUpAsync(cancellationToken);
            if (marks == null)
            {
                return done;
            }
            // Watermark images no version in use names
            var removed = await marks.RemoveUnusedImagesAsync(cancellationToken);
            return removed > 0 ? $"{done} Removed {removed} unused watermark images." : done;
        }
    }
}
