using Elysian.Application.Features.Business;
using Elysian.Application.Features.Shop;

namespace Elysian.Tests.Shop
{
    /// <summary>
    /// The times a service can be booked for: plain clocks, with nothing read from anywhere. It is 10 in the
    /// morning on Thursday 24 December 2026 in New York, at a place open 9 to 5 Monday to Saturday.
    /// </summary>
    public class ShopAppointmentsTests
    {
        private static readonly TimeZoneInfo NewYork = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");
        private static readonly DateTimeOffset Now = new(2026, 12, 24, 15, 0, 0, TimeSpan.Zero);
        private static readonly IReadOnlyList<HoursWindow> Week = [.. Enumerable.Range(1, 6).Select(day => new HoursWindow(day, "09:00", "17:00"))];

        /// <summary>A moment on New York's clock that December (five hours behind UTC)</summary>
        private static DateTimeOffset At(int day, int hour, int minute = 0) => new DateTimeOffset(2026, 12, day, hour, minute, 0, TimeSpan.FromHours(-5)).ToUniversalTime();

        private static ShopServiceRules Rules(int step = 30, int lead = 0, int days = 0, int capacity = 1) => new(step, lead, days, capacity);

        private static HashSet<(DateTimeOffset, int)> Taken(params (DateTimeOffset Start, int Minutes, int Lane)[] appointments) =>
            [.. appointments.SelectMany(a => ShopAppointments.MarksOf(a.Start, a.Minutes).Select(mark => (mark, a.Lane)))];

        [Fact]
        public void Times_start_every_step_from_now_and_the_last_one_ends_at_closing()
        {
            var offered = ShopAppointments.Offer(Week, [], NewYork, Rules(), 60, Now);

            // Ten o'clock itself is on offer with no notice asked for; the last hour that fits is four to five
            Assert.Equal(At(24, 10), offered[0].Start);
            Assert.Equal(At(24, 11), offered[0].End);
            Assert.Equal(At(24, 16), offered[^1].Start);
            Assert.Equal(At(24, 17), offered[^1].End);
            Assert.Equal(13, offered.Count);
            Assert.All(offered, w => Assert.False(w.Full));
            Assert.All(offered.Zip(offered.Skip(1)), pair => Assert.Equal(TimeSpan.FromMinutes(30), pair.Second.Start - pair.First.Start));
        }

        [Theory]
        [InlineData(15, 45, 26)]  // 10:00 to 16:15
        [InlineData(30, 45, 13)]  // 10:00 to 16:00
        [InlineData(60, 45, 7)]   // 10:00 to 16:00
        [InlineData(30, 480, 0)]  // an eight-hour job has to start at nine
        public void The_step_sets_how_far_apart_they_start_and_the_length_how_late_the_last_can_be(int step, int minutes, int count)
        {
            var offered = ShopAppointments.Offer(Week, [], NewYork, Rules(step), minutes, Now);

            Assert.Equal(count, offered.Count);
            Assert.All(offered, w => Assert.Equal(TimeSpan.FromMinutes(minutes), w.End - w.Start));
            Assert.All(offered, w => Assert.True(w.End <= At(24, 17)));
        }

        [Fact]
        public void The_notice_a_booking_needs_takes_the_soonest_times_away()
        {
            var offered = ShopAppointments.Offer(Week, [], NewYork, Rules(lead: 120), 60, Now);

            Assert.Equal(At(24, 12), offered[0].Start);
        }

        [Fact]
        public void Days_ahead_are_counted_from_the_first_day_a_booking_could_be_and_closed_days_have_no_times()
        {
            // Thursday, Friday (Christmas Day, closed specially), Saturday, Sunday (never open), Monday
            var special = new[] { new SpecialDay("2026-12-25", Closed: true) };

            var offered = ShopAppointments.Offer(Week, special, NewYork, Rules(days: 4), 60, Now);

            var days = offered.Select(w => TimeZoneInfo.ConvertTime(w.Start, NewYork).Day).Distinct().ToList();
            Assert.Equal([24, 26, 28], days);
        }

        [Fact]
        public void Opening_at_an_odd_minute_the_first_time_is_the_next_quarter_hour()
        {
            var week = new[] { new HoursWindow(4, "09:10", "12:00") };

            var offered = ShopAppointments.Offer(week, [], NewYork, Rules(), 30, At(24, 8));

            Assert.Equal(At(24, 9, 15), offered[0].Start);
            Assert.All(offered, w => Assert.True(ShopAppointments.OnMark(w.Start)));
        }

        [Fact]
        public void A_time_someone_has_is_full_for_as_long_as_their_appointment_lasts_and_no_longer()
        {
            // Booked eleven to twelve. An hour starting at 10:30 or 11:30 would run into it; one at ten or at twelve wouldn't.
            var offered = ShopAppointments.Offer(Week, [], NewYork, Rules(), 60, Now, Taken((At(24, 11), 60, 0)));

            Assert.Equal([At(24, 10, 30), At(24, 11), At(24, 11, 30)], offered.Where(w => w.Full).Select(w => w.Start));
        }

        [Fact]
        public void With_two_at_once_a_time_is_full_only_when_both_are_taken()
        {
            var one = Taken((At(24, 11), 60, 0));
            var both = Taken((At(24, 11), 60, 0), (At(24, 11), 60, 1));

            Assert.DoesNotContain(ShopAppointments.Offer(Week, [], NewYork, Rules(capacity: 2), 60, Now, one), w => w.Full);
            Assert.Equal(3, ShopAppointments.Offer(Week, [], NewYork, Rules(capacity: 2), 60, Now, both).Count(w => w.Full));
        }

        [Fact]
        public void An_appointment_needs_one_person_for_the_whole_of_it()
        {
            // One is busy ten to eleven and the other eleven to twelve. At every moment somebody is free, and
            // nobody is free from half past ten to half past eleven.
            var taken = Taken((At(24, 10), 60, 0), (At(24, 11), 60, 1));

            var offered = ShopAppointments.Offer(Week, [], NewYork, Rules(capacity: 2), 60, Now, taken);

            Assert.True(offered.Single(w => w.Start == At(24, 10, 30)).Full);
            // The second is free at ten and the first at eleven
            Assert.False(offered.Single(w => w.Start == At(24, 10)).Full);
            Assert.False(offered.Single(w => w.Start == At(24, 11)).Full);
            Assert.Equal(1, ShopAppointments.FreeLane(At(24, 10), 60, 2, taken));
            Assert.Equal(0, ShopAppointments.FreeLane(At(24, 11), 60, 2, taken));
            Assert.Null(ShopAppointments.FreeLane(At(24, 10, 30), 60, 2, taken));
        }

        [Fact]
        public void A_length_that_isnt_a_whole_number_of_quarter_hours_takes_the_next_one_up()
        {
            // Twenty minutes holds two quarter hours: nobody else is booked into the ten left over
            Assert.Equal(2, ShopAppointments.Marks(20));
            Assert.Equal([At(24, 11), At(24, 11, 15)], ShopAppointments.MarksOf(At(24, 11), 20));

            var offered = ShopAppointments.Offer(Week, [], NewYork, Rules(step: 15), 20, Now, Taken((At(24, 11), 20, 0)));

            Assert.Equal([At(24, 10, 45), At(24, 11), At(24, 11, 15)], offered.Where(w => w.Full).Select(w => w.Start));
        }

        [Fact]
        public void Something_on_the_business_own_calendar_takes_the_times_it_overlaps_whoever_is_free()
        {
            var busy = new[] { new ShopBusy(At(24, 12, 10), At(24, 12, 50)) };

            var offered = ShopAppointments.Offer(Week, [], NewYork, Rules(capacity: 3), 30, Now, null, busy);

            Assert.Equal([At(24, 12), At(24, 12, 30)], offered.Where(w => w.Full).Select(w => w.Start));
        }

        [Fact]
        public void On_the_night_the_clocks_go_forward_no_time_is_offered_in_the_hour_that_isnt_there_and_every_appointment_is_as_long_as_it_is()
        {
            // Sunday 14 March 2027: two in the morning is three. A place open one to five that night.
            var week = new[] { new HoursWindow(0, "01:00", "05:00") };
            var now = new DateTimeOffset(2027, 3, 13, 12, 0, 0, TimeSpan.Zero);

            var offered = ShopAppointments.Offer(week, [], NewYork, Rules(days: 1), 60, now);

            Assert.NotEmpty(offered);
            Assert.All(offered, w => Assert.Equal(TimeSpan.FromHours(1), w.End - w.Start));
            Assert.All(offered, w => Assert.False(NewYork.IsInvalidTime(TimeZoneInfo.ConvertTime(w.Start, NewYork).DateTime)));
            Assert.DoesNotContain(offered, w => TimeZoneInfo.ConvertTime(w.Start, NewYork).Hour == 2);
            Assert.Equal(offered.Count, offered.Select(w => w.Start).Distinct().Count());
            Assert.All(offered, w => Assert.True(ShopAppointments.OnMark(w.Start)));
        }

        [Fact]
        public void Settings_out_of_range_are_brought_into_it()
        {
            // A step nobody can choose is half an hour; no capacity is one; a length under the least is a quarter hour
            var offered = ShopAppointments.Offer(Week, [], NewYork, new ShopServiceRules(7, -5, -1, 0), 1, Now, Taken((At(24, 11), 15, 0)));

            Assert.Equal(TimeSpan.FromMinutes(15), offered[0].End - offered[0].Start);
            Assert.Equal(TimeSpan.FromMinutes(30), offered[1].Start - offered[0].Start);
            Assert.True(offered.Single(w => w.Start == At(24, 11)).Full);
        }
    }
}
