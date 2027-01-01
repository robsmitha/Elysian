using System.Text.Json;
using System.Text.RegularExpressions;
using Elysian.Application.Exceptions;
using Elysian.Application.Features.CongressTrades.Models;
using Elysian.Application.Features.CongressTrades.Queries;
using Elysian.Application.Features.Investments;
using Elysian.Application.Features.Investments.Models;
using Elysian.Application.Features.Scanners;
using Elysian.Application.Features.Scanners.Engine;
using Elysian.Application.Interfaces;
using Elysian.Domain.Data;
using Elysian.Infrastructure;
using Elysian.Tests.Assistant;
using Elysian.Tests.Investments;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Elysian.Tests.Scanners
{
    /// <summary>
    /// What is on record about each made-up stock, scripted: the context a night's scan reads for the stocks that
    /// fired, and the Form 4s saved for a stock. Nothing here asks anyone anything.
    /// </summary>
    internal sealed class MadeUpRecord : ISignalContextSource, IInsiderForms
    {
        public Dictionary<string, ContextFacts> OnRecord { get; } = new(StringComparer.Ordinal);

        /// <summary>A stock that isn't here never had its forms read</summary>
        public Dictionary<string, List<InsiderForm>> Forms { get; } = new(StringComparer.Ordinal);

        /// <summary>Every stock context was asked for, in order</summary>
        public List<string> Asked { get; } = [];

        /// <summary>The read fails, as a database or a provider might</summary>
        public bool Fails { get; set; }

        public Task<IReadOnlyDictionary<string, ContextFacts>> ReadAsync(IReadOnlyCollection<string> symbols, IReadOnlySet<string> companies, DateOnly firedOn,
            DateOnly today, CancellationToken cancellationToken)
        {
            Asked.AddRange(symbols);
            if (Fails) throw new InvalidOperationException("made-up failure");
            return Task.FromResult<IReadOnlyDictionary<string, ContextFacts>>(
                symbols.Where(OnRecord.ContainsKey).ToDictionary(s => s, s => OnRecord[s], StringComparer.Ordinal));
        }

        public Task<InsiderFormsRefresh> RefreshAsync(IReadOnlyCollection<string> stocks, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<IReadOnlyDictionary<string, IReadOnlyList<InsiderForm>>> GetAsync(IReadOnlyCollection<string> stocks, DateOnly since,
            CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyDictionary<string, IReadOnlyList<InsiderForm>>>(stocks.Where(Forms.ContainsKey)
                .ToDictionary(s => s, s => (IReadOnlyList<InsiderForm>)[.. Forms[s].Where(f => f.FiledOn >= since)], StringComparer.Ordinal));

        private static int made;

        /// <summary>A made-up Form 4: one person, one row</summary>
        public static InsiderForm Form(string person, DateOnly filed, string code, bool planned = false, bool officer = true, bool derivative = false) =>
            new($"0000000000-26-{++made:000000}", "4", filed,
                [new InsiderOwner(person, new InsiderRoles(false, officer, officer ? "Chief Financial Officer" : null, !officer, null))], planned,
                [new InsiderFormTrade(filed.AddDays(-1), code, 1_000, 50m, code is "S" or "F" or "G", 5_000, true, derivative)], "https://www.sec.gov/made-up");
    }

    /// <summary>
    /// Context by rules (robsmitha.com docs/market-scanners-plan.md, Part 4): which way each fact on record points, in
    /// words built by code. Every bar, stock, person and filing is made up.
    /// </summary>
    public class SignalContextRuleTests
    {
        private static readonly DateOnly Monday = ScanKit.Monday;
        private static readonly DateOnly Friday = new(2026, 12, 11);
        private static readonly List<PriceBar> Flat = ScanKit.Climb(60, Monday);

        private static List<ContextRow> Rows(string direction, ContextFacts facts, List<PriceBar>? bars = null, SectorFact? sector = null, int horizon = 10) =>
            SignalContextRules.Build(direction, Monday, SignalContextRules.WindowEnd(Monday, 1, horizon), BarSeries.From(bars ?? Flat), facts, sector);

        private static InsiderForm Form(string person, DateOnly filed, string code, bool planned = false, bool officer = true, bool derivative = false) =>
            MadeUpRecord.Form(person, filed, code, planned, officer, derivative);

        [Fact]
        public void The_window_is_counted_in_market_days()
        {
            // One day for the trigger and ten for the horizon, with Christmas Day closed
            Assert.Equal(new DateOnly(2026, 12, 30), SignalContextRules.WindowEnd(Monday, 1, 10));
            Assert.Equal(new DateOnly(2026, 12, 18), SignalContextRules.WindowEnd(Monday, 3, 1));
        }

        [Fact]
        public void Nothing_on_record_makes_no_rows()
        {
            Assert.Empty(Rows("up", new ContextFacts()));
            Assert.Empty(Rows("down", new ContextFacts([], [], [], [], [], [], [], [])));
        }

        // ---- Results

        [Fact]
        public void Results_and_the_first_days_move_on_the_signals_side_support_it()
        {
            var beat = new ContextFacts(Earnings: [new EarningsDate(Friday, EarningsHours.AfterClose, 1.00m, 1.20m)]);
            var rose = ScanKit.Climb(59, Friday).Then(0.05);

            var up = Assert.Single(Rows("up", beat, rose));
            Assert.Equal((ContextKinds.EarningsResult, Stances.Supports, SignalContextRules.Finnhub, Friday, false), (up.Kind, up.Stance, up.Source, up.Date, up.InWindow));
            Assert.StartsWith("Results on Dec 11: earnings of $1.20 a share against $1.00 expected, and the stock closed up 5.0% on Dec 14.", up.Line);
            Assert.Equal(Stances.Contradicts, Assert.Single(Rows("down", beat, rose)).Stance);

            var missed = new ContextFacts(Earnings: [new EarningsDate(Monday, EarningsHours.BeforeOpen, 1.00m, -0.10m)]);
            var fell = ScanKit.Climb(59, Friday).Then(-0.04);
            var down = Assert.Single(Rows("down", missed, fell));
            Assert.Equal(Stances.Supports, down.Stance);
            Assert.Contains("earnings of -$0.10 a share against $1.00 expected, and the stock closed down 4.0% on Dec 14.", down.Line);
            Assert.Equal(Stances.Contradicts, Assert.Single(Rows("up", missed, fell)).Stance);
        }

        [Fact]
        public void Results_that_point_two_ways_or_cant_be_judged_are_neutral()
        {
            var rose = ScanKit.Climb(59, Friday).Then(0.05);
            // Missed, and the stock rose anyway
            Assert.Equal(Stances.Neutral, Assert.Single(Rows("up", new ContextFacts(Earnings: [new EarningsDate(Friday, EarningsHours.AfterClose, 1.00m, 0.90m)]), rose)).Stance);
            // Met exactly
            Assert.Equal(Stances.Neutral, Assert.Single(Rows("up", new ContextFacts(Earnings: [new EarningsDate(Friday, EarningsHours.AfterClose, 1.00m, 1.00m)]), rose)).Stance);

            var noHour = Assert.Single(Rows("up", new ContextFacts(Earnings: [new EarningsDate(Friday, null, 1.00m, 1.20m)]), rose));
            Assert.Equal(Stances.Neutral, noHour.Stance);
            Assert.EndsWith("The time of day isn't given, so which day's move answers them can't be told.", noHour.Line);

            // Out after Monday's close: Monday's move was made before anyone saw them
            var tonight = Assert.Single(Rows("up", new ContextFacts(Earnings: [new EarningsDate(Monday, EarningsHours.AfterClose, 1.00m, 1.20m)]), rose));
            Assert.Equal(Stances.Neutral, tonight.Stance);
            Assert.EndsWith("the first day of trading on them is still to come.", tonight.Line);
        }

        [Fact]
        public void Old_results_and_ones_not_out_yet_say_nothing_about_the_past()
        {
            // Five market days end on Dec 8; Dec 7 is a day too old
            Assert.Empty(Rows("up", new ContextFacts(Earnings: [new EarningsDate(new DateOnly(2026, 12, 7), EarningsHours.BeforeOpen, 1.00m, 1.20m)])));
            Assert.Single(Rows("up", new ContextFacts(Earnings: [new EarningsDate(new DateOnly(2026, 12, 8), EarningsHours.BeforeOpen, 1.00m, 1.20m)])));
            // No actual figure, or no estimate to compare it with
            Assert.Empty(Rows("up", new ContextFacts(Earnings: [new EarningsDate(Friday, EarningsHours.BeforeOpen, 1.00m, null), new EarningsDate(Friday, EarningsHours.BeforeOpen, null, 1.2m)])));
        }

        [Fact]
        public void Results_due_inside_the_window_are_a_fact_about_risk_never_a_direction()
        {
            var due = new ContextFacts(Earnings: [new EarningsDate(new DateOnly(2026, 12, 22), EarningsHours.BeforeOpen, 1.00m, null),
                new EarningsDate(new DateOnly(2027, 3, 20), null, null, null)]);
            foreach (var direction in new[] { "up", "down" })
            {
                var row = Assert.Single(Rows(direction, due));
                Assert.Equal((ContextKinds.EarningsDate, Stances.Neutral, true, new DateOnly(2026, 12, 22)), (row.Kind, row.Stance, row.InWindow, row.Date!.Value));
                Assert.Equal("Results are due on Dec 22 before the open, inside this signal's window.", row.Line);
            }
            // Past the end of the window
            Assert.Empty(Rows("up", new ContextFacts(Earnings: [new EarningsDate(new DateOnly(2026, 12, 31), null, null, null)])));
            // Tonight, after the close the signal fired on
            Assert.Equal("Results are due on Dec 14 after the close, inside this signal's window.",
                Assert.Single(Rows("up", new ContextFacts(Earnings: [new EarningsDate(Monday, EarningsHours.AfterClose, 1.00m, null)]))).Line);
        }

        // ---- 8-Ks

        [Fact]
        public void A_warning_8K_argues_against_up_by_its_item_code_and_never_for_anything()
        {
            var restated = new ContextFacts(Filings: [new CompanyFiling("8-K", new DateOnly(2026, 12, 10), ["4.02", "9.01"], "https://www.sec.gov/made-up-1")]);

            var up = Assert.Single(Rows("up", restated));
            Assert.Equal((ContextKinds.Filing, Stances.Contradicts, SignalContextRules.Edgar, "https://www.sec.gov/made-up-1"), (up.Kind, up.Stance, up.Source, up.Url));
            Assert.Equal("8-K filed on Dec 10: the company said its earlier results can't be relied on.", up.Line);
            Assert.Equal(Stances.Neutral, Assert.Single(Rows("down", restated)).Stance);

            foreach (var item in SignalContextRules.WarningItems)
            {
                var filing = new ContextFacts(Filings: [new CompanyFiling("8-K", Monday, [item], "https://www.sec.gov/made-up")]);
                Assert.Equal(Stances.Contradicts, Assert.Single(Rows("up", filing)).Stance);
                Assert.DoesNotContain(Rows("down", filing), r => r.Stance == Stances.Supports);
            }
        }

        [Fact]
        public void Other_8K_items_are_neutral_and_a_change_of_control_says_so()
        {
            var agreement = Assert.Single(Rows("up", new ContextFacts(Filings: [new CompanyFiling("8-K", Friday, ["1.01"], "https://www.sec.gov/made-up")])));
            Assert.Equal((Stances.Neutral, "8-K filed on Dec 11: the company signed a major agreement."), (agreement.Stance, agreement.Line));

            var control = Assert.Single(Rows("up", new ContextFacts(Filings: [new CompanyFiling("8-K", Friday, ["5.01"], "https://www.sec.gov/made-up")])));
            Assert.Equal(Stances.Neutral, control.Stance);
            Assert.EndsWith("had a change in who controls the company. The price may now follow the deal.", control.Line);

            // An item with no plain words, one filed too long ago, and one filed after the signal fired
            Assert.Empty(Rows("up", new ContextFacts(Filings:
            [
                new CompanyFiling("8-K", Friday, ["8.01"], "https://www.sec.gov/made-up"),
                new CompanyFiling("8-K", new DateOnly(2026, 12, 7), ["4.02"], "https://www.sec.gov/made-up"),
                new CompanyFiling("8-K", new DateOnly(2026, 12, 15), ["4.02"], "https://www.sec.gov/made-up"),
            ])));
        }

        // ---- Insiders

        [Fact]
        public void An_officer_buying_with_their_own_money_supports_up_and_argues_against_down()
        {
            var bought = new ContextFacts(InsiderForms: [Form("Example Jordan", new DateOnly(2026, 12, 10), "P"), Form("Example Jordan", new DateOnly(2026, 12, 3), "P")]);

            var up = Assert.Single(Rows("up", bought));
            Assert.Equal((ContextKinds.Insiders, Stances.Supports, SignalContextRules.Form4, new DateOnly(2026, 12, 10)), (up.Kind, up.Stance, up.Source, up.Date!.Value));
            Assert.Equal("1 officer or director bought shares on the open market in the last 30 days, outside any pre-arranged plan. The newest form was filed on Dec 10.", up.Line);
            Assert.Equal(Stances.Contradicts, Assert.Single(Rows("down", bought)).Stance);
            // The line counts people and never names one
            Assert.DoesNotContain("Jordan", up.Line);
        }

        [Fact]
        public void Planned_trades_awards_exercises_and_big_holders_arent_counted()
        {
            var none = new ContextFacts(InsiderForms:
            [
                Form("Planned Pat", Friday, "P", planned: true),
                Form("Award Alex", Friday, "A"),
                Form("Exercise Eli", Friday, "M"),
                Form("Option Olive", Friday, "P", derivative: true),
                Form("Holder Fund", Friday, "P", officer: false),
                Form("Late Lee", new DateOnly(2026, 12, 15), "P"),
                Form("Early Erin", new DateOnly(2026, 11, 14), "P"),
            ]);
            Assert.Empty(Rows("up", none));
            Assert.Empty(Rows("down", none));
        }

        [Fact]
        public void Three_insiders_selling_argue_against_up_and_say_nothing_for_down()
        {
            var two = new ContextFacts(InsiderForms: [Form("Seller One", Friday, "S"), Form("Seller Two", Friday, "S"), Form("Seller Two", Monday, "S"),
                Form("Planned Three", Friday, "S", planned: true)]);
            Assert.Empty(Rows("up", two));

            var three = new ContextFacts(InsiderForms: [Form("Seller One", Friday, "S"), Form("Seller Two", Friday, "S"), Form("Seller Three", Monday, "S")]);
            var up = Assert.Single(Rows("up", three));
            Assert.Equal(Stances.Contradicts, up.Stance);
            Assert.Equal("3 officers and directors sold shares in the last 30 days, outside any pre-arranged plan. The newest form was filed on Dec 14.", up.Line);
            Assert.Equal(Stances.Neutral, Assert.Single(Rows("down", three)).Stance);
        }

        // ---- Analysts

        [Fact]
        public void Analysts_counts_moving_by_two_or_more_point_a_way_and_smaller_changes_say_nothing()
        {
            static AnalystRatings Month(int month, int strongBuy, int buy, int sell) => new(new DateOnly(2026, month, 1), strongBuy, buy, 6, sell, 0);
            var raised = new ContextFacts(Ratings: [Month(12, 5, 10, 1), Month(11, 4, 9, 2), Month(10, 1, 1, 9)]);

            var up = Assert.Single(Rows("up", raised));
            Assert.Equal((ContextKinds.Analysts, Stances.Supports, SignalContextRules.Finnhub), (up.Kind, up.Stance, up.Source));
            Assert.Equal("Analysts' positive ratings less their negative ones went from 11 to 14 between November and December. These are monthly totals, with no names and no dates.", up.Line);
            Assert.Equal(Stances.Contradicts, Assert.Single(Rows("down", raised)).Stance);

            var cut = new ContextFacts(Ratings: [Month(12, 4, 8, 3), Month(11, 4, 9, 2)]);
            Assert.Equal(Stances.Contradicts, Assert.Single(Rows("up", cut)).Stance);
            Assert.Equal(Stances.Supports, Assert.Single(Rows("down", cut)).Stance);

            Assert.Empty(Rows("up", new ContextFacts(Ratings: [Month(12, 4, 10, 2), Month(11, 4, 9, 2)])));
            // The newest month is more than 45 days old; one month alone; a month dated after the signal
            Assert.Empty(Rows("up", new ContextFacts(Ratings: [Month(10, 5, 10, 1), Month(9, 4, 9, 2)])));
            Assert.Empty(Rows("up", new ContextFacts(Ratings: [Month(12, 5, 10, 1)])));
            Assert.Empty(Rows("up", new ContextFacts(Ratings: [new AnalystRatings(new DateOnly(2027, 1, 1), 9, 9, 0, 0, 0), Month(12, 5, 10, 1)])));
        }

        // ---- Congress, the economy, the sector, dividends and headlines

        [Fact]
        public void Congress_trades_are_always_neutral_and_never_name_anyone()
        {
            var trades = new ContextFacts(CongressTrades:
            [
                new CongressTradeFact(new DateOnly(2026, 12, 1), true, false), new CongressTradeFact(new DateOnly(2026, 12, 5), false, true),
                new CongressTradeFact(new DateOnly(2026, 10, 29), true, false), new CongressTradeFact(new DateOnly(2026, 12, 15), true, false),
            ]);
            foreach (var direction in new[] { "up", "down" })
            {
                var row = Assert.Single(Rows(direction, trades));
                Assert.Equal((ContextKinds.Congress, Stances.Neutral, SignalContextRules.CongressSource, new DateOnly(2026, 12, 5)), (row.Kind, row.Stance, row.Source, row.Date!.Value));
                Assert.Equal("2 trades in this stock by members of Congress were disclosed in the last 45 days (1 purchase, 1 sale), the newest on Dec 5. "
                    + "A trade can be reported up to 45 days after it was made, so it may be older than this setup.", row.Line);
            }
            var one = Assert.Single(Rows("up", new ContextFacts(CongressTrades: [new CongressTradeFact(Friday, true, false)])));
            Assert.StartsWith("1 trade in this stock by members of Congress was disclosed in the last 45 days (1 purchase, 0 sales)", one.Line);
        }

        [Fact]
        public void A_Fed_decision_and_the_first_of_each_report_due_in_the_window_are_listed()
        {
            var reports = new ContextFacts(Economy:
            [
                new EconomyDay("the consumer prices (CPI) report", new DateOnly(2026, 12, 10), SignalContextRules.Fred),
                new EconomyDay("the consumer prices (CPI) report", new DateOnly(2026, 12, 16), SignalContextRules.Fred),
                new EconomyDay("the consumer prices (CPI) report", new DateOnly(2027, 1, 13), SignalContextRules.Fred),
                new EconomyDay("the monthly jobs report", new DateOnly(2027, 1, 8), SignalContextRules.Fred),
            ]);

            // Ten days: to Dec 30. The Fed next decides on Jan 27.
            var soon = Assert.Single(Rows("up", reports));
            Assert.Equal((ContextKinds.Economy, Stances.Neutral, true, SignalContextRules.Fred), (soon.Kind, soon.Stance, soon.InWindow, soon.Source));
            Assert.Equal("The consumer prices (CPI) report is due on Dec 16, inside this signal's window.", soon.Line);

            var long40 = Rows("down", reports, horizon: 40);
            Assert.Equal(["The Fed announces a rate decision on Jan 27, inside this signal's window.",
                "The consumer prices (CPI) report is due on Dec 16, inside this signal's window.",
                "The monthly jobs report is due on Jan 8, inside this signal's window."], long40.Select(r => r.Line));
            Assert.All(long40, r => Assert.Equal((Stances.Neutral, true), (r.Stance, r.InWindow)));
            Assert.Equal(SignalContextRules.FedCalendar, long40[0].Source);
        }

        [Fact]
        public void The_sector_fund_on_the_signals_side_of_its_average_supports_it()
        {
            var above = new SectorFact("XLK", 210, 200);
            var up = Assert.Single(Rows("up", new ContextFacts(), sector: above));
            Assert.Equal((ContextKinds.Sector, Stances.Supports, SignalContextRules.OurBars), (up.Kind, up.Stance, up.Source));
            Assert.Equal("Its sector fund XLK closed above its 50-day average on Dec 14 ($210.00 against $200.00).", up.Line);
            Assert.Equal(Stances.Contradicts, Assert.Single(Rows("down", new ContextFacts(), sector: above)).Stance);

            var below = new SectorFact("XLE", 90, 95);
            Assert.Equal(Stances.Contradicts, Assert.Single(Rows("up", new ContextFacts(), sector: below)).Stance);
            Assert.Equal(Stances.Supports, Assert.Single(Rows("down", new ContextFacts(), sector: below)).Stance);
            Assert.Empty(Rows("up", new ContextFacts(), sector: new SectorFact("XLE", 95, 95)));
        }

        [Fact]
        public void An_ex_dividend_day_in_the_window_is_said_with_its_amount()
        {
            static CorporateDividend Paid(DateOnly ex, decimal cash, string currency = "USD") => new("made-up-" + ex.DayNumber, "ACME", ex, null, null, null, cash, currency, 4, "recurring");
            var row = Assert.Single(Rows("up", new ContextFacts(Dividends: [Paid(Monday, 0.25m), Paid(new DateOnly(2026, 12, 18), 0.25m), Paid(new DateOnly(2027, 3, 18), 0.25m),
                Paid(new DateOnly(2026, 12, 17), 0.30m, "CAD")])));
            Assert.Equal((ContextKinds.Dividend, Stances.Neutral, true, SignalContextRules.Massive), (row.Kind, row.Stance, row.InWindow, row.Source));
            Assert.Equal("It goes ex-dividend on Dec 18, inside this signal's window: the price drops by about the dividend ($0.25 a share) that morning.", row.Line);
        }

        [Fact]
        public void Headlines_are_only_counted()
        {
            var row = Assert.Single(Rows("down", new ContextFacts(Headlines: [Monday, Monday, new DateOnly(2026, 12, 12), Friday, new DateOnly(2026, 12, 15)])));
            Assert.Equal((ContextKinds.News, Stances.Neutral, false), (row.Kind, row.Stance, row.InWindow));
            Assert.StartsWith("3 headlines about it in the 3 days to Dec 14. Only the count: no headline was read", row.Line);
            Assert.Empty(Rows("up", new ContextFacts(Headlines: [Friday])));
        }

        [Fact]
        public void Every_row_has_a_source_and_no_line_promises_or_advises()
        {
            var promises = new Regex(@"\b(will|won't|guarantee\w*|buy|buys|buying|sell|sells|selling|should|must|recommend\w*|profit\w*)\b", RegexOptions.IgnoreCase);
            var everything = new ContextFacts(
                [new EarningsDate(Friday, EarningsHours.AfterClose, 1.00m, 1.20m), new EarningsDate(new DateOnly(2026, 12, 22), null, 1m, null)],
                [new CompanyFiling("8-K", Friday, ["4.02", "5.01"], "https://www.sec.gov/made-up")],
                [Form("Buyer One", Friday, "P"), Form("Seller One", Friday, "S"), Form("Seller Two", Friday, "S"), Form("Seller Three", Friday, "S")],
                [new AnalystRatings(new DateOnly(2026, 12, 1), 5, 10, 6, 1, 0), new AnalystRatings(new DateOnly(2026, 11, 1), 4, 9, 6, 2, 0)],
                [new CongressTradeFact(Friday, true, false)],
                [new CorporateDividend("made-up", "ACME", new DateOnly(2026, 12, 18), null, null, null, 0.25m, "USD", 4, "recurring")],
                [Monday],
                [new EconomyDay("the monthly jobs report", new DateOnly(2026, 12, 18), SignalContextRules.Fred)]);

            foreach (var direction in new[] { "up", "down" })
            {
                var rows = Rows(direction, everything, ScanKit.Climb(59, Friday).Then(0.05), new SectorFact("XLK", 210, 200), horizon: 40);
                Assert.Equal(new[] { ContextKinds.EarningsResult, ContextKinds.EarningsDate, ContextKinds.Filing, ContextKinds.Insiders, ContextKinds.Analysts,
                    ContextKinds.Congress, ContextKinds.News, ContextKinds.Economy, ContextKinds.Sector, ContextKinds.Dividend }.Order(), rows.Select(r => r.Kind).Distinct().Order());
                Assert.All(rows, r =>
                {
                    Assert.False(string.IsNullOrWhiteSpace(r.Source));
                    Assert.NotNull(r.Date);
                    Assert.Contains(r.Stance, new[] { Stances.Supports, Stances.Contradicts, Stances.Neutral });
                    Assert.False(promises.IsMatch(r.Line), r.Line);
                    Assert.True(r.Line.Length <= 600, r.Line);
                    // What is due is a fact about risk: it never takes a side
                    if (r.InWindow) Assert.Equal(Stances.Neutral, r.Stance);
                });
            }
            Assert.All(new[] { ContextWords.Note, ContextWords.Split, ContextWords.NoneForBacktest, ContextWords.WouldChange("up", 10m, "Results are due on Dec 22."),
                ReadyMadeScanners.DriftDisputed, ReadyMadeScanners.InsidersCounted }, text => Assert.False(promises.IsMatch(text), text));
            Assert.Equal("The setup is taken to be wrong if the price trades over $12.50.", ContextWords.WouldChange("down", 12.5m, null));
        }
    }

    /// <summary>The two facts scanners 6 and 7 ask about: the first trading day after results, and insiders buying together</summary>
    public class ScanFactTests
    {
        private static readonly DateOnly Monday = ScanKit.Monday;
        private static readonly DateOnly Friday = new(2026, 12, 11);
        private static readonly List<PriceBar> Bars = ScanKit.Climb(200, Monday);

        private static string Rule(string fact, string extra = "") => $$"""
            {
              "format": 1, "name": "A made-up rule", "timeframe": "day", "direction": "up"{{extra}},
              "when": { "all": [ {{fact}} ] },
              "trigger": { "kind": "next_open" },
              "invalidation": { "kind": "atr_from_entry", "times": 2 },
              "target": { "kind": "atr_from_entry", "times": 2 },
              "horizon_bars": 10
            }
            """;

        private static ScanRule Read(string json)
        {
            var rule = ScanRuleFormat.Parse(json, out var errors);
            Assert.True(rule != null, string.Join(" ", errors));
            return rule!;
        }

        private static ScanResult On(string json, SymbolFacts? facts) => ScanEvaluator.Evaluate(Read(json), new ScanInput(BarSeries.From(Bars), Facts: facts));

        private static SymbolFacts FirstDays(params DateOnly[] days) => new([], [], days, []);

        private static SymbolFacts Buys(params (string Person, DateOnly Filed)[] buys) => new([], [], [], [.. buys.Select(b => new InsiderBuy(b.Person, b.Filed))]);

        [Fact]
        public void The_first_trading_day_after_results_is_told_from_the_time_of_day()
        {
            var days = ScanService.FirstDays(
            [
                new EarningsDate(Friday, EarningsHours.AfterClose, null, null),
                new EarningsDate(new DateOnly(2026, 12, 15), EarningsHours.BeforeOpen, null, null),
                new EarningsDate(new DateOnly(2026, 12, 16), null, null, null),
                new EarningsDate(new DateOnly(2026, 12, 19), EarningsHours.BeforeOpen, null, null),
                new EarningsDate(new DateOnly(2026, 12, 24), EarningsHours.AfterClose, null, null),
            ]);
            // After Friday's close: Monday. Before the open: that day. No time of day: that day and the next. A Saturday:
            // the Monday after. After the close on Christmas Eve: the Monday after the holiday.
            Assert.Equal([Monday, new(2026, 12, 15), new(2026, 12, 16), new(2026, 12, 17), new(2026, 12, 21), new(2026, 12, 28)], days);
        }

        [Fact]
        public void A_rule_can_ask_for_the_first_trading_day_after_results()
        {
            const string today = """{ "fact": "first_day_after_results", "bars": 1 }""";
            var fired = On(Rule(today), FirstDays(Monday));
            Assert.True(fired.Fired);
            Assert.Equal("The first trading day after results", Assert.Single(fired.Conditions).Name);

            Assert.False(On(Rule(today), FirstDays(Friday)).Fired);
            Assert.False(On(Rule(today), FirstDays(new DateOnly(2026, 12, 15))).Fired);
            Assert.True(On(Rule("""{ "fact": "first_day_after_results", "bars": 2 }"""), FirstDays(Friday)).Fired);
            Assert.Equal(["Results came out in the last 2 days"], RuleWords.Sentences(Read(Rule("""{ "fact": "first_day_after_results", "bars": 2 }"""))).Take(1));

            Assert.Equal(ScanEvaluator.ResultsUnread, On(Rule(today), null).Skipped);
            Assert.Equal(ScanEvaluator.ResultsUnread, On(Rule(today), new SymbolFacts([], [])).Skipped);
        }

        [Fact]
        public void Insiders_buying_together_counts_different_people_by_the_day_each_form_was_filed()
        {
            const string three = """{ "fact": "insider_buyers", "bars": 30, "count": 3 }""";
            var fired = On(Rule(three), Buys(("Buyer One", new(2026, 12, 1)), ("Buyer Two", new(2026, 12, 8)), ("buyer two", new(2026, 12, 9)), ("Buyer Three", Monday)));
            Assert.True(fired.Fired);
            var held = Assert.Single(fired.Conditions);
            Assert.Equal("3 or more officers or directors bought in the last 30 days", held.Name);
            Assert.Equal(3, held.Values["buyers"]);

            // One person three times; a form filed the day after; a form filed 30 days before
            Assert.False(On(Rule(three), Buys(("Buyer One", Friday), ("Buyer One", Monday), ("Buyer One", new(2026, 12, 1)))).Fired);
            Assert.False(On(Rule(three), Buys(("Buyer One", Friday), ("Buyer Two", Friday), ("Buyer Three", new(2026, 12, 15)))).Fired);
            Assert.False(On(Rule(three), Buys(("Buyer One", Friday), ("Buyer Two", Friday), ("Buyer Three", new(2026, 11, 14)))).Fired);
            Assert.True(On(Rule(three), Buys(("Buyer One", Friday), ("Buyer Two", Friday), ("Buyer Three", new(2026, 11, 15)))).Fired);
            Assert.False(On(Rule(three), Buys()).Fired);
            Assert.Null(On(Rule(three), Buys()).Skipped);
        }

        [Fact]
        public void A_stock_whose_forms_were_never_read_is_skipped_not_taken_to_have_no_buyers()
        {
            const string three = """{ "fact": "insider_buyers", "bars": 30, "count": 3 }""";
            Assert.Equal(ScanEvaluator.InsidersUnread, On(Rule(three), null).Skipped);
            Assert.Equal(ScanEvaluator.InsidersUnread, On(Rule(three), new SymbolFacts([], [])).Skipped);
            Assert.True(ScanEvaluator.IsUnreadFact(ScanEvaluator.InsidersUnread));
        }

        [Fact]
        public void Only_the_first_day_three_have_bought_counts_when_the_rule_says_so()
        {
            const string three = """{ "fact": "insider_buyers", "bars": 30, "count": 3 }""";
            const string first = """, "first_day": true""";
            // The third form was filed on Monday: Monday is the first day
            Assert.True(On(Rule(three, first), Buys(("Buyer One", Friday), ("Buyer Two", Friday), ("Buyer Three", Monday))).Fired);
            // It was filed on Friday: Monday is the second
            Assert.False(On(Rule(three, first), Buys(("Buyer One", Friday), ("Buyer Two", Friday), ("Buyer Three", Friday))).Fired);
        }

        [Fact]
        public void The_count_is_for_insiders_only_and_is_three_unless_given()
        {
            var rule = Read(Rule("""{ "fact": "insider_buyers", "bars": 30 }"""));
            Assert.Equal(["3 or more officers or directors bought in the last 30 days"], RuleWords.Sentences(rule).Take(1));
            Assert.True(ScanRuleFormat.UsesFact(rule, ScanRuleFormat.InsiderBuyers));
            Assert.False(ScanRuleFormat.UsesFact(rule, "no_8k_within", ScanRuleFormat.FirstDayAfterResults));

            Assert.Null(ScanRuleFormat.Parse(Rule("""{ "fact": "no_8k_within", "bars": 5, "count": 2 }"""), out var errors));
            Assert.Contains("A fact: only \"insider_buyers\" takes a \"count\".", errors);
            Assert.Null(ScanRuleFormat.Parse(Rule("""{ "fact": "insider_buyers", "bars": 30, "count": 0 }"""), out errors));
            Assert.Contains("A fact: \"count\" is from 1 to 20.", errors);
            Assert.Null(ScanRuleFormat.Parse(Rule("""{ "fact": "insider_buyers", "bars": 31 }"""), out errors));
            Assert.Contains("A fact: \"bars\" is from 1 to 30.", errors);
        }

        [Fact]
        public void Scanners_six_and_seven_read_as_plain_sentences_and_cant_be_replayed()
        {
            var gap = ScanKit.Rule("earnings-gap-up");
            Assert.Equal(("up", 20, "next_open"), (gap.Direction, gap.HorizonBars, gap.Trigger.Kind));
            Assert.Equal("Wrong under the firing bar's low less a quarter of an ATR", RuleWords.Invalidation(gap));
            var down = ScanKit.Rule("earnings-gap-down");
            Assert.Equal(("down", 20), (down.Direction, down.HorizonBars));
            Assert.Equal("Wrong over the firing bar's high plus a quarter of an ATR", RuleWords.Invalidation(down));

            var insiders = ScanKit.Rule("insider-purchases");
            Assert.Equal(("up", 60, true), (insiders.Direction, insiders.HorizonBars, insiders.FirstDay));
            Assert.All(new[] { gap, down, insiders }, rule => Assert.True(ScanRuleFormat.UsesFacts(rule)));

            Assert.Equal([6, 6, 7], ReadyMadeScanners.All.Where(s => s.Number is 6 or 7).Select(s => s.Number));
            Assert.All(ReadyMadeScanners.All.Where(s => s.Number is 6 or 7), s => Assert.NotNull(s.Caution));
        }
    }

    /// <summary>A night's scan with context: scanners 6 and 7 on made-up bars, what is saved beside a signal, and what the pages then show</summary>
    public class SignalContextNightTests : ScanTestBase
    {
        private static readonly DateOnly Friday = new(2026, 12, 11);

        private void Watch(string symbol)
        {
            host.Context.WatchListItems.Add(new WatchListItem { UserId = Me, Symbol = symbol, Name = symbol + " Co", Kind = "stock", AddedAt = clock.Now });
            host.Context.SaveChanges();
        }

        /// <summary>A made-up stock that opens 5% up on Monday on three times its usual volume and closes higher still</summary>
        private void Gapped(string symbol, bool up = true)
        {
            Watch(symbol);
            var made = ScanKit.Climb(261, Friday, start: 40);
            var last = made[^1].Close;
            made.Add(up
                ? ScanKit.Bar(Monday, Math.Round(last * 1.05m, 2), Math.Round(last * 1.09m, 2), Math.Round(last * 1.045m, 2), Math.Round(last * 1.08m, 2), 6_000_000m)
                : ScanKit.Bar(Monday, Math.Round(last * 0.95m, 2), Math.Round(last * 0.955m, 2), Math.Round(last * 0.91m, 2), Math.Round(last * 0.92m, 2), 6_000_000m));
            Stock(symbol, made);
        }

        private Dictionary<string, int> Skipped() =>
            host.Context.ScanRuns.AsNoTracking().OrderBy(r => r.ScanRunId).Last().SkippedJson is string json ? JsonSerializer.Deserialize<Dictionary<string, int>>(json)! : [];

        private List<SignalContext> Saved() => [.. host.Context.SignalContexts.AsNoTracking().OrderBy(c => c.SignalContextId)];

        // ---- Scanner 6

        [Fact]
        public async Task A_gap_on_results_that_holds_fires_and_the_same_gap_without_results_doesnt()
        {
            Gapped("GAPR");
            Gapped("GAPN");
            Gapped("GAPL");
            facts.Earnings["GAPR"] = [new EarningsDate(Friday, EarningsHours.AfterClose, 1.00m, 1.20m)];
            // Out after Monday's close: Monday's gap wasn't about them
            facts.Earnings["GAPL"] = [new EarningsDate(Monday, EarningsHours.AfterClose, 1.00m, null)];
            await TurnAsync("earnings-gap-up");
            await TurnAsync("earnings-gap-down");

            await Scans().ScanAsync(Me, default);

            var signal = Assert.Single(Live()).Signal;
            Assert.Equal(("GAPR", "up", 20, "next_open"), (signal.Symbol, signal.Direction, signal.HorizonBars, signal.TriggerKind));
            var detail = ScannerPages.Detail(signal)!;
            Assert.Equal(["Opened at least 3% above the last close", "Closed above its open", "Volume twice usual", "The first trading day after results"],
                detail.Conditions.Select(c => c.Name));
            Assert.StartsWith("this bar's low ($", detail.InvalidationMethod);
            Assert.EndsWith("less a quarter of an ATR", detail.InvalidationMethod);
            var low = bars["GAPR"][^1].Low;
            Assert.Equal(low - Math.Round(signal.Atr * 0.25m, 2), signal.InvalidationLevel, 1);

            // Results dates were asked only for the stocks whose bars already matched
            Assert.Equal(["GAPL", "GAPN", "GAPR"], facts.AskedEarnings.Distinct().Order());
        }

        [Fact]
        public async Task A_gap_down_on_results_points_down()
        {
            Gapped("GAPD", up: false);
            facts.Earnings["GAPD"] = [new EarningsDate(Monday, EarningsHours.BeforeOpen, 1.00m, 0.60m)];
            await TurnAsync("earnings-gap-up");
            await TurnAsync("earnings-gap-down");

            await Scans().ScanAsync(Me, default);

            var signal = Assert.Single(Live()).Signal;
            Assert.Equal(("GAPD", "down"), (signal.Symbol, signal.Direction));
            Assert.StartsWith("this bar's high ($", ScannerPages.Detail(signal)!.InvalidationMethod);
            Assert.True(signal.InvalidationLevel > bars["GAPD"][^1].High);
        }

        // ---- Scanner 7

        [Fact]
        public async Task Three_insiders_buying_fires_once_and_a_stock_with_no_saved_forms_is_skipped()
        {
            onRecord.Forms["OTHR"] = [MadeUpRecord.Form("Buyer One", new(2026, 12, 1), "P"), MadeUpRecord.Form("Buyer Two", new(2026, 12, 8), "P"),
                MadeUpRecord.Form("Buyer Three", Monday, "P"), MadeUpRecord.Form("Planned Four", Monday, "P", planned: true)];
            await TurnAsync("insider-purchases");

            await Scans().ScanAsync(Me, default);

            var signal = Assert.Single(Live()).Signal;
            Assert.Equal(("OTHR", "up", 60), (signal.Symbol, signal.Direction, signal.HorizonBars));
            var held = Assert.Single(ScannerPages.Detail(signal)!.Conditions);
            Assert.Equal(3, held.Values["buyers"]);
            // ACME's forms were never read: that is said, and it isn't counted as "nobody bought"
            Assert.Equal(1, Skipped()[ScanEvaluator.InsidersUnread]);
            // A rule about insiders makes no call for results dates
            Assert.Empty(facts.AskedEarnings);

            TheWeekGoesOn();
            clock.Now = Evening(Wednesday);
            await Scans().ScanAsync(Me, default);
            Assert.Single(Live());
        }

        [Fact]
        public async Task The_third_buyer_filing_before_tonight_isnt_news_tonight()
        {
            onRecord.Forms["OTHR"] = [MadeUpRecord.Form("Buyer One", new(2026, 12, 1), "P"), MadeUpRecord.Form("Buyer Two", new(2026, 12, 8), "P"),
                MadeUpRecord.Form("Buyer Three", Friday, "P")];
            await TurnAsync("insider-purchases");

            await Scans().ScanAsync(Me, default);

            Assert.Empty(Live());
        }

        // ---- What is saved beside a signal, and what the pages show

        [Fact]
        public async Task Context_is_saved_once_beside_the_signal_and_only_for_the_stock_that_fired()
        {
            onRecord.OnRecord["ACME"] = new ContextFacts(
                Earnings: [new EarningsDate(new DateOnly(2026, 12, 22), EarningsHours.BeforeOpen, 1.00m, null)],
                Filings: [new CompanyFiling("8-K", Friday, ["4.02"], "https://www.sec.gov/made-up")],
                InsiderForms: [MadeUpRecord.Form("Buyer One", Friday, "P")]);
            onRecord.OnRecord["OTHR"] = new ContextFacts(Filings: [new CompanyFiling("8-K", Friday, ["1.03"], "https://www.sec.gov/made-up")]);
            await TurnAsync(ScanKit.Oversold);

            await Scans().ScanAsync(Me, default);

            var signal = Assert.Single(Live()).Signal;
            Assert.Equal("ACME", signal.Symbol);
            Assert.Equal(["ACME"], onRecord.Asked);
            var rows = Saved();
            Assert.Equal(new[] { ContextKinds.EarningsDate, ContextKinds.Filing, ContextKinds.Insiders }.Order(), rows.Select(r => r.Kind).Order());
            Assert.All(rows, r => Assert.Equal((signal.SignalId, Me, SignalContext.ByRule, Monday, (string?)null), (r.SignalId, r.UserId, r.By, r.FoundOn, r.Quote)));
            // The signal's fingerprint is of the signal alone
            Assert.Equal(ScanService.RecordHash(signal), signal.RecordHash);

            // The night is done: scanning again adds nothing
            await Scans().ScanAsync(Me, default);
            Assert.Equal(3, Saved().Count);
        }

        [Fact]
        public async Task A_signal_never_waits_on_its_context()
        {
            onRecord.Fails = true;
            await TurnAsync(ScanKit.Oversold);

            await Scans().ScanAsync(Me, default);

            var signal = Assert.Single(Live()).Signal;
            Assert.Empty(Saved());
            Assert.Equal(1, Skipped()[ScanService.ContextUnread]);
            var page = await Pages().SignalAsync(signal.SignalId, default);
            Assert.Empty(page.Context!);
            Assert.Equal($"The setup is taken to be wrong if the price trades under {ScannerWords.Dollars(signal.InvalidationLevel)}.", page.WouldChange);
        }

        [Fact]
        public async Task The_signal_page_shows_what_disagrees_first_what_is_due_and_what_would_change_it()
        {
            onRecord.OnRecord["ACME"] = new ContextFacts(
                Earnings: [new EarningsDate(new DateOnly(2026, 12, 22), EarningsHours.BeforeOpen, 1.00m, null)],
                Filings: [new CompanyFiling("8-K", Friday, ["4.02"], "https://www.sec.gov/made-up")],
                InsiderForms: [MadeUpRecord.Form("Buyer One", Friday, "P")],
                CongressTrades: [new CongressTradeFact(Friday, true, false)],
                Dividends: [new CorporateDividend("made-up", "ACME", new DateOnly(2026, 12, 16), null, null, null, 0.25m, "USD", 4, "recurring")]);
            await TurnAsync(ScanKit.Oversold);
            await Scans().ScanAsync(Me, default);
            var signal = Assert.Single(Live()).Signal;

            var page = await Pages().SignalAsync(signal.SignalId, default);

            Assert.Equal([Stances.Contradicts, Stances.Supports, Stances.Neutral], page.Context!.Select(c => c.Stance));
            Assert.Equal([ContextKinds.Filing, ContextKinds.Insiders, ContextKinds.Congress], page.Context!.Select(c => c.Kind));
            Assert.Equal("https://www.sec.gov/made-up", page.Context![0].Url);
            Assert.All(page.Context!, c => Assert.False(c.InWindow));
            Assert.Equal([new DateOnly(2026, 12, 16), new DateOnly(2026, 12, 22)], page.InWindow!.Select(c => c.Date!.Value));
            Assert.StartsWith($"The setup is taken to be wrong if the price trades under {ScannerWords.Dollars(signal.InvalidationLevel)}. Still to come: It goes ex-dividend on Dec 16",
                page.WouldChange);
            Assert.Equal(ContextWords.Note, page.ContextNote);
            Assert.Equal(1, page.Signal.Disagrees);
            Assert.EndsWith("\u00b7 1 thing disagrees", page.Signal.Line);
            // Where it stands is also sent on its own, so a page never has to cut it out of the line
            Assert.False(string.IsNullOrWhiteSpace(page.Signal.StateLine));
            Assert.Contains($"\u00b7 {page.Signal.StateLine} \u00b7", page.Signal.Line);
            Assert.DoesNotContain("disagree", page.Signal.StateLine);
        }

        [Fact]
        public async Task A_new_signal_with_a_fact_against_it_needs_a_look_even_on_a_stock_that_isnt_held()
        {
            Gapped("GAPR");
            Gapped("GAPQ");
            facts.Earnings["GAPR"] = [new EarningsDate(Monday, EarningsHours.BeforeOpen, 1.00m, 1.20m)];
            facts.Earnings["GAPQ"] = [new EarningsDate(Monday, EarningsHours.BeforeOpen, 1.00m, 1.20m)];
            onRecord.OnRecord["GAPR"] = new ContextFacts(InsiderForms: [MadeUpRecord.Form("Seller One", Friday, "S"), MadeUpRecord.Form("Seller Two", Friday, "S"),
                MadeUpRecord.Form("Seller Three", Friday, "S")]);
            onRecord.OnRecord["GAPQ"] = new ContextFacts(InsiderForms: [MadeUpRecord.Form("Buyer One", Friday, "P")]);
            await TurnAsync("earnings-gap-up");
            await Scans().ScanAsync(Me, default);

            var overview = await Pages().OverviewAsync(default);

            Assert.Equal(["GAPQ", "GAPR"], overview.New.Select(s => s.Symbol).Order());
            var look = Assert.Single(overview.NeedsALook);
            Assert.Equal(("GAPR", 1, false), (look.Symbol, look.Disagrees, look.Held));
            Assert.Contains("1 of them has a fact on record that points the other way. It is under \"Needs a look\".", overview.Summary);
            Assert.Equal(0, overview.New.Single(s => s.Symbol == "GAPQ").Disagrees);
        }

        [Fact]
        public async Task A_scanners_record_is_split_by_context_once_a_fact_has_pointed_a_way()
        {
            Gapped("GAPR");
            Gapped("GAPQ");
            Gapped("GAPP");
            foreach (var symbol in new[] { "GAPR", "GAPQ", "GAPP" }) facts.Earnings[symbol] = [new EarningsDate(Monday, EarningsHours.BeforeOpen, 1.00m, 1.20m)];
            await TurnAsync("earnings-gap-up");
            Assert.Null((await PageAsync("earnings-gap-up")).ByContext);

            // GAPR has a fact each way: it counts as contradicted. GAPQ has one for it. GAPP has only a neutral one.
            onRecord.OnRecord["GAPR"] = new ContextFacts(Filings: [new CompanyFiling("8-K", Friday, ["4.02"], "https://www.sec.gov/made-up")],
                InsiderForms: [MadeUpRecord.Form("Buyer One", Friday, "P")]);
            onRecord.OnRecord["GAPQ"] = new ContextFacts(InsiderForms: [MadeUpRecord.Form("Buyer One", Friday, "P")]);
            onRecord.OnRecord["GAPP"] = new ContextFacts(CongressTrades: [new CongressTradeFact(Friday, true, false)]);
            await Scans().ScanAsync(Me, default);

            var split = (await PageAsync("earnings-gap-up")).ByContext!;

            Assert.Equal((1, 1, 1), (split.Contradicted.Signals, split.Supported.Signals, split.Neither.Signals));
            Assert.Equal(ContextWords.Split, split.Explain);
            // Nothing is left out of the three rows
            Assert.Equal((await PageAsync("earnings-gap-up")).Scanner.Record.Signals, split.Contradicted.Signals + split.Supported.Signals + split.Neither.Signals);
        }

        [Fact]
        public async Task Context_is_one_persons_own()
        {
            onRecord.OnRecord["ACME"] = new ContextFacts(Filings: [new CompanyFiling("8-K", Friday, ["4.02"], "https://www.sec.gov/made-up")]);
            await TurnAsync(ScanKit.Oversold);
            await Scans().ScanAsync(Me, default);
            var signal = Assert.Single(Live()).Signal;
            Assert.Single(await Pages().DisagreesAsync(Me, default));

            host.ClaimsPrincipalAccessor.Principal = TestHost.Principal(Them, "them@example.com");

            Assert.Empty(await Pages().DisagreesAsync(Them, default));
            await Assert.ThrowsAsync<NotFoundException>(() => Pages().SignalAsync(signal.SignalId, default));
        }

        [Fact]
        public async Task A_backtests_match_has_no_context_and_says_why()
        {
            onRecord.OnRecord["ACME"] = new ContextFacts(Filings: [new CompanyFiling("8-K", Friday, ["4.02"], "https://www.sec.gov/made-up")]);
            await TurnAsync(ScanKit.Oversold);
            await RunAsync();
            var match = Replayed().First();

            var page = await Pages().SignalAsync(match.SignalId, default);

            Assert.Empty(page.Context!);
            Assert.Empty(page.InWindow!);
            Assert.Null(page.WouldChange);
            Assert.Equal(ContextWords.NoneForBacktest, page.ContextNote);
            Assert.Empty(Saved());
        }
    }

    /// <summary>The reader of what is saved: which sources it asks, as a job, and what it leaves out when one can't be read</summary>
    public class SignalContextSourceTests
    {
        private static readonly DateOnly Monday = ScanKit.Monday;
        private readonly BacktestTests.NoFacts facts = new();
        private readonly MadeUpRecord forms = new();
        private readonly MadeUpHistory history = new();
        private readonly MadeUpEconomy economy = new();
        private readonly MadeUpCompany company = new();
        private readonly QuerySender sender = new();
        private readonly List<GetCongressTradesQuery> asked = [];
        private bool licensed = true;

        public SignalContextSourceTests()
        {
            sender.Answer<GetCongressTradesQuery, TradeListModel>(query =>
            {
                asked.Add(query);
                var list = new TradeListModel { Licensed = licensed, Page = query.Page };
                if (licensed && query.Ticker == "ACME")
                {
                    list.Groups.Add(new TradeGroupModel(new TradeMemberModel("made-up-member", "Made Up Member", null, "house", "ZZ", 1, null), new DateOnly(2026, 12, 2),
                    [
                        Trade(1, "ACME", "Purchase", new DateOnly(2026, 12, 2)), Trade(2, "ACME", "Sale (Partial)", new DateOnly(2026, 12, 2)),
                        Trade(3, "OTHR", "Purchase", new DateOnly(2026, 12, 2)),
                    ]));
                }
                return list;
            });
        }

        private static TradeModel Trade(int id, string ticker, string type, DateOnly disclosed) =>
            new(id, ticker, ticker + " Co", type, "$1,001 - $15,000", disclosed.AddDays(-20), disclosed, 20, 1, false, false, new RelatedModel(RelatedModel.NothingFound, null, []));

        private SignalContextSource Source() => new(facts, facts, forms, history, economy, sender, new PastFactsReader(company, company));

        private static readonly HashSet<string> Companies = new(StringComparer.Ordinal) { "ACME", "OTHR" };

        [Fact]
        public async Task It_gathers_what_is_saved_about_a_company_and_only_dividends_and_the_economy_for_a_fund()
        {
            facts.Earnings["ACME"] = [new EarningsDate(new DateOnly(2026, 12, 22), EarningsHours.BeforeOpen, 1m, null)];
            facts.Ratings["ACME"] = [new AnalystRatings(new DateOnly(2026, 12, 1), 5, 10, 6, 1, 0)];
            facts.News["ACME"] = [new NewsHeadline(1, "A made-up headline", "Made Up Wire", new DateTimeOffset(2026, 12, 14, 9, 0, 0, TimeSpan.FromHours(-5)), "https://example.com/1", ["ACME"])];
            forms.Forms["ACME"] = [MadeUpRecord.Form("Buyer One", new DateOnly(2026, 12, 10), "P"), MadeUpRecord.Form("Old Buyer", new DateOnly(2026, 10, 1), "P")];
            history.Dividends.Add(new CorporateDividend("made-up-1", "ACME", new DateOnly(2026, 12, 18), null, null, null, 0.25m, "USD", 4, "recurring"));
            history.Dividends.Add(new CorporateDividend("made-up-2", "SPY", new DateOnly(2026, 12, 18), null, null, null, 1.75m, "USD", 4, "recurring"));
            economy.Dates[EconomyFigures.Cpi] = [new DateOnly(2026, 12, 16)];
            economy.Dates[EconomyFigures.Jobs] = [new DateOnly(2027, 1, 8)];
            economy.Dates[EconomyFigures.Gdp] = [new DateOnly(2026, 12, 23)];

            var found = await Source().ReadAsync(["ACME", "SPY"], Companies, Monday, Monday, default);

            var acme = found["ACME"];
            Assert.Equal(new DateOnly(2026, 12, 22), Assert.Single(acme.Earnings!).Date);
            Assert.Empty(acme.Filings!);
            Assert.Equal("Buyer One", Assert.Single(acme.InsiderForms!).Owners[0].Name);
            Assert.Single(acme.Ratings!);
            Assert.Equal([new CongressTradeFact(new DateOnly(2026, 12, 2), true, false), new CongressTradeFact(new DateOnly(2026, 12, 2), false, true)], acme.CongressTrades);
            Assert.Equal(0.25m, Assert.Single(acme.Dividends!).CashAmount);
            Assert.Equal([Monday], acme.Headlines);
            Assert.Equal([("the consumer prices (CPI) report", new DateOnly(2026, 12, 16)), ("the monthly jobs report", new DateOnly(2027, 1, 8))],
                acme.Economy!.Select(e => (e.What, e.Day)));

            var fund = found["SPY"];
            Assert.Equal(1.75m, Assert.Single(fund.Dividends!).CashAmount);
            Assert.Equal(2, fund.Economy!.Count);
            Assert.True(fund.Earnings == null && fund.Filings == null && fund.InsiderForms == null && fund.Ratings == null && fund.CongressTrades == null && fund.Headlines == null);

            // Congress trades were asked for by ticker and disclosure day, for the company only, and results as a job
            var query = Assert.Single(asked);
            Assert.Equal(("ACME", Monday.AddDays(-45), false), (query.Ticker, query.DisclosedSince!.Value, query.Mine));
            Assert.Equal(["ACME"], facts.AskedEarnings);
        }

        [Fact]
        public async Task What_cant_be_read_is_left_out_and_nothing_is_said_about_it()
        {
            licensed = false;

            var found = await Source().ReadAsync(["ACME", "OTHR"], Companies, Monday, Monday, default);

            // No licence for Congress trades: asked once, then not again
            Assert.Single(asked);
            Assert.All(found.Values, f =>
            {
                Assert.Null(f.CongressTrades);
                Assert.Null(f.Ratings);
                Assert.Null(f.Headlines);
                Assert.Null(f.InsiderForms);
                Assert.Null(f.Economy);
            });
            Assert.Empty(SignalContextRules.Build("up", Monday, SignalContextRules.WindowEnd(Monday, 1, 10), BarSeries.From(ScanKit.Climb(60, Monday)), found["ACME"]));
        }

        [Fact]
        public async Task A_day_scanned_late_isnt_judged_on_todays_results_calendar_or_headlines()
        {
            facts.Earnings["ACME"] = [new EarningsDate(new DateOnly(2026, 12, 22), EarningsHours.BeforeOpen, 1m, null)];
            facts.News["ACME"] = [];

            var found = await Source().ReadAsync(["ACME"], Companies, Monday, Monday.AddDays(9), default);

            Assert.Null(found["ACME"].Earnings);
            Assert.Null(found["ACME"].Headlines);
        }

        [Fact]
        public void The_host_can_build_it_from_what_the_investment_features_register()
        {
            using var platform = MarketTestKit.Platform();
            var collection = new ServiceCollection();
            collection.AddLogging();
            collection.AddSingleton(platform);
            collection.AddSingleton(TimeProvider.System);
            collection.AddSingleton<ISender>(sender);
            collection.AddInvestmentFeatures(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["EdgarSettings:UserAgent"] = "Example example@example.com" }).Build());
            using var provider = collection.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
            using var scope = provider.CreateScope();

            Assert.IsType<SignalContextSource>(scope.ServiceProvider.GetRequiredService<ISignalContextSource>());
            Assert.NotNull(scope.ServiceProvider.GetRequiredService<IInsiderForms>());
        }

        private sealed class MadeUpHistory : IMarketHistory
        {
            public List<CorporateDividend> Dividends { get; } = [];

            public Task<string> RunAsync(IReadOnlyCollection<string> symbols, CancellationToken cancellationToken) => throw new NotSupportedException();
            public Task<SymbolHistory> FillNowAsync(string symbol, DateOnly today, CancellationToken cancellationToken) => throw new NotSupportedException();
            public Task<SymbolHistory> GetAsync(string symbol, bool tracked, DateOnly today, CancellationToken cancellationToken) => throw new NotSupportedException();
            public Task<IReadOnlyList<(DateOnly ExDate, decimal Amount)>> GetDividendsAsync(string symbol, DateOnly after, DateOnly through,
                CancellationToken cancellationToken) => throw new NotSupportedException();

            public Task<IReadOnlyList<CorporateDividend>> GetDividendsForAsync(IReadOnlyCollection<string> symbols, DateOnly exFrom,
                CancellationToken cancellationToken) =>
                Task.FromResult<IReadOnlyList<CorporateDividend>>([.. Dividends.Where(d => symbols.Contains(d.Symbol) && d.ExDividendDate >= exFrom)]);
        }

        private sealed class MadeUpEconomy : IEconomyData
        {
            public Dictionary<int, IReadOnlyList<DateOnly>> Dates { get; } = [];

            public Task<EconomyData> GetAsync(MarketCaller caller, CancellationToken cancellationToken, bool extras = false)
            {
                Assert.Equal(MarketCaller.Job, caller);
                return Task.FromResult(new EconomyData(new Dictionary<string, EconomySeries>(), Dates.Count == 0 ? null : new ReleaseCalendar(Dates, default), false, false, null));
            }
        }
    }
}
