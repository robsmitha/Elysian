using Elysian.Application.Features.Booking;
using Elysian.Application.Features.ClientGalleries.Models;
using Elysian.Application.Interfaces;
using Elysian.Domain.Constants;
using Elysian.Domain.Data;
using Elysian.Domain.Security;
using Elysian.Infrastructure.Context;
using Elysian.Infrastructure.Settings;
using Finbuckle.MultiTenant.Abstractions;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Newtonsoft.Json.Linq;

namespace Elysian.Application.Features.ClientGalleries.Commands
{
    /// <summary>
    /// Sends the current site's daily summary of client-gallery activity to its photographer, when there is
    /// one to send. Run once a day for each site with the module
    /// (<see cref="Platform.TenantJobCatalog.DeliveryDigest"/>), inside that site: everything it reads is read
    /// through the site's own context, so it can only ever speak of that site's galleries and people.
    ///
    /// Nothing is sent, and nothing is written, when the site switched it off, has no address to send it to,
    /// was sent one in the last twenty hours (a job delivered twice sends once), or has nothing worth saying.
    ///
    /// It is the least important client-gallery email: it may use the day's share less the reserve, and with
    /// nothing left it is written as refused and not sent. A summary that was refused or failed is made up
    /// for by the next run with no extra code, because every run starts after the last one that was sent.
    /// Activity older than ClientGalleries:DigestMaxDays drops out of the email; it stays in the Activity tab.
    /// </summary>
    public record SendClientGalleryDigestCommand : IRequest<string>;

    public class SendClientGalleryDigestCommandHandler(ElysianContext context, ClientGalleryMailer mailer, ITenantSettings<ClientGalleryNoticeSettings> notices,
        ITenantSettings<BookingSettings> booking, ITenantSettings<ResendSettings> resend, IOptions<ClientGallerySettings> settings,
        IMultiTenantContextAccessor<ElysianTenantInfo> multiTenantContextAccessor, TimeProvider timeProvider, ILogger<SendClientGalleryDigestCommandHandler> logger,
        IOptions<StripeSettings>? stripe = null) : IRequestHandler<SendClientGalleryDigestCommand, string>
    {
        /// <summary>A summary sent less than this long ago means today's has gone</summary>
        public static readonly TimeSpan SentRecently = TimeSpan.FromHours(20);

        /// <summary>The most rows one summary reads</summary>
        public const int MaxRows = 5000;

        public const string SwitchedOff = "Skipped: the site switched its daily summary off";
        public const string NoAddress = "Skipped: the site has no address to send its daily summary to";
        public const string AlreadySent = "Skipped: a daily summary was sent in the last 20 hours";
        public const string NothingNew = "Nothing new to say";
        public const string Refused = "Not sent: today's share of client-gallery emails is used up";

        public async Task<string> Handle(SendClientGalleryDigestCommand request, CancellationToken cancellationToken)
        {
            if (!notices.Value.DailyDigest)
            {
                return SwitchedOff;
            }
            var to = await SiteOwnerAddress.ResolveAsync(context, booking.Value, resend.Value, logger, ClientGalleryDigestSettings.Purpose, cancellationToken);
            if (to == null)
            {
                return NoAddress;
            }

            var now = timeProvider.GetUtcNow();
            var last = await context.ClientGalleryEmails.AsNoTracking()
                .Where(e => e.Kind == ClientGalleryEmailKinds.Digest && e.Status == ClientGalleryEmailStatuses.Sent)
                .OrderByDescending(e => e.SentAt)
                .Select(e => new { e.SentAt, e.ThroughActivityId })
                .FirstOrDefaultAsync(cancellationToken);
            if (last?.SentAt > now - SentRecently)
            {
                return AlreadySent;
            }

            // Everything after the last summary that was sent, so a day that was refused or failed is in this one
            var after = last?.ThroughActivityId ?? 0;
            var since = now.AddDays(-Math.Max(1, settings.Value.DigestMaxDays));
            var kinds = ClientGalleryDigest.Kinds.ToList();
            var rows = await context.ClientGalleryActivities.AsNoTracking()
                .Where(a => a.ActivityId > after && a.At >= since && kinds.Contains(a.Kind))
                // The newest, when there are more than one summary reads: what is left out is still in the feed
                .OrderByDescending(a => a.ActivityId)
                .Take(MaxRows)
                .Select(a => new ClientGalleryDigestEvent(a.ActivityId, a.GalleryId, a.Kind, a.VisitorId, a.Email, a.Detail))
                .ToListAsync(cancellationToken);
            rows.Reverse();
            if (!rows.Any(ClientGalleryDigest.IsNews))
            {
                return NothingNew;
            }

            // Only galleries that still exist
            var galleryIds = rows.Select(r => r.GalleryId).Distinct().ToList();
            var titles = await context.ClientGalleries.AsNoTracking().Where(g => galleryIds.Contains(g.GalleryId))
                .ToDictionaryAsync(g => g.GalleryId, g => g.Title, cancellationToken);

            // The only things read beside the feed: the name a visitor gave, and the message sent with a list
            var visitorIds = rows.Where(r => r.VisitorId != null && ClientGalleryDigest.IsNews(r)).Select(r => r.VisitorId!.Value).Distinct().ToList();
            var names = visitorIds.Count == 0
                ? []
                : await context.ClientGalleryVisitors.AsNoTracking().Where(v => visitorIds.Contains(v.VisitorId))
                    .ToDictionaryAsync(v => v.VisitorId, v => v.Name, cancellationToken);
            var listIds = ClientGalleryDigest.ListsSent(rows);
            var messages = listIds.Count == 0
                ? []
                : await context.ClientGalleryFavoriteLists.AsNoTracking()
                    .Where(l => listIds.Contains(l.ListId) && l.SubmittedAt != null && l.SubmitMessage != null)
                    .ToDictionaryAsync(l => l.ListId, l => l.SubmitMessage, cancellationToken);

            var content = ClientGalleryDigest.Build(rows, titles, names, messages, settings.Value.DigestMaxLines);
            if (content == null)
            {
                return NothingNew;
            }

            // The row first, as for every send. It keeps the subject and the text as sent.
            var through = rows[^1].ActivityId;
            var kept = content.Text.Length > ClientGalleryEmails.MaxMessage ? content.Text[..ClientGalleryEmails.MaxMessage] : content.Text;
            var row = await mailer.WriteAsync(null, ClientGalleryEmailKinds.Digest, to, null, content.Subject, kept, cancellationToken: cancellationToken,
                throughActivityId: through);

            // After the day's codes, ready-emails and invitations: the share less the reserve
            if ((await mailer.QuotaAsync(cancellationToken)).LeftForInvitations <= 0)
            {
                await mailer.CloseAsync(row, ClientGalleryEmailStatuses.Refused, null, ClientGalleryMailer.ShareUsedUp, cancellationToken);
                return Refused;
            }

            var site = await mailer.SiteAsync(cancellationToken);
            var tenant = multiTenantContextAccessor.MultiTenantContext.TenantInfo!.Identifier!;
            var parts = new ClientGalleryEmailParts(site.Name, site.LogoUrl, site.LogoWidth, site.LogoHeight, site.Accent, null, ClientGalleryDigest.Heading,
                content.Subject, content.Text, Button(stripe?.Value.AdminAppUrl, tenant), ClientGalleryDigest.Note);

            // To the photographer themselves: a reply has nowhere better to go than their own inbox, so none is named
            var result = await mailer.SendAsync(row, new OutgoingEmail(to, parts.Subject, ClientGalleryEmails.Html(parts), ClientGalleryEmails.Text(parts)), cancellationToken);
            return result.Sent
                ? $"Sent: {content.Lists} lists, {content.Comments} comments, {content.Downloads} downloads"
                : $"Not sent: {result.Status}";
        }

        /// <summary>The admin app's list of galleries for this site; no button while the host has no admin app address</summary>
        public static ClientGalleryEmailButton? Button(string? adminAppUrl, string tenant) =>
            string.IsNullOrWhiteSpace(adminAppUrl) || ClientGalleryEmails.Link(adminAppUrl) == null
                ? null
                : new ClientGalleryEmailButton(ClientGalleryDigest.ButtonLabel, $"{adminAppUrl.Trim().TrimEnd('/')}/s/{Uri.EscapeDataString(tenant)}/galleries");
    }

    /// <summary>
    /// Reading the site's switch for the daily summary, where it would go, and what became of the last one
    /// </summary>
    public static class ClientGalleryDigestSettings
    {
        public const string Purpose = "the client galleries' daily summary";
        public const string Unreadable = "This site's stored email settings can't be read, so they can't be changed here.";

        /// <param name="enabled">The site's choice as it is now</param>
        public static async Task<ClientGalleryDigestSettingsModel> ReadAsync(ElysianContext context, bool enabled, BookingSettings booking, ResendSettings resend,
            ILogger logger, CancellationToken cancellationToken)
        {
            var to = await SiteOwnerAddress.ResolveAsync(context, booking, resend, logger, Purpose, cancellationToken);
            var digests = context.ClientGalleryEmails.AsNoTracking().Where(e => e.Kind == ClientGalleryEmailKinds.Digest);
            var lastSentAt = await digests.Where(e => e.Status == ClientGalleryEmailStatuses.Sent).MaxAsync(e => e.SentAt, cancellationToken);
            var lastStatus = await digests.OrderByDescending(e => e.CreatedAt).Select(e => e.Status).FirstOrDefaultAsync(cancellationToken);
            return new ClientGalleryDigestSettingsModel(enabled, to, lastSentAt, lastStatus);
        }
    }

    /// <summary>
    /// Whether the current site gets the daily summary, the address it goes to (null when the site has none,
    /// and then none is sent), and what became of the last one
    /// </summary>
    [Authorize(Policy = PolicyNames.DeliveryRead)]
    public record GetClientGalleryDigestSettingsQuery : IRequest<ClientGalleryDigestSettingsModel>;

    public class GetClientGalleryDigestSettingsQueryHandler(ElysianContext context, ITenantSettings<ClientGalleryNoticeSettings> notices,
        ITenantSettings<BookingSettings> booking, ITenantSettings<ResendSettings> resend, ILogger<GetClientGalleryDigestSettingsQueryHandler> logger)
        : IRequestHandler<GetClientGalleryDigestSettingsQuery, ClientGalleryDigestSettingsModel>
    {
        public Task<ClientGalleryDigestSettingsModel> Handle(GetClientGalleryDigestSettingsQuery request, CancellationToken cancellationToken) =>
            ClientGalleryDigestSettings.ReadAsync(context, notices.Value.DailyDigest, booking.Value, resend.Value, logger, cancellationToken);
    }

    /// <summary>
    /// Switches the current site's daily summary on or off. Saved as the site's own "ClientGalleryNotices"
    /// settings, exactly as booking hours are saved: that one value is written, anything else the site has
    /// set there stays, and no other section can be reached.
    /// </summary>
    [Authorize(Policy = PolicyNames.DeliveryWrite)]
    public record SaveClientGalleryDigestSettingsCommand(bool Enabled) : IRequest<ClientGalleryDigestSettingsModel>;

    public class SaveClientGalleryDigestSettingsCommandHandler(ElysianContext context, IMemoryCache cache,
        IMultiTenantContextAccessor<ElysianTenantInfo> multiTenantContextAccessor, ITenantSettings<BookingSettings> booking, ITenantSettings<ResendSettings> resend,
        ILogger<SaveClientGalleryDigestSettingsCommandHandler> logger) : IRequestHandler<SaveClientGalleryDigestSettingsCommand, ClientGalleryDigestSettingsModel>
    {
        public async Task<ClientGalleryDigestSettingsModel> Handle(SaveClientGalleryDigestSettingsCommand request, CancellationToken cancellationToken)
        {
            await BookingSettingsWriter.WriteSectionAsync(context, cache, multiTenantContextAccessor, ClientGalleryNoticeSettings.SectionName,
                new Dictionary<string, JToken> { [nameof(ClientGalleryNoticeSettings.DailyDigest)] = request.Enabled },
                ClientGalleryDigestSettings.Unreadable, cancellationToken);

            return await ClientGalleryDigestSettings.ReadAsync(context, request.Enabled, booking.Value, resend.Value, logger, cancellationToken);
        }
    }
}
