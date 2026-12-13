using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Elysian.Application.Features.ClientGalleries.Models;
using Elysian.Application.Features.RichText;
using Elysian.Application.Interfaces;
using Elysian.Domain.Constants;
using Elysian.Domain.Data;
using Elysian.Domain.Security;
using Elysian.Infrastructure.Context;
using Elysian.Infrastructure.Settings;
using FluentValidation;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Elysian.Application.Features.ClientGalleries.Queries
{
    /// <summary>
    /// What the email requests share: reading a kind, a template as the admin app shows it, an email row as
    /// the log shows it, and the log's cursor
    /// </summary>
    public static partial class ClientGalleryMail
    {
        public const string NoKind = "Choose invitation, verification, download-ready or reminder.";
        public const string NoEmail = "No matching email found in this gallery. The ID may be incorrect.";

        public static string Kind(string? kind) => (kind ?? string.Empty).Trim().ToLowerInvariant();

        public static void KindRule<T>(IRuleBuilder<T, string?> rule) => rule
            .Must(kind => ClientGalleryEmails.IsKind(Kind(kind))).WithMessage(NoKind);

        public static ClientGalleryMailTemplateModel ToModel(string kind, ClientGalleryEmailTemplate? row)
        {
            var standard = ClientGalleryEmails.Default(kind);
            var standardMessage = RichText.RichText.ElementOf(ClientGalleryEmails.Document(kind, standard.Message));
            return new ClientGalleryMailTemplateModel(kind, row?.Subject ?? standard.Subject,
                row == null ? standardMessage : RichText.RichText.ElementOf(ClientGalleryEmails.Document(kind, row.Message)), row == null,
                standard.Subject, standardMessage, ClientGalleryEmails.ButtonLabel(kind));
        }

        /// <summary>Whether a request carried a message at all (a document or words), or left it out for the site's own to be used</summary>
        public static bool Given(JsonElement? message) => message is { ValueKind: not (JsonValueKind.Null or JsonValueKind.Undefined) };

        public static ClientGalleryEmailItemModel ToModel(this ClientGalleryEmail email) =>
            new(email.EmailId, email.Kind, email.ToEmail, email.ToName, email.Subject, email.Status, email.DueAt, email.SentAt, email.Error);

        // The log's cursor: when the last row of the page before was written, and how many rows written at
        // that same instant have been shown. Several invitations are written in one go, so the instant
        // alone would not say where a page ended.
        [GeneratedRegex(@"^([0-9]{1,19})\.([0-9]{1,6})$")]
        private static partial Regex CursorPattern();

        public static (DateTimeOffset At, int Shown)? Cursor(string? before)
        {
            var match = CursorPattern().Match(before ?? string.Empty);
            if (!match.Success || !long.TryParse(match.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var ticks)
                || ticks < DateTimeOffset.MinValue.Ticks || ticks > DateTimeOffset.MaxValue.Ticks)
            {
                return null;
            }
            return (new DateTimeOffset(ticks, TimeSpan.Zero), int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture));
        }

        public static string Cursor(DateTimeOffset at, int shown) =>
            $"{at.UtcTicks.ToString(CultureInfo.InvariantCulture)}.{shown.ToString(CultureInfo.InvariantCulture)}";
    }

    /// <summary>
    /// What the site may still send today of its share of client-gallery email, read before the photographer
    /// presses Send
    /// </summary>
    [Authorize(Policy = PolicyNames.DeliveryRead)]
    public record GetClientGalleryMailQuotaQuery : IRequest<ClientGalleryMailQuota>;

    public class GetClientGalleryMailQuotaQueryHandler(IClientGalleryMailer mailer) : IRequestHandler<GetClientGalleryMailQuotaQuery, ClientGalleryMailQuota>
    {
        public Task<ClientGalleryMailQuota> Handle(GetClientGalleryMailQuotaQuery request, CancellationToken cancellationToken) => mailer.QuotaAsync(cancellationToken);
    }

    /// <summary>
    /// The site's wording for each kind of client-gallery email, the standard wording beside it, and the tags
    /// each kind may use. It is the site's wording, used by every gallery.
    /// </summary>
    [Authorize(Policy = PolicyNames.DeliveryRead)]
    public record GetClientGalleryMailTemplatesQuery : IRequest<ClientGalleryMailTemplatesModel>;

    public class GetClientGalleryMailTemplatesQueryHandler(ElysianContext context) : IRequestHandler<GetClientGalleryMailTemplatesQuery, ClientGalleryMailTemplatesModel>
    {
        public async Task<ClientGalleryMailTemplatesModel> Handle(GetClientGalleryMailTemplatesQuery request, CancellationToken cancellationToken)
        {
            var rows = await context.ClientGalleryEmailTemplates.AsNoTracking().ToListAsync(cancellationToken);
            return new ClientGalleryMailTemplatesModel(ClientGalleryEmails.Tags,
                [.. ClientGalleryEmails.Kinds.Select(kind => ClientGalleryMail.ToModel(kind, rows.FirstOrDefault(r => r.Kind == kind)))]);
        }
    }

    /// <summary>
    /// An email as it would arrive, with its tags filled: from a gallery and one of its contacts when they are
    /// given, else from sample values. Wording left out is the site's own. Nothing is sent and nothing is kept.
    /// </summary>
    /// <param name="Kind">"invitation", "verification", "download-ready" or "reminder"</param>
    [Authorize(Policy = PolicyNames.DeliveryRead)]
    /// <param name="Message">A document, or words as a string. Left out: the site's wording</param>
    public record GetClientGalleryMailPreviewQuery(string? Kind, string? Subject = null, JsonElement? Message = null, Guid? GalleryId = null, Guid? ContactId = null)
        : IRequest<ClientGalleryMailPreviewModel>;

    public class GetClientGalleryMailPreviewQueryValidator : AbstractValidator<GetClientGalleryMailPreviewQuery>
    {
        public GetClientGalleryMailPreviewQueryValidator()
        {
            ClientGalleryMail.KindRule(RuleFor(v => v.Kind));
            RuleFor(v => v.Subject).MaximumLength(ClientGalleryEmails.MaxSubject).WithMessage($"The subject can be up to {ClientGalleryEmails.MaxSubject} characters.");
            // What is being typed is shown as it stands, an unfinished message too: only what could never be drawn is refused
            RuleFor(v => v.Message).Custom((message, context) =>
            {
                var kind = ClientGalleryMail.Kind(context.InstanceToValidate.Kind);
                if (ClientGalleryEmails.IsKind(kind) && ClientGalleryMail.Given(message))
                {
                    foreach (var problem in RichText.RichText.Parse(message, RichTextPreset.Email, ClientGalleryEmails.MessageOptions(kind)).Problems)
                    {
                        context.AddFailure(problem);
                    }
                }
            });
            RuleFor(v => v.ContactId).Must((v, contactId) => contactId == null || v.GalleryId != null).WithMessage("Choose the gallery the contact belongs to.");
        }
    }

    public class GetClientGalleryMailPreviewQueryHandler(ElysianContext context, ClientGalleryMailer mailer, IOptions<ClientGallerySettings> settings,
        TimeProvider timeProvider) : IRequestHandler<GetClientGalleryMailPreviewQuery, ClientGalleryMailPreviewModel>
    {
        public const string SampleName = "Alex";
        public const string SampleCode = "123456";

        public async Task<ClientGalleryMailPreviewModel> Handle(GetClientGalleryMailPreviewQuery request, CancellationToken cancellationToken)
        {
            var kind = ClientGalleryMail.Kind(request.Kind);
            var now = timeProvider.GetUtcNow();

            // A gallery of this site, or one made up for the occasion and never saved
            var gallery = request.GalleryId is Guid galleryId
                ? await context.ClientGalleries.AsNoTracking().FirstOrDefaultAsync(g => g.GalleryId == galleryId, cancellationToken)
                    ?? throw new Exceptions.NotFoundException(ClientGalleryLookups.NoGallery)
                : Sample(now);
            var contact = request.ContactId is Guid contactId
                ? await context.ClientGalleryContacts.AsNoTracking().FirstOrDefaultAsync(c => c.ContactId == contactId && c.GalleryId == gallery.GalleryId, cancellationToken)
                    ?? throw new Exceptions.NotFoundException(ClientGalleryPeople.NoContact)
                : null;

            var site = await mailer.SiteAsync(cancellationToken);
            var standard = await mailer.WordingAsync(kind, cancellationToken);
            var wording = new ClientGalleryEmailWording(request.Subject ?? standard.Subject, ClientGalleryMail.Given(request.Message)
                ? RichText.RichText.Parse(request.Message, RichTextPreset.Email, ClientGalleryEmails.MessageOptions(kind)).Doc?.Json ?? string.Empty
                : standard.Message);

            var values = mailer.Values(site, gallery, contact?.Name ?? SampleName,
                kind == ClientGalleryEmailKinds.Verification ? SampleCode : null,
                kind == ClientGalleryEmailKinds.DownloadReady ? now.AddDays(Math.Max(1, settings.Value.ArchiveDays)) : null);

            // The real button of a "download ready" email carries a link made for one person; a preview's just opens the gallery
            var button = kind switch
            {
                ClientGalleryEmailKinds.Invitation or ClientGalleryEmailKinds.Reminder => ClientGalleryMailer.InvitationButton(site, gallery),
                ClientGalleryEmailKinds.DownloadReady when ClientGalleryMailer.GalleryUrl(site, gallery) is { } url =>
                    new ClientGalleryEmailButton(ClientGalleryEmails.ButtonLabel(kind)!, url),
                _ => null,
            };

            var parts = await mailer.ComposeAsync(kind, wording, gallery, values, button, cancellationToken);
            return new ClientGalleryMailPreviewModel(parts.Subject, parts.Text,
                parts.Button == null ? null : new ClientGalleryMailButtonModel(parts.Button.Label, parts.Button.Url),
                parts.SiteName, parts.Accent, parts.LogoUrl, parts.Cover?.Url, ClientGalleryEmails.Color(parts.Cover?.Color));
        }

        private static ClientGallery Sample(DateTimeOffset now) => new()
        {
            GalleryId = Guid.Empty,
            Title = "Smith Wedding",
            Slug = "sample",
            EventDate = DateOnly.FromDateTime(now.UtcDateTime),
            ExpiresAt = now.AddDays(90),
            AccessCode = "ABC234",
            DownloadPin = "4821",
            Downloads = ClientGalleryDownloads.ForNewGallery,
        };
    }

    /// <summary>
    /// Every email written for a gallery, newest first, a page at a time: sent, scheduled, refused, failed
    /// and cancelled alike
    /// </summary>
    /// <param name="Before">The "next" of the page before, or null for the newest</param>
    /// <param name="Take">1 to 200; 50 when not given</param>
    [Authorize(Policy = PolicyNames.DeliveryRead)]
    public record GetClientGalleryEmailsQuery(Guid GalleryId, string? Before = null, int? Take = null) : IRequest<ClientGalleryEmailsPageModel>;

    public class GetClientGalleryEmailsQueryValidator : AbstractValidator<GetClientGalleryEmailsQuery>
    {
        public GetClientGalleryEmailsQueryValidator()
        {
            RuleFor(v => v.Before).Must(b => string.IsNullOrEmpty(b) || ClientGalleryMail.Cursor(b) != null).WithMessage("That is not a place in the list.");
            RuleFor(v => v.Take).Must(t => t is null or (>= 1 and <= ClientGalleryPeople.MaxPage)).WithMessage("Ask for between 1 and 200 at a time.");
        }
    }

    public class GetClientGalleryEmailsQueryHandler(ElysianContext context) : IRequestHandler<GetClientGalleryEmailsQuery, ClientGalleryEmailsPageModel>
    {
        public async Task<ClientGalleryEmailsPageModel> Handle(GetClientGalleryEmailsQuery request, CancellationToken cancellationToken)
        {
            var gallery = await context.RequireGalleryAsync(request.GalleryId, cancellationToken);
            var take = ClientGalleryPeople.PageSize(request.Take);
            var cursor = ClientGalleryMail.Cursor(request.Before);

            var query = context.ClientGalleryEmails.AsNoTracking().Where(e => e.GalleryId == gallery.GalleryId);
            if (cursor is { } from)
            {
                query = query.Where(e => e.CreatedAt <= from.At);
            }

            // One more than asked for says whether there is another page
            var rows = await query
                .OrderByDescending(e => e.CreatedAt).ThenBy(e => e.EmailId)
                .Skip(cursor?.Shown ?? 0)
                .Take(take + 1)
                .ToListAsync(cancellationToken);
            var page = rows.Take(take).ToList();

            string? next = null;
            if (rows.Count > take)
            {
                var last = page[^1].CreatedAt;
                var shown = page.Count(e => e.CreatedAt == last) + (cursor is { } previous && previous.At == last ? previous.Shown : 0);
                next = ClientGalleryMail.Cursor(last, shown);
            }
            return new ClientGalleryEmailsPageModel([.. page.Select(e => e.ToModel())], next);
        }
    }
}
