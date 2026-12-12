using System.Net;
using Elysian.Application.Behaviors;
using Elysian.Application.Exceptions;
using Elysian.Application.Features.Contracts;
using Elysian.Application.Features.Payments;
using Elysian.Application.Features.Platform;
using Elysian.Application.Features.Platform.Commands;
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
        DateTimeOffset? SendRequestedAt, DateTimeOffset? FinishedAt, DateTimeOffset ModifiedAt);

    public sealed record MailingModel(Guid MailingId, string Subject, string Body, string? ButtonLabel, string? ButtonUrl, string Status, int Recipients, int Sent,
        int Waiting, int Failed, DateTimeOffset? SendRequestedAt, DateTimeOffset? FinishedAt, DateTimeOffset ModifiedAt);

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

        /// <summary>Where the "leave the list" button of a mail app posts: the token is in the path, and it only ever takes that one person off</summary>
        public const string OneClickPath = "/api/subscribe/leave/";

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
                    counts.Of(m.MailingId, MailingRecipientStatuses.Queued), counts.Of(m.MailingId, MailingRecipientStatuses.Failed), m.SendRequestedAt, m.FinishedAt, m.ModifiedAt))],
                await context.Subscribers.CountAsync(s => s.Status == SubscriberStatuses.Confirmed, cancellationToken),
                Math.Max(0, dailyLimit), await context.SentTodayAsync(now, cancellationToken), settings?.PostalAddress,
                await context.PrimaryUrlAsync(cancellationToken) != null);
        }

        public static async Task<MailingModel> ToMailingModelAsync(this ElysianContext context, Mailing mailing, CancellationToken cancellationToken)
        {
            var counts = (await context.CountsAsync(cancellationToken));
            return new MailingModel(mailing.MailingId, mailing.Subject, mailing.Body, mailing.ButtonLabel, mailing.ButtonUrl, mailing.Status, mailing.Recipients,
                counts.Of(mailing.MailingId, MailingRecipientStatuses.Sent), counts.Of(mailing.MailingId, MailingRecipientStatuses.Queued),
                counts.Of(mailing.MailingId, MailingRecipientStatuses.Failed), mailing.SendRequestedAt, mailing.FinishedAt, mailing.ModifiedAt);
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

            var html = $"""<div style="{font} white-space: pre-wrap;">{Encode(mailing.Body)}</div>"""
                + (mailing.ButtonLabel == null || mailing.ButtonUrl == null ? string.Empty
                    : $"""<p style="{font}"><a href="{Encode(mailing.ButtonUrl)}" style="display: inline-block; padding: 10px 18px; background: #222222; color: #ffffff; text-decoration: none; border-radius: 4px;">{Encode(mailing.ButtonLabel)}</a></p>""")
                + $"""<hr style="border: 0; border-top: 1px solid #dddddd; margin: 28px 0 12px;"><p style="{small}">{Encode(why)} <a href="{Encode(leave)}" style="color: #666666;">Leave the list</a></p><p style="{small}">{Encode(siteName)} · {Encode(address)}</p>""";
            var text = mailing.Body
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
    public record SaveMailingCommand(Guid? MailingId, string? Subject, string? Body, string? ButtonLabel, string? ButtonUrl) : IRequest<MailingModel>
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
            RuleFor(v => v.Body)
                .Must(b => Mailings.CleanText(b) != null).WithMessage("Write your message.")
                .Must(b => (Mailings.CleanText(b)?.Length ?? 0) <= Mailing.MaxBodyLength).WithMessage($"Keep your message to {Mailing.MaxBodyLength:N0} characters or fewer.");
            RuleFor(v => v.ButtonLabel)
                .Must(l => (ContractParts.Line(l)?.Length ?? 0) <= Mailing.MaxButtonLabelLength).WithMessage($"A button's words must be {Mailing.MaxButtonLabelLength} characters or fewer.")
                .Must((v, l) => ContractParts.Line(l) != null || string.IsNullOrWhiteSpace(v.ButtonUrl)).WithMessage("Say what the button reads, or clear its link.");
            RuleFor(v => v.ButtonUrl)
                .Must(u => string.IsNullOrWhiteSpace(u) || Mailings.CleanUrl(u) != null).WithMessage("A button's link must be a full address starting with https://")
                .Must((v, u) => !string.IsNullOrWhiteSpace(u) || ContractParts.Line(v.ButtonLabel) == null).WithMessage("Say where the button leads, or clear its words.");
        }
    }

    public class SaveMailingCommandHandler(ElysianContext context) : IRequestHandler<SaveMailingCommand, MailingModel>
    {
        public async Task<MailingModel> Handle(SaveMailingCommand request, CancellationToken cancellationToken)
        {
            Mailing mailing;
            if (request.MailingId is { } id)
            {
                mailing = await context.MailingAsync(id, cancellationToken);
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
            mailing.Body = Mailings.CleanText(request.Body)!;
            mailing.ButtonLabel = ContractParts.Line(request.ButtonLabel);
            mailing.ButtonUrl = Mailings.CleanUrl(request.ButtonUrl);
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
            if (mailing.Status != MailingStatuses.Draft)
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
    public record SendMailingCommand(Guid MailingId) : IRequest<MailingModel>;

    public class SendMailingCommandHandler(ElysianContext context, IOptions<PlatformEmailSettings> platform, IMultiTenantContextAccessor<ElysianTenantInfo> multiTenantContextAccessor,
        TimeProvider timeProvider, ILogger<SendMailingCommandHandler> logger, ITenantJobQueue? queue = null) : IRequestHandler<SendMailingCommand, MailingModel>
    {
        public async Task<MailingModel> Handle(SendMailingCommand request, CancellationToken cancellationToken)
        {
            var mailing = await context.MailingAsync(request.MailingId, cancellationToken);
            if (mailing.Status != MailingStatuses.Draft)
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

            // Only people who pressed the button in the email sent to their address. Never one who left.
            var subscriberIds = await context.Subscribers.AsNoTracking().Where(s => s.Status == SubscriberStatuses.Confirmed)
                .OrderBy(s => s.ConfirmedAt).Select(s => s.SubscriberId).ToListAsync(cancellationToken);
            if (subscriberIds.Count == 0)
            {
                throw new ConflictException(Mailings.NobodyOnList);
            }

            var now = timeProvider.GetUtcNow();
            mailing.Status = MailingStatuses.Sending;
            mailing.SendRequestedAt = now;
            mailing.Recipients = subscriberIds.Count;
            mailing.PostalAddress = settings!.PostalAddress;
            foreach (var subscriberId in subscriberIds)
            {
                context.MailingRecipients.Add(new MailingRecipient
                {
                    MailingRecipientId = Guid.NewGuid(), MailingId = mailing.MailingId, SubscriberId = subscriberId, Status = MailingRecipientStatuses.Queued,
                    // Replaced by the hash of the token in their copy at the moment it goes out
                    TokenHash = BookingLinkTokens.Hash(BookingLinkTokens.New()),
                });
            }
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

            var now = timeProvider.GetUtcNow();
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

    public class EnqueueDueMailingsCommandHandler(PlatformContext platform, ITenantJobQueue queue, ILogger<EnqueueDueMailingsCommandHandler> logger)
        : IRequestHandler<EnqueueDueMailingsCommand, EnqueueTenantJobsResult>
    {
        public async Task<EnqueueTenantJobsResult> Handle(EnqueueDueMailingsCommand request, CancellationToken cancellationToken)
        {
            var tenantIds = await platform.Mailings.AsNoTracking().Where(m => m.Status == MailingStatuses.Sending).Select(m => m.TenantId).Distinct().ToListAsync(cancellationToken);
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
