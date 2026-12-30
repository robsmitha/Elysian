namespace Elysian.Domain.Constants
{
    /// <summary>
    /// Where a person stands with the photographer (<see cref="Data.StudioContact.Status"/>). Stored as text.
    /// </summary>
    public static class StudioContactStatuses
    {
        /// <summary>They wrote in or were added by hand, and haven't booked</summary>
        public const string Lead = "lead";

        /// <summary>They booked a session, or were given a gallery</summary>
        public const string Client = "client";

        /// <summary>Kept, and out of the way</summary>
        public const string Archived = "archived";

        public static readonly IReadOnlyList<string> All = [Lead, Client, Archived];

        public static string? Find(string? status) =>
            All.FirstOrDefault(s => string.Equals(s, status?.Trim(), StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// How a contact first came to be known (<see cref="Data.StudioContact.Source"/>). Stored as text.
    /// </summary>
    public static class StudioContactSources
    {
        public const string Inquiry = "inquiry";
        public const string Booking = "booking";
        public const string Gallery = "gallery";
        public const string Manual = "manual";

        /// <summary>A guest who asked for or booked a stay</summary>
        public const string Stay = "stay";

        /// <summary>A customer who placed an order</summary>
        public const string Order = "order";

        /// <summary>A customer who booked a service</summary>
        public const string Appointment = "appointment";

        /// <summary>Added from a file the photographer brought in</summary>
        public const string Import = "import";
    }

    /// <summary>
    /// Where a message from the contact form stands (<see cref="Data.StudioInquiry.Status"/>). Stored as text.
    /// </summary>
    public static class StudioInquiryStatuses
    {
        public const string New = "new";
        public const string Replied = "replied";
        public const string Booked = "booked";
        public const string Archived = "archived";

        public static readonly IReadOnlyList<string> All = [New, Replied, Booked, Archived];

        public static string? Find(string? status) =>
            All.FirstOrDefault(s => string.Equals(s, status?.Trim(), StringComparison.OrdinalIgnoreCase));
    }
}
