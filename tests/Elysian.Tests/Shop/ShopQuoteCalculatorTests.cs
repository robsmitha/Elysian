using Elysian.Application.Features.Business;
using Elysian.Application.Features.Shop;
using Elysian.Domain.Data;

namespace Elysian.Tests.Shop
{
    /// <summary>What a cart comes to, and which times a location offers: plain sums and plain clocks, with nothing read from anywhere</summary>
    public class ShopQuoteCalculatorTests
    {
        private static ShopPricedLine Line(long unit, int quantity = 1, bool taxable = true) => new(unit, quantity, taxable);

        [Fact]
        public void Goods_alone_come_to_their_prices_times_their_quantities()
        {
            var sums = ShopQuoteCalculator.Sum([Line(1250, 2), Line(400)], new ShopSumTerms(0m));

            Assert.Equal(new ShopSums(2900, 0, 0, 0, 0, 2900, 0), sums);
        }

        [Theory]
        // rate, taxable goods, tax
        [InlineData("7", 1000, 70)]
        [InlineData("6.5", 999, 65)]      // 64.935 rounds up
        [InlineData("6.5", 1000, 65)]
        [InlineData("8.875", 1999, 177)]  // 177.41 rounds down
        [InlineData("7.5", 1, 0)]         // 0.075
        [InlineData("7.5", 7, 1)]         // 0.525 rounds up
        [InlineData("0", 5000, 0)]
        public void Tax_is_rounded_once_on_the_sum_half_up(string rate, long goods, long tax)
        {
            var sums = ShopQuoteCalculator.Sum([Line(goods)], new ShopSumTerms(decimal.Parse(rate, System.Globalization.CultureInfo.InvariantCulture)));

            Assert.Equal((tax, goods + tax), (sums.TaxCents, sums.TotalCents));
        }

        [Fact]
        public void Tax_is_charged_on_the_sum_and_never_line_by_line()
        {
            // Three lines of 33 cents at 10%: 3.3 each would round to 3, 3 and 3; the sum's 9.9 rounds to 10
            var sums = ShopQuoteCalculator.Sum([Line(33), Line(33), Line(33)], new ShopSumTerms(10m));

            Assert.Equal(10, sums.TaxCents);
        }

        [Fact]
        public void Only_taxable_goods_are_taxed()
        {
            var sums = ShopQuoteCalculator.Sum([Line(1000), Line(500, taxable: false)], new ShopSumTerms(10m));

            Assert.Equal((1500L, 100L, 1600L), (sums.SubtotalCents, sums.TaxCents, sums.TotalCents));
        }

        [Fact]
        public void A_percentage_discount_comes_off_the_goods_before_tax()
        {
            var sums = ShopQuoteCalculator.Sum([Line(2000)], new ShopSumTerms(10m, Discount: new ShopDiscountTerms(ShopDiscountKinds.Percent, 25)));

            Assert.Equal(new ShopSums(2000, 500, 0, 150, 0, 1650, 0), sums);
        }

        [Fact]
        public void An_amount_off_is_spread_across_taxed_and_untaxed_goods_in_proportion()
        {
            // $10 taxed and $30 untaxed, $8 off: a quarter of it ($2) falls on the taxed goods, leaving $8 to tax at 10%
            var sums = ShopQuoteCalculator.Sum([Line(1000), Line(3000, taxable: false)], new ShopSumTerms(10m, Discount: new ShopDiscountTerms(ShopDiscountKinds.Amount, 800)));

            Assert.Equal((800L, 80L, 3280L), (sums.DiscountCents, sums.TaxCents, sums.TotalCents));
        }

        [Fact]
        public void A_discount_never_takes_the_goods_below_nothing()
        {
            var sums = ShopQuoteCalculator.Sum([Line(500)], new ShopSumTerms(10m, FeeCents: 300, Discount: new ShopDiscountTerms(ShopDiscountKinds.Amount, 9999)));

            // The delivery charge is still owed
            Assert.Equal(new ShopSums(500, 500, 300, 0, 0, 300, 0), sums);
        }

        [Fact]
        public void A_delivery_charge_is_taxed_only_where_the_shop_says_so()
        {
            var untaxed = ShopQuoteCalculator.Sum([Line(1000)], new ShopSumTerms(10m, FeeCents: 500));
            var taxed = ShopQuoteCalculator.Sum([Line(1000)], new ShopSumTerms(10m, FeeCents: 500, TaxFee: true));

            Assert.Equal((100L, 1600L), (untaxed.TaxCents, untaxed.TotalCents));
            Assert.Equal((150L, 1650L), (taxed.TaxCents, taxed.TotalCents));
        }

        [Fact]
        public void A_tip_is_a_share_of_the_goods_before_any_discount_and_is_never_taxed()
        {
            var sums = ShopQuoteCalculator.Sum([Line(2000)], new ShopSumTerms(10m, FeeCents: 500, Discount: new ShopDiscountTerms(ShopDiscountKinds.Percent, 50), TipPercent: 15));

            Assert.Equal(new ShopSums(2000, 1000, 500, 100, 300, 1900, 0), sums);
        }

        [Theory]
        [InlineData(250L, 250L)]
        [InlineData(-5L, 0L)]
        [InlineData(999_999L, ShopQuoteCalculator.MaxTipCents)]
        public void A_typed_tip_is_taken_as_typed_within_reason(long typed, long tip)
        {
            Assert.Equal(tip, ShopQuoteCalculator.Sum([Line(1000)], new ShopSumTerms(0m, TipPercent: 20, TipCents: typed)).TipCents);
        }

        [Fact]
        public void The_platforms_share_is_of_the_goods_after_the_discount_and_of_nothing_else()
        {
            // $100 of goods, $20 off, $5 delivery, 10% tax, $10 tip; 2.5% of the $80 that was sold
            var sums = ShopQuoteCalculator.Sum([Line(10000)],
                new ShopSumTerms(10m, FeeCents: 500, Discount: new ShopDiscountTerms(ShopDiscountKinds.Amount, 2000), TipCents: 1000, PlatformFeeBps: 250));

            Assert.Equal((200L, 8000L + 500 + 800 + 1000), (sums.PlatformFeeCents, sums.TotalCents));
        }

        [Fact]
        public void With_no_share_set_the_platform_takes_nothing()
        {
            Assert.Equal(0, ShopQuoteCalculator.Sum([Line(10000)], new ShopSumTerms(10m)).PlatformFeeCents);
        }

        [Theory]
        // line, taxable part, subtotal, discount, rate, left, refund
        [InlineData(1000, 1000, 1000, 0, "10", 1100, 1100)]    // the whole order
        [InlineData(1000, 1000, 4000, 800, "10", 9999, 880)]   // a quarter of the goods: $10 less $2 of the discount, plus 80 cents of tax
        [InlineData(1000, 0, 2000, 0, "10", 9999, 1000)]       // an untaxed line gives back no tax
        [InlineData(1000, 1000, 1000, 0, "10", 600, 600)]      // never more than is left
        [InlineData(0, 0, 1000, 0, "10", 600, 0)]
        public void A_refund_by_line_gives_back_the_lines_price_less_its_discount_plus_its_tax(long line, long taxable, long subtotal, long discount, string rate, long left,
            long refund)
        {
            Assert.Equal(refund, ShopQuoteCalculator.RefundFor(line, taxable, subtotal, discount, decimal.Parse(rate, System.Globalization.CultureInfo.InvariantCulture), left));
        }

        // ---- Times. Mondays to Fridays 9 to 5 in New York; it is Thursday 24 December 2026.

        private static readonly TimeZoneInfo NewYork = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");
        private static readonly IReadOnlyList<HoursWindow> Week = [.. Enumerable.Range(1, 5).Select(day => new HoursWindow(day, "09:00", "17:00"))];

        /// <summary>A moment on the New York clock in December 2026 (five hours behind UTC)</summary>
        private static DateTimeOffset At(int day, int hour, int minute = 0) => new DateTimeOffset(2026, 12, day, hour, minute, 0, TimeSpan.FromHours(-5)).ToUniversalTime();

        private static ShopWindowRules Rules(int prep = 30, int slot = 60, int perSlot = 0, int daysAhead = 1, TimeOnly? cutoff = null) => new(prep, slot, perSlot, daysAhead, cutoff);

        [Fact]
        public void The_first_time_offered_is_the_first_that_starts_after_the_order_could_be_ready()
        {
            var offered = ShopWindows.Offer(Week, [], NewYork, Rules(prep: 30, slot: 60, daysAhead: 0), At(24, 10, 15));

            // Ready at 10:45: the 10:00 time has begun, so the first is 11:00, and the last begins at 4
            Assert.Equal(At(24, 11), offered[0].Start);
            Assert.Equal(At(24, 12), offered[0].End);
            Assert.Equal(At(24, 16), offered[^1].Start);
            Assert.Equal(6, offered.Count);
        }

        [Fact]
        public void Nothing_is_offered_on_a_day_the_location_is_closed_or_outside_its_hours()
        {
            // Thursday evening, looking two days ahead: Friday is open, Saturday is not
            var offered = ShopWindows.Offer(Week, [], NewYork, Rules(daysAhead: 2), At(24, 20));

            Assert.All(offered, w => Assert.Equal(At(25, 0).Date, w.Start.Date));
            Assert.Equal((At(25, 9), At(25, 16)), (offered[0].Start, offered[^1].Start));
        }

        [Fact]
        public void A_closed_date_offers_nothing_and_a_date_with_its_own_hours_offers_those()
        {
            IReadOnlyList<SpecialDay> special = [new("2026-12-25", true), new("2026-12-28", false, [new DayWindow("10:00", "12:00")])];

            var offered = ShopWindows.Offer(Week, special, NewYork, Rules(daysAhead: 4), At(24, 20));

            // Christmas Day is closed, the weekend is closed, and Monday is two hours long
            Assert.Equal([At(28, 10), At(28, 11)], offered.Select(w => w.Start));
        }

        [Fact]
        public void After_the_cutoff_the_first_time_is_tomorrows()
        {
            var before = ShopWindows.Offer(Week, [], NewYork, Rules(cutoff: new TimeOnly(14, 0)), At(24, 13, 59));
            var after = ShopWindows.Offer(Week, [], NewYork, Rules(cutoff: new TimeOnly(14, 0)), At(24, 14));

            Assert.Equal(At(24, 15), before[0].Start);
            Assert.Equal(At(25, 9), after[0].Start);
        }

        [Fact]
        public void A_time_that_has_its_orders_is_shown_as_full_and_one_with_no_limit_never_is()
        {
            var taken = new Dictionary<DateTimeOffset, int> { [At(24, 11)] = 2, [At(24, 12)] = 1 };

            var limited = ShopWindows.Offer(Week, [], NewYork, Rules(perSlot: 2, daysAhead: 0), At(24, 10), taken);
            var unlimited = ShopWindows.Offer(Week, [], NewYork, Rules(perSlot: 0, daysAhead: 0), At(24, 10), taken);

            Assert.Equal([true, false], limited.Take(2).Select(w => w.Full));
            Assert.DoesNotContain(unlimited, w => w.Full);
        }

        [Fact]
        public void Something_that_takes_longer_to_make_pushes_the_first_time_back()
        {
            // A cake that needs two days' notice, at a shop that otherwise needs half an hour
            var offered = ShopWindows.Offer(Week, [], NewYork, Rules(prep: 30, daysAhead: 2), At(24, 10), extraPrepMinutes: 2 * 24 * 60);

            // Ready Saturday at 10, when the shop is shut. The two days ahead are counted from then, so Monday is on offer
            // though it is four days out, and Tuesday is not.
            Assert.Equal((At(28, 9), At(28, 16)), (offered[0].Start, offered[^1].Start));
        }

        [Fact]
        public void The_last_time_of_an_opening_is_cut_to_the_closing_time_and_a_sliver_is_not_offered()
        {
            IReadOnlyList<HoursWindow> odd = [new(4, "09:00", "11:40"), new(5, "09:00", "11:10")];

            var offered = ShopWindows.Offer(odd, [], NewYork, Rules(prep: 0, slot: 60, daysAhead: 1), At(24, 8));

            // Thursday: 9, 10 and a short 11:00 to 11:40. Friday: 9 and 10; ten minutes from 11 is too little to offer.
            Assert.Equal([(At(24, 9), At(24, 10)), (At(24, 10), At(24, 11)), (At(24, 11), At(24, 11, 40)), (At(25, 9), At(25, 10)), (At(25, 10), At(25, 11))],
                offered.Select(w => (w.Start, w.End)));
        }

        [Fact]
        public void What_a_customer_chose_is_only_ever_one_of_the_times_offered()
        {
            var offered = ShopWindows.Offer(Week, [], NewYork, Rules(daysAhead: 0), At(24, 10));

            Assert.NotNull(ShopWindows.Find(offered, At(24, 11)));
            Assert.Null(ShopWindows.Find(offered, At(24, 11, 30)));
            Assert.Null(ShopWindows.Find(offered, At(24, 9)));
            Assert.Null(ShopWindows.Find(offered, null));
        }

        [Fact]
        public void The_hour_a_spring_day_skips_is_never_offered()
        {
            // Sunday 14 March 2027: clocks go from 2:00 to 3:00 in New York
            IReadOnlyList<HoursWindow> night = [new(0, "01:00", "05:00")];
            var now = new DateTimeOffset(2027, 3, 14, 0, 0, 0, TimeSpan.FromHours(-5)).ToUniversalTime();

            var offered = ShopWindows.Offer(night, [], NewYork, Rules(prep: 0, slot: 60, daysAhead: 0), now);

            Assert.Equal([1, 3, 4], offered.Select(w => TimeZoneInfo.ConvertTime(w.Start, NewYork).Hour));
        }
    }
}
