using System.Security.Cryptography;
using Elysian.Application.Exceptions;
using Elysian.Application.Features.ClientGalleries.Models;
using Elysian.Application.Features.ClientGalleries.Queries;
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

namespace Elysian.Application.Features.ClientGalleries.Commands
{
    // The public requests a visitor's page makes after the photos are on screen. Like the first three, each
    // finds its gallery by slug inside the tenant the edge resolved and takes no gallery id; each asks
    // ClientGalleryAccess; and its validator checks shape and length only, never the database.
    //
    // None of them prints itself: what a visitor types (an address, a code, a PIN), their token and where
    // they came from stay out of request logging.

    /// <summary>
    /// Who the visitor is, what they may download and whether they can favorite and comment, asked once per
    /// page load after the photos are showing.
    /// A visitor with no token is given one, so every viewer has a visitor id.
    ///
    /// It is also the view count: it adds one to today's views, and one to today's visitors when this visitor
    /// hasn't been seen today. The photo list itself never waits on a write.
    /// </summary>
    /// <param name="Address">The visitor's network address, from the host. Never stored: only a keyed hash of it.</param>
    /// <param name="UserAgent">The browser's User-Agent header. Hashed with the address.</param>
    /// <param name="Preview">
    /// The X-Gallery-Preview header, when sent. With a token that stands for this gallery the answer is
    /// "nothing is on": no downloads, no favorites, no comments, no sign-in, nobody. No visitor is made, no
    /// view is counted and no token is issued, whatever the gallery's status. One that does not stand is ignored.
    /// </param>
    public record VisitClientGalleryCommand(string Slug, string? Token = null, string? Address = null, string? UserAgent = null, string? Preview = null)
        : IRequest<ClientGalleryMeResult>
    {
        public override string ToString() => nameof(VisitClientGalleryCommand);
    }

    public class VisitClientGalleryCommandValidator : AbstractValidator<VisitClientGalleryCommand>
    {
        public VisitClientGalleryCommandValidator()
        {
            ClientGalleryPublic.Slug(RuleFor(v => v.Slug));
            ClientGalleryPublic.Token(RuleFor(v => v.Token));
            ClientGalleryPublic.Caller(RuleFor(v => v.Address));
            ClientGalleryPublic.Preview(RuleFor(v => v.Preview));
        }
    }

    public class VisitClientGalleryCommandHandler(ElysianContext context, ClientGalleryVisitors visitors, IClientGalleryPreviewTokens previews,
        IMultiTenantContextAccessor<ElysianTenantInfo> multiTenantContextAccessor) : IRequestHandler<VisitClientGalleryCommand, ClientGalleryMeResult>
    {
        /// <summary>What a preview is told: a page that can look and do nothing else</summary>
        public static readonly ClientGalleryMeModel NothingOn = new(
            new ClientGalleryVisitorModel(null, null, false),
            new ClientGalleryMyDownloadsModel([], [], [], [], null, null, null),
            new ClientGalleryMyProofingModel(false, false, []),
            SignIn: false);

        public async Task<ClientGalleryMeResult> Handle(VisitClientGalleryCommand request, CancellationToken cancellationToken)
        {
            if (!string.IsNullOrEmpty(request.Preview))
            {
                var tenant = multiTenantContextAccessor.MultiTenantContext.TenantInfo!.Identifier!;
                var previewed = await context.ClientGalleries.AsNoTracking().BySlugAsync(request.Slug, cancellationToken);
                if (previews.For(tenant, previewed, request.Preview) != null)
                {
                    // A preview is not a visit: nothing is written
                    return new ClientGalleryMeResult(NothingOn, Preview: true);
                }
            }

            var visit = await visitors.OpenAsync(request.Slug, request.Token, tracked: false, cancellationToken);
            if (!visit.Decision.CanView)
            {
                return new ClientGalleryMeResult(null, visit.Requires);
            }
            var gallery = visit.Gallery;

            // A visitor with no token that stands gets one now
            (string Token, DateTimeOffset ExpiresAt)? issued = null;
            if (visit.Decision.Visitor == null)
            {
                var id = Guid.NewGuid();
                issued = visitors.Issue(visit, id, ClientGalleryGrants.None);
                visit = visit with
                {
                    Decision = visit.Decision with
                    {
                        Visitor = new ClientGalleryVisitorClaims(visit.Tenant, gallery.GalleryId, gallery.AccessVersion, id, ClientGalleryGrants.None, issued.Value.ExpiresAt)
                    }
                };
            }

            var visitor = await visitors.FindAsync(visit, cancellationToken);
            var seenToday = visitor != null && ClientGalleryVisitors.Day(visitor.LastSeenAt) >= ClientGalleryVisitors.Day(visit.Now);
            if (visitor == null)
            {
                // Null when the gallery holds as many rows as it may: the view still counts
                visitor = await visitors.AddAsync(visit, request.Address, request.UserAgent, cancellationToken);
            }
            else if (!seenToday)
            {
                visitor.LastSeenAt = visit.Now;
            }
            await visitors.CountAsync(gallery.GalleryId, ClientGalleryVisitors.Day(visit.Now), views: 1, visitors: visitor != null && !seenToday ? 1 : 0, cancellationToken);

            var (decision, isContact, audience) = await visitors.AudienceAsync(visit, visitor, cancellationToken);

            // Of the sets this caller is listed, and no other: a set's id is never told to someone not listed it
            var downloads = gallery.Downloads;
            var setsOff = await context.ListedSets(gallery.GalleryId, audience).AsNoTracking()
                .Where(s => !s.CanDownload)
                .OrderBy(s => s.SortOrder).ThenBy(s => s.CreatedAt)
                .Select(s => s.SetId)
                .ToListAsync(cancellationToken);

            // "Client sign-in" is offered whenever the gallery has a contact and this caller has not proven
            // they are one. The same for a gallery with nothing private, so it gives nothing away.
            var signIn = audience != ClientGalleryAudience.Contact
                && await context.ClientGalleryContacts.AnyAsync(c => c.GalleryId == gallery.GalleryId, cancellationToken);

            // Counted by email address, so there is nothing to count until one is known
            var allowance = downloads.Limit != null && visitor?.Email != null
                ? await visitors.AllowanceAsync(gallery.GalleryId, visitor.Email, cancellationToken)
                : null;

            var me = new ClientGalleryMeModel(
                new ClientGalleryVisitorModel(visitor?.Email, visitor?.Name, isContact),
                new ClientGalleryMyDownloadsModel(
                    Sizes(downloads.Enabled, downloads.Photo),
                    Sizes(downloads.Enabled && downloads.Limit == null, downloads.Gallery),
                    setsOff,
                    ClientGalleryAccess.Needs(gallery, decision, isContact),
                    downloads.Limit,
                    allowance?.Used,
                    allowance == null ? null : ClientGalleryAccess.Left(downloads, allowance.Used, allowance.Gifted)),
                // From the gallery and the token alone: no lists, no ids, no count, and no further query
                new ClientGalleryMyProofingModel(gallery.Favorites.Enabled, gallery.Favorites.Comments,
                    ClientGalleryAccess.ProofingNeeds(gallery, decision, isContact)),
                signIn);

            return new ClientGalleryMeResult(me, null, issued?.Token, issued?.ExpiresAt);
        }

        private static IReadOnlyList<string> Sizes(bool on, ClientGalleryDownloadKind kind) =>
            on && kind.Enabled ? [.. ClientGalleryDownloadSizes.All.Where(kind.Sizes.Contains)] : [];
    }

    /// <summary>
    /// A visitor gives their email address, and a name if they like. The address is not checked: anyone can
    /// type any address. It lets them past a gallery that asks for one, and is what a download limit counts by.
    /// Typing an address the gallery already knows makes them that visitor, with that visitor's count.
    /// </summary>
    public record RegisterClientGalleryVisitorCommand(string Slug, string? Email, string? Name = null, string? Token = null, string? Address = null,
        string? UserAgent = null) : IRequest<ClientGalleryRegisterResult>
    {
        public override string ToString() => nameof(RegisterClientGalleryVisitorCommand);
    }

    public class RegisterClientGalleryVisitorCommandValidator : AbstractValidator<RegisterClientGalleryVisitorCommand>
    {
        public RegisterClientGalleryVisitorCommandValidator()
        {
            ClientGalleryPublic.Slug(RuleFor(v => v.Slug));
            ClientGalleryPublic.Token(RuleFor(v => v.Token));
            ClientGalleryPublic.Caller(RuleFor(v => v.Address));
            ClientGalleryPublic.Email(RuleFor(v => v.Email));
            RuleFor(v => v.Name).MaximumLength(160).WithMessage("Your name can be up to 160 characters.");
        }
    }

    public class RegisterClientGalleryVisitorCommandHandler(ElysianContext context, ClientGalleryVisitors visitors)
        : IRequestHandler<RegisterClientGalleryVisitorCommand, ClientGalleryRegisterResult>
    {
        public async Task<ClientGalleryRegisterResult> Handle(RegisterClientGalleryVisitorCommand request, CancellationToken cancellationToken)
        {
            var visit = await visitors.OpenAsync(request.Slug, request.Token, tracked: false, cancellationToken);

            // The address form is behind the code screen: the code comes first
            if (visit.Decision.Requires.Contains(ClientGalleryAccess.CodeGate))
            {
                return new ClientGalleryRegisterResult(null, visit.Decision.Requires);
            }

            var email = ClientGalleryEmailAddresses.Normalize(request.Email);
            var current = await visitors.FindAsync(visit, cancellationToken);
            var sameAddress = current?.Email == email;

            var (row, moved) = await visitors.ClaimEmailAsync(visit, current, email, request.Name, request.Address, request.UserAgent, cancellationToken);
            await context.SaveChangesAsync(cancellationToken);

            // What was proven of the gallery (its code, its PIN) goes with the visitor. What was proven of an
            // address does not go to another address.
            var grants = (visit.Grants & (ClientGalleryGrants.Code | ClientGalleryGrants.Pin)) | ClientGalleryGrants.Email;
            if (sameAddress && !moved)
            {
                grants |= visit.Grants & ClientGalleryGrants.Contact;
            }

            var (token, expiresAt) = visitors.Issue(visit, row.VisitorId, grants);
            return new ClientGalleryRegisterResult(await visitors.ModelAsync(visit, row, grants, cancellationToken), [], token, expiresAt);
        }
    }

    /// <summary>
    /// A visitor asks for a six-digit code to be emailed to an address, to prove they are one of the gallery's
    /// contacts. The answer is the same whether or not the address is on the list, and an email goes out only
    /// when it is, so asking tells nobody who the contacts are.
    /// </summary>
    public record RequestClientGalleryContactCodeCommand(string Slug, string? Email, string? Token = null, string? Address = null, string? UserAgent = null)
        : IRequest<ClientGalleryContactCodeResult>
    {
        public override string ToString() => nameof(RequestClientGalleryContactCodeCommand);
    }

    public class RequestClientGalleryContactCodeCommandValidator : AbstractValidator<RequestClientGalleryContactCodeCommand>
    {
        public RequestClientGalleryContactCodeCommandValidator()
        {
            ClientGalleryPublic.Slug(RuleFor(v => v.Slug));
            ClientGalleryPublic.Token(RuleFor(v => v.Token));
            ClientGalleryPublic.Caller(RuleFor(v => v.Address));
            ClientGalleryPublic.Email(RuleFor(v => v.Email));
        }
    }

    public class RequestClientGalleryContactCodeCommandHandler(ElysianContext context, ClientGalleryVisitors visitors, IClientGalleryMailer mailer,
        IClientGalleryHashes hashes, IOptions<ClientGallerySettings> settings)
        : IRequestHandler<RequestClientGalleryContactCodeCommand, ClientGalleryContactCodeResult>
    {
        public const string Wait = "wait";
        public const string Mail = "mail";

        /// <summary>
        /// One code a minute: enough for a mistyped address, not enough to pester someone's inbox
        /// </summary>
        public static readonly TimeSpan MinimumGap = TimeSpan.FromSeconds(60);

        public async Task<ClientGalleryContactCodeResult> Handle(RequestClientGalleryContactCodeCommand request, CancellationToken cancellationToken)
        {
            var visit = await visitors.OpenAsync(request.Slug, request.Token, tracked: false, cancellationToken);
            if (!visit.Decision.CanView)
            {
                return new ClientGalleryContactCodeResult(false, Requires: visit.Requires);
            }
            var (gallery, now) = (visit.Gallery, visit.Now);
            var email = ClientGalleryEmailAddresses.Normalize(request.Email);

            var visitor = await visitors.FindForTriesAsync(visit, request.Address, request.UserAgent, cancellationToken);
            if (visitor?.CodeSentAt is { } sentAt && now - sentAt < MinimumGap)
            {
                return new ClientGalleryContactCodeResult(false, Wait, sentAt + MinimumGap);
            }

            // Before the contact list is looked at, so this answer says nothing about the address
            var quota = await mailer.QuotaAsync(cancellationToken);
            if (quota.LeftToday <= 0)
            {
                return new ClientGalleryContactCodeResult(false, Mail, quota.ResetsAt);
            }

            visitor ??= await visitors.AddAsync(visit, request.Address, request.UserAgent, cancellationToken);
            if (visitor == null)
            {
                // Nowhere to keep a code for a visitor who could never be found again. Same answer.
                return new ClientGalleryContactCodeResult(true);
            }

            // Whoever the address belongs to, asking again straight away is refused the same way,
            // and a code asked for earlier no longer works
            visitor.CodeSentAt = now;
            visitor.CodeHash = null;
            visitor.CodeExpiresAt = null;
            visitor.CodeFailedAttempts = 0;

            var contact = await context.ClientGalleryContacts.AsNoTracking()
                .FirstOrDefaultAsync(c => c.GalleryId == gallery.GalleryId && c.Email == email, cancellationToken);
            var today = new DateTimeOffset(now.UtcDateTime.Date, TimeSpan.Zero);
            var sentToday = contact == null ? 0 : await context.ClientGalleryEmails.CountAsync(e => e.GalleryId == gallery.GalleryId
                && e.Kind == ClientGalleryEmailKinds.Verification && e.ToEmail == email && e.SentAt != null && e.SentAt >= today, cancellationToken);

            if (contact == null || sentToday >= Math.Max(1, settings.Value.ContactCodesPerEmailPerDay))
            {
                await context.SaveChangesAsync(cancellationToken);
                return new ClientGalleryContactCodeResult(true);
            }

            var code = RandomNumberGenerator.GetInt32(0, 1_000_000).ToString("D6");
            visitor.CodeHash = hashes.ContactCode(visit.Tenant, gallery.GalleryId, email, code);
            visitor.CodeExpiresAt = now.AddMinutes(Math.Max(1, settings.Value.ContactCodeMinutes));

            // Saved before sending, so asking again straight away is refused even if the send is slow
            await context.SaveChangesAsync(cancellationToken);

            var sent = await mailer.SendVerificationAsync(gallery, visitor.VisitorId, email, contact.Name, code, cancellationToken);
            if (sent.Status == ClientGalleryEmailStatuses.Refused)
            {
                visitor.CodeHash = null;
                visitor.CodeExpiresAt = null;
                await context.SaveChangesAsync(cancellationToken);
                return new ClientGalleryContactCodeResult(false, Mail, quota.ResetsAt);
            }
            return new ClientGalleryContactCodeResult(true);
        }
    }

    /// <summary>
    /// A visitor types the code they were emailed. Right, and still on the contact list: they are that
    /// contact from now on, on the row of that address. Wrong, expired or never sent is one answer.
    /// A code works for a few minutes, for five wrong tries, once.
    /// </summary>
    public record VerifyClientGalleryContactCommand(string Slug, string? Email, string? Code, string? Token = null, string? Address = null,
        string? UserAgent = null) : IRequest<ClientGalleryContactVerifyResult>
    {
        public override string ToString() => nameof(VerifyClientGalleryContactCommand);
    }

    public class VerifyClientGalleryContactCommandValidator : AbstractValidator<VerifyClientGalleryContactCommand>
    {
        public VerifyClientGalleryContactCommandValidator()
        {
            ClientGalleryPublic.Slug(RuleFor(v => v.Slug));
            ClientGalleryPublic.Token(RuleFor(v => v.Token));
            ClientGalleryPublic.Caller(RuleFor(v => v.Address));
            ClientGalleryPublic.Email(RuleFor(v => v.Email));
            RuleFor(v => v.Code).MaximumLength(16).WithMessage("That code is too long.");
        }
    }

    public class VerifyClientGalleryContactCommandHandler(ElysianContext context, ClientGalleryVisitors visitors, IClientGalleryHashes hashes)
        : IRequestHandler<VerifyClientGalleryContactCommand, ClientGalleryContactVerifyResult>
    {
        public const int MaxAttempts = 5;

        public async Task<ClientGalleryContactVerifyResult> Handle(VerifyClientGalleryContactCommand request, CancellationToken cancellationToken)
        {
            var visit = await visitors.OpenAsync(request.Slug, request.Token, tracked: false, cancellationToken);
            if (!visit.Decision.CanView)
            {
                return new ClientGalleryContactVerifyResult(false, Requires: visit.Requires);
            }
            var (gallery, now) = (visit.Gallery, visit.Now);
            var email = ClientGalleryEmailAddresses.Normalize(request.Email);
            var code = new string((request.Code ?? string.Empty).Where(char.IsAsciiDigit).ToArray());

            var visitor = await visitors.FindForTriesAsync(visit, request.Address, request.UserAgent, cancellationToken);
            ClientGalleryVisitors.EnsureNotLocked(visitor, now);

            if (visitor?.CodeHash == null || visitor.CodeExpiresAt == null || visitor.CodeExpiresAt <= now || visitor.CodeFailedAttempts >= MaxAttempts)
            {
                return new ClientGalleryContactVerifyResult(false);
            }

            // The hash covers the address too: a code sent to one address proves nothing about another
            var expected = Convert.FromHexString(visitor.CodeHash);
            var given = Convert.FromHexString(hashes.ContactCode(visit.Tenant, gallery.GalleryId, email, code));
            if (!CryptographicOperations.FixedTimeEquals(expected, given))
            {
                visitor.CodeFailedAttempts++;
                await context.SaveChangesAsync(cancellationToken);
                return new ClientGalleryContactVerifyResult(false);
            }

            // Once
            visitor.CodeHash = null;
            visitor.CodeExpiresAt = null;
            visitor.CodeFailedAttempts = 0;

            // Taken off the list since the code was sent: the code proves the address, not the right
            if (!await visitors.IsContactAsync(gallery.GalleryId, email, cancellationToken))
            {
                await context.SaveChangesAsync(cancellationToken);
                return new ClientGalleryContactVerifyResult(false);
            }

            var (row, _) = await visitors.ClaimEmailAsync(visit, visitor, email, null, request.Address, request.UserAgent, cancellationToken);
            row.IsContact = true;
            visitors.AddActivity(gallery.GalleryId, ClientGalleryActivityKinds.Verified, row.VisitorId, email, null, now);
            await context.SaveChangesAsync(cancellationToken);

            var grants = (visit.Grants & (ClientGalleryGrants.Code | ClientGalleryGrants.Pin)) | ClientGalleryGrants.Email | ClientGalleryGrants.Contact;
            var (token, expiresAt) = visitors.Issue(visit, row.VisitorId, grants);
            return new ClientGalleryContactVerifyResult(true, new ClientGalleryVisitorModel(row.Email, row.Name, true), token, expiresAt);
        }
    }

    /// <summary>
    /// A visitor types the gallery's download PIN. Asked once per browser, not once per photo: the answer
    /// carries a token that remembers it. Wrong PINs are limited the way wrong access codes are, per visitor
    /// and per gallery; four digits are only safe with both.
    /// </summary>
    public record EnterClientGalleryPinCommand(string Slug, string? Pin, string? Token = null, string? Address = null, string? UserAgent = null)
        : IRequest<ClientGalleryPinResult>
    {
        public override string ToString() => nameof(EnterClientGalleryPinCommand);
    }

    public class EnterClientGalleryPinCommandValidator : AbstractValidator<EnterClientGalleryPinCommand>
    {
        public EnterClientGalleryPinCommandValidator()
        {
            ClientGalleryPublic.Slug(RuleFor(v => v.Slug));
            ClientGalleryPublic.Token(RuleFor(v => v.Token));
            ClientGalleryPublic.Caller(RuleFor(v => v.Address));
            RuleFor(v => v.Pin).MaximumLength(16).WithMessage("That PIN is too long.");
        }
    }

    public class EnterClientGalleryPinCommandHandler(ElysianContext context, ClientGalleryVisitors visitors, IOptions<ClientGallerySettings> settings,
        ILogger<EnterClientGalleryPinCommandHandler> logger) : IRequestHandler<EnterClientGalleryPinCommand, ClientGalleryPinResult>
    {
        public const string NoPin = "This gallery does not ask for a PIN.";

        public static readonly TimeSpan Window = TimeSpan.FromHours(1);

        public async Task<ClientGalleryPinResult> Handle(EnterClientGalleryPinCommand request, CancellationToken cancellationToken)
        {
            var visit = await visitors.OpenAsync(request.Slug, request.Token, tracked: true, cancellationToken);
            if (!visit.Decision.CanView)
            {
                return new ClientGalleryPinResult(false, Requires: visit.Requires);
            }
            var (gallery, now) = (visit.Gallery, visit.Now);

            if (!gallery.Downloads.Enabled || !gallery.Downloads.RequirePin || string.IsNullOrEmpty(gallery.DownloadPin))
            {
                throw new ConflictException(NoPin);
            }

            var visitor = await visitors.FindForTriesAsync(visit, request.Address, request.UserAgent, cancellationToken);
            ClientGalleryVisitors.EnsureNotLocked(visitor, now);

            if (gallery.WrongPinWindowStart == null || gallery.WrongPinWindowStart + Window <= now)
            {
                gallery.WrongPinWindowStart = null;
                gallery.WrongPinCount = 0;
            }
            if (gallery.WrongPinCount >= Math.Max(1, settings.Value.WrongPinsPerHour))
            {
                throw new TooManyRequestsException("Too many wrong PINs have been tried for this gallery. Try again later.",
                    gallery.WrongPinWindowStart!.Value + Window);
            }

            if (!ClientGalleryPins.Matches(gallery.DownloadPin, request.Pin))
            {
                gallery.WrongPinWindowStart ??= now;
                gallery.WrongPinCount++;
                visitor ??= await visitors.AddAsync(visit, request.Address, request.UserAgent, cancellationToken);
                if (visitor != null)
                {
                    visitors.CountWrongTry(visitor, now);
                }
                visitors.AddActivity(gallery.GalleryId, ClientGalleryActivityKinds.WrongPin, visitor?.VisitorId, visitor?.Email, null, now);
                await context.SaveChangesAsync(cancellationToken);

                // Which gallery and how many, never what was typed
                logger.LogWarning("Wrong download PIN for gallery {GalleryId} of {Tenant}: {Count} this hour", gallery.GalleryId, visit.Tenant, gallery.WrongPinCount);
                return new ClientGalleryPinResult(false);
            }

            if (visitor is { WrongTries: > 0 })
            {
                visitor.WrongTries = 0;
                await context.SaveChangesAsync(cancellationToken);
            }

            var (token, expiresAt) = visitors.Issue(visit, visit.Decision.Visitor?.VisitorId ?? Guid.NewGuid(), visit.Grants | ClientGalleryGrants.Pin);
            return new ClientGalleryPinResult(true, token, expiresAt);
        }
    }

    /// <summary>
    /// A visitor asks to download one photo, as uploaded or at web size. Allowed, the answer is a link that
    /// reads that one file for a few minutes and answers as an attachment; the page navigates to it, and never
    /// reads storage itself. Only a photo the visitor is listed can be asked for: anything else is not found,
    /// whatever its id.
    /// </summary>
    /// <param name="Size">"original" or "web"</param>
    public record RequestClientGalleryDownloadCommand(string Slug, Guid MediaId, string? Size, string? Token = null) : IRequest<ClientGalleryDownloadResult>
    {
        public override string ToString() => nameof(RequestClientGalleryDownloadCommand);
    }

    public class RequestClientGalleryDownloadCommandValidator : AbstractValidator<RequestClientGalleryDownloadCommand>
    {
        public RequestClientGalleryDownloadCommandValidator()
        {
            ClientGalleryPublic.Slug(RuleFor(v => v.Slug));
            ClientGalleryPublic.Token(RuleFor(v => v.Token));
            RuleFor(v => v.MediaId).NotEmpty().WithMessage("Choose a photo to download.");
            RuleFor(v => v.Size)
                .Must(size => size != null && ClientGalleryDownloadSizes.All.Contains(size))
                .WithMessage("Choose the original file or the web size.");
        }
    }

    public class RequestClientGalleryDownloadCommandHandler(ElysianContext context, ClientGalleryVisitors visitors, IClientGalleryStorage storage,
        IOptions<ClientGallerySettings> settings) : IRequestHandler<RequestClientGalleryDownloadCommand, ClientGalleryDownloadResult>
    {
        public const string NoPhoto = "There is no photo to download at this address.";

        public async Task<ClientGalleryDownloadResult> Handle(RequestClientGalleryDownloadCommand request, CancellationToken cancellationToken)
        {
            var visit = await visitors.OpenAsync(request.Slug, request.Token, tracked: false, cancellationToken);
            if (!visit.Decision.CanView)
            {
                return new ClientGalleryDownloadResult(null, Requires: visit.Requires);
            }
            var (gallery, now, size) = (visit.Gallery, visit.Now, request.Size!);

            var visitor = await visitors.FindAsync(visit, cancellationToken);
            var (decision, isContact, audience) = await visitors.AudienceAsync(visit, visitor, cancellationToken);
            var grants = decision.Visitor?.Grants ?? ClientGalleryGrants.None;
            var email = grants.HasFlag(ClientGalleryGrants.Email) ? visitor?.Email : null;

            // Exactly what the photo list shows this caller. Any other photo is the same "not found" as an id that never existed.
            var photo = await context.ListedMedia(gallery.GalleryId, audience).AsNoTracking().FirstOrDefaultAsync(m => m.MediaId == request.MediaId, cancellationToken);
            var set = photo == null ? null : await context.ListedSets(gallery.GalleryId, audience).AsNoTracking()
                .FirstOrDefaultAsync(s => s.SetId == photo.SetId, cancellationToken);
            if (photo == null || set == null)
            {
                throw new NotFoundException(NoPhoto);
            }

            var limited = gallery.Downloads.Limit != null;
            var allowance = limited ? await visitors.AllowanceAsync(gallery.GalleryId, email, cancellationToken) : new ClientGalleryAllowance(0, 0);
            var before = limited && email != null && await context.ClientGalleryDownloads.AnyAsync(d => d.GalleryId == gallery.GalleryId && d.Email == email
                && d.Kind == ClientGalleryDownloadKinds.Photo && d.MediaId == photo.MediaId, cancellationToken);

            var allowed = ClientGalleryAccess.Download(gallery, [set], decision, isContact, ClientGalleryDownloadKinds.Photo, size,
                allowance.Used, allowance.Gifted, alreadyDownloaded: before);
            if (!allowed.Allowed)
            {
                return new ClientGalleryDownloadResult(null, allowed.Reason);
            }

            var lifetime = TimeSpan.FromMinutes(Math.Max(1, settings.Value.DownloadUrlLifetimeMinutes));
            var isWeb = size == ClientGalleryDownloadSizes.Web;
            var fileName = ClientGalleryFileNames.Safe(photo.OriginalFileName, extension: isWeb ? ".jpg" : null);
            var url = isWeb
                ? await storage.CreateMediaDownloadUriAsync(ClientGalleryPaths.WebJpeg(visit.Tenant, gallery.GalleryId, photo.MediaId, photo.Version), lifetime,
                    fileName, "image/jpeg", cancellationToken)
                : await storage.CreateOriginalDownloadUriAsync(photo.OriginalBlobName, lifetime, fileName, photo.MimeType ?? "application/octet-stream", cancellationToken);

            // Written when the link is issued, which is the last thing this backend sees of a download
            var visitorId = decision.Visitor?.VisitorId;
            context.ClientGalleryDownloads.Add(new ClientGalleryDownload
            {
                GalleryId = gallery.GalleryId,
                VisitorId = visitorId,
                Email = email,
                Kind = ClientGalleryDownloadKinds.Photo,
                Size = size,
                MediaId = photo.MediaId,
                SetId = set.SetId,
                FileName = fileName,
                Photos = 1,
                Bytes = isWeb ? 0 : photo.OriginalSize,
                At = now,
            });

            // The feed gets one line per visitor per day for single photos; every download is in the log
            var today = new DateTimeOffset(now.UtcDateTime.Date, TimeSpan.Zero);
            if (!await context.ClientGalleryActivities.AnyAsync(a => a.GalleryId == gallery.GalleryId && a.Kind == ClientGalleryActivityKinds.Downloaded
                && a.VisitorId == visitorId && a.At >= today, cancellationToken))
            {
                visitors.AddActivity(gallery.GalleryId, ClientGalleryActivityKinds.Downloaded, visitorId, email, new { kind = ClientGalleryDownloadKinds.Photo }, now);
            }
            await context.SaveChangesAsync(cancellationToken);

            var left = limited ? ClientGalleryAccess.Left(gallery.Downloads, allowance.Used + (before ? 0 : 1), allowance.Gifted) : null;
            return new ClientGalleryDownloadResult(new ClientGalleryDownloadLinkModel(url.ToString(), fileName, now.Add(lifetime), left));
        }
    }
}
