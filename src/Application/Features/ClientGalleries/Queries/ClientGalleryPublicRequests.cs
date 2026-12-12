using Elysian.Application.Exceptions;
using Elysian.Application.Features.ClientGalleries.Models;
using Elysian.Application.Interfaces;
using Elysian.Domain.Constants;
using Elysian.Domain.Data;
using Elysian.Infrastructure.Context;
using Elysian.Infrastructure.Settings;
using Finbuckle.MultiTenant.Abstractions;
using FluentValidation;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Elysian.Application.Features.ClientGalleries.Queries
{
    /// <summary>
    /// What the three public requests share. A gallery is only ever found by its slug inside the tenant the
    /// edge resolved; no public request takes a gallery id. Validators here never touch the database, because
    /// validation runs before anything else in the pipeline.
    /// </summary>
    internal static class ClientGalleryPublic
    {
        public const string NotFound = "There is no gallery at this address.";
        public const string Closed = "This gallery is no longer available.";

        public static void Slug<T>(IRuleBuilder<T, string> rule) => rule
            .Must(slug => ClientGallerySlugs.IsValid(ClientGallerySlugs.Normalize(slug)))
            .WithMessage("That is not a gallery's address.");

        public static void Token<T>(IRuleBuilder<T, string?> rule) => rule
            .MaximumLength(512).WithMessage("That is not a visitor's token.");

        /// <summary>Length only: whether it is a preview token at all is the handler's to find out, with the key</summary>
        public static void Preview<T>(IRuleBuilder<T, string?> rule) => rule
            .MaximumLength(512).WithMessage("That is not a preview link.");

        /// <summary>
        /// The gallery a preview token is for, when the token stands for it: signed for this tenant, not run
        /// out, and naming the very gallery this slug leads to. Anything else is no preview at all, and the
        /// request is answered as if the header had not been sent.
        /// </summary>
        public static ClientGalleryPreviewClaims? For(this IClientGalleryPreviewTokens previews, string tenant, ClientGallery? gallery, string? token)
        {
            if (gallery == null || gallery.IsDeleted || string.IsNullOrEmpty(token))
            {
                return null;
            }
            ClientGalleryPreviewClaims? claims;
            try
            {
                claims = previews.Read(tenant, token);
            }
            catch (InvalidOperationException)
            {
                // Without the key no preview token can have been made: a stray header is no preview, not an error
                return null;
            }
            return claims != null && claims.GalleryId == gallery.GalleryId ? claims : null;
        }

        /// <summary>
        /// The address and browser the host passes in. Generous on purpose: a browser with a long name must
        /// never be turned away for it. Only a hash of the two is ever kept, and the browser's name is cut
        /// before it is hashed.
        /// </summary>
        public static void Caller<T>(IRuleBuilder<T, string?> address) =>
            address.MaximumLength(256).WithMessage("That is not a network address.");

        public static void Email<T>(IRuleBuilder<T, string?> rule) => rule
            .Must(email => ClientGalleryEmailAddresses.IsValid(ClientGalleryEmailAddresses.Normalize(email)))
            .WithMessage(ClientGalleryEmailAddresses.Invalid);

        public static Task<ClientGallery?> BySlugAsync(this IQueryable<ClientGallery> galleries, string slug, CancellationToken cancellationToken)
        {
            var normalized = ClientGallerySlugs.Normalize(slug);
            return galleries.FirstOrDefaultAsync(g => g.Slug == normalized, cancellationToken);
        }

        /// <exception cref="NotFoundException">Unknown, or still a draft</exception>
        /// <exception cref="GoneException">Expired or archived</exception>
        public static ClientGalleryDecision Open(this ClientGalleryDecision decision) => decision.Availability switch
        {
            ClientGalleryAvailability.NotFound => throw new NotFoundException(NotFound),
            ClientGalleryAvailability.Gone => throw new GoneException(Closed),
            _ => decision,
        };
    }

    /// <summary>
    /// A gallery's head, for the Worker when the edge store has no copy. An archived or expired gallery
    /// still has a head: the edge reads its status and expiry and draws the "no longer available" page itself.
    /// </summary>
    public record GetClientGalleryHeadQuery(string Slug) : IRequest<ClientGalleryHeadModel>;

    public class GetClientGalleryHeadQueryValidator : AbstractValidator<GetClientGalleryHeadQuery>
    {
        public GetClientGalleryHeadQueryValidator() => ClientGalleryPublic.Slug(RuleFor(v => v.Slug));
    }

    public class GetClientGalleryHeadQueryHandler(ElysianContext context, ClientGalleryHeads heads)
        : IRequestHandler<GetClientGalleryHeadQuery, ClientGalleryHeadModel>
    {
        public async Task<ClientGalleryHeadModel> Handle(GetClientGalleryHeadQuery request, CancellationToken cancellationToken)
        {
            var gallery = await context.ClientGalleries.AsNoTracking().BySlugAsync(request.Slug, cancellationToken);
            if (gallery == null || gallery.Status == ClientGalleryStatus.Draft)
            {
                throw new NotFoundException(ClientGalleryPublic.NotFound);
            }
            return await heads.BuildAsync(gallery, cancellationToken);
        }
    }

    /// <summary>
    /// A visitor asks to be let in. With the right access code (or when the gallery needs none) the answer
    /// carries a token for the host to set as the gallery's cookie, and says what is still to pass (an email
    /// address, when the gallery asks for one).
    ///
    /// Wrong codes are limited twice. Per gallery, counted in the database so the ceiling holds across every
    /// instance: once it is reached, every try is refused until the hour is out, right or wrong, or guessing
    /// could simply carry on. And per visitor: a few wrong in a row and that visitor waits, right or wrong.
    /// </summary>
    /// <param name="Token">The visitor's token from an earlier visit, if they have one, so they stay the same visitor</param>
    /// <param name="Address">The visitor's network address, from the host. Never stored: only a keyed hash of it, to find their wrong tries by.</param>
    /// <param name="UserAgent">The browser's User-Agent header, cut to 256 characters by the host. Hashed with the address.</param>
    public record EnterClientGalleryCommand(string Slug, string? Code, string? Token = null, string? Address = null, string? UserAgent = null)
        : IRequest<ClientGalleryEntryResult>
    {
        // Keeps what was typed, the token and the address out of request logging
        public override string ToString() => nameof(EnterClientGalleryCommand);
    }

    public class EnterClientGalleryCommandValidator : AbstractValidator<EnterClientGalleryCommand>
    {
        public EnterClientGalleryCommandValidator()
        {
            ClientGalleryPublic.Slug(RuleFor(v => v.Slug));
            ClientGalleryPublic.Token(RuleFor(v => v.Token));
            ClientGalleryPublic.Caller(RuleFor(v => v.Address));
            RuleFor(v => v.Code).MaximumLength(64).WithMessage("That access code is too long.");
        }
    }

    public class EnterClientGalleryCommandHandler(ElysianContext context, ClientGalleryVisitors visitors, IOptions<ClientGallerySettings> settings,
        ILogger<EnterClientGalleryCommandHandler> logger) : IRequestHandler<EnterClientGalleryCommand, ClientGalleryEntryResult>
    {
        public static readonly TimeSpan Window = TimeSpan.FromHours(1);

        public async Task<ClientGalleryEntryResult> Handle(EnterClientGalleryCommand request, CancellationToken cancellationToken)
        {
            var visit = await visitors.OpenAsync(request.Slug, request.Token, tracked: true, cancellationToken);
            var (gallery, now) = (visit.Gallery, visit.Now);

            var grants = visit.Grants;
            if (visit.Decision.Requires.Contains(ClientGalleryAccess.CodeGate))
            {
                var visitor = await visitors.FindForTriesAsync(visit, request.Address, request.UserAgent, cancellationToken);
                ClientGalleryVisitors.EnsureNotLocked(visitor, now);

                if (gallery.WrongCodeWindowStart == null || gallery.WrongCodeWindowStart + Window <= now)
                {
                    gallery.WrongCodeWindowStart = null;
                    gallery.WrongCodeCount = 0;
                }
                if (gallery.WrongCodeCount >= Math.Max(1, settings.Value.WrongCodesPerHour))
                {
                    throw new TooManyRequestsException("Too many wrong codes have been tried for this gallery. Try again later.",
                        gallery.WrongCodeWindowStart!.Value + Window);
                }

                if (!ClientGalleryCodes.Matches(gallery.AccessCode, request.Code))
                {
                    gallery.WrongCodeWindowStart ??= now;
                    gallery.WrongCodeCount++;
                    visitor ??= await visitors.AddAsync(visit, request.Address, request.UserAgent, cancellationToken);
                    if (visitor != null)
                    {
                        visitors.CountWrongTry(visitor, now);
                    }
                    visitors.AddActivity(gallery.GalleryId, ClientGalleryActivityKinds.WrongCode, visitor?.VisitorId, visitor?.Email, null, now);
                    await context.SaveChangesAsync(cancellationToken);

                    // Which gallery and how many, never what was typed
                    logger.LogWarning("Wrong access code for gallery {GalleryId} of {Tenant}: {Count} this hour", gallery.GalleryId, visit.Tenant, gallery.WrongCodeCount);
                    return new ClientGalleryEntryResult(false);
                }

                if (visitor is { WrongTries: > 0 })
                {
                    visitor.WrongTries = 0;
                    await context.SaveChangesAsync(cancellationToken);
                }
                grants |= ClientGalleryGrants.Code;
            }

            // The same visitor as before when their token still stands, a new one otherwise
            var (token, expiresAt) = visitors.Issue(visit, visit.Decision.Visitor?.VisitorId ?? Guid.NewGuid(), grants);
            IReadOnlyList<string> remaining = ClientGalleryAccess.RequiresEmail(gallery) && !grants.HasFlag(ClientGalleryGrants.Email)
                ? [ClientGalleryAccess.EmailGate]
                : [];
            return new ClientGalleryEntryResult(true, token, expiresAt, remaining);
        }
    }

    /// <summary>
    /// A gallery's photos for a visitor: the ready photos the caller is listed, in display order, with the
    /// address and signature to load them by given once. A gallery with no gate answers without a token, so
    /// an open gallery is one call.
    ///
    /// Who the caller is decides the list. A guest is listed public photos in public sets, and the answer is
    /// what it has always been. Someone who has proven an address on the gallery's contact list is also
    /// listed what is for contacts only, marked as such. Hidden photos and sets are listed to nobody, and an
    /// id that was never listed to someone can't be guessed by them.
    ///
    /// The two lists have different ETags, and If-None-Match is compared only with the caller's own, so a
    /// "not modified" can never confirm the other audience's list.
    /// </summary>
    /// <param name="Token">The visitor's token from the gallery's cookie. Read whenever it is sent, also for a gallery with no gate.</param>
    /// <param name="IfNoneMatch">The ETag of the list the visitor already has, if any</param>
    /// <param name="Preview">
    /// The X-Gallery-Preview header, when sent. A token that stands for this gallery answers the list for
    /// the audience it names, whatever the gallery's status and gates, and the visitor's token is not looked
    /// at. One that does not is ignored.
    /// </param>
    public record GetClientGalleryMediaQuery(string Slug, string? Token = null, string? IfNoneMatch = null, string? Preview = null)
        : IRequest<ClientGalleryMediaResult>
    {
        // Keeps the visitor's token and the preview token out of request logging
        public override string ToString() => nameof(GetClientGalleryMediaQuery);
    }

    public class GetClientGalleryMediaQueryValidator : AbstractValidator<GetClientGalleryMediaQuery>
    {
        public GetClientGalleryMediaQueryValidator()
        {
            ClientGalleryPublic.Slug(RuleFor(v => v.Slug));
            ClientGalleryPublic.Token(RuleFor(v => v.Token));
            ClientGalleryPublic.Preview(RuleFor(v => v.Preview));
        }
    }

    public class GetClientGalleryMediaQueryHandler(ElysianContext context, ClientGalleryVisitors visitors, IClientGalleryPreviewTokens previews,
        IClientGalleryMediaUrls urls, IOptions<ClientGallerySettings> settings, IMultiTenantContextAccessor<ElysianTenantInfo> multiTenantContextAccessor,
        TimeProvider timeProvider) : IRequestHandler<GetClientGalleryMediaQuery, ClientGalleryMediaResult>
    {
        /// <summary>What ends the ETag of a contact's list. A guest's has no ending: it is the tag it always was.</summary>
        public const string ContactTag = "-c";

        public async Task<ClientGalleryMediaResult> Handle(GetClientGalleryMediaQuery request, CancellationToken cancellationToken)
        {
            if (!string.IsNullOrEmpty(request.Preview))
            {
                var tenant = multiTenantContextAccessor.MultiTenantContext.TenantInfo!.Identifier!;
                var previewed = await context.ClientGalleries.AsNoTracking().BySlugAsync(request.Slug, cancellationToken);
                if (previews.For(tenant, previewed, request.Preview) is { } preview)
                {
                    // Whatever the status and the gates: never kept by anything, so no ETag and nothing to match
                    var shown = await ListAsync(tenant, previewed!, preview.Audience, timeProvider.GetUtcNow(), cancellationToken);
                    return new ClientGalleryMediaResult(shown, null, null, Preview: true);
                }
            }

            var visit = await visitors.OpenAsync(request.Slug, request.Token, tracked: false, cancellationToken, forList: true);
            if (!visit.Decision.CanView)
            {
                return new ClientGalleryMediaResult(null, null, visit.Decision.Requires);
            }
            var (gallery, now) = (visit.Gallery, visit.Now);

            // Worked out on every request, from this request's own token: no query at all for a guest
            var audience = await visitors.AudienceAsync(visit, cancellationToken);

            // The list changes when the gallery's content does, and once a day when the signature in it does.
            // Each audience has its own tag, and only the caller's own can say "you already have it".
            var etag = $"\"{gallery.GalleryId:N}-{gallery.ContentVersion}-{ClientGalleryPaths.SignatureExpiry(now)}"
                + $"{(audience == ClientGalleryAudience.Contact ? ContactTag : string.Empty)}\"";
            if (request.IfNoneMatch != null && request.IfNoneMatch.Split(',').Any(tag => tag.Trim() == etag))
            {
                return new ClientGalleryMediaResult(null, etag, null, NotModified: true, VaryByCookie: true);
            }

            var list = await ListAsync(visit.Tenant, gallery, audience, now, cancellationToken);
            return new ClientGalleryMediaResult(list, etag, null, VaryByCookie: true);
        }

        private async Task<ClientGalleryMediaListModel> ListAsync(string tenant, ClientGallery gallery, ClientGalleryAudience audience, DateTimeOffset now,
            CancellationToken cancellationToken)
        {
            var sets = await context.ListedSets(gallery.GalleryId, audience).AsNoTracking()
                .OrderBy(s => s.SortOrder).ThenBy(s => s.CreatedAt)
                .ToListAsync(cancellationToken);
            var index = sets.Select((set, i) => (set.SetId, i)).ToDictionary(x => x.SetId, x => x.i);

            var media = await context.ListedMedia(gallery.GalleryId, audience).AsNoTracking().ForList().ToListAsync(cancellationToken);

            // "Only you can see this": said to a contact alone. A guest is listed nothing it could be said of.
            var marks = audience == ClientGalleryAudience.Contact;
            var contactsOnly = sets.Where(s => marks && s.IsContactsOnly()).Select(s => s.SetId).ToHashSet();

            return new ClientGalleryMediaListModel(
                gallery.ContentVersion,
                // The watermarked set the gallery shows, every photo of which has been drawn: a different base, nothing else
                gallery.MarkVersion is int shown
                    ? $"{urls.Base(tenant, gallery.GalleryId)}/m{shown}"
                    : urls.Base(tenant, gallery.GalleryId),
                urls.Sign(tenant, gallery.GalleryId, now),
                [.. settings.Value.VariantWidths.Order()],
                [.. sets.Select(s => new ClientGalleryPublicSetModel(s.SetId, s.Name, s.Description, contactsOnly.Contains(s.SetId), s.FavoriteLimit))],
                [.. media.Where(m => index.ContainsKey(m.SetId))
                    .OrderBy(m => index[m.SetId]).ThenBy(m => m.SortOrder).ThenBy(m => m.CreatedAt)
                    .Select(m => new ClientGalleryMediaEntry(m.MediaId, index[m.SetId], m.Width ?? 0, m.Height ?? 0, m.Color, m.Version, m.OriginalFileName,
                        marks && (m.ContactsOnly || contactsOnly.Contains(m.SetId))))]);
        }
    }

    /// <summary>
    /// The head of a gallery for a preview inside the admin app: as it would be published, whatever its
    /// status. The Worker posts the token from the preview's address; a browser can't reach this at all.
    /// A token that is malformed, altered, run out, another site's or another gallery's, and a gallery that
    /// has been deleted, are all the same "not found".
    /// </summary>
    /// <param name="Token">From the body, so it is in no address anything logs</param>
    public record GetClientGalleryPreviewQuery(string? Token) : IRequest<ClientGalleryPreviewModel>
    {
        // Keeps the preview token out of request logging
        public override string ToString() => nameof(GetClientGalleryPreviewQuery);
    }

    public class GetClientGalleryPreviewQueryValidator : AbstractValidator<GetClientGalleryPreviewQuery>
    {
        public GetClientGalleryPreviewQueryValidator() => ClientGalleryPublic.Preview(RuleFor(v => v.Token));
    }

    public class GetClientGalleryPreviewQueryHandler(ElysianContext context, IClientGalleryPreviewTokens previews, ClientGalleryHeads heads,
        IMultiTenantContextAccessor<ElysianTenantInfo> multiTenantContextAccessor) : IRequestHandler<GetClientGalleryPreviewQuery, ClientGalleryPreviewModel>
    {
        public const string NotValid = "This preview link is not valid or has expired.";

        public async Task<ClientGalleryPreviewModel> Handle(GetClientGalleryPreviewQuery request, CancellationToken cancellationToken)
        {
            var tenant = multiTenantContextAccessor.MultiTenantContext.TenantInfo!.Identifier!;

            // The signature is checked for this tenant before the database is asked anything
            var claims = string.IsNullOrEmpty(request.Token) ? null : previews.Read(tenant, request.Token);
            var gallery = claims == null
                ? null
                : await context.ClientGalleries.AsNoTracking().FirstOrDefaultAsync(g => g.GalleryId == claims.GalleryId, cancellationToken);
            if (gallery == null || gallery.IsDeleted)
            {
                throw new NotFoundException(NotValid);
            }
            return new ClientGalleryPreviewModel(await heads.BuildAsync(gallery, cancellationToken));
        }
    }
}
