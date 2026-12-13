using System.Globalization;
using Elysian.Application.Exceptions;
using Elysian.Application.Features.SiteContent;
using Elysian.Application.Interfaces;
using Elysian.Domain.Constants;
using Elysian.Domain.Data;
using Elysian.Domain.Platforms;
using Elysian.Infrastructure.Context;
using Elysian.Infrastructure.Settings;
using Finbuckle.MultiTenant.Abstractions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Elysian.Application.Features.ClientGalleries
{
    /// <summary>
    /// What the layout takes from the site: its name, its address, its logo and accent as visitors see them
    /// now (the published look, never a draft), and where replies go
    /// </summary>
    /// <param name="Url">"https://{host}", or null while the site has no address</param>
    /// <param name="LogoWidth">How wide the logo is shown, in pixels</param>
    /// <param name="ReplyTo">The site's confirmed contact address, when it has one</param>
    public sealed record ClientGalleryMailSite(string Name, string? Url, string? LogoUrl, int LogoWidth, int LogoHeight, string Accent, string? ReplyTo);

    /// <summary>
    /// Client-gallery email for the current site, and the record of every send: the code that proves a
    /// visitor reads a contact's address, invitations, and "your download is ready".
    ///
    /// Every kind is the site's own wording for it (<see cref="ClientGalleryEmailTemplate"/>, or the standard
    /// wording while there is none) drawn in the one layout (<see cref="ClientGalleryEmails"/>). Every send
    /// is three steps: <see cref="WriteAsync"/> (the row first), <see cref="SendAsync"/>, and
    /// <see cref="CloseAsync"/>.
    ///
    /// A send goes through <see cref="IEmailService"/> as the site, so it also counts against the site's own
    /// daily limit. Everything typed by anyone is HTML-encoded in the body.
    /// </summary>
    public class ClientGalleryMailer(ElysianContext context, IOptions<ClientGallerySettings> settings,
        IMultiTenantContextAccessor<ElysianTenantInfo> multiTenantContextAccessor, TimeProvider timeProvider, ILogger<ClientGalleryMailer> logger,
        IEmailService? emailService = null, ClientGalleryHeadBuilder? heads = null, IClientGalleryHashes? hashes = null,
        SiteTemplateCatalog? templates = null, IPlacementStore? placements = null) : IClientGalleryMailer
    {
        /// <summary>What a code is replaced with in the subject that is kept</summary>
        public const string HiddenCode = "......";

        public const string NotFinished = "The send did not finish.";
        public const string ShareUsedUp = "Today's share of client-gallery emails is used up.";
        public const string LimitReached = "Today's email limit was reached.";
        public const string NoAddress = "Your site has no address yet, so there is nothing to link to.";

        /// <summary>The tallest a logo is shown</summary>
        public const int LogoMaxHeight = 48;

        /// <summary>The cover width an email asks for</summary>
        public const int CoverWidth = 800;

        /// <summary>
        /// The gap left between one send and the next when several go out together: the provider takes
        /// two a second
        /// </summary>
        public static readonly TimeSpan Pace = TimeSpan.FromMilliseconds(550);

        /// <summary>How a gap is waited out. Replaced in tests, which have no time to spare.</summary>
        public Func<TimeSpan, CancellationToken, Task> Wait { get; set; } = Task.Delay;

        private ClientGalleryMailSite? site;

        private string Tenant => multiTenantContextAccessor.MultiTenantContext.TenantInfo!.Identifier!;

        public async Task<ClientGalleryMailQuota> QuotaAsync(CancellationToken cancellationToken = default)
        {
            var now = timeProvider.GetUtcNow();
            var today = new DateTimeOffset(now.UtcDateTime.Date, TimeSpan.Zero);

            // Counted from the rows, per site: the context sees only this tenant's
            var sent = await context.ClientGalleryEmails.CountAsync(e => e.SentAt != null && e.SentAt >= today, cancellationToken);
            return Quota(settings.Value, sent, today.AddDays(1));
        }

        /// <summary>
        /// The day's arithmetic: codes and "download ready" may use the whole share, invitations the share
        /// less the reserve
        /// </summary>
        public static ClientGalleryMailQuota Quota(ClientGallerySettings settings, int sentToday, DateTimeOffset resetsAt)
        {
            var share = Math.Max(0, settings.DailyEmailShare);
            var left = Math.Max(0, share - sentToday);
            return new ClientGalleryMailQuota(share, sentToday, left, Math.Max(0, left - Math.Max(0, settings.DailyEmailReserve)), resetsAt);
        }

        // ---- What an email is made from

        /// <summary>
        /// The site as the layout needs it, read once per request. Nothing here can stop an email going:
        /// a site with no published look, no logo or no template gets the plain defaults.
        /// </summary>
        public async Task<ClientGalleryMailSite> SiteAsync(CancellationToken cancellationToken = default)
        {
            if (site != null)
            {
                return site;
            }

            var tenant = multiTenantContextAccessor.MultiTenantContext.TenantInfo!;
            var host = await context.TenantDomains.AsNoTracking()
                .Where(d => d.Status == Domain.Platforms.TenantDomainStatuses.Active)
                .OrderByDescending(d => d.IsPrimary).ThenBy(d => d.Host)
                .Select(d => d.Host)
                .FirstOrDefaultAsync(cancellationToken);
            var replyTo = await context.TenantContactEmails.AsNoTracking().Select(c => c.Email).FirstOrDefaultAsync(cancellationToken);

            string? accent = null;
            string? logoUrl = null;
            var (logoWidth, logoHeight) = (0, 0);
            var published = await context.SiteContentVersions.AsNoTracking().OrderByDescending(v => v.Version).FirstOrDefaultAsync(cancellationToken);
            if (published != null)
            {
                try
                {
                    var content = SiteContentDocument.FromJson(published.Json);
                    accent = ClientGalleryEmails.Color(content.Theme?.Accent)
                        ?? ClientGalleryEmails.Color(templates?.Find(published.TemplateKey, published.TemplateVersion)?.FindPalette(content.Theme?.Palette)?.Accent);

                    if (content.Logo is { } logo && placements != null && SiteLogoPaths.IsWellFormed(logo))
                    {
                        logoUrl = placements.GetPublicUrl(SiteLogoPaths.File(tenant.Identifier!, logo.Version, logo.Height));
                        // The file is twice the size a page shows it at
                        logoHeight = Math.Min(LogoMaxHeight, logo.Height / 2);
                        logoWidth = Math.Max(1, (int)Math.Round((double)logo.Width * logoHeight / logo.Height));
                    }
                }
                catch (InvalidOperationException)
                {
                    // Content this host can't read: the email goes out in the plain look
                }
            }

            return site = new ClientGalleryMailSite(string.IsNullOrWhiteSpace(tenant.Name) ? tenant.Identifier! : tenant.Name.Trim(),
                host == null ? null : TenantHosts.Url(host), logoUrl, logoWidth, logoHeight, accent ?? ClientGalleryEmails.DefaultAccent,
                string.IsNullOrWhiteSpace(replyTo) ? null : replyTo);
        }

        /// <summary>
        /// The site's own wording for a kind, or the standard wording while it has none. The message is always
        /// a document's JSON, whatever form it was kept or written in, so a row written from it holds a document.
        /// </summary>
        public async Task<ClientGalleryEmailWording> WordingAsync(string kind, CancellationToken cancellationToken = default)
        {
            var row = await context.ClientGalleryEmailTemplates.AsNoTracking().FirstOrDefaultAsync(t => t.Kind == kind, cancellationToken);
            var wording = row == null ? ClientGalleryEmails.Default(kind) : new ClientGalleryEmailWording(row.Subject, row.Message);
            return wording with { Message = ClientGalleryEmails.Document(kind, wording.Message)?.Json ?? string.Empty };
        }

        /// <summary>"https://{site}/g/{slug}", or null while the site has no address</summary>
        public static string? GalleryUrl(ClientGalleryMailSite site, ClientGallery gallery) => site.Url == null ? null : $"{site.Url}/g/{gallery.Slug}";

        /// <summary>
        /// What each tag stands for in an email about this gallery to this person. Every tag has a value,
        /// possibly empty; which tags a kind may use is decided when its wording is saved.
        /// </summary>
        /// <param name="code">The six digits of a sign-in code</param>
        /// <param name="downloadExpiry">When the ZIP is deleted</param>
        public IReadOnlyDictionary<string, string> Values(ClientGalleryMailSite site, ClientGallery gallery, string? name, string? code = null,
            DateTimeOffset? downloadExpiry = null) => new Dictionary<string, string>
            {
                [ClientGalleryEmails.ClientName] = name?.Trim() ?? string.Empty,
                [ClientGalleryEmails.GalleryTitle] = gallery.Title,
                [ClientGalleryEmails.SiteName] = site.Name,
                [ClientGalleryEmails.EventDate] = ClientGalleryEmails.Date(gallery.EventDate),
                [ClientGalleryEmails.ExpiryDate] = ClientGalleryEmails.Date(gallery.ExpiresAt),
                [ClientGalleryEmails.GalleryLink] = GalleryUrl(site, gallery) ?? string.Empty,
                [ClientGalleryEmails.AccessCode] = gallery.AccessCode?.Trim() ?? string.Empty,
                [ClientGalleryEmails.DownloadPin] = gallery.Downloads is { Enabled: true, RequirePin: true } ? gallery.DownloadPin?.Trim() ?? string.Empty : string.Empty,
                [ClientGalleryEmails.Code] = code ?? string.Empty,
                [ClientGalleryEmails.Minutes] = Math.Max(1, settings.Value.ContactCodeMinutes).ToString(CultureInfo.InvariantCulture),
                [ClientGalleryEmails.DownloadExpiry] = ClientGalleryEmails.Date(downloadExpiry),
            };

        /// <summary>
        /// The gallery's cover as an email shows it: the 800-wide file, or the widest there is below that
        /// when the photo is narrower
        /// </summary>
        public async Task<ClientGalleryEmailCover?> CoverAsync(ClientGallery gallery, CancellationToken cancellationToken = default)
        {
            if (heads == null || gallery.CoverMediaId == null)
            {
                return null;
            }
            var cover = (await heads.CoversAsync([gallery], cancellationToken)).GetValueOrDefault(gallery.GalleryId);
            if (cover == null || cover.Widths.Count == 0)
            {
                return null;
            }
            var width = cover.Widths.Contains(CoverWidth) ? CoverWidth : cover.Widths.Where(w => w < CoverWidth).DefaultIfEmpty(cover.Widths.Min()).Max();
            return new ClientGalleryEmailCover($"{cover.Base}-{width}.webp", cover.Color, cover.Width, cover.Height);
        }

        /// <summary>
        /// The address the button of an invitation or a reminder opens: the gallery, with its access code after
        /// the "#" when it has one
        /// </summary>
        public static ClientGalleryEmailButton? InvitationButton(ClientGalleryMailSite site, ClientGallery gallery) =>
            GalleryUrl(site, gallery) is not { } url
                ? null
                : new ClientGalleryEmailButton(ClientGalleryEmails.ButtonLabel(ClientGalleryEmailKinds.Invitation)!,
                    string.IsNullOrWhiteSpace(gallery.AccessCode) ? url : $"{url}#code={Uri.EscapeDataString(gallery.AccessCode.Trim())}");

        /// <summary>
        /// One email, drawn: the wording with its tags filled, in the layout. A sign-in code has no cover.
        /// </summary>
        public async Task<ClientGalleryEmailParts> ComposeAsync(string kind, ClientGalleryEmailWording wording, ClientGallery gallery,
            IReadOnlyDictionary<string, string> values, ClientGalleryEmailButton? button, CancellationToken cancellationToken = default)
        {
            var from = await SiteAsync(cancellationToken);
            var cover = kind == ClientGalleryEmailKinds.Verification ? null : await CoverAsync(gallery, cancellationToken);
            var message = ClientGalleryEmails.Document(kind, wording.Message);
            return new ClientGalleryEmailParts(from.Name, from.LogoUrl, from.LogoWidth, from.LogoHeight, from.Accent, cover, gallery.Title,
                ClientGalleryEmails.FillSubject(wording.Subject, values), ClientGalleryEmails.FilledText(message, values), button, Message: message, Values: values);
        }

        private async Task<OutgoingEmail> OutgoingAsync(string to, ClientGalleryEmailParts parts, CancellationToken cancellationToken) =>
            new(to, parts.Subject, ClientGalleryEmails.Html(parts), ClientGalleryEmails.Text(parts), (await SiteAsync(cancellationToken)).ReplyTo);

        // ---- The three kinds

        public async Task<ClientGalleryMailResult> SendVerificationAsync(ClientGallery gallery, Guid visitorId, string toEmail, string? toName, string code,
            CancellationToken cancellationToken = default)
        {
            var from = await SiteAsync(cancellationToken);
            var wording = await WordingAsync(ClientGalleryEmailKinds.Verification, cancellationToken);

            // The code is in the email and nowhere else: the row keeps the subject with dots in its place, and no message
            var kept = ClientGalleryEmails.FillSubject(wording.Subject, Values(from, gallery, toName, HiddenCode));
            var row = await WriteAsync(gallery.GalleryId, ClientGalleryEmailKinds.Verification, toEmail, toName, kept,
                message: null, visitorId: visitorId, cancellationToken: cancellationToken);

            if ((await QuotaAsync(cancellationToken)).LeftToday <= 0)
            {
                return await CloseAsync(row, ClientGalleryEmailStatuses.Refused, null, ShareUsedUp, cancellationToken);
            }

            var parts = await ComposeAsync(ClientGalleryEmailKinds.Verification, wording, gallery, Values(from, gallery, toName, code), null, cancellationToken);
            return await SendAsync(row, await OutgoingAsync(toEmail, parts, cancellationToken), cancellationToken);
        }

        /// <summary>
        /// Sends an invitation whose row is already written and holds its wording as written. The row then
        /// keeps the subject and message as sent. The day's share is the caller's to check first: all the
        /// people of one send go, or none.
        /// </summary>
        /// <param name="name">The contact's name</param>
        public async Task<ClientGalleryMailResult> SendInvitationAsync(ClientGalleryEmail row, ClientGallery gallery, string? name, CancellationToken cancellationToken = default)
        {
            var from = await SiteAsync(cancellationToken);
            var parts = await ComposeAsync(ClientGalleryEmailKinds.Invitation, new ClientGalleryEmailWording(row.Subject, row.Message ?? string.Empty), gallery,
                Values(from, gallery, name), InvitationButton(from, gallery), cancellationToken);
            Keep(row, parts);
            return await SendAsync(row, await OutgoingAsync(row.ToEmail, parts, cancellationToken), cancellationToken);
        }

        /// <summary>
        /// Sends a reminder that the gallery closes, for a row the reminder job wrote with its wording as
        /// written. Its button opens the gallery as an invitation's does. The row then keeps the subject and
        /// message as sent. The day's share is the caller's to check first.
        /// </summary>
        /// <param name="name">The contact's name</param>
        public async Task<ClientGalleryMailResult> SendReminderAsync(ClientGalleryEmail row, ClientGallery gallery, string? name, CancellationToken cancellationToken = default)
        {
            var from = await SiteAsync(cancellationToken);
            var parts = await ComposeAsync(ClientGalleryEmailKinds.Reminder, new ClientGalleryEmailWording(row.Subject, row.Message ?? string.Empty), gallery,
                Values(from, gallery, name), InvitationButton(from, gallery), cancellationToken);
            Keep(row, parts);
            return await SendAsync(row, await OutgoingAsync(row.ToEmail, parts, cancellationToken), cancellationToken);
        }

        /// <summary>
        /// Sends "your download is ready" for a row that was waiting on its ZIP. May use the whole of the
        /// day's share; refused when that is gone, and not tried again: the page still shows the download.
        /// The link in it is made here and kept nowhere.
        /// </summary>
        /// <param name="name">The visitor's name, when they gave one</param>
        public async Task<ClientGalleryMailResult> SendDownloadReadyAsync(ClientGalleryEmail row, ClientGallery gallery, ClientGalleryArchive archive, string? name,
            CancellationToken cancellationToken = default)
        {
            var from = await SiteAsync(cancellationToken);
            if (GalleryUrl(from, gallery) is not { } url || hashes == null)
            {
                return await CloseAsync(row, ClientGalleryEmailStatuses.Failed, null, NoAddress, cancellationToken);
            }
            if ((await QuotaAsync(cancellationToken)).LeftToday <= 0)
            {
                return await CloseAsync(row, ClientGalleryEmailStatuses.Refused, null, ShareUsedUp, cancellationToken);
            }

            // After the "#", so it reaches no server's log; it carries no storage address
            var token = hashes.ArchiveLink(Tenant, gallery.GalleryId, archive.ArchiveId, gallery.AccessVersion, row.VisitorId ?? Guid.Empty, archive.ExpiresAt);
            var button = new ClientGalleryEmailButton(ClientGalleryEmails.ButtonLabel(ClientGalleryEmailKinds.DownloadReady)!, $"{url}#archive={archive.ArchiveId:D}.{token}");

            var parts = await ComposeAsync(ClientGalleryEmailKinds.DownloadReady, new ClientGalleryEmailWording(row.Subject, row.Message ?? string.Empty), gallery,
                Values(from, gallery, name, downloadExpiry: archive.ExpiresAt), button, cancellationToken);
            Keep(row, parts);
            return await SendAsync(row, await OutgoingAsync(row.ToEmail, parts, cancellationToken), cancellationToken);
        }

        /// <summary>
        /// The row keeps the subject and message as sent: the message as the plain words this person got,
        /// tags filled, no longer a document. Tracked; saved with the send's outcome.
        /// </summary>
        private static void Keep(ClientGalleryEmail row, ClientGalleryEmailParts parts)
        {
            row.Subject = parts.Subject.Length == 0 ? "(no subject)" : parts.Subject;
            row.Message = parts.Text;
        }

        // ---- The record of a send

        /// <summary>
        /// The row for one email to one person, saved before the send is tried. It starts as failed with
        /// "did not finish", so a host that stops halfway leaves the truth behind.
        /// </summary>
        public async Task<ClientGalleryEmail> WriteAsync(Guid? galleryId, string kind, string toEmail, string? toName, string subject, string? message,
            Guid? contactId = null, Guid? visitorId = null, Guid? archiveId = null, CancellationToken cancellationToken = default, long? throughActivityId = null)
        {
            var row = new ClientGalleryEmail
            {
                EmailId = Guid.NewGuid(),
                GalleryId = galleryId,
                Kind = kind,
                ToEmail = toEmail,
                ToName = string.IsNullOrWhiteSpace(toName) ? null : toName.Trim(),
                ContactId = contactId,
                VisitorId = visitorId,
                ArchiveId = archiveId,
                ThroughActivityId = throughActivityId,
                Subject = subject,
                Message = message,
                Status = ClientGalleryEmailStatuses.Failed,
                Error = NotFinished,
            };
            context.ClientGalleryEmails.Add(row);
            await context.SaveChangesAsync(cancellationToken);
            return row;
        }

        /// <summary>
        /// Takes a row that is waiting for its time or its ZIP, so that only one run sends it. In the database
        /// this is one statement that changes the row only if it is still as expected; whoever loses finds
        /// nothing changed and leaves it alone. The row is then "failed: did not finish" until the send
        /// says otherwise, as a new row is.
        /// </summary>
        /// <param name="from">The status the row must still have: "scheduled" or "waiting"</param>
        public async Task<bool> ClaimAsync(ClientGalleryEmail row, string from, CancellationToken cancellationToken = default)
        {
            if (context.Database.IsRelational())
            {
                var claimed = await context.ClientGalleryEmails
                    .Where(e => e.EmailId == row.EmailId && e.Status == from)
                    .ExecuteUpdateAsync(set => set
                        .SetProperty(e => e.Status, ClientGalleryEmailStatuses.Failed)
                        .SetProperty(e => e.Error, NotFinished), cancellationToken);
                if (claimed == 0)
                {
                    return false;
                }
                await context.Entry(row).ReloadAsync(cancellationToken);
                return true;
            }

            // The in-memory database tests run on has no conditional update; nothing is concurrent there
            if (row.Status != from)
            {
                return false;
            }
            row.Status = ClientGalleryEmailStatuses.Failed;
            row.Error = NotFinished;
            await context.SaveChangesAsync(cancellationToken);
            return true;
        }

        /// <summary>
        /// Sends one email and marks its row. A send that the site's daily limit or the provider's own limit
        /// refuses is "refused"; anything else that goes wrong is "failed". Neither throws.
        /// </summary>
        public async Task<ClientGalleryMailResult> SendAsync(ClientGalleryEmail row, OutgoingEmail email, CancellationToken cancellationToken)
        {
            var tenant = Tenant;
            row.Attempts++;
            try
            {
                if (emailService == null)
                {
                    throw new InvalidOperationException("This host has no email service.");
                }
                var providerId = await emailService.SendAsync(email, cancellationToken);
                return await CloseAsync(row, ClientGalleryEmailStatuses.Sent, providerId, null, cancellationToken);
            }
            catch (Exception ex) when (IsRefusal(ex))
            {
                logger.LogWarning("A client-gallery email ({Kind}) of {Tenant} was refused: {Reason}", row.Kind, tenant, ex.GetType().Name);
                return await CloseAsync(row, ClientGalleryEmailStatuses.Refused, null, LimitReached, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // The kind and the site, never the address or what the email said
                logger.LogError(ex, "A client-gallery email ({Kind}) of {Tenant} could not be sent", row.Kind, tenant);
                return await CloseAsync(row, ClientGalleryEmailStatuses.Failed, null, "The email could not be sent.", cancellationToken);
            }
        }

        public async Task<ClientGalleryMailResult> CloseAsync(ClientGalleryEmail row, string status, string? providerId, string? error, CancellationToken cancellationToken)
        {
            row.Status = status;
            row.ProviderId = providerId is { Length: > 100 } ? providerId[..100] : providerId;
            row.SentAt = status == ClientGalleryEmailStatuses.Sent ? timeProvider.GetUtcNow() : null;
            row.Error = error;
            await context.SaveChangesAsync(cancellationToken);
            return new ClientGalleryMailResult(row.EmailId, status);
        }

        /// <summary>
        /// The site's own daily limit, or the email provider saying its limit is reached
        /// </summary>
        public static bool IsRefusal(Exception exception) =>
            exception is TooManyRequestsException
            || exception is Resend.ResendException { ErrorType: Resend.ErrorType.DailyQuotaExceeded or Resend.ErrorType.MonthlyQuotaExceeded or Resend.ErrorType.RateLimitExceeded };
    }
}
