using Elysian.Application.Exceptions;
using Elysian.Application.Features.Studio.Models;
using Elysian.Application.Interfaces;
using Elysian.Domain.Constants;
using Elysian.Domain.Data;
using Elysian.Domain.Security;
using Elysian.Infrastructure.Context;
using Elysian.Infrastructure.Settings;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace Elysian.Application.Features.Studio.Queries
{
    /// <summary>
    /// The inbox: the messages sent through the site's contact form that stand at one status, newest first,
    /// with how many stand at each.
    /// </summary>
    /// <param name="Status">One of <see cref="StudioInquiryStatuses"/>; "new" when empty or not one of them</param>
    [Authorize(Policy = PolicyNames.ClientRead)]
    public record GetStudioInquiriesQuery(string? Status = null) : IRequest<StudioInquiryListModel>;

    public class GetStudioInquiriesQueryHandler(ElysianContext context) : IRequestHandler<GetStudioInquiriesQuery, StudioInquiryListModel>
    {
        public const int MaxListed = 200;

        public async Task<StudioInquiryListModel> Handle(GetStudioInquiriesQuery request, CancellationToken cancellationToken)
        {
            var status = StudioInquiryStatuses.Find(request.Status) ?? StudioInquiryStatuses.New;

            var rows = await context.StudioInquiries.AsNoTracking()
                .Where(i => i.Status == status)
                .OrderByDescending(i => i.ReceivedAt)
                .Take(MaxListed + 1)
                .ToListAsync(cancellationToken);

            var counted = await context.StudioInquiries.AsNoTracking()
                .GroupBy(i => i.Status)
                .Select(g => new { Status = g.Key, Count = g.Count() })
                .ToListAsync(cancellationToken);
            var counts = StudioInquiryStatuses.All.ToDictionary(s => s, s => counted.FirstOrDefault(c => c.Status == s)?.Count ?? 0);

            return new StudioInquiryListModel([.. rows.Take(MaxListed).Select(ListItem)], counts, rows.Count > MaxListed);
        }

        public static StudioInquiryListItemModel ListItem(StudioInquiry inquiry) => new(inquiry.InquiryId, inquiry.Name, inquiry.Email,
            inquiry.Subject, StudioInquiries.Preview(inquiry.Message), inquiry.ReceivedAt, inquiry.Status, inquiry.IsSpam, inquiry.ContactId,
            inquiry.OwnerEmailedAt != null);
    }

    /// <summary>
    /// One message, whole, with the replies sent to it from here and the person who sent it
    /// </summary>
    [Authorize(Policy = PolicyNames.ClientRead)]
    public record GetStudioInquiryQuery(Guid InquiryId) : IRequest<StudioInquiryModel>;

    public class GetStudioInquiryQueryHandler(ElysianContext context, ITenantSettings<ResendSettings> resendSettings)
        : IRequestHandler<GetStudioInquiryQuery, StudioInquiryModel>
    {
        public async Task<StudioInquiryModel> Handle(GetStudioInquiryQuery request, CancellationToken cancellationToken)
        {
            var inquiry = await context.StudioInquiries.AsNoTracking().FirstOrDefaultAsync(i => i.InquiryId == request.InquiryId, cancellationToken)
                ?? throw new NotFoundException(StudioInquiryReads.NotFound);

            return await context.ToInquiryModelAsync(inquiry, resendSettings.Value, cancellationToken);
        }
    }

    public static class StudioInquiryReads
    {
        public const string NotFound = "That message isn't here. It may have been removed.";

        public static async Task<StudioInquiryModel> ToInquiryModelAsync(this ElysianContext context, StudioInquiry inquiry, ResendSettings resend,
            CancellationToken cancellationToken)
        {
            var replies = await context.StudioInquiryMessages.AsNoTracking()
                .Where(m => m.InquiryId == inquiry.InquiryId)
                .OrderBy(m => m.SentAt)
                .Select(m => new StudioInquiryReplyModel(m.MessageId, m.Body, m.SentAt))
                .ToListAsync(cancellationToken);

            var contact = inquiry.ContactId is { } contactId
                ? await context.StudioContacts.AsNoTracking().FirstOrDefaultAsync(c => c.ContactId == contactId, cancellationToken)
                : null;

            return new StudioInquiryModel(inquiry.InquiryId, inquiry.Name, inquiry.Email, inquiry.Phone, inquiry.Subject, inquiry.Message,
                inquiry.ReferralSource, inquiry.SocialHandle, inquiry.ReceivedAt, inquiry.Status, inquiry.IsSpam, inquiry.SpamReason,
                inquiry.OwnerEmailedAt != null, replies, contact == null ? null : StudioContactReads.ListItem(contact),
                await context.OwnerAddressAsync(resend, cancellationToken) != null);
        }
    }
}
