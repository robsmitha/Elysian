using Elysian.Application.Exceptions;
using Elysian.Application.Features.Studio.Models;
using Elysian.Domain.Constants;
using Elysian.Domain.Data;
using Elysian.Domain.Security;
using Elysian.Infrastructure.Context;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace Elysian.Application.Features.Studio.Queries
{
    /// <summary>
    /// The site's contacts, by name, with how many stand at each status
    /// </summary>
    /// <param name="Search">Part of a name, an email or a phone number</param>
    /// <param name="Status">One of <see cref="StudioContactStatuses"/>. Empty lists everyone who isn't archived.</param>
    [Authorize(Policy = PolicyNames.ClientRead)]
    public record GetStudioContactsQuery(string? Search = null, string? Status = null) : IRequest<StudioContactListModel>;

    public class GetStudioContactsQueryHandler(ElysianContext context) : IRequestHandler<GetStudioContactsQuery, StudioContactListModel>
    {
        public const int MaxListed = 500;

        public async Task<StudioContactListModel> Handle(GetStudioContactsQuery request, CancellationToken cancellationToken)
        {
            var contacts = context.StudioContacts.AsNoTracking();

            var counted = await contacts.GroupBy(c => c.Status).Select(g => new { Status = g.Key, Count = g.Count() }).ToListAsync(cancellationToken);
            var counts = StudioContactStatuses.All.ToDictionary(s => s, s => counted.FirstOrDefault(c => c.Status == s)?.Count ?? 0);

            var status = StudioContactStatuses.Find(request.Status);
            contacts = status == null
                ? contacts.Where(c => c.Status != StudioContactStatuses.Archived)
                : contacts.Where(c => c.Status == status);

            var search = request.Search?.Trim().ToLowerInvariant();
            if (!string.IsNullOrEmpty(search))
            {
                contacts = contacts.Where(c => c.Name.ToLower().Contains(search) || c.Email.Contains(search)
                    || (c.Phone != null && c.Phone.Contains(search)));
            }

            var total = await contacts.CountAsync(cancellationToken);
            var rows = await contacts.OrderBy(c => c.Name).ThenBy(c => c.Email).Take(MaxListed).ToListAsync(cancellationToken);

            return new StudioContactListModel([.. rows.Select(StudioContactReads.ListItem)], total, counts);
        }
    }

    /// <summary>
    /// One person, with the photographer's notes and what is known of them: what they wrote in, what they
    /// booked and the galleries they were given
    /// </summary>
    [Authorize(Policy = PolicyNames.ClientRead)]
    public record GetStudioContactQuery(Guid ContactId) : IRequest<StudioContactModel>;

    public class GetStudioContactQueryHandler(ElysianContext context) : IRequestHandler<GetStudioContactQuery, StudioContactModel>
    {
        public async Task<StudioContactModel> Handle(GetStudioContactQuery request, CancellationToken cancellationToken)
        {
            var contact = await context.StudioContacts.AsNoTracking().FirstOrDefaultAsync(c => c.ContactId == request.ContactId, cancellationToken)
                ?? throw new NotFoundException(StudioContactReads.NotFound);

            return await context.ToContactModelAsync(contact, cancellationToken);
        }
    }

    public static class StudioContactReads
    {
        public const string NotFound = "That contact isn't here. They may have been removed.";
        public const int MaxHistory = 100;

        public static StudioContactListItemModel ListItem(StudioContact contact) => new(contact.ContactId, contact.Name, contact.Email,
            contact.Phone, contact.Status, StudioContacts.SplitTags(contact.Tags), contact.Source, contact.LastHeardAt);

        /// <summary>
        /// A person's bookings and galleries are found by their address, which is how each of those keeps
        /// who it is for. Bookings that were let go, declined or cancelled never happened and aren't listed.
        /// </summary>
        public static async Task<StudioContactModel> ToContactModelAsync(this ElysianContext context, StudioContact contact, CancellationToken cancellationToken)
        {
            var email = contact.Email;
            var history = new List<StudioContactHistoryItemModel>();

            var inquiries = await context.StudioInquiries.AsNoTracking()
                .Where(i => i.ContactId == contact.ContactId)
                .OrderByDescending(i => i.ReceivedAt).Take(MaxHistory)
                .Select(i => new { i.InquiryId, i.Subject, i.Status, i.ReceivedAt })
                .ToListAsync(cancellationToken);
            history.AddRange(inquiries.Select(i => new StudioContactHistoryItemModel("inquiry", i.InquiryId.ToString(), i.Subject, i.Status, i.ReceivedAt)));

            var bookings = await context.SessionBookings.AsNoTracking()
                .Where(b => b.ClientEmail.ToLower() == email && !b.IsTest && !SessionBookingStatuses.Ended.Contains(b.Status))
                .OrderByDescending(b => b.Start).Take(MaxHistory)
                .Select(b => new { b.SessionBookingId, b.SessionName, b.Status, b.Start })
                .ToListAsync(cancellationToken);
            history.AddRange(bookings.Select(b => new StudioContactHistoryItemModel("booking", b.SessionBookingId.ToString(), b.SessionName, b.Status, b.Start)));

            var galleries = await (
                    from person in context.ClientGalleryContacts.AsNoTracking()
                    join gallery in context.ClientGalleries.AsNoTracking() on person.GalleryId equals gallery.GalleryId
                    where person.Email == email
                    orderby gallery.CreatedAt descending
                    select new { gallery.GalleryId, gallery.Title, gallery.CreatedAt })
                .Take(MaxHistory)
                .ToListAsync(cancellationToken);
            history.AddRange(galleries.Select(g => new StudioContactHistoryItemModel("gallery", g.GalleryId.ToString(), g.Title, null, g.CreatedAt)));

            // A guest's stays. The day of a stay is a day on a calendar and not a moment: midday, so it reads as
            // the same day wherever the owner is.
            var stays = await context.StayBookings.AsNoTracking()
                .Where(b => b.GuestEmail != null && b.GuestEmail.ToLower() == email && !b.IsTest && b.Status == StayBookingStatuses.Confirmed)
                .OrderByDescending(b => b.CheckIn).Take(MaxHistory)
                .Select(b => new { b.StayBookingId, b.PropertyName, b.Status, b.CheckIn })
                .ToListAsync(cancellationToken);
            history.AddRange(stays.Select(b => new StudioContactHistoryItemModel("stay", b.StayBookingId.ToString(), b.PropertyName, b.Status,
                new DateTimeOffset(b.CheckIn.ToDateTime(new TimeOnly(12, 0)), TimeSpan.Zero))));

            // A customer's orders and appointments: the paid ones, finished or not
            var paid = ShopOrderStatuses.Paid;
            var orders = await context.ShopOrders.AsNoTracking()
                .Where(o => o.CustomerEmail.ToLower() == email && !o.IsTest && paid.Contains(o.Status))
                .OrderByDescending(o => o.CreatedAt).Take(MaxHistory)
                .Select(o => new
                {
                    o.ShopOrderId, o.Number, o.Method, o.Status, o.WindowStart, When = o.PaidAt ?? o.CreatedAt,
                    What = o.Lines.OrderBy(l => l.SortOrder).Select(l => l.Name).FirstOrDefault(),
                })
                .ToListAsync(cancellationToken);
            history.AddRange(orders.Select(o => o.Method == ShopMethods.Service
                ? new StudioContactHistoryItemModel("appointment", o.ShopOrderId.ToString(), o.What ?? $"Booking #{o.Number}", o.Status, o.WindowStart ?? o.When)
                : new StudioContactHistoryItemModel("order", o.ShopOrderId.ToString(), $"Order #{o.Number}", o.Status, o.When)));

            return new StudioContactModel(contact.ContactId, contact.Name, contact.Email, contact.Phone, contact.Status,
                StudioContacts.SplitTags(contact.Tags), contact.Source, contact.LastHeardAt, contact.Notes, contact.CreatedAt,
                [.. history.OrderByDescending(h => h.When)]);
        }
    }
}
