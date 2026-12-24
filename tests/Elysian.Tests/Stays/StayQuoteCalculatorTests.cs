using Elysian.Application.Features.Stays;

namespace Elysian.Tests.Stays
{
    /// <summary>What a stay costs and whether its dates follow the property's rules. 1 January 2027 is a Friday.</summary>
    public class StayQuoteCalculatorTests
    {
        private static readonly DateOnly Today = new(2026, 12, 24);
        private static readonly StayPricing Pricing = new(20000, 25000, [5, 6], 7500,
            [new StayTax("Occupancy tax", 8.5m), new StayTax("Sales tax", 4m, OnCleaning: true)], MinNights: 2, MaxNights: 14, MinNoticeDays: 1, MaxAdvanceDays: 365,
            CheckInDays: [], MaxGuests: 6);

        private static DateOnly Jan(int day) => new(2027, 1, day);

        private static StayQuoteResult Quote(DateOnly checkIn, DateOnly checkOut, int guests = 2, StayPricing? pricing = null, IReadOnlyList<StaySeason>? seasons = null, bool forOwner = false) =>
            StayQuoteCalculator.Quote(pricing ?? Pricing, seasons ?? [], checkIn, checkOut, guests, Today, forOwner);

        [Fact]
        public void A_stay_is_its_nights_the_cleaning_fee_and_each_tax_on_what_it_applies_to()
        {
            // Monday to Friday: four weeknights. The Friday is the day they leave, and its night is not theirs.
            var quote = Quote(Jan(4), Jan(8)).Quote!;

            Assert.Equal((4, 2, "usd"), (quote.Nights, quote.Guests, quote.Currency));
            Assert.Equal([Jan(4), Jan(5), Jan(6), Jan(7)], quote.PerNight.Select(n => n.Night));
            Assert.All(quote.PerNight, n => Assert.Equal((20000L, (string?)null), (n.Cents, n.Season)));
            Assert.Equal((80000L, 7500L), (quote.NightsCents, quote.CleaningCents));
            // 8.5% of the nights; 4% of the nights and the cleaning fee
            Assert.Equal([("Occupancy tax", 6800L), ("Sales tax", 3500L)], quote.Taxes.Select(t => (t.Name, t.Cents)));
            Assert.Equal((10300L, 97800L), (quote.TaxCents, quote.TotalCents));
        }

        [Fact]
        public void Weekend_nights_cost_the_weekend_rate_where_there_is_one()
        {
            // Thursday, Friday, Saturday
            Assert.Equal([20000L, 25000L, 25000L], Quote(Jan(7), Jan(10)).Quote!.PerNight.Select(n => n.Cents));
            // No weekend rate: every night the same
            Assert.Equal([20000L, 20000L, 20000L], Quote(Jan(7), Jan(10), pricing: Pricing with { WeekendCents = null }).Quote!.PerNight.Select(n => n.Cents));
            // The owner says which nights are the weekend
            Assert.Equal([25000L, 20000L, 20000L], Quote(Jan(7), Jan(10), pricing: Pricing with { WeekendNights = [4] }).Quote!.PerNight.Select(n => n.Cents));
        }

        [Fact]
        public void A_seasonal_rate_prices_its_nights_and_the_one_that_starts_later_wins()
        {
            StaySeason[] seasons =
            [
                new("Winter", new(2026, 12, 1), new(2027, 2, 28), 30000, null, 3),
                new("New Year", new(2026, 12, 30), Jan(2), 50000, 60000, null),
            ];

            // Wednesday 30 December to Tuesday 5 January
            var quote = Quote(new(2026, 12, 30), Jan(5), seasons: seasons).Quote!;

            Assert.Equal([("New Year", 50000L), ("New Year", 50000L), ("New Year", 60000L), ("New Year", 60000L), ("Winter", 30000L), ("Winter", 30000L)],
                quote.PerNight.Select(n => (n.Season!, n.Cents)));
            // A season with no weekend rate charges its own nightly rate at the weekend, not the property's weekend rate
            Assert.Equal([30000L, 30000L, 30000L], Quote(Jan(8), Jan(11), seasons: seasons).Quote!.PerNight.Select(n => n.Cents));
            // Outside every season, the property's own rates
            Assert.Equal([20000L, 20000L], Quote(new(2027, 3, 1), new(2027, 3, 3), seasons: seasons).Quote!.PerNight.Select(n => n.Cents));

            // Two that start on the same day: the shorter is the more particular
            StaySeason[] together = [new("Long", Jan(1), Jan(31), 30000, null, null), new("Short", Jan(1), Jan(3), 40000, null, null)];
            Assert.Equal("Short", StayQuoteCalculator.SeasonFor(together, Jan(2))!.Name);
            Assert.Equal("Long", StayQuoteCalculator.SeasonFor(together, Jan(4))!.Name);
            Assert.Null(StayQuoteCalculator.SeasonFor(together, new(2027, 2, 1)));
        }

        [Fact]
        public void The_shortest_stay_is_the_one_for_the_season_the_guest_arrives_in()
        {
            StaySeason[] seasons = [new("Winter", Jan(1), Jan(31), 30000, null, 3)];

            var tooShort = Quote(Jan(4), Jan(6), seasons: seasons);
            Assert.Equal((StayQuoteProblems.TooShort, "The shortest stay for these dates is 3 nights."), (tooShort.Problem, tooShort.Message));
            Assert.True(Quote(Jan(4), Jan(7), seasons: seasons).Ok);
            // Outside the season the property's own two nights apply
            Assert.True(Quote(new(2027, 2, 1), new(2027, 2, 3), seasons: seasons).Ok);
            Assert.Equal("The shortest stay for these dates is 2 nights.", Quote(new(2027, 2, 1), new(2027, 2, 2), seasons: seasons).Message);
            Assert.Equal("The shortest stay for these dates is one night.",
                Quote(Jan(4), Jan(5), seasons: [new("Winter", Jan(1), Jan(31), 30000, null, 1)], pricing: Pricing with { MinNights = 1 }) is { Ok: true } ? "The shortest stay for these dates is one night." : "refused");
        }

        [Theory]
        // Leaves before, or the day, they arrive
        [InlineData("2027-01-08", "2027-01-08", 2, StayQuoteProblems.Dates, "Choose a check-out date after your check-in date.")]
        [InlineData("2027-01-08", "2027-01-04", 2, StayQuoteProblems.Dates, "Choose a check-out date after your check-in date.")]
        // Too many, or nobody
        [InlineData("2027-01-04", "2027-01-08", 7, StayQuoteProblems.Guests, "This place sleeps up to 6 guests.")]
        [InlineData("2027-01-04", "2027-01-08", 0, StayQuoteProblems.Guests, "This place sleeps up to 6 guests.")]
        // Yesterday, and today with a day's notice asked for
        [InlineData("2026-12-23", "2026-12-27", 2, StayQuoteProblems.Past, "That check-in date has passed. Please choose another.")]
        [InlineData("2026-12-24", "2026-12-27", 2, StayQuoteProblems.TooSoon, "The earliest check-in is Friday, December 25.")]
        // Ends after the calendar closes
        [InlineData("2027-12-20", "2027-12-25", 2, StayQuoteProblems.TooFar, "Stays can be booked up to Friday, December 24 for now.")]
        // Longer than the owner lets
        [InlineData("2027-01-04", "2027-01-19", 2, StayQuoteProblems.TooLong, "The longest stay here is 14 nights.")]
        [InlineData("2027-01-04", "2029-01-04", 2, StayQuoteProblems.TooLong, "The longest stay here is 14 nights.")]
        public void Dates_that_break_a_rule_are_refused_in_words_a_guest_can_act_on(string checkIn, string checkOut, int guests, string problem, string message)
        {
            var result = Quote(DateOnly.Parse(checkIn), DateOnly.Parse(checkOut), guests);

            Assert.False(result.Ok);
            Assert.Null(result.Quote);
            Assert.Equal((problem, message), (result.Problem, result.Message));
        }

        [Fact]
        public void The_edges_of_each_rule_are_allowed()
        {
            // Tomorrow with a day's notice; today with none
            Assert.True(Quote(new(2026, 12, 25), new(2026, 12, 27)).Ok);
            Assert.True(Quote(Today, Today.AddDays(2), pricing: Pricing with { MinNoticeDays = 0 }).Ok);
            // Ending on the very day the calendar closes
            Assert.True(Quote(new(2027, 12, 20), new(2027, 12, 24)).Ok);
            // Exactly the shortest and the longest
            Assert.True(Quote(Jan(4), Jan(6)).Ok);
            Assert.True(Quote(Jan(4), Jan(18)).Ok);
            Assert.True(Quote(Jan(4), Jan(8), guests: 6).Ok);
            Assert.Equal("This place sleeps one guest.", Quote(Jan(4), Jan(8), guests: 2, pricing: Pricing with { MaxGuests = 1 }).Message);
        }

        [Fact]
        public void A_stay_may_have_to_start_on_certain_days()
        {
            var weekends = Pricing with { CheckInDays = [6, 5] };

            var refused = Quote(Jan(4), Jan(8), pricing: weekends);
            Assert.Equal((StayQuoteProblems.CheckInDay, "Stays here start on a Friday or Saturday."), (refused.Problem, refused.Message));
            Assert.True(Quote(Jan(8), Jan(11), pricing: weekends).Ok);
            Assert.Equal("Stays here start on a Sunday.", Quote(Jan(4), Jan(8), pricing: Pricing with { CheckInDays = [0] }).Message);
            Assert.Equal("Stays here start on a Sunday, Friday or Saturday.", Quote(Jan(4), Jan(8), pricing: Pricing with { CheckInDays = [5, 0, 6] }).Message);
        }

        [Fact]
        public void A_property_with_no_price_cant_be_booked_by_anyone()
        {
            var none = Pricing with { NightlyCents = null, WeekendCents = null };

            Assert.Equal(StayQuoteProblems.NotBookable, Quote(Jan(4), Jan(8), pricing: none).Problem);
            Assert.Equal(StayQuoteProblems.NotBookable, Quote(Jan(4), Jan(8), pricing: none, forOwner: true).Problem);
            Assert.False(none.Bookable);
            Assert.Null(StayQuoteCalculator.FromCents(none, [], Today));
        }

        [Fact]
        public void An_owner_entering_a_stay_is_held_to_none_of_the_rules_made_for_guests()
        {
            // Last week, one night, nine people, on a day stays don't start
            var quote = Quote(new(2026, 12, 14), new(2026, 12, 15), guests: 9, pricing: Pricing with { CheckInDays = [5] }, forOwner: true);

            Assert.True(quote.Ok);
            Assert.Equal(20000 + 7500 + 1700 + 1100, quote.Quote!.TotalCents);
            // The dates still have to be dates, and no stay is longer than a year
            Assert.Equal(StayQuoteProblems.Dates, Quote(Jan(8), Jan(8), forOwner: true).Problem);
            Assert.Equal(StayQuoteProblems.TooLong, Quote(Jan(4), new(2029, 1, 4), forOwner: true).Problem);
        }

        [Theory]
        [InlineData(333, "7.5", 25)]     // 24.975
        [InlineData(250, "0.5", 1)]      // 1.25
        [InlineData(100, "2.5", 3)]      // 2.5: a half goes up
        [InlineData(100, "0.5", 1)]      // 0.5
        [InlineData(80000, "8.5", 6800)]
        [InlineData(0, "8.5", 0)]
        public void A_percentage_is_taken_to_the_nearest_cent(long cents, string percent, long expected)
        {
            Assert.Equal(expected, StayQuoteCalculator.Percent(cents, decimal.Parse(percent, System.Globalization.CultureInfo.InvariantCulture)));
        }

        [Fact]
        public void The_first_price_a_visitor_sees_is_the_least_a_night_costs_from_today()
        {
            Assert.Equal(20000, StayQuoteCalculator.FromCents(Pricing, [], Today));
            Assert.Equal(15000, StayQuoteCalculator.FromCents(Pricing with { WeekendCents = 15000 }, [], Today));
            // A cheaper season still to come counts; one that has ended, or starts after the calendar closes, doesn't
            Assert.Equal(12000, StayQuoteCalculator.FromCents(Pricing, [new("Spring", new(2027, 3, 1), new(2027, 3, 31), 12000, null, null)], Today));
            Assert.Equal(9000, StayQuoteCalculator.FromCents(Pricing, [new("Spring", new(2027, 3, 1), new(2027, 3, 31), 12000, 9000, null)], Today));
            Assert.Equal(20000, StayQuoteCalculator.FromCents(Pricing, [new("Autumn", new(2026, 9, 1), new(2026, 12, 23), 12000, null, null)], Today));
            Assert.Equal(20000, StayQuoteCalculator.FromCents(Pricing, [new("Far off", new(2028, 3, 1), new(2028, 3, 31), 12000, null, null)], Today));
        }

        [Fact]
        public void Taxes_and_quotes_are_kept_as_json_and_read_back_and_an_unreadable_one_stops_nothing()
        {
            var taxes = StayPricingRead.Taxes(StayPricingRead.TaxesJson(Pricing.Taxes));
            Assert.Equal(Pricing.Taxes, taxes);
            Assert.Null(StayPricingRead.TaxesJson([]));
            Assert.Empty(StayPricingRead.Taxes(null));
            Assert.Empty(StayPricingRead.Taxes("{not json"));

            var quote = Quote(Jan(4), Jan(8)).Quote!;
            var read = StayPricingRead.Quote(StayPricingRead.QuoteJson(quote))!;
            Assert.Equal((quote.CheckIn, quote.CheckOut, quote.TotalCents, quote.PerNight.Count), (read.CheckIn, read.CheckOut, read.TotalCents, read.PerNight.Count));
            Assert.Null(StayPricingRead.Quote("nonsense"));
            Assert.Null(StayPricingRead.Quote(null));
        }
    }
}
