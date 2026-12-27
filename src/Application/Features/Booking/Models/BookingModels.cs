using Elysian.Application.Features.Photos.Models;

namespace Elysian.Application.Features.Booking.Models
{
    /// <summary>
    /// Public shape of a session product, used by the Investment and booking pages
    /// </summary>
    /// <param name="Slug">URL segment, stored as the product's serial number</param>
    /// <param name="IsPriceFrom">Variable pricing: the price is a starting point, shown as "$400+"</param>
    /// <param name="CoverPhoto">Chosen cover, else null (the site falls back to the portfolio category's cover)</param>
    /// <param name="DepositCents">The deposit paid online for this session; null when none is taken online</param>
    /// <param name="DepositMode">
    /// When it is paid: "Required" (to book) or "AfterApproval" (by a link the client is emailed once the
    /// photographer approves). Null with <paramref name="DepositCents"/>.
    /// </param>
    /// <param name="Description">What the session is, as plain text. Always there, for a page that draws plain text.</param>
    /// <param name="DescriptionDoc">The same as formatted words (a document of the "site" kind), or null when the description is only plain text</param>
    /// <param name="IsSample">Put there to show what a session looks like. Never bookable. Left out of every other session.</param>
    public record BookingSessionModel(
        int ProductId,
        string Slug,
        string Title,
        string? Description,
        int DurationMinutes,
        decimal? Price,
        bool IsPriceFrom,
        string? Location,
        string Collection,
        List<string> Features,
        string? PortfolioCategory,
        bool IsBookable,
        int SortOrder,
        PortfolioPhotoModel? CoverPhoto,
        int? DepositCents = null,
        string? DepositMode = null,
        System.Text.Json.JsonElement? DescriptionDoc = null,
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
        bool IsSample = false,
        // Only ever true for a browser holding the key of the owner's test link, while the site's payments are in
        // sandbox: booking from this answer makes a test booking, paid with a test card. The page says so only when
        // this does, never because it holds a key (a key opens nothing once a site is live). Left out of every other answer.
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
        bool IsTest = false);

    /// <summary>
    /// Bookable start times for one month. <see cref="Days"/> are the photographer's dates (with a day either side,
    /// so clients in other time zones see every time on their own dates); each slot is an exact instant with offset.
    /// </summary>
    /// <param name="TimeZone">Photographer's IANA time zone</param>
    public record BookingAvailabilityModel(
        string Slug,
        string TimeZone,
        int DurationMinutes,
        DateOnly FirstBookableDate,
        DateOnly LastBookableDate,
        List<BookingDayModel> Days);

    public record BookingDayModel(DateOnly Date, List<DateTimeOffset> Slots);

    public enum BookingAvailabilityStatus
    {
        Available,

        /// <summary>
        /// The calendar can't be read (not connected, revoked or unreachable): send clients to the Contact page
        /// </summary>
        Unavailable,
    }

    public record BookingAvailabilityResult(BookingAvailabilityStatus Status, BookingAvailabilityModel? Availability = null);

    public enum BookingStatus
    {
        Booked,

        /// <summary>
        /// The time isn't offered any more (taken since the client loaded it, or never valid)
        /// </summary>
        Conflict,

        /// <summary>
        /// The calendar can't be used right now: send clients to the Contact page
        /// </summary>
        Unavailable,

        /// <summary>
        /// The time is held, and becomes a booking once the deposit is paid at <see cref="BookingPaymentModel.PaymentUrl"/>
        /// </summary>
        PaymentRequired,
    }

    public record CreateBookingResult(BookingStatus Status, BookingConfirmationModel? Booking = null, BookingPaymentModel? Payment = null);

    /// <summary>
    /// What a client is sent on to when a deposit is due to book
    /// </summary>
    /// <param name="PaymentUrl">Stripe's page for this deposit</param>
    /// <param name="HoldEndsAt">When the time is let go if the deposit isn't paid</param>
    public record BookingPaymentModel(string PaymentUrl, int DepositCents, DateTimeOffset HoldEndsAt);

    /// <param name="Token">
    /// The key to this booking's page on the site, for the client who just made it. Null when the booking has
    /// no record to show (it couldn't be saved, or this is a repeat of a booking already answered): the page
    /// that booked then says so itself.
    /// </param>
    /// <param name="Reference">A short name for the booking, e.g. "4F7K-2M9Q"</param>
    public record BookingConfirmationModel(
        string Slug,
        string Title,
        DateTimeOffset Start,
        DateTimeOffset End,
        int DurationMinutes,
        decimal? Price,
        bool IsPriceFrom,
        string? Location,
        string Name,
        string Email,
        string? Token = null,
        string? Reference = null)
    {
        // The token lets whoever holds it see this booking
        public override string ToString() => $"{nameof(BookingConfirmationModel)} {{ Slug = {Slug}, Start = {Start:O} }}";
    }

    /// <summary>
    /// What the admin overview shows of the sessions booked through the site
    /// </summary>
    /// <param name="Available">False when the calendar can't be read right now (not connected, or Google unreachable)</param>
    /// <param name="Bookings">Soonest first</param>
    public record UpcomingBookingsModel(bool Available, List<UpcomingBookingModel> Bookings);

    /// <param name="Title">The event's title, without the "pending" marker</param>
    /// <param name="Tentative">Booked online and not yet confirmed by the photographer</param>
    public record UpcomingBookingModel(string Id, string Title, DateTimeOffset Start, DateTimeOffset End, bool Tentative);
}
