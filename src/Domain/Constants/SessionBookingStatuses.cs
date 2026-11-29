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
        /// The deposit is paid. The calendar event is confirmed and both emails have gone out.
        /// </summary>
        public const string Confirmed = "Confirmed";

        /// <summary>
        /// The deposit was never paid and the time was let go. The calendar event is removed.
        /// </summary>
        public const string Expired = "Expired";
    }
}
