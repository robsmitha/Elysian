namespace Elysian.Application.Features.Studio.Models
{
    // Everything here holds what a visitor typed or a client's details. It is plain text for the admin app
    // to draw as text, and it is returned only by requests that need a client policy.

    /// <param name="Preview">The start of the message, on one line</param>
    /// <param name="OwnerEmailed">False when the email telling the photographer about it couldn't be sent</param>
    public record StudioInquiryListItemModel(Guid InquiryId, string Name, string Email, string Subject, string Preview, DateTimeOffset ReceivedAt,
        string Status, bool IsSpam, Guid? ContactId, bool OwnerEmailed);

    /// <param name="Counts">How many messages stand at each status, whichever one is listed</param>
    /// <param name="More">There are more than were returned</param>
    public record StudioInquiryListModel(IReadOnlyList<StudioInquiryListItemModel> Items, IReadOnlyDictionary<string, int> Counts, bool More);

    public record StudioInquiryReplyModel(Guid MessageId, string Body, DateTimeOffset SentAt);

    /// <param name="CanReply">The site has an address for the client's answer to come back to</param>
    public record StudioInquiryModel(Guid InquiryId, string Name, string Email, string? Phone, string Subject, string? Message,
        string? ReferralSource, string? SocialHandle, DateTimeOffset ReceivedAt, string Status, bool IsSpam, string? SpamReason,
        bool OwnerEmailed, IReadOnlyList<StudioInquiryReplyModel> Replies, StudioContactListItemModel? Contact, bool CanReply);

    public record StudioContactListItemModel(Guid ContactId, string Name, string Email, string? Phone, string Status, IReadOnlyList<string> Tags,
        string Source, DateTimeOffset? LastHeardAt);

    /// <param name="Total">Everyone matching, of whom <paramref name="Items"/> is the first part</param>
    /// <param name="Counts">How many contacts stand at each status</param>
    public record StudioContactListModel(IReadOnlyList<StudioContactListItemModel> Items, int Total, IReadOnlyDictionary<string, int> Counts);

    /// <param name="Kind">"inquiry", "booking" or "gallery"; "stay" on a stays site; "order" or "appointment" on a shop's</param>
    /// <param name="Id">The inquiry's, booking's, gallery's, stay's or order's own id, to open it by</param>
    /// <param name="When">When it arrived, when the session, the stay or the appointment is, when it was paid for, or when the gallery was made</param>
    public record StudioContactHistoryItemModel(string Kind, string Id, string Title, string? Detail, DateTimeOffset When);

    public record StudioContactModel(Guid ContactId, string Name, string Email, string? Phone, string Status, IReadOnlyList<string> Tags,
        string Source, DateTimeOffset? LastHeardAt, string? Notes, DateTimeOffset CreatedAt, IReadOnlyList<StudioContactHistoryItemModel> History);
}
