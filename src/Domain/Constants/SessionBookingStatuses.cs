namespace Elysian.Domain.Constants
{
    /// <summary>
    /// Where a <see cref="Data.SessionBooking"/> stands. Stored as text.
    /// </summary>
    public static class SessionBookingStatuses
    {
        /// <summary>
        /// The client asked for the time and it is held on the calendar as tentative. Whether the photographer
        /// has since confirmed it is read from the calendar event, which is what they edit.
        /// </summary>
        public const string Requested = "Requested";

        /// <summary>
        /// The time is held while the client pays the deposit on Stripe's page. Nobody has been emailed. It
        /// becomes <see cref="Confirmed"/> when the payment is made, or <see cref="Expired"/> when the hold
        /// runs out (<see cref="Data.SessionBooking.HoldEndsAt"/>) or the client gives up.
        /// </summary>
        public const string PendingPayment = "PendingPayment";

        /// <summary>
        /// The photographer approved the request and the client has been emailed a link to pay the deposit.
        /// The time stays held until it is paid (<see cref="Confirmed"/>) or the photographer declines it.
        /// </summary>
        public const string AwaitingDeposit = "AwaitingDeposit";

        /// <summary>
        /// The deposit is paid, online or (<see cref="Data.SessionBooking.PaidOutsideAt"/>) straight to the
        /// photographer. The calendar event is confirmed and the client has been told.
        /// </summary>
        public const string Confirmed = "Confirmed";

        /// <summary>
        /// The photographer turned the request down. The calendar event is removed and the client has been told.
        /// </summary>
        public const string Declined = "Declined";

        /// <summary>
        /// The deposit was never paid and the time was let go. The calendar event is removed.
        /// </summary>
        public const string Expired = "Expired";

        /// <summary>
        /// The photographer cancelled a booking that had been confirmed. The calendar event is removed and the
        /// client has been told. Whether a deposit was given back is on its payment
        /// (<see cref="Data.BookingPayment.RefundedCents"/>).
        /// </summary>
        public const string Cancelled = "Cancelled";

        /// <summary>
        /// No longer a booking: its time is free, its calendar event is removed, and it isn't listed or counted
        /// </summary>
        public static readonly string[] Ended = [Declined, Expired, Cancelled];
    }
}
