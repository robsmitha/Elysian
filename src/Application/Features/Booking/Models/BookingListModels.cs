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
    public record BookingListModel(bool CalendarAvailable, List<BookingListItemModel> Bookings);

    /// <param name="Id">The record's id, or the calendar event's for a booking with no record</param>
    /// <param name="Title">"Family Session – Castillo"</param>
    /// <param name="Start">Where it is on the calendar now; as booked when it isn't there</param>
    /// <param name="State">One of <see cref="BookingListStates"/></param>
    /// <param name="Details">Null for a booking made before records were kept: only its calendar event is known</param>
    public record BookingListItemModel(string Id, string Title, DateTimeOffset Start, DateTimeOffset End, string State,
        BookingDetailsModel? Details);

    /// <summary>
    /// What the client sent when they booked. Contact details: for the admin app only.
    /// </summary>
    /// <param name="PriceCents">The session's price when it was booked</param>
    /// <param name="IsPriceFrom">The price was a starting point ("$400+")</param>
    /// <param name="RequestedAt">When the client booked</param>
    /// <param name="DepositCents">The deposit asked for online; null when none was</param>
    /// <param name="DepositPaid">It was paid online</param>
    public record BookingDetailsModel(string SessionName, int? PriceCents, bool IsPriceFrom, string ClientName, string ClientEmail,
        string? ClientPhone, string? Message, string? ReferralSource, string? ClientTimeZone, DateTimeOffset RequestedAt,
        int? DepositCents = null, bool DepositPaid = false)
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

        /// <summary>On the calendar and confirmed there</summary>
        public const string Confirmed = "Confirmed";

        /// <summary>Booked, but no longer on the calendar at this time: the photographer removed it or moved it far away</summary>
        public const string NotOnCalendar = "NotOnCalendar";

        /// <summary>The calendar couldn't be read, so only what was booked is known</summary>
        public const string Unknown = "Unknown";
    }
}
