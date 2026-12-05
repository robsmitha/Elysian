using Elysian.Application.Features.Booking;
using Elysian.Application.Features.Booking.Commands;
using Elysian.Application.Features.Booking.Models;
using Elysian.Application.Features.Booking.Queries;
using Elysian.Application.Exceptions;
using Elysian.Application.Interfaces;
using Elysian.Domain.Constants;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace Elysian.Tests.Booking
{
    public class BookingRecordsTests : IDisposable
    {
        private static readonly DateTimeOffset Now = new(2026, 11, 22, 12, 0, 0, TimeSpan.Zero);

        private readonly TestHost host = new();
        private readonly Mock<IGoogleCalendarService> calendar = new();

        public void Dispose() => host.Dispose();

        [Fact]
        public async Task A_booking_is_recorded_as_it_was_made()
        {
            var start = Now.AddDays(3);

            var record = await host.Context.RecordSessionBookingAsync(Booking("event-1", start) with
            {
                Price = 425.50m,
                IsPriceFrom = true,
                ClientPhone = "850 555 0100",
                Message = "Our first family photos",
                ReferralSource = "Instagram",
                SocialHandle = "@dana.castillo",
                ClientTimeZone = "America/Chicago",
            });

            using var other = host.OtherContext();
            var saved = await other.SessionBookings.SingleAsync();
            Assert.Equal(record.SessionBookingId, saved.SessionBookingId);
            Assert.NotEqual(Guid.Empty, saved.SessionBookingId);
            Assert.Equal(TestHost.Tenant.Id, saved.TenantId);
            Assert.Equal(7, saved.ProductId);
            Assert.Equal("family", saved.SessionSlug);
            Assert.Equal("Family Session", saved.SessionName);
            Assert.Equal(60, saved.DurationMinutes);
            Assert.Equal(42550, saved.PriceCents);
            Assert.True(saved.IsPriceFrom);
            Assert.Equal(start, saved.Start);
            Assert.Equal(start.AddMinutes(60), saved.End);
            Assert.Equal("Dana Castillo", saved.ClientName);
            Assert.Equal("dana@example.com", saved.ClientEmail);
            Assert.Equal("850 555 0100", saved.ClientPhone);
            Assert.Equal("Our first family photos", saved.Message);
            Assert.Equal("Instagram", saved.ReferralSource);
            Assert.Equal("@dana.castillo", saved.SocialHandle);
            Assert.Equal("America/Chicago", saved.ClientTimeZone);
            Assert.Equal(SessionBookingStatuses.Requested, saved.Status);
            Assert.Equal("event-1", saved.CalendarEventId);
        }

        [Fact]
        public async Task The_same_booking_submitted_twice_makes_one_record()
        {
            var first = await host.Context.RecordSessionBookingAsync(Booking("event-1", Now.AddDays(3)));

            using var second = host.OtherContext();
            var again = await second.RecordSessionBookingAsync(Booking("event-1", Now.AddDays(3)) with { ClientName = "Someone Else" });

            Assert.Equal(first.SessionBookingId, again.SessionBookingId);
            Assert.Equal("Dana Castillo", (await host.OtherContext().SessionBookings.SingleAsync()).ClientName);
        }

        [Theory]
        [InlineData("400", 40000)]
        [InlineData("0", 0)]
        [InlineData("19.99", 1999)]
        [InlineData("19.995", 2000)]
        [InlineData("0.004", 0)]
        public void Dollars_become_whole_cents(string dollars, int cents) =>
            Assert.Equal(cents, BookingRecords.ToCents(decimal.Parse(dollars, System.Globalization.CultureInfo.InvariantCulture)));

        [Theory]
        [InlineData(null)]
        [InlineData("-1")]
        [InlineData("99999999999")]
        public void A_price_that_is_missing_or_impossible_is_no_price(string? dollars) =>
            Assert.Null(BookingRecords.ToCents(dollars == null ? null : decimal.Parse(dollars, System.Globalization.CultureInfo.InvariantCulture)));

        [Fact]
        public void A_booking_being_recorded_never_prints_the_client()
        {
            var text = Booking("event-1", Now).ToString();

            Assert.DoesNotContain("Dana", text);
            Assert.DoesNotContain("dana@example.com", text);
            Assert.Contains("family", text);
        }

        [Fact]
        public async Task The_list_gives_each_booking_its_client_and_its_state_from_the_calendar()
        {
            var pending = await host.Context.RecordSessionBookingAsync(Booking("event-a", Now.AddDays(2)));
            var confirmed = await host.Context.RecordSessionBookingAsync(Booking("event-b", Now.AddDays(9)) with { ClientName = "Sam Reyes", SocialHandle = "@samreyes" });
            Returns(
                Event("event-b", "Family Session – Sam Reyes", Now.AddDays(9), tentative: false),
                Event("event-a", $"{CreateBookingCommandHandler.PendingPrefix}Family Session – Dana Castillo", Now.AddDays(2), tentative: true));

            var result = await Ask();

            Assert.True(result.CalendarAvailable);
            Assert.Equal([pending.SessionBookingId.ToString(), confirmed.SessionBookingId.ToString()], result.Bookings.Select(b => b.Id));
            Assert.Equal([BookingListStates.Pending, BookingListStates.Confirmed], result.Bookings.Select(b => b.State));
            Assert.Equal("Family Session – Dana Castillo", result.Bookings[0].Title);
            Assert.Equal("dana@example.com", result.Bookings[0].Details!.ClientEmail);
            Assert.Equal("Sam Reyes", result.Bookings[1].Details!.ClientName);
            Assert.Equal("@samreyes", result.Bookings[1].Details!.SocialHandle);
            Assert.Null(result.Bookings[0].Details!.SocialHandle);
        }

        [Fact]
        public async Task A_booking_the_photographer_moved_is_listed_at_its_new_time()
        {
            await host.Context.RecordSessionBookingAsync(Booking("event-a", Now.AddDays(2)));
            Returns(Event("event-a", "Family Session – Dana Castillo", Now.AddDays(5), tentative: false));

            var booking = Assert.Single((await Ask()).Bookings);

            Assert.Equal(Now.AddDays(5), booking.Start);
            Assert.Equal(Now.AddDays(5).AddHours(1), booking.End);
            Assert.NotNull(booking.Details);
        }

        [Fact]
        public async Task A_past_booking_moved_into_the_future_is_upcoming_and_keeps_its_client()
        {
            await host.Context.RecordSessionBookingAsync(Booking("event-a", Now.AddDays(-3)));
            Returns(Event("event-a", "Family Session – Dana Castillo", Now.AddDays(4), tentative: false));

            var booking = Assert.Single((await Ask()).Bookings);

            Assert.Equal(Now.AddDays(4), booking.Start);
            Assert.Equal("Dana Castillo", booking.Details!.ClientName);
        }

        [Fact]
        public async Task A_booking_made_before_records_were_kept_is_listed_from_its_calendar_event()
        {
            Returns(Event("old-event", $"{CreateBookingCommandHandler.PendingPrefix}Mini Session – Reyes", Now.AddDays(1), tentative: true));

            var booking = Assert.Single((await Ask()).Bookings);

            Assert.Equal("old-event", booking.Id);
            Assert.Equal("Mini Session – Reyes", booking.Title);
            Assert.Equal(BookingListStates.Pending, booking.State);
            Assert.Null(booking.Details);
        }

        [Fact]
        public async Task A_booking_taken_off_the_calendar_is_still_listed_and_says_so()
        {
            await host.Context.RecordSessionBookingAsync(Booking("event-a", Now.AddDays(2)));
            Returns();

            var booking = Assert.Single((await Ask()).Bookings);

            Assert.Equal(BookingListStates.NotOnCalendar, booking.State);
            Assert.Equal(Now.AddDays(2), booking.Start);
        }

        [Fact]
        public async Task Without_the_calendar_the_records_are_listed_with_no_state()
        {
            await host.Context.RecordSessionBookingAsync(Booking("event-a", Now.AddDays(2)));
            calendar.Setup(c => c.GetTaggedEventsAsync(It.IsAny<DateTimeOffset>(), It.IsAny<DateTimeOffset>(), It.IsAny<string>(),
                It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .ThrowsAsync(new CalendarAuthorizationException(CalendarAuthorizationFailure.Forbidden, "no access"));

            var result = await Ask();

            Assert.False(result.CalendarAvailable);
            Assert.Equal(BookingListStates.Unknown, Assert.Single(result.Bookings).State);
        }

        [Fact]
        public async Task Upcoming_and_past_are_separate_lists_each_nearest_to_now_first()
        {
            await host.Context.RecordSessionBookingAsync(Booking("past-1", Now.AddDays(-20)));
            await host.Context.RecordSessionBookingAsync(Booking("past-2", Now.AddDays(-2)));
            await host.Context.RecordSessionBookingAsync(Booking("too-old", Now.AddDays(-GetBookingsQueryHandler.PastDays - 5)));
            await host.Context.RecordSessionBookingAsync(Booking("next-1", Now.AddDays(1)));
            await host.Context.RecordSessionBookingAsync(Booking("next-2", Now.AddDays(30)));
            Returns();

            var upcoming = await Ask();
            var past = await Ask(BookingRanges.Past);

            Assert.Equal([Now.AddDays(1), Now.AddDays(30)], upcoming.Bookings.Select(b => b.Start));
            Assert.Equal([Now.AddDays(-2), Now.AddDays(-20)], past.Bookings.Select(b => b.Start));
        }

        [Fact]
        public async Task The_calendar_is_asked_only_for_bookings_in_the_range()
        {
            Returns();

            await Ask();
            await Ask(BookingRanges.Past);

            calendar.Verify(c => c.GetTaggedEventsAsync(Now, Now.AddDays(GetBookingsQueryHandler.UpcomingDays),
                CreateBookingCommandHandler.SourceProperty, "true", It.IsAny<CancellationToken>()), Times.Once);
            calendar.Verify(c => c.GetTaggedEventsAsync(Now.AddDays(-GetBookingsQueryHandler.PastDays), Now,
                CreateBookingCommandHandler.SourceProperty, "true", It.IsAny<CancellationToken>()), Times.Once);
        }

        [Fact]
        public async Task A_session_under_way_is_past_not_upcoming()
        {
            await host.Context.RecordSessionBookingAsync(Booking("event-a", Now.AddMinutes(-20)));
            Returns(Event("event-a", "Family Session – Dana Castillo", Now.AddMinutes(-20), tentative: false));

            Assert.Empty((await Ask()).Bookings);
            Assert.Single((await Ask(BookingRanges.Past)).Bookings);
        }

        private static NewSessionBooking Booking(string eventId, DateTimeOffset start) =>
            new(eventId, 7, "family", "Family Session", 60, 400m, false, start, "Dana Castillo", "dana@example.com", null, null, null, null);

        private static TaggedCalendarEvent Event(string id, string summary, DateTimeOffset start, bool tentative) =>
            new(id, summary, start, start.AddHours(1), tentative);

        private void Returns(params TaggedCalendarEvent[] events) =>
            calendar.Setup(c => c.GetTaggedEventsAsync(It.IsAny<DateTimeOffset>(), It.IsAny<DateTimeOffset>(), It.IsAny<string>(),
                It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync([.. events]);

        private Task<BookingListModel> Ask(string? range = null)
        {
            // A site that isn't offered payments: the list is as it was before deposits existed
            var context = host.OtherContext();
            var connections = new Elysian.Application.Features.Payments.PaymentConnections(context, Mock.Of<IPaymentGateway>(),
                Microsoft.Extensions.Options.Options.Create(new Elysian.Infrastructure.Settings.StripeSettings()), host.TenantAccessor, new FixedClock());
            var deposits = new Elysian.Application.Features.Payments.Deposits(connections,
                new Elysian.Infrastructure.Services.FixedTenantSettings<Elysian.Infrastructure.Settings.BookingSettings>(new Elysian.Infrastructure.Settings.BookingSettings()));
            return new GetBookingsQueryHandler(context, calendar.Object, new FixedClock(), deposits, NullLogger<GetBookingsQueryHandler>.Instance)
                .Handle(new GetBookingsQuery(range), default);
        }

        private sealed class FixedClock : TimeProvider
        {
            public override DateTimeOffset GetUtcNow() => Now;
        }
    }
}
