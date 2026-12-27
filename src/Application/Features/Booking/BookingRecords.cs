using Elysian.Domain.Constants;
using Elysian.Domain.Data;
using Elysian.Infrastructure.Context;
using Microsoft.EntityFrameworkCore;

namespace Elysian.Application.Features.Booking
{
    /// <summary>
    /// A booking as it was just made, for its record
    /// </summary>
    /// <param name="CalendarEventId">The calendar event holding the time; the same booking always has the same one</param>
    /// <param name="Price">The session's price in dollars, as the product stores it</param>
    public record NewSessionBooking(
        string CalendarEventId,
        int ProductId,
        string SessionSlug,
        string SessionName,
        int DurationMinutes,
        decimal? Price,
        bool IsPriceFrom,
        DateTimeOffset Start,
        string ClientName,
        string ClientEmail,
        string? ClientPhone,
        string? Message,
        string? ReferralSource,
        string? ClientTimeZone,
        string? LinkTokenHash = null,
        bool IsPreview = false,
        string? SocialHandle = null,
        bool IsTest = false)
    {
        // Keeps client details out of logging
        public override string ToString() => $"{nameof(NewSessionBooking)} {{ SessionSlug = {SessionSlug}, Start = {Start:O} }}";
    }

    /// <summary>
    /// A short name for a booking that a client and the photographer can both say and find it by, e.g.
    /// "4F7K-2M9Q". Worked out from the booking's id, so nothing more is stored and it never changes. Letters
    /// and digits that are easily confused (I, L, O, U) are left out.
    /// </summary>
    public static class BookingReferences
    {
        private const string Alphabet = "0123456789ABCDEFGHJKMNPQRSTVWXYZ";

        public static string For(Guid bookingId)
        {
            var bytes = bookingId.ToByteArray();
            ulong value = 0;
            for (var index = 0; index < 5; index++)
            {
                value = (value << 8) | bytes[index];
            }

            Span<char> text = stackalloc char[9];
            for (var index = 0; index < 8; index++)
            {
                text[index < 4 ? index : index + 1] = Alphabet[(int)((value >> (35 - 5 * index)) & 31)];
            }
            text[4] = '-';
            return new string(text);
        }
    }

    public static class BookingRecords
    {
        /// <summary>
        /// Saves the booking's record, once. A booking already recorded (the same calendar event) is left as it
        /// is and returned, so a form submitted twice makes one row.
        /// </summary>
        public static async Task<SessionBooking> RecordSessionBookingAsync(this ElysianContext context, NewSessionBooking booking,
            CancellationToken cancellationToken = default)
        {
            var existing = await context.SessionBookings.FirstOrDefaultAsync(b => b.CalendarEventId == booking.CalendarEventId, cancellationToken);
            if (existing != null)
            {
                return existing;
            }

            var record = NewRecord(booking);

            context.SessionBookings.Add(record);
            try
            {
                await context.SaveChangesAsync(cancellationToken);
                return record;
            }
            catch (Exception ex)
            {
                // Whatever went wrong, the row must not stay queued on this context: the request goes on to
                // save other things (the day's email count), and they must not fail with it
                context.Entry(record).State = EntityState.Detached;

                if (ex is not DbUpdateException)
                {
                    throw;
                }

                // Two submissions of the same booking at once: the other one's row is the record
                var winner = await context.SessionBookings.FirstOrDefaultAsync(b => b.CalendarEventId == booking.CalendarEventId, cancellationToken);
                if (winner == null)
                {
                    throw;
                }

                return winner;
            }
        }

        /// <summary>
        /// A booking's row as a request, not yet saved
        /// </summary>
        public static SessionBooking NewRecord(NewSessionBooking booking) => new()
        {
            SessionBookingId = Guid.NewGuid(),
            ProductId = booking.ProductId,
            SessionSlug = booking.SessionSlug,
            SessionName = booking.SessionName,
            DurationMinutes = booking.DurationMinutes,
            PriceCents = ToCents(booking.Price),
            IsPriceFrom = booking.IsPriceFrom,
            Start = booking.Start,
            End = booking.Start.AddMinutes(booking.DurationMinutes),
            ClientName = booking.ClientName,
            ClientEmail = booking.ClientEmail,
            ClientPhone = booking.ClientPhone,
            Message = booking.Message,
            ReferralSource = booking.ReferralSource,
            SocialHandle = booking.SocialHandle,
            ClientTimeZone = booking.ClientTimeZone,
            Status = SessionBookingStatuses.Requested,
            CalendarEventId = booking.CalendarEventId,
            LinkTokenHash = booking.LinkTokenHash,
            IsPreview = booking.IsPreview,
            IsTest = booking.IsTest,
        };

        /// <summary>
        /// Dollars to whole cents. Null for no price, and for one too large to be a real session price.
        /// </summary>
        public static int? ToCents(decimal? dollars)
        {
            if (dollars is not { } value || value < 0)
            {
                return null;
            }

            var cents = Math.Round(value * 100m, MidpointRounding.AwayFromZero);
            return cents > int.MaxValue ? null : (int)cents;
        }
    }
}
