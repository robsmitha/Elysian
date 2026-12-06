using Elysian.Domain.Constants;
using Elysian.Domain.Data;
using Elysian.Infrastructure.Context;
using Elysian.Infrastructure.Settings;
using MediatR;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Elysian.Application.Features.ClientGalleries.Commands
{
    /// <summary>
    /// Writes the day's reminder emails of the current site: for each published gallery with its reminder on
    /// that has not closed yet and whose reminder window has opened (its closing time less its days before),
    /// one scheduled row for each of its contacts, about that closing date. The next run of
    /// <see cref="SendDueClientGalleryEmailsCommand"/> sends them, with the same share, pace and waits as an
    /// invitation. Run once a day for each site with the module (<see cref="Platform.TenantJobCatalog.DeliveryReminders"/>),
    /// late in the UTC day so reminders only use email the day's codes and invitations did not need.
    ///
    /// A contact added, or a gallery first published, after its window opened is passed over: they were
    /// invited inside it, and the invitation already says when the gallery closes. Registered visitors are
    /// never sent one: nobody checked their addresses.
    ///
    /// Safe to run twice, and on two instances at once: a unique index lets one row in for each contact and
    /// closing date, and a row already written (sent, cancelled, refused or failed) is never written again.
    /// A date that is moved is a new date, with a reminder of its own in its own window.
    ///
    /// Sent by the host's tenant-jobs queue, never from a route, so it carries no [Authorize]; everything it
    /// reads is read inside the site the job was queued for.
    /// </summary>
    public record QueueClientGalleryRemindersCommand : IRequest<string>;

    public class QueueClientGalleryRemindersCommandHandler(ElysianContext context, ClientGalleryMailer mailer, IOptions<ClientGallerySettings> settings,
        TimeProvider timeProvider, ILogger<QueueClientGalleryRemindersCommandHandler> logger)
        : IRequestHandler<QueueClientGalleryRemindersCommand, string>
    {
        /// <summary>SQL Server: a row a unique index already holds</summary>
        private static readonly int[] DuplicateKey = [2601, 2627];

        public async Task<string> Handle(QueueClientGalleryRemindersCommand request, CancellationToken cancellationToken)
        {
            var now = timeProvider.GetUtcNow();
            var ceiling = ClientGalleryReminderRules.Ceiling(settings.Value);
            var reach = now.AddDays(ceiling);

            // No window can be open on a gallery that closes later than the ceiling's days from now. The
            // switch is inside a JSON value, so it is read here, from the few galleries that close soon.
            var closing = await context.ClientGalleries.AsNoTracking()
                .Where(g => g.Status == ClientGalleryStatus.Published && g.ExpiresAt != null && g.ExpiresAt > now && g.ExpiresAt <= reach)
                .ToListAsync(cancellationToken);
            var due = closing.Where(g => g.Reminder.Enabled && now >= OpensAt(g, ceiling)).ToList();
            if (due.Count == 0)
            {
                return "Wrote 0 reminders";
            }

            var ids = due.Select(g => g.GalleryId).ToList();
            var contacts = (await context.ClientGalleryContacts.AsNoTracking()
                    .Where(c => ids.Contains(c.GalleryId))
                    .OrderBy(c => c.CreatedAt)
                    .ToListAsync(cancellationToken))
                .ToLookup(c => c.GalleryId);
            var written = (await context.ClientGalleryEmails.AsNoTracking()
                    .Where(e => e.Kind == ClientGalleryEmailKinds.Reminder && e.GalleryId != null && ids.Contains(e.GalleryId.Value) && e.ReminderFor != null)
                    .Select(e => new { e.GalleryId, e.ContactId, e.ReminderFor })
                    .ToListAsync(cancellationToken))
                .Select(e => (e.GalleryId!.Value, e.ContactId, e.ReminderFor!.Value))
                .ToHashSet();

            // The site's wording as it is now, tags and all; they are filled when it is sent
            var site = await mailer.WordingAsync(ClientGalleryEmailKinds.Reminder, cancellationToken);
            var wording = ClientGalleryEmails.Clean(site.Subject, site.Message);

            var (wrote, already, inside) = (0, 0, 0);
            foreach (var gallery in due)
            {
                var opens = OpensAt(gallery, ceiling);
                var closes = gallery.ExpiresAt!.Value;
                foreach (var contact in contacts[gallery.GalleryId])
                {
                    if (gallery.PublishedAt > opens || contact.CreatedAt > opens)
                    {
                        inside++;
                        continue;
                    }
                    if (written.Contains((gallery.GalleryId, contact.ContactId, closes)))
                    {
                        already++;
                        continue;
                    }

                    // One at a time: a row another run wrote first is refused alone, and passed over
                    var row = new ClientGalleryEmail
                    {
                        EmailId = Guid.NewGuid(),
                        GalleryId = gallery.GalleryId,
                        Kind = ClientGalleryEmailKinds.Reminder,
                        ToEmail = contact.Email,
                        ToName = contact.Name,
                        ContactId = contact.ContactId,
                        ReminderFor = closes,
                        Subject = wording.Subject,
                        Message = wording.Message,
                        Status = ClientGalleryEmailStatuses.Scheduled,
                        DueAt = now,
                    };
                    context.ClientGalleryEmails.Add(row);
                    try
                    {
                        await context.SaveChangesAsync(cancellationToken);
                        wrote++;
                    }
                    catch (DbUpdateException ex) when (ex.InnerException is SqlException { Number: var number } && DuplicateKey.Contains(number))
                    {
                        context.Entry(row).State = EntityState.Detached;
                        already++;
                    }
                }
            }

            if (wrote > 0)
            {
                logger.LogInformation("Client-gallery reminders: wrote {Wrote}, already written {Already}, invited inside the window {Inside}", wrote, already, inside);
            }
            return $"Wrote {wrote} reminders, {already} already written, {inside} invited inside the window";
        }

        /// <summary>When a gallery's window opens, its days before held to the host's ceiling</summary>
        private static DateTimeOffset OpensAt(ClientGallery gallery, int ceiling) =>
            (gallery.Reminder with { DaysBefore = Math.Clamp(gallery.Reminder.DaysBefore, ClientGalleryReminder.MinDaysBefore, ceiling) }).OpensAt(gallery.ExpiresAt!.Value);
    }
}
