using System.Text.Json;
using Elysian.Application.Exceptions;
using Elysian.Application.Features.ClientGalleries.Models;
using Elysian.Application.Features.ClientGalleries.Queries;
using Elysian.Domain.Constants;
using Elysian.Domain.Data;
using Elysian.Domain.Security;
using Elysian.Infrastructure.Context;
using Elysian.Infrastructure.Settings;
using FluentValidation;
using FluentValidation.Results;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Elysian.Application.Features.ClientGalleries.Commands
{
    /// <summary>
    /// Saves the site's own wording for one kind of client-gallery email. Every gallery of the site uses it
    /// from then on; emails already scheduled keep the wording they were written with.
    /// </summary>
    /// <param name="Kind">"invitation", "verification", "download-ready" or "reminder"</param>
    [Authorize(Policy = PolicyNames.DeliveryWrite)]
    /// <param name="Message">The wording as a document (the "email" kind of formatted words, with this kind's tags); words sent as a string are read as paragraphs</param>
    public record SaveClientGalleryMailTemplateCommand(string? Kind, string? Subject, JsonElement? Message) : IRequest<ClientGalleryMailTemplateModel>;

    public class SaveClientGalleryMailTemplateCommandValidator : AbstractValidator<SaveClientGalleryMailTemplateCommand>
    {
        public SaveClientGalleryMailTemplateCommandValidator()
        {
            ClientGalleryMail.KindRule(RuleFor(v => v.Kind));

            // Each problem under the field it is about, in the words the admin app's own check uses
            RuleFor(v => v).Custom((command, context) =>
            {
                var kind = ClientGalleryMail.Kind(command.Kind);
                if (!ClientGalleryEmails.IsKind(kind))
                {
                    return;
                }
                foreach (var (field, message) in ClientGalleryEmails.Problems(kind, command.Subject, command.Message))
                {
                    context.AddFailure(new ValidationFailure(field, message));
                }
            });
        }
    }

    public class SaveClientGalleryMailTemplateCommandHandler(ElysianContext context)
        : IRequestHandler<SaveClientGalleryMailTemplateCommand, ClientGalleryMailTemplateModel>
    {
        public async Task<ClientGalleryMailTemplateModel> Handle(SaveClientGalleryMailTemplateCommand request, CancellationToken cancellationToken)
        {
            var kind = ClientGalleryMail.Kind(request.Kind);
            var message = ClientGalleryEmails.Document(kind, request.Message) ?? throw new ConflictException("Write a message.");
            var wording = ClientGalleryEmails.Clean(request.Subject!, message.Json);

            var row = await context.ClientGalleryEmailTemplates.FirstOrDefaultAsync(t => t.Kind == kind, cancellationToken);
            if (row == null)
            {
                context.ClientGalleryEmailTemplates.Add(row = new ClientGalleryEmailTemplate { Kind = kind });
            }
            row.Subject = wording.Subject;
            row.Message = wording.Message;
            await context.SaveChangesAsync(cancellationToken);

            return ClientGalleryMail.ToModel(kind, row);
        }
    }

    /// <summary>
    /// Goes back to the standard wording for one kind of email. The site's own wording for it is deleted for good.
    /// </summary>
    [Authorize(Policy = PolicyNames.DeliveryWrite)]
    public record ResetClientGalleryMailTemplateCommand(string? Kind) : IRequest<ClientGalleryMailTemplateModel>;

    public class ResetClientGalleryMailTemplateCommandValidator : AbstractValidator<ResetClientGalleryMailTemplateCommand>
    {
        public ResetClientGalleryMailTemplateCommandValidator() => ClientGalleryMail.KindRule(RuleFor(v => v.Kind));
    }

    public class ResetClientGalleryMailTemplateCommandHandler(ElysianContext context)
        : IRequestHandler<ResetClientGalleryMailTemplateCommand, ClientGalleryMailTemplateModel>
    {
        public async Task<ClientGalleryMailTemplateModel> Handle(ResetClientGalleryMailTemplateCommand request, CancellationToken cancellationToken)
        {
            var kind = ClientGalleryMail.Kind(request.Kind);

            // Removed outright, not marked deleted: one row per site and kind is all the table may hold, and
            // a marked row would stand in the way of the next save
            var rows = await context.ClientGalleryEmailTemplates.Where(t => t.Kind == kind).ToListAsync(cancellationToken);
            context.ClientGalleryEmailTemplates.RemoveRange(rows);
            await context.SaveChangesAsync(cancellationToken);

            return ClientGalleryMail.ToModel(kind, null);
        }
    }

    /// <summary>
    /// Invites contacts of a gallery by email: now, or at a time to come.
    ///
    /// Now, it is all or nothing against the day's share: with more people than invitations may still use
    /// today, nobody is sent anything and the answer says how many could go. Otherwise they go one after
    /// another, no faster than the provider takes them, and each has its own outcome.
    ///
    /// Later, a row is kept for each person and nothing is counted until it goes.
    /// </summary>
    /// <param name="ContactIds">1 to <see cref="ClientGallerySettings.MaxInvitationRecipients"/> contacts of this gallery</param>
    /// <param name="Subject">Left out: the site's wording</param>
    /// <param name="Message">A document, or words as a string. Left out: the site's wording</param>
    /// <param name="SendAt">Left out: now. Otherwise from 5 minutes to 90 days ahead, and before the gallery expires.</param>
    [Authorize(Policy = PolicyNames.DeliveryWrite)]
    public record SendClientGalleryInvitationsCommand(Guid GalleryId, IReadOnlyList<Guid>? ContactIds, string? Subject = null, JsonElement? Message = null,
        DateTimeOffset? SendAt = null) : IRequest<ClientGalleryInvitationsResult>;

    public class SendClientGalleryInvitationsCommandValidator : AbstractValidator<SendClientGalleryInvitationsCommand>
    {
        public SendClientGalleryInvitationsCommandValidator()
        {
            RuleFor(v => v.ContactIds)
                .Must(ids => ids is { Count: > 0 }).WithMessage("Choose at least one person to invite.")
                .Must(ids => ids == null || ids.Count <= ClientGalleryContact.MaxPerGallery).WithMessage("That is too many people for one send.")
                .Must(ids => ids == null || (ids.Distinct().Count() == ids.Count && !ids.Contains(Guid.Empty))).WithMessage("Each person can be chosen once.");

            RuleFor(v => v).Custom((command, context) =>
            {
                // Wording typed for this one send is held to the same rules as the site's own
                var standard = ClientGalleryEmails.Default(ClientGalleryEmailKinds.Invitation);
                foreach (var (field, message) in ClientGalleryEmails.Problems(ClientGalleryEmailKinds.Invitation,
                    command.Subject ?? standard.Subject, command.Message, messageGiven: ClientGalleryMail.Given(command.Message)))
                {
                    context.AddFailure(new ValidationFailure(field, message));
                }
            });
        }
    }

    public class SendClientGalleryInvitationsCommandHandler(ElysianContext context, ClientGalleryMailer mailer, ClientGalleryVisitors visitors,
        IOptions<ClientGallerySettings> settings, TimeProvider timeProvider)
        : IRequestHandler<SendClientGalleryInvitationsCommand, ClientGalleryInvitationsResult>
    {
        public const string NotPublished = "Publish the gallery first.";
        public const string Expired = "This gallery has expired. Give it a later expiry date in Settings first.";

        public static readonly TimeSpan SoonestLater = TimeSpan.FromMinutes(5);
        public static readonly TimeSpan FarthestLater = TimeSpan.FromDays(90);

        public async Task<ClientGalleryInvitationsResult> Handle(SendClientGalleryInvitationsCommand request, CancellationToken cancellationToken)
        {
            var gallery = await context.RequireGalleryAsync(request.GalleryId, cancellationToken);
            var now = timeProvider.GetUtcNow();
            var ids = request.ContactIds!;

            var most = Math.Max(1, settings.Value.MaxInvitationRecipients);
            if (ids.Count > most)
            {
                throw Invalid("contactIds", $"You can invite {most} people at a time. Take some off and send to the rest afterwards.");
            }

            // Every one of them a contact of this gallery, or nothing happens
            var found = await context.ClientGalleryContacts.Where(c => c.GalleryId == gallery.GalleryId && ids.Contains(c.ContactId)).ToListAsync(cancellationToken);
            if (found.Count != ids.Count)
            {
                throw new NotFoundException(ClientGalleryPeople.NoContact);
            }
            var contacts = ids.Select(id => found.First(c => c.ContactId == id)).ToList();

            if (gallery.Status != ClientGalleryStatus.Published)
            {
                throw new ConflictException(NotPublished);
            }
            if (ClientGalleryAccess.IsExpired(gallery, now))
            {
                throw new ConflictException(Expired);
            }

            if (request.SendAt is DateTimeOffset sendAt)
            {
                if (sendAt < now + SoonestLater)
                {
                    throw Invalid("sendAt", "Choose a time at least 5 minutes from now.");
                }
                if (sendAt > now + FarthestLater)
                {
                    throw Invalid("sendAt", "Choose a time within the next 90 days.");
                }
                if (gallery.ExpiresAt != null && sendAt >= gallery.ExpiresAt)
                {
                    throw Invalid("sendAt", "The gallery will have expired by then. Choose an earlier time, or move the expiry in Settings.");
                }
            }

            var site = await mailer.SiteAsync(cancellationToken);
            if (site.Url == null)
            {
                throw new ConflictException(ClientGalleryMailer.NoAddress);
            }

            // The wording as written, tags and all: typed for this send, or the site's own as it is now
            var standard = await mailer.WordingAsync(ClientGalleryEmailKinds.Invitation, cancellationToken);
            var typed = ClientGalleryMail.Given(request.Message)
                ? ClientGalleryEmails.Document(ClientGalleryEmailKinds.Invitation, request.Message)?.Json ?? throw Invalid("message", "Write a message.")
                : null;
            var wording = ClientGalleryEmails.Clean(request.Subject ?? standard.Subject, typed ?? standard.Message);

            if (request.SendAt is DateTimeOffset dueAt)
            {
                // Nothing is counted until it goes: the day it is due has its own share
                var scheduled = contacts.Select(contact => new ClientGalleryEmail
                {
                    EmailId = Guid.NewGuid(),
                    GalleryId = gallery.GalleryId,
                    Kind = ClientGalleryEmailKinds.Invitation,
                    ToEmail = contact.Email,
                    ToName = contact.Name,
                    ContactId = contact.ContactId,
                    Subject = wording.Subject,
                    Message = wording.Message,
                    Status = ClientGalleryEmailStatuses.Scheduled,
                    DueAt = dueAt.ToUniversalTime(),
                }).ToList();
                context.ClientGalleryEmails.AddRange(scheduled);
                await context.SaveChangesAsync(cancellationToken);

                return new ClientGalleryInvitationsResult(
                    [.. scheduled.Select(e => new ClientGalleryInvitationModel(e.EmailId, e.ContactId!.Value, e.ToEmail, e.Status))],
                    (await mailer.QuotaAsync(cancellationToken)).LeftToday);
            }

            // All or nothing: nobody is left wondering why half the family got theirs
            var quota = await mailer.QuotaAsync(cancellationToken);
            if (contacts.Count > quota.LeftForInvitations)
            {
                return new ClientGalleryInvitationsResult(null, quota.LeftToday, quota.LeftForInvitations, quota.ResetsAt);
            }

            var sent = new List<ClientGalleryInvitationModel>();
            foreach (var contact in contacts)
            {
                if (sent.Count > 0)
                {
                    await mailer.Wait(ClientGalleryMailer.Pace, cancellationToken);
                }
                var row = await mailer.WriteAsync(gallery.GalleryId, ClientGalleryEmailKinds.Invitation, contact.Email, contact.Name, wording.Subject, wording.Message,
                    contactId: contact.ContactId, cancellationToken: cancellationToken);
                var result = await mailer.SendInvitationAsync(row, gallery, contact.Name, cancellationToken);
                sent.Add(new ClientGalleryInvitationModel(row.EmailId, contact.ContactId, contact.Email, result.Status));
            }

            // One line in the feed per send, with how many people it reached
            var reached = sent.Count(s => s.Status == ClientGalleryEmailStatuses.Sent);
            if (reached > 0)
            {
                visitors.AddActivity(gallery.GalleryId, ClientGalleryActivityKinds.Invited, null, null, new { count = reached }, now);
                await context.SaveChangesAsync(cancellationToken);
            }

            return new ClientGalleryInvitationsResult(sent, (await mailer.QuotaAsync(cancellationToken)).LeftToday);
        }

        private static CustomValidationException Invalid(string field, string message) => new([new ValidationFailure(field, message)]);
    }

    /// <summary>
    /// Cancels an email that is waiting for its time. One that has gone, or is going, can't be called back.
    /// </summary>
    [Authorize(Policy = PolicyNames.DeliveryWrite)]
    public record CancelClientGalleryEmailCommand(Guid GalleryId, Guid EmailId) : IRequest<ClientGalleryEmailItemModel>;

    public class CancelClientGalleryEmailCommandHandler(ElysianContext context) : IRequestHandler<CancelClientGalleryEmailCommand, ClientGalleryEmailItemModel>
    {
        public const string NotScheduled = "This email is not waiting to be sent, so there is nothing to cancel.";

        public async Task<ClientGalleryEmailItemModel> Handle(CancelClientGalleryEmailCommand request, CancellationToken cancellationToken)
        {
            var gallery = await context.RequireGalleryAsync(request.GalleryId, cancellationToken);
            var email = await context.ClientGalleryEmails.FirstOrDefaultAsync(e => e.EmailId == request.EmailId && e.GalleryId == gallery.GalleryId, cancellationToken)
                ?? throw new NotFoundException(ClientGalleryMail.NoEmail);

            if (email.Status != ClientGalleryEmailStatuses.Scheduled)
            {
                throw new ConflictException(NotScheduled);
            }

            if (context.Database.IsRelational())
            {
                // Only if it is still waiting at this very moment: the job that sends due emails takes a row
                // the same way, so exactly one of the two gets it
                var cancelled = await context.ClientGalleryEmails
                    .Where(e => e.EmailId == email.EmailId && e.Status == ClientGalleryEmailStatuses.Scheduled)
                    .ExecuteUpdateAsync(set => set.SetProperty(e => e.Status, ClientGalleryEmailStatuses.Cancelled), cancellationToken);
                if (cancelled == 0)
                {
                    throw new ConflictException(NotScheduled);
                }
                await context.Entry(email).ReloadAsync(cancellationToken);
            }
            else
            {
                email.Status = ClientGalleryEmailStatuses.Cancelled;
                await context.SaveChangesAsync(cancellationToken);
            }
            return email.ToModel();
        }
    }

    /// <summary>
    /// Sends the client-gallery emails of the current site whose time has come: invitations scheduled for
    /// now or earlier, and the reminders the reminder job wrote, oldest first, a few at a time. Run every
    /// quarter of an hour for each site with the module (<see cref="Platform.TenantJobCatalog.DeliveryMail"/>).
    /// Safe to run twice: a row is taken before it is sent, and only one run can take it. A run that stops
    /// after taking a row leaves it "failed", and it is never sent again: at most once, on purpose.
    ///
    /// An invitation or a reminder the day's share has no room for waits for the next UTC day, and after three
    /// such days is given up as refused. One whose gallery is no longer open, or whose contact is gone, is
    /// cancelled; so is a reminder whose gallery now closes on another date (that date gets its own) or has
    /// reminders switched off.
    ///
    /// It also sends any "your download is ready" email whose ZIP is finished but whose own message never
    /// arrived, so a lost queue message costs a few minutes, not the email.
    /// </summary>
    public record SendDueClientGalleryEmailsCommand : IRequest<string>;

    public class SendDueClientGalleryEmailsCommandHandler(ElysianContext context, ClientGalleryMailer mailer, ClientGalleryVisitors visitors,
        TimeProvider timeProvider, ILogger<SendDueClientGalleryEmailsCommandHandler> logger, ClientGalleryArchiveJobs? archives = null)
        : IRequestHandler<SendDueClientGalleryEmailsCommand, string>
    {
        /// <summary>The most sent in one run; the rest wait for the next, a quarter of an hour on</summary>
        public const int BatchSize = 25;

        /// <summary>Days running an invitation may find the share used up before it is given up</summary>
        public const int MaxDaysRefused = 3;

        public const string GaveUp = "Today's email limit was reached three days running, so this was not sent.";

        public const string ContactGone = "The contact was removed before this was due.";
        public const string NotOpen = "The gallery was no longer open when this was due.";
        public const string DateChanged = "The gallery's closing date changed.";
        public const string RemindersOff = "Reminders were switched off for this gallery.";

        public async Task<string> Handle(SendDueClientGalleryEmailsCommand request, CancellationToken cancellationToken)
        {
            var now = timeProvider.GetUtcNow();
            var due = await context.ClientGalleryEmails
                .Where(e => e.Status == ClientGalleryEmailStatuses.Scheduled && e.DueAt != null && e.DueAt <= now)
                .OrderBy(e => e.DueAt).ThenBy(e => e.CreatedAt)
                .Take(BatchSize)
                .ToListAsync(cancellationToken);

            var galleryIds = due.Where(e => e.GalleryId != null).Select(e => e.GalleryId!.Value).Distinct().ToList();
            var galleries = galleryIds.Count == 0
                ? []
                : await context.ClientGalleries.AsNoTracking().Where(g => galleryIds.Contains(g.GalleryId)).ToDictionaryAsync(g => g.GalleryId, cancellationToken);
            var contactIds = due.Where(e => e.ContactId != null).Select(e => e.ContactId!.Value).Distinct().ToList();
            var contacts = contactIds.Count == 0
                ? []
                : await context.ClientGalleryContacts.AsNoTracking().Where(c => contactIds.Contains(c.ContactId)).ToDictionaryAsync(c => c.ContactId, cancellationToken);

            var (sent, waiting, cancelled, failed) = (0, 0, 0, 0);
            var invited = new Dictionary<Guid, int>();
            var reminded = new Dictionary<Guid, int>();
            var full = false;
            foreach (var row in due)
            {
                var gallery = row.GalleryId is Guid galleryId ? galleries.GetValueOrDefault(galleryId) : null;
                var contact = row.ContactId is Guid contactId ? contacts.GetValueOrDefault(contactId) : null;

                // Taken first: a second run, or a cancel pressed at the same moment, finds it gone
                if (!await mailer.ClaimAsync(row, ClientGalleryEmailStatuses.Scheduled, cancellationToken))
                {
                    continue;
                }
                var written = new ClientGalleryEmailWording(row.Subject, row.Message ?? string.Empty);

                if (WhyNot(row, gallery, contact, now) is { } why)
                {
                    await mailer.CloseAsync(row, ClientGalleryEmailStatuses.Cancelled, null, why, cancellationToken);
                    cancelled++;
                    continue;
                }

                // The share is asked each time: a code or a "download ready" may have gone out in between
                if (full || (await mailer.QuotaAsync(cancellationToken)).LeftForInvitations <= 0)
                {
                    full = true;
                    waiting += await WaitOrGiveUpAsync(row, written, now, cancellationToken);
                    continue;
                }

                if (sent > 0)
                {
                    await mailer.Wait(ClientGalleryMailer.Pace, cancellationToken);
                }
                // To the contact as they are now: an address corrected since it was scheduled is the one used
                row.ToEmail = contact!.Email;
                row.ToName = contact.Name;
                var reminder = row.Kind == ClientGalleryEmailKinds.Reminder;
                var result = reminder
                    ? await mailer.SendReminderAsync(row, gallery!, contact.Name, cancellationToken)
                    : await mailer.SendInvitationAsync(row, gallery!, contact.Name, cancellationToken);
                if (result.Status == ClientGalleryEmailStatuses.Refused)
                {
                    // The site's own limit, or the provider's: everything else due today would meet the same
                    full = true;
                    row.Attempts--;
                    waiting += await WaitOrGiveUpAsync(row, written, now, cancellationToken);
                }
                else if (result.Sent)
                {
                    sent++;
                    var reached = reminder ? reminded : invited;
                    reached[gallery!.GalleryId] = reached.GetValueOrDefault(gallery.GalleryId) + 1;
                }
                else
                {
                    failed++;
                }
            }

            // One line in each gallery's feed per run and kind, with how many people it reached
            foreach (var (galleryId, count) in invited)
            {
                visitors.AddActivity(galleryId, ClientGalleryActivityKinds.Invited, null, null, new { count }, now);
            }
            foreach (var (galleryId, count) in reminded)
            {
                visitors.AddActivity(galleryId, ClientGalleryActivityKinds.Reminded, null, null, new { count }, now);
            }
            await context.SaveChangesAsync(cancellationToken);

            var ready = archives == null ? 0 : await archives.SendWaitingAsync(cancellationToken);
            if (sent + waiting + cancelled + failed + ready > 0)
            {
                logger.LogInformation("Client-gallery email: sent {Sent}, waiting for tomorrow {Waiting}, cancelled {Cancelled}, failed {Failed}, download-ready {Ready}",
                    sent, waiting, cancelled, failed, ready);
            }
            return $"Sent {sent}, waiting {waiting}, cancelled {cancelled}, failed {failed}, download-ready {ready}";
        }

        /// <summary>
        /// Why a scheduled email whose time has come must not go, in the words the email log shows; null when it
        /// may. Only invitations and reminders are ever scheduled; anything else is cancelled.
        /// </summary>
        public static string? WhyNot(ClientGalleryEmail row, ClientGallery? gallery, ClientGalleryContact? contact, DateTimeOffset now)
        {
            if (contact == null)
            {
                return ContactGone;
            }
            if (row.Kind is not (ClientGalleryEmailKinds.Invitation or ClientGalleryEmailKinds.Reminder) || gallery == null
                || contact.GalleryId != gallery.GalleryId || gallery.Status != ClientGalleryStatus.Published || ClientGalleryAccess.IsExpired(gallery, now))
            {
                return NotOpen;
            }
            if (row.Kind == ClientGalleryEmailKinds.Reminder)
            {
                // A date that was moved has its own reminder, in its own window
                if (row.ReminderFor == null || gallery.ExpiresAt != row.ReminderFor)
                {
                    return DateChanged;
                }
                if (!gallery.Reminder.Enabled)
                {
                    return RemindersOff;
                }
            }
            return null;
        }

        /// <summary>
        /// Puts an invitation or a reminder back to wait for the next UTC day, as it was written, or gives it up
        /// when this was its third day without room
        /// </summary>
        /// <returns>1 when it waits, 0 when it was given up</returns>
        private async Task<int> WaitOrGiveUpAsync(ClientGalleryEmail row, ClientGalleryEmailWording written, DateTimeOffset now, CancellationToken cancellationToken)
        {
            row.Attempts++;
            row.Subject = written.Subject;
            row.Message = written.Message;
            if (row.Attempts >= MaxDaysRefused)
            {
                await mailer.CloseAsync(row, ClientGalleryEmailStatuses.Refused, null, GaveUp, cancellationToken);
                return 0;
            }

            row.DueAt = new DateTimeOffset(now.UtcDateTime.Date, TimeSpan.Zero).AddDays(1);
            await mailer.CloseAsync(row, ClientGalleryEmailStatuses.Scheduled, null, null, cancellationToken);
            return 1;
        }
    }
}
