namespace Elysian.Domain.Constants
{
    /// <summary>Where someone stands on a site's mailing list</summary>
    public static class SubscriberStatuses
    {
        /// <summary>They asked to join and haven't pressed the button in the email yet. Not on the list.</summary>
        public const string Waiting = "waiting";

        /// <summary>On the list</summary>
        public const string Confirmed = "confirmed";

        /// <summary>They left. Kept so they are never written to again by mistake.</summary>
        public const string Left = "left";
    }
}
