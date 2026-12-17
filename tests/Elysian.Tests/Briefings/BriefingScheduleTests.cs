using Elysian.Application.Features.Briefings;
using Elysian.Application.Features.Investments;
using Elysian.Domain.Data;

namespace Elysian.Tests.Briefings
{
    public class BriefingScheduleTests
    {
        private static readonly TimeOnly HalfPastSeven = new(7, 30);

        [Fact]
        public void The_calendar_lists_market_holidays_at_least_six_months_ahead()
        {
            // Fails when the holiday lists run short: add the next year's NYSE holidays and early closes to MarketCalendar
            var sixMonths = DateOnly.FromDateTime(DateTime.UtcNow).AddMonths(6);
            Assert.True(MarketCalendar.ListedThrough >= sixMonths, $"MarketCalendar lists holidays only through {MarketCalendar.ListedThrough}.");
            Assert.Contains(MarketCalendar.Holidays.Keys, d => d.Year == MarketCalendar.ListedThrough.Year);
        }

        [Fact]
        public void Holidays_and_early_closes()
        {
            var mlk = new DateOnly(2027, 1, 18);
            Assert.False(MarketCalendar.IsMarketDay(mlk));
            Assert.Equal("Martin Luther King Jr. Day", MarketCalendar.HolidayOn(mlk));
            Assert.Equal(new DateOnly(2027, 1, 19), MarketCalendar.NextMarketDay(new DateOnly(2027, 1, 15)));
            Assert.Equal(new DateOnly(2027, 1, 15), MarketCalendar.PreviousMarketDay(new DateOnly(2027, 1, 19)));

            var afterThanksgiving = new DateOnly(2027, 11, 26);
            Assert.True(MarketCalendar.IsMarketDay(afterThanksgiving));
            Assert.Equal(new TimeOnly(13, 0), MarketCalendar.ClosesEarlyOn(afterThanksgiving));
            Assert.Null(MarketCalendar.ClosesEarlyOn(new DateOnly(2027, 11, 29)));

            // Jan 1, 2028 is a Saturday, and NYSE doesn't close the Friday before
            Assert.True(MarketCalendar.IsMarketDay(new DateOnly(2027, 12, 31)));
            Assert.Equal(2, MarketCalendar.MarketDaysBetween(new DateOnly(2027, 1, 15), new DateOnly(2027, 1, 20)));
        }

        [Theory]
        // Spring forward on Sunday, March 14, 2027: 7:30 in New York is 12:30 UTC before and 11:30 UTC after
        [InlineData(2027, 3, 12, 12, 30)]
        [InlineData(2027, 3, 15, 11, 30)]
        // Fall back on Sunday, November 7, 2027
        [InlineData(2027, 11, 5, 11, 30)]
        [InlineData(2027, 11, 8, 12, 30)]
        public void The_time_stays_7_30_in_New_York_across_the_clock_change(int year, int month, int day, int utcHour, int utcMinute)
        {
            var slot = BriefingSchedule.Slot(new DateOnly(year, month, day), HalfPastSeven);
            Assert.Equal(new DateTimeOffset(year, month, day, utcHour, utcMinute, 0, TimeSpan.Zero), slot.DueAt);
            Assert.Equal(slot.DueAt.AddMinutes(-30), slot.BuildFrom);
            // A morning digest is emailed by 9:30 AM, or two hours after its time when that's later
            Assert.Equal(BriefingSchedule.At(slot.Day, new TimeOnly(9, 30)), slot.SendBy);
        }

        [Fact]
        public void An_evening_digest_is_emailed_within_two_hours()
        {
            var slot = BriefingSchedule.Slot(new DateOnly(2027, 1, 12), new TimeOnly(18, 0));
            Assert.Equal(slot.DueAt.AddHours(2), slot.SendBy);
        }

        [Theory]
        [InlineData(5, 0, true)]
        [InlineData(21, 0, true)]
        [InlineData(7, 45, true)]
        [InlineData(2, 30, false)]
        [InlineData(4, 45, false)]
        [InlineData(21, 15, false)]
        [InlineData(7, 40, false)]
        public void Times_run_from_5_AM_to_9_PM_on_the_quarter_hour(int hour, int minute, bool allowed) =>
            Assert.Equal(allowed, BriefingSchedule.IsAllowedTime(new TimeOnly(hour, minute)));

        [Fact]
        public void No_digest_on_a_market_holiday_or_a_day_not_picked()
        {
            var weekdays = BriefingSettings.Weekdays;
            // Martin Luther King Jr. Day, 2027
            Assert.Null(BriefingSchedule.Today(weekdays, HalfPastSeven, new DateTimeOffset(2027, 1, 18, 12, 0, 0, TimeSpan.Zero)));
            Assert.NotNull(BriefingSchedule.Today(weekdays, HalfPastSeven, new DateTimeOffset(2027, 1, 19, 12, 0, 0, TimeSpan.Zero)));

            var mondaysOnly = BriefingSchedule.Mask(["mon"]);
            Assert.Null(BriefingSchedule.Today(mondaysOnly, HalfPastSeven, new DateTimeOffset(2027, 1, 19, 12, 0, 0, TimeSpan.Zero)));
            // From the holiday Monday, the next Monday digest is a week later
            var next = BriefingSchedule.Next(mondaysOnly, HalfPastSeven, new DateTimeOffset(2027, 1, 15, 20, 0, 0, TimeSpan.Zero));
            Assert.Equal(new DateOnly(2027, 1, 25), next?.Day);
            Assert.Equal(["mon"], BriefingSchedule.Names(mondaysOnly));
        }

        [Fact]
        public void The_next_digest_skips_the_weekend()
        {
            // Friday at 8 AM in New York, after its 7:30 digest
            var next = BriefingSchedule.Next(BriefingSettings.Weekdays, HalfPastSeven, new DateTimeOffset(2027, 1, 8, 13, 0, 0, TimeSpan.Zero));
            Assert.Equal(new DateOnly(2027, 1, 11), next?.Day);
            Assert.Equal(new DateOnly(2027, 1, 4), BriefingSchedule.WeekStart(new DateOnly(2027, 1, 8)));
            Assert.Equal(new DateOnly(2027, 1, 13), BriefingSchedule.MarketDaysBefore(new DateOnly(2027, 1, 19), 3));
        }
    }
}
