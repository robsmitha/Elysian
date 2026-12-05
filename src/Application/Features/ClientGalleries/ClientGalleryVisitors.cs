using System.Text.Json;
using Elysian.Application.Exceptions;
using Elysian.Application.Features.ClientGalleries.Models;
using Elysian.Application.Features.ClientGalleries.Queries;
using Elysian.Application.Interfaces;
using Elysian.Domain.Constants;
using Elysian.Domain.Data;
using Elysian.Infrastructure.Context;
using Elysian.Infrastructure.Settings;
using Finbuckle.MultiTenant.Abstractions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Elysian.Application.Features.ClientGalleries
{
    /// <summary>
    /// One public request as every handler starts it: the gallery found by its slug inside the current tenant,
    /// and what <see cref="ClientGalleryAccess"/> says of the visitor's token. The gallery is open (not a
    /// draft, not closed) or this was never made.
    /// </summary>
    public sealed record ClientGalleryVisit(string Tenant, ClientGallery Gallery, ClientGalleryDecision Decision, DateTimeOffset Now)
    {
        public ClientGalleryGrants Grants => Decision.Visitor?.Grants ?? ClientGalleryGrants.None;

        /// <summary>The gates still to pass, or null when there are none: what the result of a refused request carries</summary>
        public IReadOnlyList<string>? Requires => Decision.Requires.Count > 0 ? Decision.Requires : null;
    }

    /// <summary>
    /// What an email address has used of a gallery's download limit
    /// </summary>
    /// <param name="Used">Distinct photos downloaded one at a time, at either size</param>
    /// <param name="Gifted">Extra downloads given to the address</param>
    public sealed record ClientGalleryAllowance(int Used, int Gifted);

    /// <summary>
    /// The rows behind a visitor's token, for the public handlers: finding and making them, counting wrong
    /// tries, moving a visitor onto the row of the address they typed, and the records kept of what they did.
    /// Everything here stays inside the current tenant's context; nothing is ever found by a visitor id alone
    /// without the gallery it belongs to.
    /// </summary>
    public class ClientGalleryVisitors(ElysianContext context, IClientGalleryVisitorTokens tokens, IClientGalleryHashes hashes,
        IOptions<ClientGallerySettings> settings, IMultiTenantContextAccessor<ElysianTenantInfo> multiTenantContextAccessor, TimeProvider timeProvider)
    {
        public const string Locked = "Too many tries. Please wait a few minutes.";
        public const string Full = "This gallery can't take any more visitors right now. Please try again later.";

        private static readonly JsonSerializerOptions DetailJson = new(JsonSerializerDefaults.Web);

        private ClientGallerySettings Settings => settings.Value;

        /// <summary>
        /// Finds the gallery and reads the visitor's token.
        /// </summary>
        /// <param name="tracked">True when the handler will change the gallery (its wrong-try counters)</param>
        /// <param name="forList">
        /// True for the photo list alone. A token is read whenever one is sent, also for a gallery with no
        /// gate, because it may be a contact's. But a gallery with no gate must go on showing its photos when
        /// the visitor-token key was never set: there, a token that can't be read is no token, and the
        /// caller is a guest.
        /// </param>
        /// <exception cref="NotFoundException">Unknown, or still a draft</exception>
        /// <exception cref="GoneException">Expired or archived</exception>
        public async Task<ClientGalleryVisit> OpenAsync(string slug, string? token, bool tracked, CancellationToken cancellationToken, bool forList = false)
        {
            var tenant = multiTenantContextAccessor.MultiTenantContext.TenantInfo!.Identifier!;
            var now = timeProvider.GetUtcNow();

            var galleries = tracked ? context.ClientGalleries : context.ClientGalleries.AsNoTracking();
            var gallery = await galleries.BySlugAsync(slug, cancellationToken);

            ClientGalleryVisitorClaims? claims = null;
            if (gallery != null && !string.IsNullOrEmpty(token))
            {
                try
                {
                    claims = tokens.Read(tenant, token);
                }
                catch (InvalidOperationException) when (forList && !ClientGalleryAccess.HasGate(gallery))
                {
                    // No key to check a token with. Nothing here is behind one, so the list a guest gets is still right.
                }
            }
            var decision = ClientGalleryAccess.Evaluate(gallery, tenant, claims, now).Open();

            return new ClientGalleryVisit(tenant, gallery!, decision, now);
        }

        /// <summary>
        /// Who this request is answered as, for a handler that needs nothing else of the visitor. A guest
        /// costs no query: the contact list is looked at only when the token has the contact grant, and then
        /// once, for the visitor row and the list together.
        /// </summary>
        public async Task<ClientGalleryAudience> AudienceAsync(ClientGalleryVisit visit, CancellationToken cancellationToken)
        {
            if (!visit.Decision.CanView || visit.Decision.Visitor is not { } claims || !claims.Grants.HasFlag(ClientGalleryGrants.Contact))
            {
                return ClientGalleryAudience.Guest;
            }

            var galleryId = visit.Gallery.GalleryId;
            var rows = context.ClientGalleryVisitors.Where(v => v.VisitorId == claims.VisitorId && v.GalleryId == galleryId && v.Email != null);
            var isContactNow = await context.ClientGalleryContacts.AnyAsync(c => c.GalleryId == galleryId && rows.Any(v => v.Email == c.Email), cancellationToken);
            return ClientGalleryAccess.Audience(visit.Decision, isContactNow);
        }

        /// <summary>
        /// Who this request is answered as, for a handler that has already found the visitor's row.
        /// </summary>
        /// <returns>The token as far as the row backs it, whether its address is a contact now, and the audience</returns>
        public async Task<(ClientGalleryDecision Decision, bool IsContact, ClientGalleryAudience Audience)> AudienceAsync(ClientGalleryVisit visit,
            ClientGalleryVisitor? visitor, CancellationToken cancellationToken)
        {
            var decision = Backed(visit.Decision, visitor);
            var grants = decision.Visitor?.Grants ?? ClientGalleryGrants.None;
            var isContact = grants.HasFlag(ClientGalleryGrants.Contact) && await IsContactAsync(visit.Gallery.GalleryId, visitor?.Email, cancellationToken);
            return (decision, isContact, ClientGalleryAccess.Audience(decision, isContact));
        }

        public (string Token, DateTimeOffset ExpiresAt) Issue(ClientGalleryVisit visit, Guid visitorId, ClientGalleryGrants grants) =>
            tokens.Issue(visit.Tenant, visit.Gallery.GalleryId, visit.Gallery.AccessVersion, visitorId, grants);

        /// <summary>The row of the visitor the token names, in this gallery, or null when nothing has needed one yet</summary>
        public async Task<ClientGalleryVisitor?> FindAsync(ClientGalleryVisit visit, CancellationToken cancellationToken) =>
            visit.Decision.Visitor is { } claims
                ? await context.ClientGalleryVisitors.FirstOrDefaultAsync(v => v.VisitorId == claims.VisitorId && v.GalleryId == visit.Gallery.GalleryId, cancellationToken)
                : null;

        /// <summary>
        /// The row wrong tries are counted on, and an emailed code is kept on: the token's when there is one,
        /// else the newest row seen from this address and browser that has no email address. Null when there
        /// is neither; <see cref="AddAsync"/> then makes one.
        /// </summary>
        public async Task<ClientGalleryVisitor?> FindForTriesAsync(ClientGalleryVisit visit, string? address, string? userAgent, CancellationToken cancellationToken)
        {
            if (visit.Decision.Visitor != null)
            {
                return await FindAsync(visit, cancellationToken);
            }

            var key = hashes.VisitorKey(visit.Tenant, visit.Gallery.GalleryId, address, userAgent);
            return key == null
                ? null
                : await context.ClientGalleryVisitors
                    .Where(v => v.GalleryId == visit.Gallery.GalleryId && v.AddressHash == key && v.Email == null)
                    .OrderByDescending(v => v.LastSeenAt)
                    .FirstOrDefaultAsync(cancellationToken);
        }

        /// <summary>
        /// A new row for this visitor, tracked and not yet saved: under the token's id when they have one, so
        /// the token finds it again, else under a new id that only the address and browser lead back to.
        /// Null when it could never be found again (no token and no address), or the gallery has as many
        /// rows as it may hold.
        /// </summary>
        public async Task<ClientGalleryVisitor?> AddAsync(ClientGalleryVisit visit, string? address, string? userAgent, CancellationToken cancellationToken,
            Guid? visitorId = null)
        {
            var key = hashes.VisitorKey(visit.Tenant, visit.Gallery.GalleryId, address, userAgent);
            var id = visitorId ?? visit.Decision.Visitor?.VisitorId;
            if ((id == null && key == null) || await IsFullAsync(visit.Gallery.GalleryId, cancellationToken))
            {
                return null;
            }

            var visitor = new ClientGalleryVisitor
            {
                VisitorId = id ?? Guid.NewGuid(),
                GalleryId = visit.Gallery.GalleryId,
                FirstSeenAt = visit.Now,
                LastSeenAt = visit.Now,
                AddressHash = key,
            };
            context.ClientGalleryVisitors.Add(visitor);
            return visitor;
        }

        public async Task<bool> IsFullAsync(Guid galleryId, CancellationToken cancellationToken) =>
            await context.ClientGalleryVisitors.CountAsync(v => v.GalleryId == galleryId, cancellationToken) >= Math.Max(1, Settings.MaxVisitorsPerGallery);

        /// <exception cref="TooManyRequestsException">The visitor typed too many wrong codes or PINs and has to wait</exception>
        public static void EnsureNotLocked(ClientGalleryVisitor? visitor, DateTimeOffset now)
        {
            if (visitor?.LockedUntil is { } until && until > now)
            {
                throw new TooManyRequestsException(Locked, until);
            }
        }

        /// <summary>
        /// Counts one wrong access code or PIN against the visitor, and locks them out for a while once they
        /// have typed too many in a row. Tracked, not saved.
        /// </summary>
        public void CountWrongTry(ClientGalleryVisitor visitor, DateTimeOffset now)
        {
            visitor.WrongTries++;
            if (visitor.WrongTries >= Math.Max(1, Settings.WrongTriesPerVisitor))
            {
                visitor.LockedUntil = now.AddMinutes(Math.Max(1, Settings.VisitorLockMinutes));
                visitor.WrongTries = 0;
            }
        }

        public async Task<bool> IsContactAsync(Guid galleryId, string? email, CancellationToken cancellationToken) =>
            email != null && await context.ClientGalleryContacts.AnyAsync(c => c.GalleryId == galleryId && c.Email == email, cancellationToken);

        /// <summary>
        /// What a limit counts for an address: the distinct photos it has downloaded one at a time, at either
        /// size, and the extra downloads it was given
        /// </summary>
        public async Task<ClientGalleryAllowance> AllowanceAsync(Guid galleryId, string? email, CancellationToken cancellationToken)
        {
            if (email == null)
            {
                return new ClientGalleryAllowance(0, 0);
            }

            var used = await context.ClientGalleryDownloads
                .Where(d => d.GalleryId == galleryId && d.Email == email && d.Kind == ClientGalleryDownloadKinds.Photo && d.MediaId != null)
                .Select(d => d.MediaId)
                .Distinct()
                .CountAsync(cancellationToken);
            var gifted = await context.ClientGalleryDownloadGrants
                .Where(g => g.GalleryId == galleryId && g.Email == email)
                .SumAsync(g => (int?)g.Count, cancellationToken) ?? 0;
            return new ClientGalleryAllowance(used, gifted);
        }

        /// <summary>
        /// The visitor's token as far as their row backs it. An email address is only "known" while the row
        /// that holds it is there, so a token that outlived its row can't download under an address nobody
        /// can count by.
        /// </summary>
        public static ClientGalleryDecision Backed(ClientGalleryDecision decision, ClientGalleryVisitor? visitor) =>
            decision.Visitor == null || visitor?.Email != null
                ? decision
                : decision with { Visitor = decision.Visitor with { Grants = decision.Visitor.Grants & ~(ClientGalleryGrants.Email | ClientGalleryGrants.Contact) } };

        /// <summary>
        /// Puts a visitor on the row of an email address. There is one row per address per gallery: an address
        /// the gallery already knows is that row, whoever types it, which is how someone on a second device
        /// keeps their download count. Tracked, not saved.
        /// </summary>
        /// <param name="current">The visitor's own row, when they have one</param>
        /// <param name="email">Trimmed and lower case</param>
        /// <param name="name">What they typed as their name; empty keeps the name the row has</param>
        /// <returns>The row, and whether it is the row they were already on</returns>
        /// <exception cref="TooManyRequestsException">A row is needed and the gallery has as many as it may hold</exception>
        public async Task<(ClientGalleryVisitor Visitor, bool Moved)> ClaimEmailAsync(ClientGalleryVisit visit, ClientGalleryVisitor? current, string email, string? name,
            string? address, string? userAgent, CancellationToken cancellationToken)
        {
            var galleryId = visit.Gallery.GalleryId;
            var typedName = string.IsNullOrWhiteSpace(name) ? null : name.Trim();

            var row = current?.Email == email
                ? current
                : await context.ClientGalleryVisitors.FirstOrDefaultAsync(v => v.GalleryId == galleryId && v.Email == email, cancellationToken);
            var moved = row != null && row != current;

            if (row == null)
            {
                // Their own row when it has no address yet; a row of its own otherwise
                row = current is { Email: null }
                    ? current
                    : await AddAsync(visit, address, userAgent, cancellationToken, current == null ? visit.Decision.Visitor?.VisitorId ?? Guid.NewGuid() : Guid.NewGuid())
                        ?? throw new TooManyRequestsException(Full, visit.Now.AddHours(1));
                moved = row != current && current != null;

                row.Email = email;
                row.RegisteredAt = visit.Now;
                AddActivity(galleryId, ClientGalleryActivityKinds.Registered, row.VisitorId, email, null, visit.Now);
            }

            row.Name = typedName ?? row.Name;
            return (row, moved);
        }

        /// <summary>
        /// One line for the photographer's feed. Tracked, not saved. Never pass anything a visitor typed to
        /// get in: not a code, not a PIN.
        /// </summary>
        /// <param name="detail">A small object written as JSON, or null</param>
        public void AddActivity(Guid galleryId, string kind, Guid? visitorId, string? email, object? detail, DateTimeOffset at) =>
            context.ClientGalleryActivities.Add(new ClientGalleryActivity
            {
                GalleryId = galleryId,
                Kind = kind,
                VisitorId = visitorId,
                Email = email,
                Detail = detail == null ? null : JsonSerializer.Serialize(detail, DetailJson),
                At = at,
            });

        /// <summary>
        /// Adds to a gallery's views and new visitors for a UTC day. The database does the adding ("add one"),
        /// so two page loads at the same moment both count; the day's row is made when there is none, and if
        /// another request made it first the adding is simply tried again. Saves what is tracked first.
        /// </summary>
        public async Task CountAsync(Guid galleryId, DateOnly day, int views, int visitors, CancellationToken cancellationToken)
        {
            await context.SaveChangesAsync(cancellationToken);

            if (!context.Database.IsRelational())
            {
                // The in-memory database tests run on can't run a set-based update; nothing is concurrent there
                var row = await context.ClientGalleryDailyStats.FirstOrDefaultAsync(s => s.GalleryId == galleryId && s.Day == day, cancellationToken);
                if (row == null)
                {
                    context.ClientGalleryDailyStats.Add(row = new ClientGalleryDailyStat { GalleryId = galleryId, Day = day });
                }
                row.Views += views;
                row.Visitors += visitors;
                await context.SaveChangesAsync(cancellationToken);
                return;
            }

            if (await AddToDayAsync(galleryId, day, views, visitors, cancellationToken) > 0)
            {
                return;
            }

            var made = new ClientGalleryDailyStat { GalleryId = galleryId, Day = day, Views = views, Visitors = visitors };
            context.ClientGalleryDailyStats.Add(made);
            try
            {
                await context.SaveChangesAsync(cancellationToken);
            }
            catch (DbUpdateException)
            {
                // Another page load made today's row at the same moment: add to theirs
                context.Entry(made).State = EntityState.Detached;
                await AddToDayAsync(galleryId, day, views, visitors, cancellationToken);
            }
        }

        private Task<int> AddToDayAsync(Guid galleryId, DateOnly day, int views, int visitors, CancellationToken cancellationToken) =>
            context.ClientGalleryDailyStats.Where(s => s.GalleryId == galleryId && s.Day == day).ExecuteUpdateAsync(set => set
                .SetProperty(s => s.Views, s => s.Views + views)
                .SetProperty(s => s.Visitors, s => s.Visitors + visitors), cancellationToken);

        public static DateOnly Day(DateTimeOffset at) => DateOnly.FromDateTime(at.UtcDateTime);

        public async Task<ClientGalleryVisitorModel> ModelAsync(ClientGalleryVisit visit, ClientGalleryVisitor? visitor, ClientGalleryGrants grants, CancellationToken cancellationToken) =>
            new(visitor?.Email, visitor?.Name,
                visitor?.Email != null && grants.HasFlag(ClientGalleryGrants.Contact) && await IsContactAsync(visit.Gallery.GalleryId, visitor.Email, cancellationToken));
    }
}
