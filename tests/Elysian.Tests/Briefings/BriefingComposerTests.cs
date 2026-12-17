using Elysian.Application.Features.Briefings;
using Elysian.Application.Features.Briefings.Models;
using Elysian.Application.Features.Investments.Models;
using Elysian.Domain.Data;
using static Elysian.Tests.Briefings.BriefingKit;

namespace Elysian.Tests.Briefings
{
    public class BriefingComposerTests
    {
        private static ComposeContext Context(BriefingRules rules, int length = 8, bool firstOfWeek = false, bool nothingNewLine = false) =>
            new(BriefingKinds.Digest, Tuesday, new DateTimeOffset(2027, 1, 11, 12, 30, 0, TimeSpan.Zero), TuesdayDue, TuesdayDue.AddMinutes(-30),
                rules, length, firstOfWeek, Monday, nothingNewLine);

        /// <summary>A serious 8-K, two big moves (one held, one watched) and CPI</summary>
        private static BriefingFacts Busy() => Facts(Portfolio(alerts:
            [
                new("ACMT", AlertKinds.BigMove, true, 50m, -4.2m, null, null, null),
                new("CDRW", AlertKinds.BigMove, false, 12m, 6.1m, null, null, null),
            ])) with
        {
            Filings = new FilingListModel { Items = [Filing("BRCH", Monday, "1.03", "went into bankruptcy or receivership")] },
            Economy = new EconomyModel { Inflation = new InflationModel(2.9m, new DateOnly(2026, 12, 1), Monday, 3.1m) },
        };

        private static readonly BriefingRules BusyRules = Rules(BriefingSections.Filings, BriefingSections.Moves, BriefingSections.Economy);

        [Fact]
        public void Serious_first_then_stocks_you_hold_then_watched_then_the_economy()
        {
            var facts = Busy();
            var content = BriefingComposer.Compose(facts, BriefingEvents.Find(facts, BusyRules, Monday, NothingTold), Context(BusyRules))!;

            Assert.Equal(["Birch Foods Co., BRCH", "Acme Tools Inc., ACMT", "Cedarwood Labs, CDRW", "Economy"], content.Items.Select(i => i.Heading).ToList());
            Assert.Equal([1, 2, 3, 4], content.Items.Select(i => i.Number).ToList());
            Assert.Equal("you hold it, 30% of your portfolio", content.Items[1].Relation);
            Assert.Equal("on your watch list", content.Items[2].Relation);
            Assert.Equal(4, content.EmailCount);
            Assert.Equal("Prices are Monday's close.", content.PricesLine);
            Assert.True(content.FredNotice);
            Assert.False(content.CongressCredit);
            Assert.Equal(["SEC EDGAR", "Finnhub", "FRED"], content.Sources);
            Assert.Empty(content.NotChecked);
            // The next week holds Martin Luther King Jr. Day
            Assert.Equal("Coming up", content.ComingTitle);
            Assert.Contains(content.Coming, c => c.Date == new DateOnly(2027, 1, 18) && c.Text == "Market closed (Martin Luther King Jr. Day)");
        }

        [Fact]
        public void The_subject_and_preview_never_name_a_stock()
        {
            var facts = Busy();
            var content = BriefingComposer.Compose(facts, BriefingEvents.Find(facts, BusyRules, Monday, NothingTold), Context(BusyRules, length: 5))!;

            Assert.Equal("Market briefing · Tue, Jan 12 · 4 updates", content.Subject);
            Assert.Equal("A filing, big moves, and CPI.", content.Preview);
            foreach (var name in new[] { "ACMT", "BRCH", "CDRW", "Acme", "Birch", "Cedarwood" })
            {
                Assert.DoesNotContain(name, content.Subject);
                Assert.DoesNotContain(name, content.Preview);
            }
        }

        [Fact]
        public void An_email_holds_only_its_length_and_the_rest_are_on_the_page()
        {
            var facts = Busy();
            var content = BriefingComposer.Compose(facts, BriefingEvents.Find(facts, BusyRules, Monday, NothingTold), Context(BusyRules, length: 2))!;

            Assert.Equal(4, content.Items.Count);
            Assert.Equal(2, content.EmailCount);
            Assert.Contains("2 more on the page.", BriefingEmail.Render(content, "AAAAAAAAAAAAAAAAAAAAAA", "https://example.com", new string('t', 43), false).Text);
        }

        [Fact]
        public void Reminders_never_send_a_digest_and_small_items_wait_three_market_days()
        {
            BriefingLineModel Line(DateOnly on, bool reminder = false, bool small = false) =>
                new("k", "h", BriefingEventKinds.DividendDeclared, on, "text", null, "source") { Reminder = reminder, Small = small };

            Assert.False(BriefingComposer.WorthSending([Line(Tuesday, reminder: true)], Tuesday));
            Assert.False(BriefingComposer.WorthSending([Line(Monday, small: true)], Tuesday));
            Assert.True(BriefingComposer.WorthSending([Line(new DateOnly(2027, 1, 7), small: true)], Tuesday));
            Assert.True(BriefingComposer.WorthSending([Line(Monday)], Tuesday));
        }

        [Fact]
        public void A_quiet_day_sends_nothing_unless_the_person_asked_for_a_line()
        {
            var facts = Facts() with
            {
                Earnings = new EarningsModel { Upcoming = [new UpcomingEarningsModel("BRCH", "Birch Foods Co.", true, new DateOnly(2027, 1, 13), EarningsHours.BeforeOpen, 0.4m)] },
            };
            var rules = Rules(BriefingSections.Earnings);
            var lines = BriefingEvents.Find(facts, rules, Monday, NothingTold);
            Assert.Single(lines);

            Assert.Null(BriefingComposer.Compose(facts, lines, Context(rules)));

            var quiet = BriefingComposer.Compose(facts, lines, Context(rules, nothingNewLine: true))!;
            Assert.Empty(quiet.Items);
            Assert.Equal("Nothing new in your stocks since Monday. Next: Wednesday, Birch Foods Co. (BRCH) reports before the open.", quiet.NothingNewLine);
            Assert.Equal("Market briefing · Tue, Jan 12 · nothing new", quiet.Subject);
            Assert.Equal("Nothing new in your stocks today.", quiet.Preview);
        }

        [Fact]
        public void The_first_digest_of_a_week_says_what_moved_the_portfolio_last_week()
        {
            var facts = Busy() with
            {
                LastWeek = new LastWeekFacts(new DateOnly(2027, 1, 4), Friday, 10_000m,
                [
                    new LastWeekMove("ACMT", "Acme Tools Inc.", 100, 50m, 45m, -10m),
                    new LastWeekMove("BRCH", "Birch Foods Co.", 200, 20m, 21m, 5m),
                ], []),
            };

            var content = BriefingComposer.Compose(facts, BriefingEvents.Find(facts, BusyRules, Monday, NothingTold), Context(BusyRules, firstOfWeek: true))!;

            Assert.Equal(
            [
                "The holdings that moved your portfolio most from Mon Jan 4 to Fri Jan 8, as if you held today's shares all week:",
                "Acme Tools Inc. (ACMT) took 5.0 percentage points off the portfolio; it fell 10.0%.",
                "Birch Foods Co. (BRCH) added 2.0 percentage points to the portfolio; it rose 5.0%.",
            ], content.LastWeek);
            Assert.Equal("This week", content.ComingTitle);
        }

        [Fact]
        public void A_source_that_didnt_answer_is_not_checked_never_nothing_found()
        {
            var facts = Busy() with
            {
                Filings = new FilingListModel { ProviderDown = true },
                InsidersProviderFailed = true,
            };
            var rules = Rules(BriefingSections.Filings, BriefingSections.Moves, BriefingSections.Insiders);

            var content = BriefingComposer.Compose(facts, BriefingEvents.Find(facts, rules, Monday, NothingTold), Context(rules))!;

            Assert.Contains(content.NotChecked, n => n.StartsWith("SEC filings (SEC EDGAR didn't answer at ", StringComparison.Ordinal));
            Assert.Contains(content.NotChecked, n => n.StartsWith("insider trades (Finnhub didn't answer at ", StringComparison.Ordinal));
            Assert.Contains("Not checked: ", BriefingEmail.Render(content, "AAAAAAAAAAAAAAAAAAAAAA", "https://example.com", new string('t', 43), false).Text);
        }

        [Fact]
        public void A_correction_says_corrected_and_keeps_an_acronym_as_it_is()
        {
            var item = new BriefingItemModel
            {
                Lines =
                [
                    new BriefingLineModel("cpi:2027-01-11", "h", BriefingEventKinds.EconomyOut, Monday, "CPI for December came out Mon Jan 11.", null, "s", BriefingMarks.Update),
                    new BriefingLineModel("div:d2", "h", BriefingEventKinds.DividendChanged, Monday, "Raised its regular dividend to $0.55 a share.", null, "s", BriefingMarks.Corrected),
                ],
            };

            Assert.Equal(["Update: CPI for December came out Mon Jan 11.", "Corrected: raised its regular dividend to $0.55 a share."], BriefingEmail.Sentences(item));
        }
    }
}
