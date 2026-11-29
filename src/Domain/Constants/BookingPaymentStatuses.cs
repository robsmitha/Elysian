namespace Elysian.Domain.Constants
{
    /// <summary>
    /// Where a <see cref="Data.BookingPayment"/> stands. Stored as text.
    /// </summary>
    public static class BookingPaymentStatuses
    {
        /// <summary>The client has been sent to Stripe and hasn't paid yet</summary>
        public const string Pending = "Pending";

        public const string Paid = "Paid";

        /// <summary>Never paid: it ran out of time, or the client gave up and the hold was let go</summary>
        public const string Expired = "Expired";
    }
}
