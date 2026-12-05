namespace Elysian.Infrastructure.Settings
{
    /// <summary>
    /// Bound from the "Booking" configuration section. Every time of day is wall-clock time in <see cref="TimeZone"/>.
    /// </summary>
    public static class BookingDepositModes
    {
        /// <summary>A booking is a request, and the photographer collects the deposit themselves</summary>
        public const string Off = "Off";

        /// <summary>The client pays the deposit to book: the time is held while they do, and let go if they don't</summary>
        public const string Required = "Required";

        /// <summary>
        /// A booking is a request. When the photographer approves it, the client is emailed a link to pay the
        /// deposit, and paying confirms the session.
        /// </summary>
        public const string AfterApproval = "AfterApproval";

        /// <summary>The mode as one of the three above; anything unknown is <see cref="Off"/></summary>
        public static string Normalize(string? mode) =>
            string.Equals(mode, Required, StringComparison.OrdinalIgnoreCase) ? Required
            : string.Equals(mode, AfterApproval, StringComparison.OrdinalIgnoreCase) ? AfterApproval
            : Off;
    }

    public class BookingSettings
    {
        public const string SectionName = "Booking";

        /// <summary>
        /// IANA time zone the photographer works in. Clients see times converted to their own browser's zone.
        /// </summary>
        public string TimeZone { get; set; } = "America/New_York";

        /// <summary>
        /// Ranges a session may start in, inclusive of both ends, e.g. "07:30"-"10:30"
        /// </summary>
        public List<StartWindow> StartWindows { get; set; } =
        [
            new() { Start = "07:30", End = "10:30" },
            new() { Start = "16:00", End = "18:00" },
        ];

        /// <summary>
        /// Every session must finish by this time, e.g. "20:00"
        /// </summary>
        public string LatestEnd { get; set; } = "20:00";

        public int SlotIncrementMinutes { get; set; } = 30;

        /// <summary>
        /// Gap kept clear before and after each session, and around anything else that blocks time
        /// </summary>
        public int BufferMinutes { get; set; }

        /// <summary>
        /// Days of the week sessions are offered on, by English name ("Saturday"). Empty means every day.
        /// </summary>
        public List<string> Days { get; set; } = [];

        /// <summary>
        /// Sessions booked through the site a day can hold. 0 means no limit.
        /// </summary>
        public int MaxSessionsPerDay { get; set; } = 1;

        /// <summary>
        /// What anything else on the calendar does: "CloseDay" (a birthday, an all-day reminder, anything at all
        /// takes the day off the booking page) or "BlockTime" (only the time it covers is taken, and events
        /// marked Free are ignored)
        /// </summary>
        public string OtherEvents { get; set; } = nameof(BookingOtherEvents.CloseDay);

        /// <summary>
        /// Earliest bookable day is today plus this many days (e.g. 7 = a week out)
        /// </summary>
        public int MinimumNoticeDays { get; set; } = 7;

        /// <summary>
        /// Latest bookable day is today plus this many months
        /// </summary>
        public int HorizonMonths { get; set; } = 3;

        /// <summary>
        /// Sessions with booking hours of their own, by the session's product id. A session not listed here
        /// is offered at the site's hours above. The day's limit, the time kept clear, what other events do
        /// and the time zone are the site's for every session.
        /// </summary>
        public Dictionary<string, OwnHours> SessionHours { get; set; } = [];

        /// <summary>
        /// Inbox told about new bookings. Falls back to Resend:ToEmailAddress.
        /// </summary>
        public string? NotificationEmailAddress { get; set; }

        /// <summary>
        /// Sender for booking emails; must be on a domain verified in Resend. Falls back to Resend:FromEmailAddress.
        /// </summary>
        public string? FromEmailAddress { get; set; }

        /// <summary>
        /// Shown to clients in emails as where to reach the photographer
        /// </summary>
        public string? ContactEmailAddress { get; set; }

        /// <summary>
        /// Whether a deposit is taken online: one of <see cref="BookingDepositModes"/>. Only has an effect
        /// while the site's payment account can take payments.
        /// </summary>
        public string DepositMode { get; set; } = BookingDepositModes.Off;

        /// <summary>
        /// The deposit, in cents. A session can have its own, and one with a fixed price lower than its
        /// deposit asks for its price instead.
        /// </summary>
        public int DepositCents { get; set; }

        /// <summary>
        /// SHA-256, in hex, of the key in the site's payments preview link: whoever opens the site with it
        /// sees deposits as they will be once the site is live, and nobody else does. The key itself is
        /// never stored. Empty when no link has been made.
        /// </summary>
        public string? PaymentsPreviewKeyHash { get; set; }

        /// <summary>
        /// The path of a session's booking page on the site, where a client comes back to after paying.
        /// "{slug}" is the session's.
        /// </summary>
        public string SessionPagePath { get; set; } = "/booking/{slug}";

        /// <summary>
        /// The path of the site's page that shows a booking once it is made: where a client lands after
        /// booking or paying, and where the link they are emailed to pay at leads. Empty on a site that has
        /// no such page: the session's own page (<see cref="SessionPagePath"/>) is used instead.
        /// </summary>
        public string ConfirmationPagePath { get; set; } = "/booking/confirmed";

        public enum BookingOtherEvents
        {
            CloseDay,
            BlockTime,
        }

        /// <summary>
        /// One session's hours. A value left out is the site's.
        /// </summary>
        public class OwnHours
        {
            public List<string>? Days { get; set; }
            public List<StartWindow>? StartWindows { get; set; }
            public string? LatestEnd { get; set; }
            public int? SlotIncrementMinutes { get; set; }
            public int? MinimumNoticeDays { get; set; }
            public int? HorizonMonths { get; set; }
        }

        /// <summary>The key of a session in <see cref="SessionHours"/></summary>
        public static string SessionKey(int sessionProductId) => sessionProductId.ToString(System.Globalization.CultureInfo.InvariantCulture);

        public bool HasOwnHours(int sessionProductId) => SessionHours != null && SessionHours.ContainsKey(SessionKey(sessionProductId));

        public class StartWindow
        {
            public string Start { get; set; } = string.Empty;
            public string End { get; set; } = string.Empty;
        }
    }
}
