using Elysian.Application.Features.Sites;
using Elysian.Domain.Constants;
using Elysian.Domain.Data;
using Elysian.Infrastructure.Context;
using Microsoft.EntityFrameworkCore;

namespace Elysian.Application.Features.Studio
{
    /// <summary>
    /// The reminder to choose photos: for a gallery that asks for choices by a day, sent to each of its
    /// contacts who hasn't sent a list yet. Only the people the photographer added to the gallery are ever
    /// written to; a visitor who registered themselves is not.
    /// </summary>
    public static partial class StudioEmailReasons
    {
        public const string AlreadyChosen = "They had already sent their choices.";

        private static string ChoiceKey(Guid contactId, DateOnly day) => $"g:{contactId:N}:{day:yyyyMMdd}";

        public static async Task<List<StudioEmail>> ChoiceRowsAsync(ElysianContext context, IReadOnlyList<EmailStep> steps, DateTimeOffset now,
            Func<EmailStep, string, DateTimeOffset, string, string, StudioEmail> row, CancellationToken cancellationToken)
        {
            var wanted = new List<StudioEmail>();
            var about = steps.Where(s => s.Trigger == EmailTriggers.ChoicesDue).ToList();
            if (about.Count == 0)
            {
                return wanted;
            }
            // The day is inside a JSON value, so it is read here from the galleries that are open
            var today = DateOnly.FromDateTime(now.UtcDateTime);
            var galleries = (await context.ClientGalleries.AsNoTracking()
                    .Where(g => g.Status == ClientGalleryStatus.Published && (g.ExpiresAt == null || g.ExpiresAt > now))
                    .ToListAsync(cancellationToken))
                .Where(g => g.Favorites is { Enabled: true, ChooseBy: not null } && g.Favorites.ChooseBy >= today)
                .ToList();
            if (galleries.Count == 0)
            {
                return wanted;
            }
            var ids = galleries.Select(g => g.GalleryId).ToList();
            var contacts = (await context.ClientGalleryContacts.AsNoTracking().Where(c => ids.Contains(c.GalleryId)).ToListAsync(cancellationToken)).ToLookup(c => c.GalleryId);
            var sent = await SentAsync(context, ids, cancellationToken);

            foreach (var step in about)
            {
                foreach (var gallery in galleries)
                {
                    var day = gallery.Favorites.ChooseBy!.Value;
                    var dueAt = MomentOf(day).AddDays(-step.Days);
                    // Only a reminder whose moment comes after the step was turned on and the gallery went out
                    if (dueAt < step.EnabledAt || dueAt < gallery.PublishedAt || dueAt < now.AddDays(-2))
                    {
                        continue;
                    }
                    foreach (var contact in contacts[gallery.GalleryId].Where(c => c.CreatedAt <= dueAt && !sent.Contains((gallery.GalleryId, c.Email.ToLowerInvariant()))))
                    {
                        var email = row(step, ChoiceKey(contact.ContactId, day), dueAt, contact.Email, contact.Name);
                        email.RefId = contact.ContactId;
                        wanted.Add(email);
                    }
                }
            }
            return wanted;
        }

        /// <summary>The addresses that have sent a list, by gallery</summary>
        private static async Task<HashSet<(Guid, string)>> SentAsync(ElysianContext context, IReadOnlyList<Guid> galleryIds, CancellationToken cancellationToken) =>
            (await (from list in context.ClientGalleryFavoriteLists.AsNoTracking()
                    join visitor in context.ClientGalleryVisitors.AsNoTracking() on list.VisitorId equals visitor.VisitorId
                    where galleryIds.Contains(list.GalleryId) && list.SubmittedAt != null && visitor.Email != null
                    select new { list.GalleryId, visitor.Email }).ToListAsync(cancellationToken))
            .Select(s => (s.GalleryId, s.Email!.ToLowerInvariant())).ToHashSet();

        private static async Task<EmailReason> CheckChoiceAsync(ElysianContext context, StudioEmail row, DateTimeOffset now, Dictionary<string, string> values,
            CancellationToken cancellationToken)
        {
            var contact = await context.ClientGalleryContacts.AsNoTracking().FirstOrDefaultAsync(c => c.ContactId == row.RefId, cancellationToken);
            var gallery = contact == null ? null : await context.ClientGalleries.AsNoTracking().FirstOrDefaultAsync(g => g.GalleryId == contact.GalleryId, cancellationToken);
            // Closed, switched off, or the day moved since the reminder was planned: a new day has a reminder of its own
            if (contact == null || gallery == null || gallery.Status != ClientGalleryStatus.Published || gallery.ExpiresAt <= now
                || gallery.Favorites is not { Enabled: true, ChooseBy: not null }
                || !row.DedupeKey.EndsWith(ChoiceKey(contact.ContactId, gallery.Favorites.ChooseBy.Value), StringComparison.Ordinal))
            {
                return new EmailReason(Skip: StudioEmailSweep.ReasonGone);
            }
            if ((await SentAsync(context, [gallery.GalleryId], cancellationToken)).Contains((gallery.GalleryId, contact.Email.ToLowerInvariant())))
            {
                return new EmailReason(Skip: AlreadyChosen);
            }
            var day = gallery.Favorites.ChooseBy.Value;
            if (now - row.DueAt > TimeSpan.FromDays(3) || DateOnly.FromDateTime(now.UtcDateTime) > day)
            {
                return new EmailReason(Skip: StudioEmailSweep.TooLate);
            }
            values[StudioEmails.GalleryName] = gallery.Title;
            values[StudioEmails.ChooseBy] = StudioEmails.Day(day);
            return new EmailReason(values, Button: async ct =>
            {
                var site = await context.PrimaryUrlAsync(ct);
                return site == null ? null : new EmailButton("Open the gallery", $"{site}/g/{gallery.Slug}");
            });
        }
    }
}
