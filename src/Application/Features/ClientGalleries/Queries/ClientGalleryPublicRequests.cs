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
    /// A gallery's photos for a visitor: ready photos in public sets, in display order, with the address
    /// and signature to load them by given once. A gallery with no gate answers without a token, so an open
    /// gallery is one call. Hidden and client-only photos are never listed, and an id that was never
    /// listed can't be guessed.
    /// </summary>
    /// <param name="IfNoneMatch">The ETag of the list the visitor already has, if any</param>
    public record GetClientGalleryMediaQuery(string Slug, string? Token = null, string? IfNoneMatch = null) : IRequest<ClientGalleryMediaResult>
    {
        // Keeps the visitor's token out of request logging
        public override string ToString() => nameof(GetClientGalleryMediaQuery);
    }

    public class GetClientGalleryMediaQueryValidator : AbstractValidator<GetClientGalleryMediaQuery>
    {
        public GetClientGalleryMediaQueryValidator()
        {
            ClientGalleryPublic.Slug(RuleFor(v => v.Slug));
            ClientGalleryPublic.Token(RuleFor(v => v.Token));
        }
    }

    public class GetClientGalleryMediaQueryHandler(ElysianContext context, IClientGalleryVisitorTokens tokens, IClientGalleryMediaUrls urls,
        IOptions<ClientGallerySettings> settings, IMultiTenantContextAccessor<ElysianTenantInfo> multiTenantContextAccessor, TimeProvider timeProvider)
        : IRequestHandler<GetClientGalleryMediaQuery, ClientGalleryMediaResult>
    {
        public async Task<ClientGalleryMediaResult> Handle(GetClientGalleryMediaQuery request, CancellationToken cancellationToken)
        {
            var tenant = multiTenantContextAccessor.MultiTenantContext.TenantInfo!.Identifier!;
            var now = timeProvider.GetUtcNow();

            var gallery = await context.ClientGalleries.AsNoTracking().BySlugAsync(request.Slug, cancellationToken);

            // A token is only read when there is a gate for it to open
            var claims = gallery != null && ClientGalleryAccess.HasGate(gallery) && !string.IsNullOrEmpty(request.Token)
                ? tokens.Read(tenant, request.Token)
                : null;
            var decision = ClientGalleryAccess.Evaluate(gallery, tenant, claims, now).Open();
            if (!decision.CanView)
            {
                return new ClientGalleryMediaResult(null, null, decision.Requires);
            }

            // The list changes when the gallery's content does, and once a day when the signature in it does
            var etag = $"\"{gallery!.GalleryId:N}-{gallery.ContentVersion}-{ClientGalleryPaths.SignatureExpiry(now)}\"";
            if (request.IfNoneMatch != null && request.IfNoneMatch.Split(',').Any(tag => tag.Trim() == etag))
            {
                return new ClientGalleryMediaResult(null, etag, null, NotModified: true);
            }

            var sets = await context.ClientGallerySets.AsNoTracking()
                .Where(s => s.GalleryId == gallery.GalleryId && s.Visibility == ClientGallerySetVisibility.Public)
                .OrderBy(s => s.SortOrder).ThenBy(s => s.CreatedAt)
                .ToListAsync(cancellationToken);
            var index = sets.Select((set, i) => (set.SetId, i)).ToDictionary(x => x.SetId, x => x.i);
            var setIds = index.Keys.ToList();

            var media = await context.ClientGalleryMedia.AsNoTracking()
                .Where(m => m.GalleryId == gallery.GalleryId && setIds.Contains(m.SetId)
                    && m.Status == ClientGalleryMediaStatus.Ready && !m.IsHidden && !m.IsClientPrivate)
                .Select(m => new { m.MediaId, m.SetId, m.SortOrder, m.Width, m.Height, m.Color, m.Version, m.OriginalFileName, m.CreatedAt })
                .ToListAsync(cancellationToken);

            var list = new ClientGalleryMediaListModel(
                gallery.ContentVersion,
                urls.Base(tenant, gallery.GalleryId),
                urls.Sign(tenant, gallery.GalleryId, now),
                [.. settings.Value.VariantWidths.Order()],
                [.. sets.Select(s => new ClientGalleryPublicSetModel(s.SetId, s.Name, s.Description))],
                [.. media.OrderBy(m => index[m.SetId]).ThenBy(m => m.SortOrder).ThenBy(m => m.CreatedAt)
                    .Select(m => new ClientGalleryMediaEntry(m.MediaId, index[m.SetId], m.Width ?? 0, m.Height ?? 0, m.Color, m.Version, m.OriginalFileName))]);

            return new ClientGalleryMediaResult(list, etag, null);
        }
    }
}
