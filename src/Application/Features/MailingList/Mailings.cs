using System.Net;
using System.Text.Json;
using Elysian.Application.Behaviors;
using Elysian.Application.Exceptions;
using Elysian.Application.Features.Contracts;
using Elysian.Application.Features.Payments;
using Elysian.Application.Features.Platform;
using Elysian.Application.Features.Platform.Commands;
using Elysian.Application.Features.RichText;
using Elysian.Application.Features.Sites;
using Elysian.Application.Features.Studio;
using Elysian.Application.Interfaces;
using Elysian.Domain.Constants;
using Elysian.Domain.Data;
using Elysian.Domain.Platforms;
using Elysian.Domain.Security;
using Elysian.Infrastructure.Context;
using Elysian.Infrastructure.Settings;
using Finbuckle.MultiTenant.Abstractions;
using FluentValidation;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Elysian.Application.Features.MailingList
{
    /// <param name="Sent">How many copies have gone out</param>
    /// <param name="Waiting">How many are still to go out</param>
    /// <param name="Failed">How many couldn't be sent after every try</param>
    public sealed record MailingSummaryModel(Guid MailingId, string Subject, string Status, int Recipients, int Sent, int Waiting, int Failed,
        DateTimeOffset? SendRequestedAt, DateTimeOffset? FinishedAt, DateTimeOffset ModifiedAt, DateTimeOffset? SendAt = null, Guid? PostId = null);

    /// <param name="Body">The message as a document (the "email" kind of formatted words)</param>
    public sealed record MailingModel(Guid MailingId, string Subject, JsonElement? Body, string? ButtonLabel, string? ButtonUrl, string Status, int Recipients, int Sent,
        int Waiting, int Failed, DateTimeOffset? SendRequestedAt, DateTimeOffset? FinishedAt, DateTimeOffset ModifiedAt,
        Guid? PhotoId = null, string? PhotoUrl = null, DateTimeOffset? SendAt = null, Guid? PostId = null);

    /// <param name="OnList">How many people an email sent now would go to</param>
    /// <param name="DailyLimit">The most copies that go out in a day; a longer list takes more than one</param>
    /// <param name="SentToday">How many have gone out today (UTC)</param>
    /// <param name="PostalAddress">The address at the foot of every email; nothing is sent until there is one</param>
    /// <param name="CanSend">Whether the site has an address for the links in an email to lead to</param>
    public sealed record MailingsModel(IReadOnlyList<MailingSummaryModel> Items, int OnList, int DailyLimit, int SentToday, string? PostalAddress, bool CanSend);

    public static class Mailings
    {
        public const string NotFound = "That email isn't one of yours, or it was deleted.";
        public const string AlreadySent = "This email has been sent, so it can't be changed.";
        public const string NoAddress = "Add your mailing address first. It is printed at the foot of every email to your list, which the law asks for.";
        public const string NobodyOnList = "Nobody is on your list yet, so there is no one to send this to.";
        public const string NoSite = "Your site needs an address before it can send to your list: every email carries a link to leave it.";
        public const string NoOwnerAddress = "There is no email address for you to send a test to. Add one under Contact.";
        public const string TooMany = "You have as many emails as can be kept. Delete an old draft first.";
        public const string NotToday = "Emails to your list are switched off for now.";
        public const string IsScheduled = "This email is set to go out later. Cancel that first to change it.";
        public const string NotScheduled = "This email isn't waiting to go out.";
        public const string BadTime = "Choose a time that is still to come, within the next year.";
        public const string NoPhoto = "That photo isn't ready or was deleted. Choose another.";
        public const string PostNotOut = "Publish the post first, so the email has somewhere to lead.";

        /// <summary>The width of the photo an email shows: wide enough for a sharp picture, no wider than a mail app draws</summary>
        public const int PhotoWidth = 1000;

        /// <summary>Where the "leave the list" button of a mail app posts: the token is in the path, and it only ever takes that one person off</summary>
        public const string OneClickPath = "/api/subscribe/leave/";

        /// <summary>What a message may hold: an email's formatting, nothing filled in for each person</summary>
        public static readonly RichTextOptions BodyOptions = new(MaxLength: Mailing.MaxBodyLength);

        /// <summary>A stored message as a document. One written before there was an editor is read as its paragraphs.</summary>
        public static RichDoc? BodyOf(Mailing mailing) => RichText.RichText.Read(mailing.Body, RichTextPreset.Email);

        public static string? CleanText(string? value)
        {
            var text = (value ?? string.Empty).ReplaceLineEndings("\n").Trim();
            return text.Length == 0 ? null : text;
        }

        /// <summary>An https address with a host, or null. A button never leads anywhere else.</summary>
        public static string? CleanUrl(string? value)
        {
            var text = (value ?? string.Empty).Trim();
            return text.Length is > 0 and <= Mailing.MaxButtonUrlLength && !text.Any(c => char.IsControl(c) || char.IsWhiteSpace(c))
                && Uri.TryCreate(text, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps && uri.Host.Contains('.') && string.IsNullOrEmpty(uri.UserInfo)
                ? uri.AbsoluteUri : null;
        }

        /// <summary>
        /// The link to a page of the site itself, which the backend made. It is https everywhere but on a
        /// developer's own machine, where a site is plain http on localhost; any other http address is refused.
        /// </summary>
        public static string? OwnUrl(string? value)
        {
            if (CleanUrl(value) is { } https)
            {
                return https;
            }
            return Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttp && string.IsNullOrEmpty(uri.UserInfo)
                && (uri.Host is "localhost" or "127.0.0.1" || uri.Host.EndsWith(".localhost", StringComparison.Ordinal)) && value!.Length <= Mailing.MaxButtonUrlLength
                ? uri.AbsoluteUri : null;
        }

        /// <summary>
        /// Puts everyone on the list, as it stands now, down for a copy. Returns how many; with nobody on
        /// the list nothing is changed. Nothing is saved here.
        /// </summary>
        public static async Task<int> StartAsync(this ElysianContext context, Mailing mailing, string postalAddress, DateTimeOffset now, CancellationToken cancellationToken)
        {
            // Only people who pressed the button in the email sent to their address. Never one who left.
            var subscriberIds = await context.Subscribers.AsNoTracking().Where(s => s.Status == SubscriberStatuses.Confirmed)
                .OrderBy(s => s.ConfirmedAt).Select(s => s.SubscriberId).ToListAsync(cancellationToken);
            if (subscriberIds.Count == 0)
            {
                return 0;
            }

            mailing.Status = MailingStatuses.Sending;
            mailing.SendRequestedAt = now;
            mailing.Recipients = subscriberIds.Count;
            mailing.PostalAddress = postalAddress;
            foreach (var subscriberId in subscriberIds)
            {
                context.MailingRecipients.Add(new MailingRecipient
                {
                    MailingRecipientId = Guid.NewGuid(), MailingId = mailing.MailingId, SubscriberId = subscriberId, Status = MailingRecipientStatuses.Queued,
                    // Replaced by the hash of the token in their copy at the moment it goes out
                    TokenHash = BookingLinkTokens.Hash(BookingLinkTokens.New()),
                });
            }
            return subscriberIds.Count;
        }

        public static async Task<Mailing> MailingAsync(this ElysianContext context, Guid mailingId, CancellationToken cancellationToken) =>
            await context.Mailings.FirstOrDefaultAsync(m => m.MailingId == mailingId, cancellationToken) ?? throw new NotFoundException(NotFound);

        /// <summary>The subscriber the link at the foot of an email to the list names, or null</summary>
        public static async Task<Subscriber?> SubscriberByMailingTokenAsync(this ElysianContext context, string? token, CancellationToken cancellationToken)
        {
            if (!BookingLinkTokens.IsWellFormed(token))
            {
                return null;
            }
            var hash = BookingLinkTokens.Hash(token!);
            var subscriberId = await context.MailingRecipients.AsNoTracking().Where(r => r.TokenHash == hash).Select(r => (Guid?)r.SubscriberId).FirstOrDefaultAsync(cancellationToken);
            return subscriberId == null ? null : await context.Subscribers.FirstOrDefaultAsync(s => s.SubscriberId == subscriberId, cancellationToken);
        }

        public static DateTimeOffset DayStart(DateTimeOffset now) => new(now.UtcDateTime.Date, TimeSpan.Zero);

        public static async Task<int> SentTodayAsync(this ElysianContext context, DateTimeOffset now, CancellationToken cancellationToken)
        {
            var from = DayStart(now);
            return await context.MailingRecipients.CountAsync(r => r.SentAt != null && r.SentAt >= from, cancellationToken);
        }

        private sealed record Counts(Guid MailingId, string Status, int Count);

        private static async Task<List<Counts>> CountsAsync(this ElysianContext context, CancellationToken cancellationToken) =>
            (await context.MailingRecipients.AsNoTracking().GroupBy(r => new { r.MailingId, r.Status }).Select(g => new { g.Key.MailingId, g.Key.Status, Count = g.Count() })
                .ToListAsync(cancellationToken)).Select(c => new Counts(c.MailingId, c.Status, c.Count)).ToList();

        private static int Of(this List<Counts> counts, Guid mailingId, string status) => counts.Where(c => c.MailingId == mailingId && c.Status == status).Sum(c => c.Count);

        public static async Task<MailingsModel> ToMailingsModelAsync(this ElysianContext context, int dailyLimit, DateTimeOffset now, CancellationToken cancellationToken)
        {
            var mailings = await context.Mailings.AsNoTracking().OrderByDescending(m => m.SendRequestedAt ?? m.ModifiedAt).Take(Mailing.MaxPerSite).ToListAsync(cancellationToken);
            var counts = await context.CountsAsync(cancellationToken);
            var settings = await context.MailingListSettings.AsNoTracking().FirstOrDefaultAsync(cancellationToken);
            return new MailingsModel(
                [.. mailings.Select(m => new MailingSummaryModel(m.MailingId, m.Subject, m.Status, m.Recipients, counts.Of(m.MailingId, MailingRecipientStatuses.Sent),
                    counts.Of(m.MailingId, MailingRecipientStatuses.Queued), counts.Of(m.MailingId, MailingRecipientStatuses.Failed), m.SendRequestedAt, m.FinishedAt, m.ModifiedAt,
                    m.SendAt, m.PostId))],
                await context.Subscribers.CountAsync(s => s.Status == SubscriberStatuses.Confirmed, cancellationToken),
                Math.Max(0, dailyLimit), await context.SentTodayAsync(now, cancellationToken), settings?.PostalAddress,
                await context.PrimaryUrlAsync(cancellationToken) != null);
        }

        public static async Task<MailingModel> ToMailingModelAsync(this ElysianContext context, Mailing mailing, CancellationToken cancellationToken)
        {
            var counts = (await context.CountsAsync(cancellationToken));
            return new MailingModel(mailing.MailingId, mailing.Subject, RichText.RichText.ElementOf(BodyOf(mailing)), mailing.ButtonLabel, mailing.ButtonUrl, mailing.Status, mailing.Recipients,
                counts.Of(mailing.MailingId, MailingRecipientStatuses.Sent), counts.Of(mailing.MailingId, MailingRecipientStatuses.Queued),
                counts.Of(mailing.MailingId, MailingRecipientStatuses.Failed), mailing.SendRequestedAt, mailing.FinishedAt, mailing.ModifiedAt,
                mailing.PhotoId, mailing.PhotoUrl, mailing.SendAt, mailing.PostId);
        }

        /// <summary>
        /// One person's copy. Everything the photographer typed is encoded; the only links are the button,
        /// which was checked to be https when it was saved, and the way off the list. Nothing in it tells
        /// anyone whether it was opened.
        /// </summary>
        public static OutgoingEmail Email(Mailing mailing, string to, string siteName, string site, string postalAddress, string? leaveToken, string? replyTo)
        {
            static string Encode(string value) => WebUtility.HtmlEncode(value);
            const string font = "font-family: Arial, sans-serif; font-size: 15px; line-height: 1.6; color: #222222;";
            const string small = "font-family: Arial, sans-serif; font-size: 12px; line-height: 1.5; color: #666666;";

            // A test has no one to take off a list
            var leave = leaveToken == null ? $"{site}{MailingLists.PagePath}" : $"{site}{MailingLists.PagePath}#l.{leaveToken}";
            var address = string.Join(", ", postalAddress.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
            var why = $"You are getting this because you joined the mailing list of {siteName}.";

            // The photo's address was made by the backend from the site's own library; its words are the photographer's, and encoded
            var photo = mailing.PhotoUrl == null ? string.Empty
                : $"""<p style="margin: 0 0 20px;"><img src="{Encode(mailing.PhotoUrl)}" width="560" alt="{Encode(mailing.PhotoAlt ?? string.Empty)}" style="display: block; width: 100%; max-width: 560px; height: auto; border: 0;"></p>""";
            // The words are written one element at a time, each word encoded: nothing typed is ever read as markup
            var body = BodyOf(mailing);
            var html = photo + RichTextEmail.Html(body, style: new RichTextEmailStyle(Text: font, Link: "color: #222222; text-decoration: underline;"))
                + (mailing.ButtonLabel == null || mailing.ButtonUrl == null ? string.Empty
                    : $"""<p style="{font}"><a href="{Encode(mailing.ButtonUrl)}" style="display: inline-block; padding: 10px 18px; background: #222222; color: #ffffff; text-decoration: none; border-radius: 4px;">{Encode(mailing.ButtonLabel)}</a></p>""")
                + $"""<hr style="border: 0; border-top: 1px solid #dddddd; margin: 28px 0 12px;"><p style="{small}">{Encode(why)} <a href="{Encode(leave)}" style="color: #666666;">Leave the list</a></p><p style="{small}">{Encode(siteName)} · {Encode(address)}</p>""";
            var text = RichText.RichText.PlainText(body)
                + (mailing.ButtonLabel == null || mailing.ButtonUrl == null ? string.Empty : $"\n\n{mailing.ButtonLabel}: {mailing.ButtonUrl}")
                + $"\n\n--\n{why}\nLeave the list: {leave}\n{siteName} · {address}";

            return new OutgoingEmail(to, mailing.Subject, html, text, ReplyTo: replyTo)
            {
                // What puts a "leave the list" button in a mail app, which takes one press and no visit
                Headers = leaveToken == null ? null : new Dictionary<string, string>
                {
                    ["List-Unsubscribe"] = $"<{site}{OneClickPath}{leaveToken}>",
                    ["List-Unsubscribe-Post"] = "List-Unsubscribe=One-Click",
                },
            };
        }
    }

    // ---- The owner's side

    /// <summary>The emails a site has written to its list, and what sending one now would mean</summary>
    [Authorize(Policy = PolicyNames.SiteRead)]
    public record GetMailingsQuery : IRequest<MailingsModel>;

    public class GetMailingsQueryHandler(ElysianContext context, IOptions<PlatformEmailSettings> platform, TimeProvider timeProvider) : IRequestHandler<GetMailingsQuery, MailingsModel>
    {
        public Task<MailingsModel> Handle(GetMailingsQuery request, CancellationToken cancellationToken) =>
            context.ToMailingsModelAsync(platform.Value.DailyListEmailsPerTenant, timeProvider.GetUtcNow(), cancellationToken);
    }

    [Authorize(Policy = PolicyNames.SiteRead)]
    public record GetMailingQuery(Guid MailingId) : IRequest<MailingModel>;

    public class GetMailingQueryHandler(ElysianContext context) : IRequestHandler<GetMailingQuery, MailingModel>
    {
        public async Task<MailingModel> Handle(GetMailingQuery request, CancellationToken cancellationToken) =>
            await context.ToMailingModelAsync(await context.MailingAsync(request.MailingId, cancellationToken), cancellationToken);
    }

    /// <summary>The address at the foot of every email to the list</summary>
    [Authorize(Policy = PolicyNames.SiteWrite)]
    public record SaveMailingAddressCommand(string? PostalAddress) : IRequest<MailingsModel>;

    public class SaveMailingAddressCommandValidator : AbstractValidator<SaveMailingAddressCommand>
    {
        public SaveMailingAddressCommandValidator()
        {
            RuleFor(v => v.PostalAddress)
                .Must(a => Mailings.CleanText(a) != null).WithMessage("Enter the address you get mail at.")
                .Must(a => (Mailings.CleanText(a)?.Length ?? 0) <= MailingListSettings.MaxPostalAddressLength).WithMessage($"Keep it to {MailingListSettings.MaxPostalAddressLength} characters or fewer.")
                .Must(a => (Mailings.CleanText(a) ?? string.Empty).Split('\n').Length <= 5).WithMessage("Keep it to five lines or fewer.");
        }
    }

    public class SaveMailingAddressCommandHandler(ElysianContext context, IOptions<PlatformEmailSettings> platform, TimeProvider timeProvider)
        : IRequestHandler<SaveMailingAddressCommand, MailingsModel>
    {
        public async Task<MailingsModel> Handle(SaveMailingAddressCommand request, CancellationToken cancellationToken)
        {
            var settings = await context.SettingsAsync(cancellationToken);
            if (settings == null)
            {
                // A site that never turned its invitation on can still have a list (people it once invited)
                settings = new MailingListSettings { Enabled = false, Heading = MailingListSettings.DefaultHeading, Text = MailingListSettings.DefaultText };
                context.MailingListSettings.Add(settings);
            }
            settings.PostalAddress = Mailings.CleanText(request.PostalAddress);
            await context.SaveChangesAsync(cancellationToken);
            return await context.ToMailingsModelAsync(platform.Value.DailyListEmailsPerTenant, timeProvider.GetUtcNow(), cancellationToken);
        }
    }

    /// <summary>Starts an email to the list, or changes one that hasn't been sent</summary>
    [Authorize(Policy = PolicyNames.SiteWrite)]
    public record SaveMailingCommand(Guid? MailingId, string? Subject, JsonElement? Body, string? ButtonLabel, string? ButtonUrl, Guid? PhotoId = null) : IRequest<MailingModel>
    {
        // What a photographer writes to their list is theirs, not for a log
        public override string ToString() => nameof(SaveMailingCommand);
    }

    public class SaveMailingCommandValidator : AbstractValidator<SaveMailingCommand>
    {
        public SaveMailingCommandValidator()
        {
            RuleFor(v => v.Subject)
                .Must(s => ContractParts.Line(s) != null).WithMessage("Enter a subject.")
                .Must(s => (ContractParts.Line(s)?.Length ?? 0) <= Mailing.MaxSubjectLength).WithMessage($"A subject must be {Mailing.MaxSubjectLength} characters or fewer.");
            RuleFor(v => v.Body).Document(RichTextPreset.Email, Mailings.BodyOptions, whenEmpty: "Write your message.");
            RuleFor(v => v.ButtonLabel)
                .Must(l => (ContractParts.Line(l)?.Length ?? 0) <= Mailing.MaxButtonLabelLength).WithMessage($"A button's words must be {Mailing.MaxButtonLabelLength} characters or fewer.")
                .Must((v, l) => ContractParts.Line(l) != null || string.IsNullOrWhiteSpace(v.ButtonUrl)).WithMessage("Say what the button reads, or clear its link.");
            RuleFor(v => v.ButtonUrl)
                .Must(u => string.IsNullOrWhiteSpace(u) || Mailings.OwnUrl(u) != null).WithMessage("A button's link must be a full address starting with https://")
                .Must((v, u) => !string.IsNullOrWhiteSpace(u) || ContractParts.Line(v.ButtonLabel) == null).WithMessage("Say where the button leads, or clear its words.");
        }
    }

    public class SaveMailingCommandHandler(ElysianContext context, IPhotoStorage? photoStorage = null,
        IMultiTenantContextAccessor<ElysianTenantInfo>? multiTenantContextAccessor = null) : IRequestHandler<SaveMailingCommand, MailingModel>
    {
        /// <summary>
        /// Sets the photo an email shows from the site's own library, or clears it. The address is built
        /// here from the photo's record: the smallest rendition at least <see cref="Mailings.PhotoWidth"/>
        /// wide, or the widest there is.
        /// </summary>
        public static async Task SetPhotoAsync(ElysianContext context, Mailing mailing, Guid? photoId, IPhotoStorage? photoStorage, string? tenantIdentifier, CancellationToken cancellationToken)
        {
            if (photoId == null)
            {
                (mailing.PhotoId, mailing.PhotoUrl, mailing.PhotoAlt) = (null, null, null);
                return;
            }
            var photo = await context.Photos.AsNoTracking().FirstOrDefaultAsync(p => p.PhotoId == photoId && p.Status == PhotoStatus.Ready, cancellationToken);
            var widths = photo?.VariantWidths.Order().ToList() ?? [];
            if (photo == null || photoStorage == null || string.IsNullOrEmpty(tenantIdentifier) || photo.Version <= 0 || widths.Count == 0)
            {
                throw new ConflictException(Mailings.NoPhoto);
            }
            var width = widths.FirstOrDefault(w => w >= Mailings.PhotoWidth, widths[^1]);
            var url = photoStorage.GetPublicUrl(Elysian.Application.Features.Photos.PhotoPaths.Variant(tenantIdentifier, photo.PhotoId, photo.Version, width));
            if (url.Length > Mailing.MaxPhotoUrlLength)
            {
                throw new ConflictException(Mailings.NoPhoto);
            }
            var alt = photo.AltText?.Trim();
            (mailing.PhotoId, mailing.PhotoUrl, mailing.PhotoAlt) = (photo.PhotoId, url, alt is { Length: > Mailing.MaxPhotoAltLength } ? alt[..Mailing.MaxPhotoAltLength] : alt);
        }

        public async Task<MailingModel> Handle(SaveMailingCommand request, CancellationToken cancellationToken)
        {
            var body = RichText.RichText.Parse(request.Body, RichTextPreset.Email, Mailings.BodyOptions).Doc ?? throw new ConflictException("Write your message.");
            Mailing mailing;
            if (request.MailingId is { } id)
            {
                mailing = await context.MailingAsync(id, cancellationToken);
                if (mailing.Status == MailingStatuses.Scheduled)
                {
                    throw new ConflictException(Mailings.IsScheduled);
                }
                if (mailing.Status != MailingStatuses.Draft)
                {
                    throw new ConflictException(Mailings.AlreadySent);
                }
            }
            else
            {
                if (await context.Mailings.CountAsync(cancellationToken) >= Mailing.MaxPerSite)
                {
                    throw new ConflictException(Mailings.TooMany);
                }
                mailing = new Mailing { MailingId = Guid.NewGuid(), Status = MailingStatuses.Draft };
                context.Mailings.Add(mailing);
            }

            mailing.Subject = ContractParts.Line(request.Subject)!;
            mailing.Body = body.Json;
            mailing.ButtonLabel = ContractParts.Line(request.ButtonLabel);
            mailing.ButtonUrl = Mailings.OwnUrl(request.ButtonUrl);
            if (request.PhotoId != mailing.PhotoId)
            {
                await SetPhotoAsync(context, mailing, request.PhotoId, photoStorage, multiTenantContextAccessor?.MultiTenantContext?.TenantInfo?.Identifier, cancellationToken);
            }
            await context.SaveChangesAsync(cancellationToken);
            return await context.ToMailingModelAsync(mailing, cancellationToken);
        }
    }

    /// <summary>
    /// Starts an email to the list about a published blog post: its title as the subject, its summary as
    /// the words, its cover as the photo and a button to the post. A draft: nothing is sent, and the
    /// photographer changes whatever they like before sending it.
    /// </summary>
    [Authorize(Policy = PolicyNames.SiteWrite)]
    public record CreateMailingFromPostCommand(Guid PostId) : IRequest<MailingModel>;

    public class CreateMailingFromPostCommandHandler(ElysianContext context, IMultiTenantContextAccessor<ElysianTenantInfo> multiTenantContextAccessor,
        IPhotoStorage? photoStorage = null) : IRequestHandler<CreateMailingFromPostCommand, MailingModel>
    {
        public async Task<MailingModel> Handle(CreateMailingFromPostCommand request, CancellationToken cancellationToken)
        {
            var post = await context.Posts.AsNoTracking().FirstOrDefaultAsync(p => p.PostId == request.PostId, cancellationToken)
                ?? throw new NotFoundException(Blog.Posts.NotFound);
            if (post.Status != PostStatuses.Published)
            {
                throw new ConflictException(Mailings.PostNotOut);
            }
            if (post.IsSample)
            {
                throw new ConflictException("This is a sample post. Make it your own first: edit it and save.");
            }
            var site = await context.PrimaryUrlAsync(cancellationToken) ?? throw new ConflictException(Mailings.NoSite);
            if (await context.Mailings.CountAsync(cancellationToken) >= Mailing.MaxPerSite)
            {
                throw new ConflictException(Mailings.TooMany);
            }

            var subject = ContractParts.Line(post.Title) ?? "A new post";
            var mailing = new Mailing
            {
                MailingId = Guid.NewGuid(),
                Status = MailingStatuses.Draft,
                PostId = post.PostId,
                Subject = subject.Length > Mailing.MaxSubjectLength ? subject[..Mailing.MaxSubjectLength] : subject,
                Body = RichText.RichText.FromText(Mailings.CleanText(post.Excerpt) ?? $"There is a new post on {multiTenantContextAccessor.SiteName()}: {subject}.")!.Json,
                ButtonLabel = "Read the post",
                ButtonUrl = Mailings.OwnUrl($"{site}/blog/{post.Slug}"),
            };
            if (mailing.ButtonUrl == null)
            {
                mailing.ButtonLabel = null;
            }
            try
            {
                await SaveMailingCommandHandler.SetPhotoAsync(context, mailing, post.CoverPhotoId, photoStorage,
                    multiTenantContextAccessor.MultiTenantContext?.TenantInfo?.Identifier, cancellationToken);
            }
            catch (ConflictException)
            {
                // A cover that can't be shown is no reason not to write the email
            }
            context.Mailings.Add(mailing);
            await context.SaveChangesAsync(cancellationToken);
            return await context.ToMailingModelAsync(mailing, cancellationToken);
        }
    }

    /// <summary>Takes back an email set to go out later. It is a draft again, and nothing was sent.</summary>
    [Authorize(Policy = PolicyNames.SiteWrite)]
    public record CancelMailingScheduleCommand(Guid MailingId) : IRequest<MailingModel>;

    public class CancelMailingScheduleCommandHandler(ElysianContext context) : IRequestHandler<CancelMailingScheduleCommand, MailingModel>
    {
        public async Task<MailingModel> Handle(CancelMailingScheduleCommand request, CancellationToken cancellationToken)
        {
            var mailing = await context.MailingAsync(request.MailingId, cancellationToken);
            if (mailing.Status != MailingStatuses.Scheduled)
            {
                throw new ConflictException(Mailings.NotScheduled);
            }
            mailing.Status = MailingStatuses.Draft;
            mailing.SendAt = null;
            await context.SaveChangesAsync(cancellationToken);
            return await context.ToMailingModelAsync(mailing, cancellationToken);
        }
    }

    /// <summary>Deletes a draft. One that was sent is a record of what people were sent, and stays.</summary>
    [Authorize(Policy = PolicyNames.SiteWrite)]
    public record DeleteMailingCommand(Guid MailingId) : IRequest<MailingsModel>;

    public class DeleteMailingCommandHandler(ElysianContext context, IOptions<PlatformEmailSettings> platform, TimeProvider timeProvider)
        : IRequestHandler<DeleteMailingCommand, MailingsModel>
    {
        public async Task<MailingsModel> Handle(DeleteMailingCommand request, CancellationToken cancellationToken)
        {
            var mailing = await context.MailingAsync(request.MailingId, cancellationToken);
            // One waiting to go out has gone to nobody yet: deleting it is how it is called off for good
            if (mailing.Status is not (MailingStatuses.Draft or MailingStatuses.Scheduled))
            {
                throw new ConflictException(Mailings.AlreadySent);
            }
            context.Mailings.Remove(mailing);
            await context.SaveChangesAsync(cancellationToken);
            return await context.ToMailingsModelAsync(platform.Value.DailyListEmailsPerTenant, timeProvider.GetUtcNow(), cancellationToken);
        }
    }

    /// <summary>Sends the photographer their own copy, to see it as their list will. Nobody else gets it.</summary>
    [Authorize(Policy = PolicyNames.SiteWrite)]
    public record SendMailingTestCommand(Guid MailingId) : IRequest<bool>;

    public class SendMailingTestCommandHandler(ElysianContext context, IEmailService emailService, ITenantSettings<ResendSettings> resendSettings,
        IMultiTenantContextAccessor<ElysianTenantInfo> multiTenantContextAccessor) : IRequestHandler<SendMailingTestCommand, bool>
    {
        public async Task<bool> Handle(SendMailingTestCommand request, CancellationToken cancellationToken)
        {
            var mailing = await context.MailingAsync(request.MailingId, cancellationToken);
            var owner = await context.OwnerAddressAsync(resendSettings.Value, cancellationToken) ?? throw new ConflictException(Mailings.NoOwnerAddress);
            var settings = await context.MailingListSettings.AsNoTracking().FirstOrDefaultAsync(cancellationToken);
            var email = Mailings.Email(mailing, owner, multiTenantContextAccessor.SiteName(), await context.PrimaryUrlOrSampleAsync(cancellationToken),
                settings?.PostalAddress ?? "Your mailing address goes here", null, owner);
            await emailService.SendAsync(email with { Subject = $"[Test] {email.Subject}" }, cancellationToken);
            return true;
        }
    }

    /// <summary>
    /// Sends an email to everyone on the list as it stands now. From here its words are frozen and it can't
    /// be called back; the copies go out a few at a time, and over more than one day for a long list.
    /// </summary>
    [Authorize(Policy = PolicyNames.SiteWrite)]
    /// <param name="SendAt">When to send it, for later. Null, or a time already here, sends it now.</param>
    public record SendMailingCommand(Guid MailingId, DateTimeOffset? SendAt = null) : IRequest<MailingModel>;

    public class SendMailingCommandHandler(ElysianContext context, IOptions<PlatformEmailSettings> platform, IMultiTenantContextAccessor<ElysianTenantInfo> multiTenantContextAccessor,
        TimeProvider timeProvider, ILogger<SendMailingCommandHandler> logger, ITenantJobQueue? queue = null) : IRequestHandler<SendMailingCommand, MailingModel>
    {
        public async Task<MailingModel> Handle(SendMailingCommand request, CancellationToken cancellationToken)
        {
            var mailing = await context.MailingAsync(request.MailingId, cancellationToken);
            // One waiting to go out can be given another time, or sent now
            if (mailing.Status is not (MailingStatuses.Draft or MailingStatuses.Scheduled))
            {
                throw new ConflictException(Mailings.AlreadySent);
            }
            if (platform.Value.DailyListEmailsPerTenant <= 0)
            {
                throw new ConflictException(Mailings.NotToday);
            }
            var settings = await context.MailingListSettings.AsNoTracking().FirstOrDefaultAsync(cancellationToken);
            if (string.IsNullOrWhiteSpace(settings?.PostalAddress))
            {
                throw new ConflictException(Mailings.NoAddress);
            }
            if (await context.PrimaryUrlAsync(cancellationToken) == null)
            {
                throw new ConflictException(Mailings.NoSite);
            }

            var now = timeProvider.GetUtcNow();
            if (request.SendAt is { } sendAt && sendAt > now)
            {
                if (sendAt > now.AddDays(Mailing.MaxDaysAhead))
                {
                    throw new ConflictException(Mailings.BadTime);
                }
                if (!await context.Subscribers.AnyAsync(s => s.Status == SubscriberStatuses.Confirmed, cancellationToken))
                {
                    throw new ConflictException(Mailings.NobodyOnList);
                }
                // Who gets it is whoever is on the list when its time comes, not now
                mailing.Status = MailingStatuses.Scheduled;
                mailing.SendAt = sendAt;
                await context.SaveChangesAsync(cancellationToken);
                return await context.ToMailingModelAsync(mailing, cancellationToken);
            }

            if (await context.StartAsync(mailing, settings!.PostalAddress!, now, cancellationToken) == 0)
            {
                throw new ConflictException(Mailings.NobodyOnList);
            }
            mailing.SendAt = null;
            await context.SaveChangesAsync(cancellationToken);

            try
            {
                if (queue != null)
                {
                    await queue.EnqueueAsync(new TenantJobMessage(multiTenantContextAccessor.MultiTenantContext.TenantInfo!.Identifier!, TenantJobCatalog.MailingSend), cancellationToken);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                // The sweep finds it within a quarter of an hour
                logger.LogWarning(ex, "An email to a mailing list couldn't be queued at once");
            }
            return await context.ToMailingModelAsync(mailing, cancellationToken);
        }
    }

    // ---- The job

    /// <summary>
    /// Sends the next copies of a site's emails to its list: a few each run, no more in a day than the
    /// site's allowance for its list, and never the same copy twice.
    /// </summary>
    public record SendDueMailingsCommand : IRequest<string>;

    public class SendDueMailingsCommandHandler(ElysianContext context, IEmailService emailService, ITenantSettings<ResendSettings> resendSettings,
        IOptions<PlatformEmailSettings> platform, IMultiTenantContextAccessor<ElysianTenantInfo> multiTenantContextAccessor, TimeProvider timeProvider,
        ILogger<SendDueMailingsCommandHandler> logger, ITenantJobQueue? queue = null) : IRequestHandler<SendDueMailingsCommand, string>
    {
        /// <summary>The most copies one run sends: a run stays well inside a job's time</summary>
        public const int BatchSize = 40;

        /// <summary>Between two copies, to stay under what the email provider takes in a second</summary>
        public TimeSpan Pause { get; set; } = TimeSpan.FromMilliseconds(600);

        public async Task<string> Handle(SendDueMailingsCommand request, CancellationToken cancellationToken)
        {
            var now = timeProvider.GetUtcNow();
            await StartDueAsync(now, cancellationToken);

            var mailings = await context.Mailings.Where(m => m.Status == MailingStatuses.Sending).OrderBy(m => m.SendRequestedAt).ToListAsync(cancellationToken);
            if (mailings.Count == 0)
            {
                return "nothing to send";
            }
            var site = await context.PrimaryUrlAsync(cancellationToken);
            if (site == null)
            {
                return "the site has no address";
            }

            var room = Math.Min(BatchSize, platform.Value.DailyListEmailsPerTenant - await context.SentTodayAsync(now, cancellationToken));
            var siteName = multiTenantContextAccessor.SiteName();
            var replyTo = await context.OwnerAddressAsync(resendSettings.Value, cancellationToken);
            var (sent, skipped, failed, stopped) = (0, 0, 0, false);

            foreach (var mailing in mailings)
            {
                var queued = room <= 0 || stopped ? [] : await context.MailingRecipients
                    .Where(r => r.MailingId == mailing.MailingId && r.Status == MailingRecipientStatuses.Queued)
                    .OrderBy(r => r.CreatedAt).ThenBy(r => r.MailingRecipientId).Take(room).ToListAsync(cancellationToken);
                var subscriberIds = queued.Select(r => r.SubscriberId).ToList();
                var subscribers = await context.Subscribers.AsNoTracking().Where(s => subscriberIds.Contains(s.SubscriberId)).ToDictionaryAsync(s => s.SubscriberId, cancellationToken);

                foreach (var recipient in queued)
                {
                    // They left, or were removed, after it was sent and before their copy went out
                    if (!subscribers.TryGetValue(recipient.SubscriberId, out var subscriber) || subscriber.Status != SubscriberStatuses.Confirmed)
                    {
                        recipient.Status = MailingRecipientStatuses.Skipped;
                        await context.SaveChangesAsync(cancellationToken);
                        skipped++;
                        continue;
                    }

                    var token = BookingLinkTokens.New();
                    if (!await ClaimAsync(recipient, BookingLinkTokens.Hash(token), now, cancellationToken))
                    {
                        continue;
                    }

                    try
                    {
                        await emailService.SendAsync(Mailings.Email(mailing, subscriber.Email, siteName, site, mailing.PostalAddress ?? string.Empty, token, replyTo), cancellationToken);
                        sent++;
                        room--;
                    }
                    catch (TooManyRequestsException)
                    {
                        // The site's whole allowance for the day is used: nothing more goes out until tomorrow, and this copy wasn't a try
                        recipient.Status = MailingRecipientStatuses.Queued;
                        recipient.SentAt = null;
                        recipient.Attempts--;
                        await context.SaveChangesAsync(cancellationToken);
                        stopped = true;
                        break;
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
                    {
                        logger.LogWarning(ex, "A copy of an email to a mailing list couldn't be sent (try {Attempt})", recipient.Attempts);
                        recipient.Status = recipient.Attempts >= MailingRecipient.MaxAttempts ? MailingRecipientStatuses.Failed : MailingRecipientStatuses.Queued;
                        recipient.SentAt = null;
                        await context.SaveChangesAsync(cancellationToken);
                        failed++;
                    }

                    if (Pause > TimeSpan.Zero)
                    {
                        await Task.Delay(Pause, cancellationToken);
                    }
                }

                if (!await context.MailingRecipients.AnyAsync(r => r.MailingId == mailing.MailingId && r.Status == MailingRecipientStatuses.Queued, cancellationToken))
                {
                    mailing.Status = MailingStatuses.Sent;
                    mailing.FinishedAt = timeProvider.GetUtcNow();
                    await context.SaveChangesAsync(cancellationToken);
                }
            }

            // More to send and room left today: the next few go out now, not at the next sweep
            var more = !stopped && room > 0 && sent > 0 && await context.Mailings.AnyAsync(m => m.Status == MailingStatuses.Sending, cancellationToken);
            if (more && queue != null)
            {
                try
                {
                    await queue.EnqueueAsync(new TenantJobMessage(multiTenantContextAccessor.MultiTenantContext.TenantInfo!.Identifier!, TenantJobCatalog.MailingSend), cancellationToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
                {
                    logger.LogWarning(ex, "The next copies of an email to a mailing list couldn't be queued; the sweep will");
                }
            }
            return $"sent {sent}, skipped {skipped}, failed {failed}{(stopped ? ", stopped for today" : string.Empty)}";
        }

        /// <summary>
        /// Starts the emails set to go out later whose time has come. One that can't go out (the address
        /// was cleared, or everyone left) is a draft again, so the photographer finds it unsent.
        /// </summary>
        private async Task StartDueAsync(DateTimeOffset now, CancellationToken cancellationToken)
        {
            var due = await context.Mailings.Where(m => m.Status == MailingStatuses.Scheduled && m.SendAt <= now).ToListAsync(cancellationToken);
            if (due.Count == 0)
            {
                return;
            }
            var address = (await context.MailingListSettings.AsNoTracking().FirstOrDefaultAsync(cancellationToken))?.PostalAddress;
            foreach (var mailing in due)
            {
                if (string.IsNullOrWhiteSpace(address) || await context.StartAsync(mailing, address, now, cancellationToken) == 0)
                {
                    logger.LogWarning("An email set to go out to a mailing list couldn't: there is no postal address, or nobody is on the list");
                    mailing.Status = MailingStatuses.Draft;
                }
                mailing.SendAt = null;
                await context.SaveChangesAsync(cancellationToken);
            }
        }

        /// <summary>
        /// Takes a copy for sending: it reads as sent from this moment, so two runs at once, or a run that
        /// dies half way, can never send it twice. A copy lost that way is not sent at all.
        /// </summary>
        private async Task<bool> ClaimAsync(MailingRecipient recipient, string tokenHash, DateTimeOffset now, CancellationToken cancellationToken)
        {
            if (context.Database.IsRelational())
            {
                var claimed = await context.MailingRecipients
                    .Where(r => r.MailingRecipientId == recipient.MailingRecipientId && r.Status == MailingRecipientStatuses.Queued)
                    .ExecuteUpdateAsync(set => set.SetProperty(r => r.Status, MailingRecipientStatuses.Sent).SetProperty(r => r.SentAt, now)
                        .SetProperty(r => r.TokenHash, tokenHash).SetProperty(r => r.Attempts, r => r.Attempts + 1), cancellationToken);
                if (claimed == 0)
                {
                    return false;
                }
                await context.Entry(recipient).ReloadAsync(cancellationToken);
                return true;
            }
            // The in-memory database tests run on has no conditional update; nothing is concurrent there
            if (recipient.Status != MailingRecipientStatuses.Queued)
            {
                return false;
            }
            recipient.Status = MailingRecipientStatuses.Sent;
            recipient.SentAt = now;
            recipient.TokenHash = tokenHash;
            recipient.Attempts++;
            await context.SaveChangesAsync(cancellationToken);
            return true;
        }
    }

    /// <summary>
    /// The sweep, run every quarter of an hour outside any tenant: queues the sending job for each site
    /// with an email to its list still going out. A site with none is never queued.
    /// </summary>
    public record EnqueueDueMailingsCommand : IRequest<EnqueueTenantJobsResult>;

    public class EnqueueDueMailingsCommandHandler(PlatformContext platform, ITenantJobQueue queue, ILogger<EnqueueDueMailingsCommandHandler> logger,
        TimeProvider? timeProvider = null) : IRequestHandler<EnqueueDueMailingsCommand, EnqueueTenantJobsResult>
    {
        public async Task<EnqueueTenantJobsResult> Handle(EnqueueDueMailingsCommand request, CancellationToken cancellationToken)
        {
            var now = (timeProvider ?? TimeProvider.System).GetUtcNow();
            var tenantIds = await platform.Mailings.AsNoTracking()
                .Where(m => m.Status == MailingStatuses.Sending || (m.Status == MailingStatuses.Scheduled && m.SendAt <= now))
                .Select(m => m.TenantId).Distinct().ToListAsync(cancellationToken);
            if (tenantIds.Count == 0)
            {
                return new EnqueueTenantJobsResult(0, 0);
            }
            var identifiers = await platform.Tenants.AsNoTracking().Where(t => tenantIds.Contains(t.Id!)).Select(t => t.Identifier).ToListAsync(cancellationToken);

            var (queued, failed) = (0, 0);
            foreach (var identifier in identifiers.Where(i => !string.IsNullOrEmpty(i)))
            {
                try
                {
                    await queue.EnqueueAsync(new TenantJobMessage(identifier!, TenantJobCatalog.MailingSend), cancellationToken);
                    queued++;
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
                {
                    failed++;
                    logger.LogError(ex, "Couldn't queue {Job} for {Tenant}", TenantJobCatalog.MailingSend, identifier);
                }
            }
            return new EnqueueTenantJobsResult(queued, failed);
        }
    }
}
