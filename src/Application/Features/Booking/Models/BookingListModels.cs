namespace Elysian.Application.Features.Booking.Models
{
    /// <summary>
    /// The admin app's list of sessions booked through the site
    /// </summary>
    /// <param name="CalendarAvailable">
    /// False when the calendar can't be read right now (not connected, or Google unreachable). The list then
    /// holds only what has a record, as booked, with no word on whether it was confirmed, moved or removed.
    /// </param>
    /// <param name="Bookings">Upcoming: soonest first. Past: most recent first.</param>
    /// <param name="Tests">How many test bookings the site holds, in any range: the page offers to remove them while there are any</param>
    public record BookingListModel(bool CalendarAvailable, List<BookingListItemModel> Bookings, int Tests = 0);

    /// <param name="Id">The record's id, or the calendar event's for a booking with no record</param>
    /// <param name="Title">"Family Session – Castillo"</param>
    /// <param name="Start">Where it is on the calendar now; as booked when it isn't there</param>
    /// <param name="State">One of <see cref="BookingListStates"/></param>
    /// <param name="Details">Null for a booking made before records were kept: only its calendar event is known</param>
    /// <param name="CanApprove">
    /// The photographer can approve it, which emails the client a link to pay the deposit. On a booking
    /// already approved, it sends a new link.
    /// </param>
    /// <param name="CanDecline">The photographer can turn it down, which lets the time go and tells the client</param>
    /// <param name="CanMarkPaid">The photographer can say the deposit reached them some other way, which confirms it</param>
    /// <param name="CanCancel">
    /// It is confirmed and hasn't happened yet: the photographer can cancel it, which takes it off the calendar,
    /// tells the client and, when they choose to, gives the deposit back
    /// </param>
    public record BookingListItemModel(string Id, string Title, DateTimeOffset Start, DateTimeOffset End, string State,
        BookingDetailsModel? Details, bool CanApprove = false, bool CanDecline = false, bool CanMarkPaid = false, bool CanCancel = false);

    /// <summary>
    /// What the client sent when they booked. Contact details: for the admin app only.
    /// </summary>
    /// <param name="PriceCents">The session's price when it was booked</param>
    /// <param name="IsPriceFrom">The price was a starting point ("$400+")</param>
    /// <param name="RequestedAt">When the client booked</param>
    /// <param name="DepositCents">The deposit asked for online; null when none was</param>
    /// <param name="DepositPaid">It was paid online</param>
    /// <param name="DepositPaidOutside">The photographer said it reached them some other way</param>
    /// <param name="RefundedCents">How much of a deposit paid online the photographer has since given back; null when none</param>
    /// <param name="ApprovedAt">When the photographer approved it and the client was sent a link to pay</param>
    /// <param name="Reference">The short name the client was given for the booking, e.g. "4F7K-2M9Q"</param>
    /// <param name="IsPreview">Made through the site's payments preview link, before its visitors were asked for deposits</param>
    /// <param name="SocialHandle">The client's Instagram or Facebook, when they gave one</param>
    /// <param name="IsTest">A test booking, made through the site's test link while its payments were in sandbox: nothing is booked and no money moved</param>
    public record BookingDetailsModel(string SessionName, int? PriceCents, bool IsPriceFrom, string ClientName, string ClientEmail,
        string? ClientPhone, string? Message, string? ReferralSource, string? ClientTimeZone, DateTimeOffset RequestedAt,
        int? DepositCents = null, bool DepositPaid = false, bool DepositPaidOutside = false, int? RefundedCents = null,
        DateTimeOffset? ApprovedAt = null, string? Reference = null, bool IsPreview = false, string? SocialHandle = null, bool IsTest = false)
    {
        // Keeps client details out of logging
        public override string ToString() => $"{nameof(BookingDetailsModel)} {{ SessionName = {SessionName} }}";
    }

    public static class BookingListStates
    {
        /// <summary>On the calendar as tentative: the photographer hasn't confirmed it</summary>
        public const string Pending = "Pending";

        /// <summary>Held while the client pays the deposit; let go by itself if they don't</summary>
        public const string AwaitingPayment = "AwaitingPayment";

        /// <summary>Approved by the photographer; the client has a link and hasn't paid the deposit yet. The time stays held.</summary>
        public const string AwaitingDeposit = "AwaitingDeposit";

        /// <summary>On the calendar and confirmed there</summary>
        public const string Confirmed = "Confirmed";

        /// <summary>Booked, but no longer on the calendar at this time: the photographer removed it or moved it far away</summary>
        public const string NotOnCalendar = "NotOnCalendar";

        /// <summary>The calendar couldn't be read, so only what was booked is known</summary>
        public const string Unknown = "Unknown";
    }
}
