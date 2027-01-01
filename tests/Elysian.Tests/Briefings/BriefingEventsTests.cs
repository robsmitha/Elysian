using Elysian.Application.Features.Briefings;
using Elysian.Application.Features.Briefings.Models;
using Elysian.Application.Features.Investments;
using Elysian.Application.Features.Investments.Models;
using Elysian.Application.Interfaces;
using static Elysian.Tests.Briefings.BriefingKit;

namespace Elysian.Tests.Briefings
{
    public class BriefingEventsTests
    {
        private static List<EventLine> Find(BriefingFacts facts, IReadOnlyDictionary<string, ToldEvent>? told = null, DateOnly? since = null,
            BriefingRules? rules = null) =>
            BriefingEvents.Find(facts, rules ?? Rules(), since ?? Monday, told ?? NothingTold);

        // ---- 8-Ks

        [Fact]
        public void A_serious_8K_comes_first_and_amendments_and_older_ones_are_left_out()
        {
            var facts = Facts() with
            {
                Filings = new FilingListModel
                {
                    Items =
                    [
                        Filing("ACMT", Monday, "1.03", "went into bankruptcy or receivership"),
                        Filing("ACMT", Monday, "5.02", "had a director or officer leave or join", amended: true, accession: "000123456727000013"),
                        Filing("BRCH", Friday, "1.01", "signed a major agreement", accession: "000123456727000014"),
                        Filing("BRCH", Monday, "1.01", "signed a major agreement", accession: "000123456727000015"),
                    ],
                },
            };

            var lines = Find(facts, rules: Rules(BriefingSections.Filings));

            Assert.Equal(2, lines.Count);
            var serious = Assert.Single(lines, l => l.Symbol == "ACMT").Line;
            Assert.Equal("8k:000123456727000012", serious.Key);
            Assert.Equal(1, serious.Tier);
            Assert.Equal("Filed an 8-K saying it went into bankruptcy or receivership (item 1.03).", serious.Text);
            Assert.Equal("8-K, filed Jan 11. SEC EDGAR.", serious.Source);
            Assert.Equal(2, Assert.Single(lines, l => l.Symbol == "BRCH").Line.Tier);
        }

        [Fact]
        public void An_event_already_told_with_the_same_facts_is_left_out_and_a_changed_one_is_an_update()
        {
            var facts = Facts() with { Filings = new FilingListModel { Items = [Filing("ACMT", Monday, "1.01", "signed a major agreement")] } };
            var filings = Rules(BriefingSections.Filings);
            var first = Assert.Single(Find(facts, rules: filings)).Line;

            Assert.Empty(Find(facts, Told((first.Key, first.Hash, Monday)), rules: filings));

            var updated = Assert.Single(Find(facts, Told((first.Key, "an older hash", Monday)), rules: filings)).Line;
            Assert.Equal(BriefingMarks.Update, updated.Mark);
            Assert.Null(updated.Corrects);
        }

        // ---- Insiders

        [Fact]
        public void Insider_purchases_count_from_100k_or_10_percent_more_shares_and_never_sales()
        {
            var facts = Facts() with
            {
                Insiders = new()
                {
                    ["ACMT"] =
                    [
                        Purchase("Jordan Example", Friday, 5_000, 40m, filed: Monday),
                        Purchase("Sam Sample", Friday, 100, 40m, after: 100_100, filed: Monday),
                        new InsiderTrade("Riley Placeholder", -9_000, Friday, "S", 41m, false, 1_000, Monday),
                    ],
                    ["BRCH"] = [Purchase("Casey Test", Friday, 500, 20m, after: 5_500, filed: Monday)],
                },
            };

            var lines = Find(facts, rules: Rules(BriefingSections.Insiders));
            var buys = lines.Where(l => l.Line.Kind == BriefingEventKinds.InsiderBuy).Select(l => l.Line).ToList();

            Assert.Equal(2, buys.Count);
            var big = Assert.Single(buys, b => b.Key == "insider:ACMT:Jordan Example:2027-01-08:P");
            Assert.StartsWith("An insider bought shares on the open market. Jordan Example bought 5,000 shares at $40.00 on Fri Jan 8, about $200,000.", big.Text);
            Assert.Equal("Form 4, filed Jan 11. Finnhub.", big.Source);
            var more = Assert.Single(buys, b => b.Key.StartsWith("insider:BRCH:", StringComparison.Ordinal));
            Assert.Contains("That adds 10.0% to what they held.", more.Text);
            Assert.DoesNotContain(lines, l => l.Line.Text.Contains("Riley Placeholder", StringComparison.Ordinal));
            Assert.DoesNotContain(lines, l => l.Line.Text.Contains("Sam Sample bought", StringComparison.Ordinal));
        }

        [Fact]
        public void Two_insiders_buying_within_14_days_is_a_line_at_the_top()
        {
            var facts = Facts() with
            {
                Insiders = new()
                {
                    ["ACMT"] =
                    [
                        Purchase("Jordan Example", Friday, 5_000, 40m, filed: Monday),
                        Purchase("Avery Sample", new DateOnly(2026, 12, 30), 3_000, 41m, filed: new DateOnly(2027, 1, 4)),
                    ],
                },
            };

            var several = Assert.Single(Find(facts, rules: Rules(BriefingSections.Insiders)), l => l.Line.Kind == BriefingEventKinds.InsidersSeveral).Line;
            Assert.Equal(1, several.Tier);
            Assert.Equal("2 insiders bought on the open market within 14 days: Avery Sample and Jordan Example, 8,000 shares in all, from Dec 30, 2026 to Jan 8.",
                several.Text);
        }

        [Fact]
        public void A_corrected_insider_filing_says_corrected()
        {
            var facts = Facts() with { Insiders = new() { ["ACMT"] = [Purchase("Jordan Example", Friday, 5_000, 40m, filed: Monday)] } };
            var key = "insider:ACMT:Jordan Example:2027-01-08:P";

            var line = Assert.Single(Find(facts, Told((key, "what it said before", Monday)), rules: Rules(BriefingSections.Insiders))).Line;

            Assert.Equal(BriefingMarks.Corrected, line.Mark);
            Assert.Equal(1, line.Corrects?.BriefingId);
        }

        // ---- Moves, highs and lows

        [Fact]
        public void Moves_use_the_floor_for_holdings_and_for_watched_stocks()
        {
            var alerts = new List<AlertModel>
            {
                new("ACMT", AlertKinds.BigMove, true, 50m, -4.2m, null, null, null),
                new("BRCH", AlertKinds.BigMove, true, 20m, 2.5m, null, null, null),
                new("CDRW", AlertKinds.BigMove, false, 12m, 6.1m, null, null, null),
            };
            var facts = Facts(Portfolio(alerts: alerts));

            var moves = Find(facts, rules: Rules(BriefingSections.Moves));

            Assert.Equal(["Closed down 4.2% on Mon Jan 11.", "Closed up 6.1% on Mon Jan 11."], Texts(moves));
            Assert.Equal("move:ACMT:2027-01-11", moves[0].Line.Key);
        }

        [Fact]
        public void No_moves_while_the_market_is_open_only_close_to_close()
        {
            var alerts = new List<AlertModel> { new("ACMT", AlertKinds.BigMove, true, 50m, -4.2m, null, null, null) };
            var facts = Facts(Portfolio(Open(Tuesday), alerts));

            Assert.Empty(Find(facts, rules: Rules(BriefingSections.Moves)));
        }

        [Fact]
        public void A_new_high_isnt_told_again_within_10_market_days_unless_it_flips()
        {
            var alerts = new List<AlertModel> { new("ACMT", AlertKinds.NewHigh, true, 50m, 1.2m, null, null, null) };
            var facts = Facts(Portfolio(alerts: alerts));
            var rules = Rules(BriefingSections.Moves);

            Assert.Single(Find(facts, rules: rules));
            Assert.Empty(Find(facts, Told(("52w-high:ACMT:2027-01-05", "x", new DateOnly(2027, 1, 5))), rules: rules));
            // A low told after that high: a new high is news again
            Assert.Single(Find(facts, Told(("52w-high:ACMT:2027-01-05", "x", new DateOnly(2027, 1, 5)), ("52w-low:ACMT:2027-01-07", "y", new DateOnly(2027, 1, 7))), rules: rules));
            // More than 10 market days ago
            Assert.Single(Find(facts, Told(("52w-high:ACMT:2026-12-21", "x", new DateOnly(2026, 12, 21))), rules: rules));
        }

        [Fact]
        public void A_watched_stocks_new_high_is_small()
        {
            var alerts = new List<AlertModel> { new("CDRW", AlertKinds.NewHigh, false, 12m, 6.1m, null, null, null) };
            var line = Assert.Single(Find(Facts(Portfolio(alerts: alerts)), rules: Rules(BriefingSections.Moves))).Line;
            Assert.True(line.Small);
        }

        // ---- Earnings

        [Fact]
        public void Earnings_against_the_estimate_and_tomorrows_report_as_a_reminder()
        {
            var alerts = new List<AlertModel> { new("ACMT", AlertKinds.Reported, true, 50m, null, 1.12m, 1.05m, Monday) };
            var facts = Facts(Portfolio(alerts: alerts)) with
            {
                Earnings = new EarningsModel { Upcoming = [new UpcomingEarningsModel("BRCH", "Birch Foods Co.", true, new DateOnly(2027, 1, 13), EarningsHours.BeforeOpen, 0.4m)] },
            };

            var lines = Find(facts, rules: Rules(BriefingSections.Earnings));

            var result = Assert.Single(lines, l => l.Line.Kind == BriefingEventKinds.EarningsResult).Line;
            Assert.Equal("Reported quarterly earnings on Mon Jan 11: $1.12 a share, above the $1.05 a share analysts estimated.", result.Text);
            var soon = Assert.Single(lines, l => l.Line.Kind == BriefingEventKinds.EarningsSoon).Line;
            Assert.True(soon.Reminder);
            Assert.Equal("Reports earnings tomorrow, Wed Jan 13, before the open.", soon.Text);
        }

        [Fact]
        public void A_report_within_the_week_is_mentioned_once_even_when_its_day_moves()
        {
            BriefingFacts On(DateOnly day) => Facts() with
            {
                Earnings = new EarningsModel { Upcoming = [new UpcomingEarningsModel("BRCH", "Birch Foods Co.", true, day, null, 0.4m)] },
            };

            // Tuesday Jan 12; Monday the 18th is a holiday, so the 20th is the fifth market day
            var line = Assert.Single(Find(On(new DateOnly(2027, 1, 20)), rules: Rules(BriefingSections.Earnings))).Line;
            Assert.StartsWith("Is expected to report earnings", line.Text);
            Assert.True(line.Reminder);
            Assert.Empty(Find(On(new DateOnly(2027, 1, 21)), rules: Rules(BriefingSections.Earnings)));
            Assert.Empty(Find(On(new DateOnly(2027, 1, 19)), rules: Rules(BriefingSections.Earnings), told: Told((line.Key, line.Hash, Monday))));
        }

        // ---- Dividends

        [Fact]
        public void A_raised_dividend_comes_first_the_usual_one_is_small_and_ex_dividend_tomorrow_is_a_reminder()
        {
            var facts = Facts() with
            {
                Dividends =
                [
                    Dividend("d1", "ACMT", new DateOnly(2026, 11, 2), 0.50m, new DateOnly(2026, 10, 12)),
                    Dividend("d2", "ACMT", new DateOnly(2027, 2, 1), 0.55m, Monday, pay: new DateOnly(2027, 2, 15)),
                    Dividend("d3", "BRCH", new DateOnly(2026, 10, 5), 0.25m, new DateOnly(2026, 9, 14)),
                    Dividend("d4", "BRCH", new DateOnly(2027, 1, 13), 0.25m, Monday, pay: new DateOnly(2027, 1, 29)),
                ],
            };

            var lines = Find(facts, rules: Rules(BriefingSections.Dividends));

            var raised = Assert.Single(lines, l => l.Line.Key == "div:d2").Line;
            Assert.Equal(BriefingEventKinds.DividendChanged, raised.Kind);
            Assert.Equal(1, raised.Tier);
            Assert.Equal("Raised its regular dividend to $0.55 a share from $0.50 (up 10.0%), going ex-dividend Feb 1 and paid Feb 15.", raised.Text);
            var usual = Assert.Single(lines, l => l.Line.Key == "div:d4").Line;
            Assert.True(usual.Small);
            var exDividend = Assert.Single(lines, l => l.Line.Key == "exdiv:d4").Line;
            Assert.True(exDividend.Reminder);
            Assert.Equal("Goes ex-dividend tomorrow, Wed Jan 13: $0.25 a share, paid Jan 29.", exDividend.Text);
        }

        // ---- The economy

        [Fact]
        public void CPI_that_came_out_is_told_only_with_the_month_it_covers()
        {
            var current = Facts() with { Economy = new EconomyModel { Inflation = new InflationModel(2.9m, new DateOnly(2026, 12, 1), Monday, 3.1m) } };
            var line = Assert.Single(Find(current, rules: Rules(BriefingSections.Economy))).Line;
            Assert.Equal("CPI for December came out Mon Jan 11: prices were 2.9% higher than a year before; 3.1% higher leaving out food and energy.", line.Text);

            // FRED still has November's: the old figure is never given as new
            var waiting = Facts() with { Economy = new EconomyModel { Inflation = new InflationModel(2.7m, new DateOnly(2026, 11, 1), Monday, 3.0m) } };
            var early = Assert.Single(Find(waiting, rules: Rules(BriefingSections.Economy))).Line;
            Assert.Equal("CPI came out Mon Jan 11. FRED doesn't have December's figures yet.", early.Text);
            Assert.Equal("waiting", early.Hash);
            Assert.DoesNotContain("2.7", early.Text);
        }

        [Fact]
        public void The_Fed_changed_kept_or_not_known_yet()
        {
            var decided = FomcCalendar.DecisionDays.First(d => d.Year == 2027);
            var today = MarketCalendar.NextMarketDay(decided);
            string Said(FedRateModel rate) => Assert.Single(BriefingEvents.Find(
                Facts(today: today) with { GatheredAt = BriefingSchedule.At(today, new TimeOnly(7, 0)), Economy = new EconomyModel { FedRate = rate } },
                Rules(BriefingSections.Economy), decided, NothingTold)).Line.Text;

            Assert.StartsWith("The Fed changed its target range to 4.00% to 4.25%", Said(new FedRateModel(4.0m, 4.25m, decided.AddDays(1), null, decided.AddDays(1))));
            Assert.StartsWith("The Fed kept its target range at 4.25% to 4.50%", Said(new FedRateModel(4.25m, 4.5m, new DateOnly(2026, 12, 10), null, decided.AddDays(1))));
            Assert.Contains("FRED doesn't have the range after it yet", Said(new FedRateModel(4.25m, 4.5m, new DateOnly(2026, 12, 10), null, decided)));
        }

        [Fact]
        public void CPI_tomorrow_is_a_reminder_with_the_last_figure()
        {
            var facts = Facts() with
            {
                Economy = new EconomyModel
                {
                    Inflation = new InflationModel(2.7m, new DateOnly(2026, 11, 1), new DateOnly(2026, 12, 10), 3.0m),
                    Coming = [new EconomyReportModel(EconomyReports.Cpi, "Inflation (CPI)", new DateOnly(2027, 1, 13))],
                },
            };

            var line = Assert.Single(Find(facts, rules: Rules(BriefingSections.Economy))).Line;

            Assert.True(line.Reminder);
            Assert.Equal("CPI comes out tomorrow, Wed Jan 13, at 8:30 AM ET (December's figures). Last time, prices were 2.7% higher than a year before; 3.0% higher leaving out food and energy.",
                line.Text);
            Assert.Equal("November's figures. FRED (BLS).", line.Source);
        }

        // ---- Congress

        [Fact]
        public void Congress_trades_are_a_count_by_stock_never_the_trades()
        {
            var facts = Facts() with
            {
                CongressLicensed = true,
                CongressTrades = [Trade(1, "ACMT", Monday), Trade(2, "ACMT", Monday, count: 2), Trade(3, "BRCH", Friday), Trade(4, "ACMT", Monday)],
            };

            var line = Assert.Single(Find(facts, Told(("congress:4", "1", Friday)), rules: Rules(BriefingSections.Congress))).Line;

            Assert.Equal("4 trades by members of Congress were newly disclosed: 3 in ACMT and 1 in BRCH. Who, when and how much are on the page.", line.Text);
            Assert.Equal(["congress:1", "congress:2", "congress:3"], line.Keys.ToList());
            Assert.DoesNotContain("$", line.Text);

            Assert.Empty(Find(facts with { CongressLicensed = false }, rules: Rules(BriefingSections.Congress)));
        }

        // ---- One stock over the limit

        [Fact]
        public void Over_the_limit_is_said_again_only_five_points_on_or_back_under()
        {
            var rules = Rules(BriefingSections.Limits);
            var over = Assert.Single(Find(Facts(), rules: rules)).Line;
            Assert.Equal("It's 30% of your portfolio, over your 25% limit for one stock.", over.Text);
            Assert.Equal("band:1", over.Hash);

            Assert.Empty(Find(Facts(), Told(("limit:ACMT", "band:1", Friday)), rules: rules));
            Assert.Equal(BriefingMarks.Update, Assert.Single(Find(Facts(), Told(("limit:ACMT", "band:0", Friday)), rules: rules)).Line.Mark);

            var under = Portfolio() with { Holdings = [Held("ACMT", "Acme Tools Inc.", 100, 40m, 24m), Held("BRCH", "Birch Foods Co.", 200, 20m, 20m)] };
            var back = Assert.Single(Find(Facts(under), Told(("limit:ACMT", "band:1", Friday)), rules: rules)).Line;
            Assert.Equal(BriefingEventKinds.BackUnderLimit, back.Kind);
        }
    }
}
