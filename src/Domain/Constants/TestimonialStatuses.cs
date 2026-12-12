namespace Elysian.Domain.Constants
{
    /// <summary>
    /// Whether a testimonial is on the site (<see cref="Data.Testimonial.Status"/>). Stored as text.
    /// </summary>
    public static class TestimonialStatuses
    {
        /// <summary>A client sent it and the photographer hasn't decided. Never on the site.</summary>
        public const string Waiting = "waiting";

        /// <summary>On the site</summary>
        public const string Shown = "shown";

        /// <summary>Kept, and not on the site</summary>
        public const string Hidden = "hidden";

        public static readonly IReadOnlyList<string> All = [Waiting, Shown, Hidden];

        public static string? Find(string? status) =>
            All.FirstOrDefault(s => string.Equals(s, status?.Trim(), StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Who wrote a testimonial down (<see cref="Data.Testimonial.Source"/>). Stored as text.
    /// </summary>
    public static class TestimonialSources
    {
        /// <summary>The photographer typed it in</summary>
        public const string Owner = "owner";

        /// <summary>A client wrote it on the page they were sent a link to</summary>
        public const string Client = "client";
    }
}
