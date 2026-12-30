using Elysian.Application.Features.ClientGalleries;
using Elysian.Domain.Constants;
using Elysian.Domain.Data;
using Elysian.Domain.Platforms;
using Elysian.Infrastructure.Context;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Elysian.Application.Features.Studio
{
    /// <summary>
    /// Someone who has just written in, booked or been given a gallery, for their contact
    /// </summary>
    /// <param name="Source">One of <see cref="StudioContactSources"/></param>
    /// <param name="IsClient">They booked or were given a gallery, so they are more than a lead</param>
    /// <param name="At">When it happened</param>
    public record SeenContact(string Name, string Email, string? Phone, string Source, bool IsClient, DateTimeOffset At)
    {
        // Keeps a person's details out of logging
        public override string ToString() => $"{nameof(SeenContact)} {{ Source = {Source} }}";
    }

    public static class StudioContacts
    {
        public const int MaxTags = 12;
        public const int MaxTagLength = 40;
        public const string DuplicateEmail = "Someone with that email is already in your contacts.";

        /// <summary>The same, by this kind of site's name for its people</summary>
        public static string DuplicateEmailOn(ElysianTenantInfo? tenant) => PlatformCatalog.Of(tenant?.Platform).Key switch
        {
            PlatformNames.Stays => "Someone with that email is already in your guest list.",
            PlatformNames.Shop => "Someone with that email is already in your customer list.",
            _ => DuplicateEmail,
        };

        /// <summary>
        /// The form an address is stored and found in
        /// </summary>
        public static string NormalizeEmail(string? email) => ClientGalleryEmailAddresses.Normalize(email);

        /// <summary>
        /// Finds the person's contact by their address, or makes it. Someone already known keeps the name and
        /// notes the photographer may have corrected: only what is missing is filled in, a lead who books
        /// becomes a client, and "last heard from" moves forward.
        /// </summary>
        public static async Task<StudioContact> SeeContactAsync(this ElysianContext context, SeenContact seen, CancellationToken cancellationToken = default)
        {
            var email = NormalizeEmail(seen.Email);
            var contact = await context.StudioContacts.FirstOrDefaultAsync(c => c.Email == email, cancellationToken);
            if (contact != null)
            {
                Apply(contact, seen);
                await context.SaveChangesAsync(cancellationToken);
                return contact;
            }

            contact = new StudioContact
            {
                ContactId = Guid.NewGuid(),
                Name = Truncate(seen.Name.Trim(), StudioContact.MaxNameLength),
                Email = email,
                Phone = CleanPhone(seen.Phone),
                Status = seen.IsClient ? StudioContactStatuses.Client : StudioContactStatuses.Lead,
                Source = seen.Source,
                LastHeardAt = seen.At,
            };
            context.StudioContacts.Add(contact);
            try
            {
                await context.SaveChangesAsync(cancellationToken);
                return contact;
            }
            catch (DbUpdateException)
            {
                // Two things about the same person at once: the other one's row is the contact
                context.Entry(contact).State = EntityState.Detached;
                var winner = await context.StudioContacts.FirstOrDefaultAsync(c => c.Email == email, cancellationToken);
                if (winner == null)
                {
                    throw;
                }

                Apply(winner, seen);
                await context.SaveChangesAsync(cancellationToken);
                return winner;
            }
        }

        /// <summary>
        /// <see cref="SeeContactAsync"/> for callers whose own work must not fail with it: a booking, a
        /// message, a gallery. A contact that can't be written is logged, nothing about the person with it,
        /// and nothing is left on the context to fail the caller's next save.
        /// </summary>
        /// <returns>The contact's id, or null when it couldn't be written</returns>
        public static async Task<Guid?> TrySeeContactAsync(this ElysianContext context, SeenContact seen, ILogger logger, CancellationToken cancellationToken = default)
        {
            try
            {
                return (await context.SeeContactAsync(seen, cancellationToken)).ContactId;
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                foreach (var entry in context.ChangeTracker.Entries<StudioContact>().Where(e => e.State != EntityState.Unchanged).ToList())
                {
                    entry.State = EntityState.Detached;
                }

                logger.LogError(ex, "A contact couldn't be saved for someone seen through {Source}", seen.Source);
                return null;
            }
        }

        /// <summary>
        /// A guest, for the people list: as someone who asked, and once their stay is confirmed as a guest. A
        /// test, and a stay entered with no address, is nobody. Never throws: the stay is already saved.
        /// </summary>
        public static Task TrySeeGuestAsync(this ElysianContext context, StayBooking booking, DateTimeOffset at, ILogger logger, CancellationToken cancellationToken = default) =>
            booking.IsTest || string.IsNullOrWhiteSpace(booking.GuestEmail) || booking.Status is not (StayBookingStatuses.Requested or StayBookingStatuses.Confirmed)
                ? Task.CompletedTask
                : context.TrySeeContactAsync(new SeenContact(booking.GuestName, booking.GuestEmail, booking.GuestPhone, StudioContactSources.Stay,
                    IsClient: booking.Status == StayBookingStatuses.Confirmed, at), logger, cancellationToken);

        /// <summary>A customer whose order or appointment is paid for, for the people list. A test is nobody. Never throws.</summary>
        public static Task TrySeeCustomerAsync(this ElysianContext context, ShopOrder order, DateTimeOffset at, ILogger logger, CancellationToken cancellationToken = default) =>
            order.IsTest || string.IsNullOrWhiteSpace(order.CustomerEmail) || !ShopOrderStatuses.Paid.Contains(order.Status)
                ? Task.CompletedTask
                : context.TrySeeContactAsync(new SeenContact(order.CustomerName, order.CustomerEmail, order.CustomerPhone,
                    order.Method == ShopMethods.Service ? StudioContactSources.Appointment : StudioContactSources.Order, IsClient: true, at), logger, cancellationToken);

        private static void Apply(StudioContact contact, SeenContact seen)
        {
            if (string.IsNullOrWhiteSpace(contact.Phone))
            {
                contact.Phone = CleanPhone(seen.Phone);
            }

            if (seen.IsClient)
            {
                contact.Status = StudioContactStatuses.Client;
            }

            if (contact.LastHeardAt == null || contact.LastHeardAt < seen.At)
            {
                contact.LastHeardAt = seen.At;
            }
        }

        public static string? CleanPhone(string? phone) =>
            string.IsNullOrWhiteSpace(phone) ? null : Truncate(phone.Trim(), StudioContact.MaxPhoneLength);

        /// <summary>
        /// The photographer's labels as they are stored: trimmed, without repeats, one per line
        /// </summary>
        public static string? JoinTags(IEnumerable<string>? tags)
        {
            var cleaned = (tags ?? [])
                .Select(t => (t ?? string.Empty).ReplaceLineEndings(" ").Trim())
                .Where(t => t.Length > 0)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            return cleaned.Count == 0 ? null : string.Join('\n', cleaned);
        }

        public static IReadOnlyList<string> SplitTags(string? tags) =>
            string.IsNullOrEmpty(tags) ? [] : tags.Split('\n', StringSplitOptions.RemoveEmptyEntries);

        private static string Truncate(string value, int length) => value.Length <= length ? value : value[..length];
    }
}
