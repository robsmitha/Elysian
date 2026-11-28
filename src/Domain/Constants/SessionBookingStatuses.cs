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
    }
}
