using System.Text.Json;
using Elysian.Application.Behaviors;
using Elysian.Application.Exceptions;
using Elysian.Application.Features.Assistant;
using Elysian.Application.Features.Assistant.Models;
using Elysian.Application.Features.Investments;
using Elysian.Application.Features.Investments.Models;
using Elysian.Application.Features.Investments.Queries;
using Elysian.Application.Features.Scanners;
using Elysian.Application.Interfaces;
using Elysian.Domain.Data;
using Elysian.Domain.Platforms;
using Elysian.Domain.Responses.Finnhub;
using Elysian.Domain.Security;
using Elysian.Infrastructure.Assistant;
using Elysian.Infrastructure.Context;
using Elysian.Infrastructure.Services;
using Elysian.Infrastructure.Services.Edgar;
using Elysian.Infrastructure.Services.Market;
using Elysian.Infrastructure.Settings;
using Elysian.Tests.Investments;
using FluentValidation;
using MediatR;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using static Elysian.Tests.Financial.PlaidTestKit;
using static Elysian.Tests.Investments.MarketTestKit;

namespace Elysian.Tests.Assistant
{
    /// <summary>The figures behind "how did it move between these dates" (robsmitha.com docs/markets-assistant-review.md, Phase 1)</summary>
    public class PriceMathTests
    {
        private static readonly DateOnly Today = new(2026, 12, 14);

        /// <summary>Weekday closes from <paramref name="start"/>, one per value</summary>
        private static List<CloseModel> Weekdays(DateOnly start, params decimal[] values)
        {
            var closes = new List<CloseModel>();
            var day = start;
            foreach (var v in values)
            {
                while (day.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday) day = day.AddDays(1);
                closes.Add(new CloseModel(day, v));
                day = day.AddDays(1);
            }
            return closes;
        }

        [Fact]
        public void A_start_on_a_weekend_uses_the_friday_close_and_a_fall_keeps_its_sign()
        {
            // Mon Dec 7 to Mon Dec 14
            var closes = Weekdays(new DateOnly(2026, 12, 7), 100m, 101m, 102m, 103m, 104m, 91.2m);
            var (w, problem) = PriceMath.Window(closes, new DateOnly(2026, 12, 12), Today, Today);

            Assert.Null(problem);
            Assert.Equal(new DateOnly(2026, 12, 11), w!.From);
            Assert.Equal(104m, w.StartClose);
            Assert.Equal(-12.31m, PriceMath.Change(w.StartClose, w.EndClose));
        }

        [Fact]
        public void A_future_date_a_date_before_history_and_no_trading_day_give_no_figure()
        {
            var closes = Weekdays(new DateOnly(2026, 12, 7), 100m, 101m, 102m);

            Assert.Equal(WindowProblems.Future, PriceMath.Window(closes, Today, Today.AddMonths(3), Today).Problem);
            Assert.Equal(WindowProblems.BeforeHistory, PriceMath.Window(closes, new DateOnly(2015, 1, 5), Today, Today).Problem);
            Assert.Equal(WindowProblems.TooShort, PriceMath.Window(closes, new DateOnly(2026, 12, 12), new DateOnly(2026, 12, 13), Today).Problem);
            Assert.Equal(WindowProblems.NoHistory, PriceMath.Window([], new DateOnly(2026, 12, 1), Today, Today).Problem);
        }

        [Fact]
        public void A_split_in_the_range_is_adjusted_for_so_it_isnt_a_fall()
        {
            // 4-for-1 on Wed Dec 9: $400 becomes $100
            var raw = new PriceHistory(
            [
                new SavedClose(new DateOnly(2026, 12, 7), 400m), new SavedClose(new DateOnly(2026, 12, 8), 404m),
                new SavedClose(new DateOnly(2026, 12, 9), 102m), new SavedClose(new DateOnly(2026, 12, 10), 103m),
            ], [new SplitFound(new DateOnly(2026, 12, 9), 4m)]);
            var (closes, _) = InvestmentStock.Closes(raw);
            var (w, _) = PriceMath.Window(closes, new DateOnly(2026, 12, 7), new DateOnly(2026, 12, 10), Today);

            Assert.Equal(3m, PriceMath.Change(w!.StartClose, w.EndClose));
            Assert.Equal("4-for-1", PriceMath.SplitLabel(4m));
            Assert.Equal("1-for-10", PriceMath.SplitLabel(0.1m));
        }

        [Fact]
        public void Dividends_are_bought_back_in_at_the_ex_date_close()
        {
            var closes = Weekdays(new DateOnly(2026, 12, 7), 100m, 100m, 100m, 100m);
            var (w, _) = PriceMath.Window(closes, closes[0].Date, closes[^1].Date, Today);
            var dividends = PriceMath.AdjustDividends([(new DateOnly(2026, 12, 9), 4m)], [new SplitFound(new DateOnly(2026, 12, 10), 4m)]);

            // The $4 before a 4-for-1 split is $1 a share after it
            Assert.Equal(1m, dividends[0].Amount);
            Assert.Equal(1m, PriceMath.TotalReturn(closes, dividends, w!));
            Assert.Equal(1m, PriceMath.DividendsIn(dividends, w!));
            Assert.Null(PriceMath.TotalReturn(closes, [], w!));
        }

        [Fact]
        public void The_biggest_drop_best_and_worst_days_and_swings()
        {
            var closes = Weekdays(new DateOnly(2026, 11, 2), 100m, 120m, 90m, 99m, 130m);
            var (w, _) = PriceMath.Window(closes, closes[0].Date, closes[^1].Date, Today);
            var moves = PriceMath.DailyMoves(closes, w!);

            var drop = PriceMath.BiggestDrop(closes, w!)!;
            Assert.Equal(-25m, drop.Percent);
            Assert.Equal(closes[1].Date, drop.PeakOn);
            Assert.Equal(closes[2].Date, drop.LowOn);
            Assert.Equal(closes[4].Date, drop.RecoveredOn);
            Assert.Equal(31.31m, PriceMath.BestDays(moves)[0].Percent);
            Assert.Equal(-25m, PriceMath.WorstDays(moves)[0].Percent);
            var swings = PriceMath.SwingsOf(moves)!;
            Assert.Equal((4, 3, 1, 4), (swings.Days, swings.UpDays, swings.DownDays, swings.BigDays));
        }

        [Fact]
        public void A_gap_of_missing_days_isnt_counted_as_one_days_move()
        {
            List<CloseModel> closes = [new(new DateOnly(2026, 12, 1), 100m), new(new DateOnly(2026, 12, 2), 101m), new(new DateOnly(2026, 12, 10), 150m)];
            var (w, _) = PriceMath.Window(closes, closes[0].Date, closes[^1].Date, Today);

            Assert.Single(PriceMath.DailyMoves(closes, w!));
        }

        [Fact]
        public void Moving_together_is_1_in_step_and_minus_1_opposite_and_needs_enough_days()
        {
            var up = Enumerable.Range(0, 30).Select(i => new DayMove(new DateOnly(2026, 1, 1).AddDays(i), i % 2 == 0 ? 1m : -0.5m)).ToList();
            var same = up.Select(m => m with { Percent = m.Percent * 2 }).ToList();
            var opposite = up.Select(m => m with { Percent = -m.Percent }).ToList();

            Assert.Equal(1m, PriceMath.MovesTogether(up, same));
            Assert.Equal(-1m, PriceMath.MovesTogether(up, opposite));
            Assert.Null(PriceMath.MovesTogether(up.Take(10).ToList(), same));
        }

        [Fact]
        public void The_chart_series_is_thinned_and_starts_at_100()
        {
            var closes = Weekdays(new DateOnly(2025, 1, 1), [.. Enumerable.Range(0, 300).Select(i => 50m + i)]);
            var (w, _) = PriceMath.Window(closes, closes[0].Date, closes[^1].Date, new DateOnly(2026, 12, 31));
            var indexed = PriceMath.Indexed(closes, w!);

            Assert.True(indexed.Count <= 60);
            Assert.Equal(100m, indexed[0].Close);
            Assert.Equal(closes[^1].Date, indexed[^1].Date);
        }
    }

    /// <summary>
    /// The answer checks on market answers: every row of "How AnswerChecks would treat market answers today" in
    /// robsmitha.com docs/markets-assistant-review.md, and the advice wording
    /// </summary>
    public class MarketAnswerCheckTests
    {
        private static readonly HashSet<string> None = [];

        private static AnswerDraft Draft(string answer, params AssistantHighlight[] highlights) =>
            new("answered", answer, [.. highlights], "", "none", [], []);

        private static MarketEvidence Evidence(params MarketFact[] facts) => new(facts, new HashSet<string>(), new HashSet<string>());

        private static MarketFact Fact(decimal value, string unit, string provider = "finnhub", string call = "toolu_1", string? date = "2026-12-14") =>
            new(call, "x", value, unit, provider, date);

        private static AnswerCheckResult Check(string answer, params MarketFact[] facts) =>
            AnswerChecks.Check(Draft(answer), [], "q", None, None, null, Evidence(facts));

        [Fact]
        public void Scale_words_match_the_scaled_figure()
        {
            Assert.True(Check("ACME is worth **$2.1 trillion**.", Fact(2_147_000_000_000m, "usd")).Passed);
            Assert.True(Check("About 12.4 million shares changed hands.", Fact(12_400_000m, "shares")).Passed);
            Assert.True(Check("Company value: $2.15T.", Fact(2_147_000_000_000m, "usd")).Passed);
            Assert.False(Check("ACME is worth $2.5 trillion.", Fact(2_147_000_000_000m, "usd")).Passed);
        }

        [Fact]
        public void A_rise_said_as_a_fall_or_a_fall_as_a_rise_is_refused()
        {
            var fell = Fact(-12.3m, "percent");
            var r = Check("ACME rose 12.3% this year.", fell);
            Assert.Equal(["12.3%"], r.WrongDirection);
            Assert.False(r.Passed);

            Assert.True(Check("ACME fell 12.3% this year.", fell).Passed);
            Assert.True(Check("ACME is down 12.3% this year.", fell).Passed);
            Assert.True(Check("A 12.3% drop this year.", fell).Passed);
            Assert.False(Check("A 12.3% gain this year.", fell).Passed);
            Assert.False(Check("ACME: +12.3% this year.", fell).Passed);
            // A level isn't a change: "fell to 2.7%" is fine when inflation is 2.7
            Assert.True(Check("Inflation fell to 2.7% in November.", Fact(2.7m, "percent", "fred")).Passed);
            // No direction word: not judged
            Assert.True(Check("The change was 12.3%.", fell).Passed);
        }

        [Fact]
        public void Small_numbers_need_a_count_word_once_a_market_tool_ran()
        {
            var r = Check("ACME trades at a P/E of 28.", Fact(30.1m, "ratio"));
            Assert.Equal(["28"], r.UnsupportedNumbers);

            Assert.True(Check("It filed 3 reports and 2 of them were 8-Ks in the last 4 quarters.").Passed);
            Assert.True(Check("Your top 3 holdings.").Passed);
            // Without a market tool, the budget's rule is unchanged
            Assert.True(AnswerChecks.Check(Draft("A P/E of 28."), [], "q", None, None).Passed);
        }

        [Fact]
        public void A_fraction_isnt_a_percent_and_units_must_fit()
        {
            Assert.False(Check("It's up 45%.", Fact(0.45m, "ratio")).Passed);
            Assert.False(Check("It's at $40.", Fact(40m, "percent")).Passed);
            Assert.False(Check("It's 40% of your portfolio.", Fact(40m, "usd")).Passed);
            Assert.True(Check("It's 40% of your portfolio.", Fact(40m, "percent")).Passed);
        }

        [Fact]
        public void Names_with_numbers_in_them_arent_figures()
        {
            var r = Check("Against the S&P 500, near its 52-week high; its 10-K and an 8-K with Item 2.02 and 5.02, after a 4-for-1 split, a 10-year yield and Q3.",
                Fact(4m, "ratio", "massive"));
            Assert.Empty(r.UnsupportedNumbers);
        }

        [Fact]
        public void A_budget_number_still_counts_beside_market_facts()
        {
            var r = AnswerChecks.Check(Draft("You spent $412.85 and ACME rose 5.2%."), [412.85m], "q", None, None, null, Evidence(Fact(5.2m, "percent")));
            Assert.True(r.Passed);
        }

        [Fact]
        public void Advice_and_forecasts_are_refused_and_analysts_views_are_allowed_as_theirs()
        {
            Assert.NotNull(AnswerChecks.AdviceIn("You should buy more ACME while it's down."));
            Assert.NotNull(AnswerChecks.AdviceIn("I'd sell half of it."));
            Assert.NotNull(AnswerChecks.AdviceIn("Now is a good time to buy."));
            Assert.NotNull(AnswerChecks.AdviceIn("Consider trimming your ACME position."));
            Assert.NotNull(AnswerChecks.AdviceIn("ACME looks undervalued."));
            Assert.NotNull(AnswerChecks.AdviceIn("ACME will rise next year."));
            Assert.NotNull(AnswerChecks.AdviceIn("My price target is $200."));
            Assert.Null(AnswerChecks.AdviceIn("Analysts' average price target was $200 in November, and 12 rate it a strong buy."));
            Assert.Null(AnswerChecks.AdviceIn("ACME fell 4.2% today. That's your call."));
            Assert.Null(AnswerChecks.AdviceIn("You should see the filing on the SEC's site."));
            // Saying a forecast can't be made isn't one
            Assert.Null(AnswerChecks.AdviceIn("I can't predict whether ACME will go up next year, and no one knows if it will rise."));
            Assert.NotNull(AnswerChecks.AdviceIn("I think ACME will go up next year."));
        }

        [Fact]
        public void Budget_wording_isnt_taken_for_market_advice()
        {
            // "will drop" and "you should" are only market wording once a market tool ran
            Assert.Null(AnswerChecks.AdviceIn("Checking will drop to $212 before payday, so you should keep $300 back.", market: false));
            var r = AnswerChecks.Check(Draft("Checking will drop to $212 before payday."), [212m], "q", None, None);
            Assert.True(r.Passed);
        }

        [Fact]
        public void A_highlight_takes_the_source_and_date_of_the_fact_its_value_came_from()
        {
            var draft = Draft("ACME rose 5.2%.",
                new AssistantHighlight("ACME since March", "+5.2%") { CallId = "toolu_2" },
                new AssistantHighlight("Price", "$140.10"));
            var r = AnswerChecks.Check(draft, [], "q", None, None, null,
                Evidence(Fact(5.2m, "percent", "finnhub", "toolu_1", "2026-12-14"), Fact(5.2m, "percent", "massive", "toolu_2", "2026-03-03..2026-12-14"),
                    Fact(140.1m, "usd", "finnhub", "toolu_1", "2026-12-14 4:00 PM ET")));

            Assert.True(r.Passed);
            Assert.Equal(("massive", "2026-03-03..2026-12-14"), (r.Draft.Highlights[0].Provider, r.Draft.Highlights[0].AsOf));
            Assert.Equal("finnhub", r.Draft.Highlights[1].Provider);
            // Without a market tool, highlights are as they were
            Assert.Null(AnswerChecks.Check(draft with { Answer = "x" }, [5.2m, 140.1m], "q", None, None).Draft.Highlights[0].Provider);
        }

        [Fact]
        public void Outside_links_must_come_from_a_tool_and_be_on_the_allow_list()
        {
            const string Filing = "https://www.sec.gov/Archives/edgar/data/320193/000032019326000001/doc.htm";
            const string Story = "https://www.example.com/story";
            var draft = Draft("Here.") with
            {
                Sources =
                [
                    new("The 8-K", Filing),
                    new("Made up", "https://www.sec.gov/Archives/edgar/data/1/2/other.htm"),
                    new("Elsewhere", "https://evil.example.com/x"),
                    new("The story", Story),
                ],
            };
            var market = new MarketEvidence([], new HashSet<string> { Filing, "https://evil.example.com/x" }, new HashSet<string> { Story });
            var r = AnswerChecks.Check(draft, [], "q", None, None, null, market);

            Assert.Equal([Filing, Story], r.Draft.Sources!.Select(s => s.Url));
            Assert.Equal("sec.gov", r.Draft.Sources![0].Site);
            Assert.Empty(AnswerChecks.Check(draft, [], "q", None, None).Draft.Sources!);
        }

        [Fact]
        public void Markets_pages_are_app_routes()
        {
            Assert.True(AnswerChecks.IsAppRoute("/markets"));
            Assert.True(AnswerChecks.IsAppRoute("/markets/stocks/BRK.B"));
            Assert.True(AnswerChecks.IsAppRoute("/markets/congress/members/A000001"));
            Assert.False(AnswerChecks.IsAppRoute("/markets/stocks/<script>"));
            Assert.False(AnswerChecks.IsAppRoute("https://www.sec.gov/"));
        }

        [Fact]
        public void Facts_take_the_provider_and_date_of_the_object_around_them()
        {
            using var doc = JsonDocument.Parse("""
                { "as_of": "2026-12-14", "provider": "finnhub",
                  "totals": { "facts": [ { "label": "Worth", "value": 1000, "unit": "usd" } ] },
                  "days": [ { "date": "2026-12-01", "provider": "massive", "facts": [ { "label": "Change", "value": -2.5, "unit": "percent" } ] } ],
                  "count": 7, "facts": [ { "label": "Own", "value": 3, "unit": "count", "provider": "sec", "date": "2026-11-30" } ] }
                """);
            var facts = new List<MarketFact>();
            AnswerChecks.CollectFacts(doc.RootElement, "toolu_9", facts);

            Assert.Equal(3, facts.Count);
            Assert.Contains(facts, f => f.Value == 1000 && f.Provider == "finnhub" && f.Date == "2026-12-14");
            Assert.Contains(facts, f => f.Value == -2.5m && f.Provider == "massive" && f.Date == "2026-12-01");
            Assert.Contains(facts, f => f.Value == 3 && f.Provider == "sec" && f.Date == "2026-11-30");
            Assert.DoesNotContain(facts, f => f.Value == 7);
        }
    }

    /// <summary>The market tools against the Markets pages' own handlers, through a sender that runs their validators and the module check</summary>
    public sealed class MarketToolTests : IDisposable
    {
        private readonly TestHost host = new(TestHost.Principal(Me, "me@example.com"));
        private readonly FakeClock clock = new(AfterTheClose);
        private readonly PlatformContext platform = Platform();
        private readonly FakeFinnhub finnhub = new();
        private readonly FakeMassive massive = new();
        private readonly QuerySender sender;
        private readonly MarketModules modules = new();
        private readonly AssistantTools tools;
        private static readonly DateOnly Today = new(2026, 12, 14);

        public MarketToolTests()
        {
            finnhub.Quotes["AAPL"] = Aapl;
            finnhub.Quotes["MSFT"] = Msft;
            finnhub.Quotes["SPY"] = Spy;
            finnhub.Profiles["AAPL"] = AaplProfile;
            finnhub.Metrics["AAPL"] = AaplMetric;
            finnhub.Metrics["SPY"] = new FinnhubMetric { High52 = 711.64m, High52Date = "2026-12-10", Low52 = 560m, Low52Date = "2026-04-08", Return52Weeks = 15.2m };
            sender = QuerySender.ForMarkets(host, platform, finnhub, massive, new NoFilings(), clock);
            tools = new AssistantTools(host.Context, null!, null!, null!, null!, clock, null, null, sender, modules);
        }

        public void Dispose()
        {
            platform.Dispose();
            host.Dispose();
        }

        private Task<ToolOutcome> Run(string tool, string input = "{}") =>
            tools.RunAsync(Me, Today, new ModelToolCall("toolu_1", tool, JsonDocument.Parse(input).RootElement), CancellationToken.None);

        private static List<MarketFact> FactsOf(ToolOutcome r)
        {
            using var doc = JsonDocument.Parse(r.Json);
            var facts = new List<MarketFact>();
            AnswerChecks.CollectFacts(doc.RootElement, "toolu_1", facts);
            return facts;
        }

        /// <summary>Weekday closes for a symbol from Nov 2 to Dec 14, rising by <paramref name="step"/> a day from <paramref name="start"/></summary>
        private void Closes(string symbol, decimal start, decimal step)
        {
            var close = start;
            for (var day = new DateOnly(2026, 11, 2); day <= Today; day = day.AddDays(1))
            {
                if (day.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday) continue;
                platform.MarketCloses.Add(new MarketClose { Symbol = symbol, TradingDate = day, Close = close, Source = MarketClose.FromMassive, SavedAt = clock.Now });
                close += step;
            }
            platform.SaveChanges();
        }

        [Fact]
        public async Task Without_the_investments_module_the_tools_arent_offered_and_a_forced_call_is_refused()
        {
            modules.On = false;
            sender.InvestmentsOn = false;
            HoldingSeeds.Brokerage(host, Me, 1, "mine", ("AAPL", 40, 13_000, "equity"));

            Assert.DoesNotContain(await tools.DefinitionsForAsync(default), d => d.Name == "get_portfolio");
            var r = await Run("get_portfolio");
            Assert.True(r.IsError);
            Assert.Contains("no tool called get_portfolio", r.Json);
            Assert.Empty(sender.Sent);

            // Without a sender, the same
            var bare = new AssistantTools(host.Context, null!, null!, null!, null!, clock);
            Assert.False(await bare.MarketsOnAsync(default));
            Assert.Equal(AssistantTools.Definitions.Count, (await bare.DefinitionsForAsync(default)).Count);
        }

        [Fact]
        public async Task With_the_module_the_tools_are_offered_and_the_page_check_still_runs_inside_the_tool()
        {
            Assert.Contains(await tools.DefinitionsForAsync(default), d => d.Name == "get_price_moves");

            // The module switched off after the list was sent: the query's own check refuses it
            sender.InvestmentsOn = false;
            var r = await Run("get_portfolio");
            Assert.True(r.IsError);
            Assert.Contains("Investments aren\\u0027t set up", r.Json);
        }

        [Fact]
        public async Task The_portfolio_is_mine_only_and_every_fact_has_a_provider_and_a_date()
        {
            HoldingSeeds.Brokerage(host, Me, 1, "mine", ("AAPL", 40, 13_000, "equity"), (null, 500, 500, "cash"));
            HoldingSeeds.Brokerage(host, "someone-else", 2, "theirs", ("MSFT", 18, 7_800, "equity"));

            var r = await Run("get_portfolio", """{ "group_by": "industry" }""");

            Assert.False(r.IsError, r.Json);
            Assert.Contains("\"symbol\":\"AAPL\"", r.Json);
            Assert.DoesNotContain("MSFT", r.Json);
            Assert.Contains("Technology", r.Json);
            var facts = FactsOf(r);
            Assert.NotEmpty(facts);
            Assert.All(facts, f => Assert.False(string.IsNullOrEmpty(f.Provider), f.Label));
            Assert.All(facts, f => Assert.False(string.IsNullOrEmpty(f.Date), f.Label));
            // 40 × $332.67
            Assert.Contains(facts, f => f.Label == "Worth" && f.Value == 13_306.80m && f.Provider == "finnhub");
            Assert.Contains(facts, f => f.Label == "Worth" && f.Value == 500m && f.Provider == "bank");
        }

        [Fact]
        public async Task Price_moves_use_the_saved_closes_beside_spy_and_chart_both()
        {
            HoldingSeeds.Brokerage(host, Me, 1, "mine", ("AAPL", 40, 13_000, "equity"));
            Closes("AAPL", 100m, 1m);
            Closes("SPY", 600m, -1m);

            var r = await Run("get_price_moves", """{ "symbols": ["AAPL"], "from": "2026-11-02", "measures": ["change", "biggest_drop"], "portfolio": true }""");

            Assert.False(r.IsError, r.Json);
            var facts = FactsOf(r);
            // AAPL: 100 on Nov 2 to 130 on Dec 14 (31 weekdays); SPY: 600 to 570
            Assert.Contains(facts, f => f.Label == "Change" && f.Value == 30m && f.Unit == "percent" && f.Date == "2026-11-02..2026-12-14");
            Assert.Contains(facts, f => f.Label == "Change" && f.Value == -5m);
            Assert.All(facts, f => Assert.False(string.IsNullOrEmpty(f.Provider)));
            Assert.NotNull(r.Chart);
            Assert.Equal("AAPL", r.Chart!.Series);
            Assert.Equal("SPY", r.Chart.SecondSeries);
            Assert.Equal(100m, r.Chart.Values[0]);
            Assert.Equal(100m, r.Chart.SecondValues![0]);
            Assert.DoesNotContain("\"indexed\"", r.Json);
            // Today's 40 shares: $4,000 on Nov 2, $5,200 on Dec 14
            Assert.Contains(facts, f => f.Label == "Change" && f.Unit == "usd" && f.Value == 1200m);
        }

        [Fact]
        public async Task A_symbol_nobody_holds_is_fetched_for_the_question_and_kept_for_the_next()
        {
            Closes("SPY", 600m, 1m);
            massive.Daily("ZZZT", new DateOnly(2024, 12, 2), Today, 20m);

            var r = await Run("get_price_moves", """{ "symbols": ["ZZZT"], "from": "2026-11-02" }""");

            Assert.False(r.IsError, r.Json);
            Assert.Equal(["splits:ZZZT", "dividends:ZZZT", "range:ZZZT"], massive.Asked);
            Assert.Contains(FactsOf(r), f => f.Label == "Change" && f.Provider == "massive" && f.Date!.StartsWith("2026-11-02", StringComparison.Ordinal));

            // A later question reads what was saved, and may fetch another
            var next = new AssistantTools(host.Context, null!, null!, null!, null!, clock, null, null, sender, modules);
            var again = await next.RunAsync(Me, Today, new ModelToolCall("toolu_2", "get_price_moves",
                JsonDocument.Parse("""{ "symbols": ["ZZZT"], "from": "2026-11-02" }""").RootElement), CancellationToken.None);
            Assert.DoesNotContain("aren\\u0027t kept", again.Json);
            Assert.Equal(3, massive.Asked.Count);
        }

        [Fact]
        public async Task A_second_symbol_not_kept_a_future_date_and_a_date_before_history_get_no_figure()
        {
            Closes("SPY", 600m, 1m);

            // The question's one fetch: Massive has nothing for it
            var missing = await Run("get_price_moves", """{ "symbols": ["ZZZT"], "from": "2026-11-02" }""");
            Assert.Contains("No closes are saved for ZZZT", missing.Json);
            Assert.Contains("range:ZZZT", massive.Asked);
            var notKept = await Run("get_price_moves", """{ "symbols": ["PLTR"], "from": "2026-11-02" }""");
            Assert.Contains("aren\\u0027t kept for PLTR", notKept.Json);
            Assert.Contains("only one symbol", notKept.Json);
            Assert.DoesNotContain("range:PLTR", massive.Asked);
            Assert.DoesNotContain(FactsOf(notKept), f => f.Label == "Change" && f.Date!.Contains("PLTR"));
            // The next question may fetch it, but ZZZT used 3 of Massive's 4 calls this minute
            tools.NewQuestion();
            var busy = await Run("get_price_moves", """{ "symbols": ["PLTR"], "from": "2026-11-02" }""");
            Assert.Contains("ready in about 1 minute, ask again then", busy.Json);
            Assert.DoesNotContain("range:PLTR", massive.Asked);
            // Asked again a minute later, it's fetched
            clock.Now += TimeSpan.FromMinutes(1);
            tools.NewQuestion();
            await Run("get_price_moves", """{ "symbols": ["PLTR"], "from": "2026-11-02" }""");
            Assert.Contains("range:PLTR", massive.Asked);

            var future = await Run("get_price_moves", """{ "symbols": ["SPY"], "from": "2026-12-01", "to": "2027-03-01" }""");
            Assert.Empty(FactsOf(future));
            Assert.Contains("after today", future.Json);

            var early = await Run("get_price_moves", """{ "symbols": ["SPY"], "from": "2015-01-05" }""");
            Assert.Empty(FactsOf(early));
            Assert.Contains("start on 2026-11-02", early.Json);

            var bad = await Run("get_price_moves", """{ "symbols": ["<script>"], "from": "2026-11-02" }""");
            Assert.True(bad.IsError);
        }

        [Fact]
        public async Task Someone_elses_watch_list_is_never_mine()
        {
            host.Context.WatchListItems.Add(new WatchListItem { UserId = "someone-else", Symbol = "MSFT", Name = "Microsoft", AddedAt = clock.Now });
            host.Context.SaveChanges();
            Closes("MSFT", 400m, 1m);
            Closes("SPY", 600m, 1m);
            finnhub.News["MSFT"] = [new FinnhubNewsItem { Id = 1, Datetime = AfterTheClose.AddDays(-1).ToUnixTimeSeconds(), Headline = "Microsoft news", Source = "Example Wire", Url = "https://www.example.com/msft" }];

            // Not mine, so not kept for me: the question's one fetch asks Massive for it
            await Run("get_price_moves", """{ "symbols": ["MSFT"], "from": "2026-11-02" }""");
            Assert.Contains("range:MSFT", massive.Asked);
            var updates = await Run("get_market_updates");
            Assert.DoesNotContain("MSFT", updates.Json);
            Assert.DoesNotContain("Microsoft", updates.Json);
        }

        [Fact]
        public async Task A_company_name_that_matches_several_returns_candidates_and_no_figures()
        {
            finnhub.Searches["apple"] = [Match("AAPL", "Apple Inc"), Match("APLE", "Apple Example Hospitality")];

            var r = await Run("get_stock", """{ "company": "apple" }""");

            Assert.Contains("candidates", r.Json);
            Assert.Contains("APLE", r.Json);
            Assert.Empty(FactsOf(r));
        }

        [Fact]
        public async Task A_name_written_like_a_symbol_that_no_company_matches_is_tried_as_a_symbol()
        {
            var r = await Run("get_stock", """{ "company": "AAPL" }""");

            Assert.False(r.IsError, r.Json);
            Assert.Contains(FactsOf(r), f => f.Label == "Price" && f.Value == 332.67m);
            // Not written like one: no match is no match
            Assert.Contains("No US stock or fund matches", (await Run("get_stock", """{ "company": "Nothing Like It" }""")).Json);
        }

        [Fact]
        public async Task A_stock_by_symbol_has_its_price_with_its_time_and_my_position()
        {
            HoldingSeeds.Brokerage(host, Me, 1, "mine", ("AAPL", 40, 13_000, "equity"));

            var r = await Run("get_stock", """{ "symbol": "aapl" }""");

            Assert.False(r.IsError, r.Json);
            var facts = FactsOf(r);
            Assert.Contains(facts, f => f.Label == "Price" && f.Value == 332.67m && f.Provider == "finnhub" && f.Date!.EndsWith(" ET"));
            Assert.Contains(facts, f => f.Label == "Shares" && f.Value == 40m);
            Assert.Contains("/markets/stocks/AAPL", r.Json);
            Assert.All(facts, f => Assert.False(string.IsNullOrEmpty(f.Date), f.Label));
        }

        [Fact]
        public async Task The_economy_comes_from_fred_with_dates()
        {
            var r = await Run("get_economy");
            var facts = FactsOf(r);

            Assert.Contains(facts, f => f.Label == "High end" && f.Value == 4.5m && f.Provider == "fred");
            Assert.Contains(facts, f => f.Value == 2.7m && f.Date == "2026-11");
            Assert.Contains("2027-01-13", r.Json);
            Assert.Equal("fred", Assert.Single(r.Credits!).Kind);
        }

        [Fact]
        public async Task The_planner_never_runs_a_market_tool()
        {
            var r = await tools.RunAsync(Me, Today, new ModelToolCall("toolu_1", "get_portfolio", JsonDocument.Parse("{}").RootElement), default,
                new PlannerScope(Guid.NewGuid(), []));
            Assert.True(r.IsError);
            Assert.Empty(sender.Sent);
        }

        [Fact]
        public async Task An_answer_shows_each_figures_source_and_the_freds_notice_and_wrong_way_figures_are_retried()
        {
            var service = Service(new ScriptedModel(
                ("get_economy", "{}"),
                """{ "status": "answered", "answer": "The Fed's range is 4.25% to **4.5%**, set Oct 28.", "highlights": [ { "label": "Fed range, top", "value": "4.5%", "call_id": "CALL" } ], "chart_kind": "none", "chart_tool_call_id": "", "links": [], "sources": [], "follow_ups": [], "action_id": "" }"""));

            var reply = await service.AskAsync(Me, new AskAssistantRequest("What's the Fed's rate?", null, Today, "markets-calendar", null));

            Assert.Equal("answered", reply.Status);
            Assert.Equal("fred", reply.Highlights[0].Provider);
            Assert.Equal("fred", Assert.Single(reply.Credits!).Kind);

            // FRED gave +2.7: "fell 2.7%" says it the wrong way round, so the model is asked once more
            var model = new ScriptedModel(
                ("get_economy", "{}"),
                """{ "status": "answered", "answer": "Core inflation fell 2.7% in November.", "highlights": [], "chart_kind": "none", "chart_tool_call_id": "", "links": [], "sources": [], "follow_ups": [], "action_id": "" }""",
                """{ "status": "answered", "answer": "Inflation was 2.7% in November.", "highlights": [], "chart_kind": "none", "chart_tool_call_id": "", "links": [], "sources": [], "follow_ups": [], "action_id": "" }""");
            var retried = await Service(model).AskAsync(Me, new AskAssistantRequest("Inflation?", null, Today, null, null));
            Assert.Equal("Inflation was 2.7% in November.", retried.Answer);
            Assert.Contains(model.Sent, m => m.Contains("went the wrong way"));
        }

        [Fact]
        public async Task Advice_is_asked_once_to_go_and_then_replaced()
        {
            const string Advice = """{ "status": "answered", "answer": "You should buy more while it's cheap.", "highlights": [], "chart_kind": "none", "chart_tool_call_id": "", "links": [], "sources": [], "follow_ups": [], "action_id": "" }""";
            var model = new ScriptedModel(("get_economy", "{}"), Advice, Advice);

            var reply = await Service(model).AskAsync(Me, new AskAssistantRequest("Should I buy?", null, Today, null, null));

            Assert.Equal(AssistantService.FactsOnly, reply.Answer);
            Assert.Contains(model.Sent, m => m.Contains("is advice or a forecast"));
        }

        [Fact]
        public async Task The_stock_page_tells_the_assistant_what_is_being_looked_at()
        {
            var model = new ScriptedModel("""{ "status": "answered", "answer": "Fine.", "highlights": [], "chart_kind": "none", "chart_tool_call_id": "", "links": [], "sources": [], "follow_ups": [], "action_id": "" }""");

            await Service(model).AskAsync(Me, new AskAssistantRequest("How has it done?", null, Today, "markets-stock", null, Symbol: "AAPL"));

            Assert.Contains("Opened from: Markets, a stock's page. Looking at: AAPL.", model.Sent[0]);
            Assert.Contains("INVESTMENTS AND MARKETS", model.Systems[0]);
            Assert.Contains(model.Tools[0], t => t == "get_stock");
        }

        private AssistantService Service(IAssistantModel model)
        {
            var settings = new AssistantSettings { Enabled = true, PerDay = 30, PerMinute = 100 };
            var monitor = new Monitor<AssistantSettings>(settings);
            var classifier = new TransactionClassifier(host.Context, new CategoryService(host.Context, Financial.PlaidServiceTests.Mapper), clock);
            return new AssistantService(host.Context, monitor, new AssistantLimiter(host.Context, monitor, clock), tools, model, classifier, clock,
                NullLogger<AssistantService>.Instance);
        }

        internal sealed class Monitor<T>(T value) : IOptionsMonitor<T>
        {
            public T CurrentValue => value;
            public T Get(string? name) => value;
            public IDisposable? OnChange(Action<T, string?> listener) => null;
        }

        /// <summary>Whether the tenant has the investments module, as the platform would say</summary>
        public sealed class MarketModules : ITenantModuleService
        {
            public bool On { get; set; } = true;
            public Task<bool> IsEnabledAsync(string module, CancellationToken cancellationToken = default) => Task.FromResult(module != ModuleNames.Investments || On);
            public Task<IReadOnlySet<string>> GetActiveModulesAsync(CancellationToken cancellationToken = default) =>
                Task.FromResult<IReadOnlySet<string>>(On ? new HashSet<string> { ModuleNames.Investments } : new HashSet<string>());
            public void Invalidate() { }
        }

        /// <summary>
        /// Calls the tools named, one round, then gives each answer in turn. "CALL" in an answer becomes the id of the
        /// first tool call. Keeps the user turns, systems and tool names it was sent.
        /// </summary>
        internal sealed class ScriptedModel(params object[] steps) : IAssistantModel
        {
            private int next;
            private string callId = "";
            public List<string> Sent { get; } = [];
            public List<string> Systems { get; } = [];
            public List<List<string>> Tools { get; } = [];

            public Task<ModelResponse> CreateAsync(ModelRequest request, CancellationToken cancellationToken)
            {
                Systems.Add(request.System);
                Tools.Add([.. request.Tools.Select(t => t.Name)]);
                if (request.Messages[^1] is UserText u) Sent.Add(u.Text);
                var step = steps[Math.Min(next++, steps.Length - 1)];
                var usage = new ModelUsage(10, 5, 0, 0);
                if (step is ValueTuple<string, string> call)
                {
                    callId = $"toolu_{next}";
                    return Task.FromResult(new ModelResponse(ModelStop.ToolUse, "", [new ModelToolCall(callId, call.Item1, JsonDocument.Parse(call.Item2).RootElement.Clone())], usage, "scripted", null));
                }
                return Task.FromResult(new ModelResponse(ModelStop.EndTurn, ((string)step).Replace("CALL", callId), [], usage, "scripted", null));
            }
        }
    }

    /// <summary>
    /// Sends each query to its page's real handler, after the query's validator and the investments module check, as
    /// the MediatR pipeline does. Records what was sent.
    /// </summary>
    public sealed class QuerySender : ISender
    {
        private readonly Dictionary<Type, Func<object, CancellationToken, Task<object?>>> handlers = [];
        public bool InvestmentsOn { get; set; } = true;
        public List<Type> Sent { get; } = [];

        /// <summary>The policies the person holds, as the pipeline's [Authorize] check sees them: an owner has both</summary>
        public HashSet<string> Policies { get; set; } = [PolicyNames.BudgetRead, PolicyNames.BudgetWrite];

        /// <summary>The Markets pages' queries over the given fakes, and a made-up economy panel</summary>
        public static QuerySender ForMarkets(TestHost host, PlatformContext platform, FakeFinnhub finnhub, FakeMassive massive, IFilingData filings, TimeProvider clock,
            FakeEdgar? edgar = null, IFilingTextStore? filingText = null)
        {
            var sender = new QuerySender();
            var market = new MarketDataService(platform, finnhub, new MarketApiLimiter(platform, clock), clock, NullLogger<MarketDataService>.Instance);
            // A wait for Massive's next call moves the test's clock, as the wait would
            var pacing = new NoWaitPacing(clock is FakeClock fake ? wait => fake.Now += wait : null);
            var history = new MarketHistoryService(platform, massive, new MarketApiLimiter(platform, clock), pacing, clock, new MemoryMarketDayStore());
            edgar ??= new FakeEdgar();
            var secFilings = new EdgarFilingsService(platform, edgar, new MarketApiLimiter(platform, clock), pacing, clock);
            var figures = new CompanyFiguresService(platform, edgar, secFilings, new MarketApiLimiter(platform, clock), pacing, clock);
            sender.Handle(new GetCompanyFiguresQueryHandler(figures, market, clock));
            var text = new FilingTextService(platform, edgar, secFilings, new MarketApiLimiter(platform, clock), pacing, filingText ?? new MemoryFilingTextStore(), clock,
                NullLogger<FilingTextService>.Instance);
            sender.Handle(new SearchFilingsQueryHandler(text, clock));
            var who = host.ClaimsPrincipalAccessor;
            sender.Handle(new GetInvestmentsQueryHandler(host.Context, market, filings, who));
            sender.Handle(new GetInvestmentStockQueryHandler(host.Context, market, history, filings, who));
            sender.Handle(new GetPriceMovesQueryHandler(host.Context, market, history, who));
            sender.Handle(new GetSymbolProfilesQueryHandler(market));
            sender.Handle(new SearchInvestmentSymbolsQueryHandler(host.Context, market, who));
            sender.Handle(new GetInvestmentFilingsQueryHandler(host.Context, market, filings, who));
            sender.Handle(new GetInvestmentNewsQueryHandler(host.Context, market, who));
            sender.Handle(new GetInvestmentEarningsQueryHandler(host.Context, market, who));
            // The scanner pages' queries, for a site that scanners are on for
            var pages = new ScannerPages(host.Context, who, new MarketBarsReader(platform), Options.Create(new ScannersSettings { Tenants = ["test"] }), host.TenantAccessor);
            var facts = MarketTestKit.Facts(platform, clock);
            var backtests = new BacktestService(host.Context, new MarketBarsReader(platform), new ScanStocks(host.Context, market), new PastFactsReader(facts, figures), clock);
            sender.Handle(new FindSignalsQueryHandler(host.Context, pages));
            sender.Handle(new GetSignalQueryHandler(pages));
            sender.Handle(new GetScannerQueryHandler(pages, backtests));
            sender.Handle(new GetEarningsPreviewQueryHandler(market, facts, sender, pages, clock));
            sender.Answer<GetEconomyQuery, EconomyModel>(_ => new EconomyModel
            {
                FedRate = new FedRateModel(4.25m, 4.5m, new DateOnly(2026, 10, 28), null),
                Inflation = new InflationModel(2.7m, new DateOnly(2026, 11, 1), new DateOnly(2026, 12, 10), 2.9m),
                Coming = [new EconomyReportModel(EconomyReports.Cpi, "Inflation (CPI)", new DateOnly(2027, 1, 13))],
                SavedAt = AfterTheClose,
            });
            return sender;
        }

        public void Handle<TRequest, TResponse>(IRequestHandler<TRequest, TResponse> handler) where TRequest : IRequest<TResponse> =>
            handlers[typeof(TRequest)] = async (r, ct) => await handler.Handle((TRequest)r, ct);

        public void Answer<TRequest, TResponse>(Func<TRequest, TResponse> answer) where TRequest : IRequest<TResponse> =>
            handlers[typeof(TRequest)] = (r, _) => Task.FromResult<object?>(answer((TRequest)r));

        public async Task<TResponse> Send<TResponse>(IRequest<TResponse> request, CancellationToken cancellationToken = default)
        {
            var type = request.GetType();
            foreach (var policy in type.GetCustomAttributes(typeof(AuthorizeAttribute), true).Cast<AuthorizeAttribute>().Select(a => a.Policy))
            {
                if (policy != null && !Policies.Contains(policy)) throw new ForbiddenAccessException();
            }
            if (RequestModules.For(type) == ModuleNames.Investments && !InvestmentsOn) throw new ModuleNotEnabledException(ModuleNames.Investments);
            if (type.Assembly.GetType(type.FullName + "Validator") is { } validatorType && Activator.CreateInstance(validatorType) is IValidator validator)
            {
                var result = validator.Validate(new ValidationContext<object>(request));
                if (!result.IsValid) throw new CustomValidationException(result.Errors);
            }
            Sent.Add(type);
            return (TResponse)(await handlers[type](request, cancellationToken))!;
        }

        public Task Send<TRequest>(TRequest request, CancellationToken cancellationToken = default) where TRequest : IRequest => throw new NotSupportedException();
        public Task<object?> Send(object request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public IAsyncEnumerable<TResponse> CreateStream<TResponse>(IStreamRequest<TResponse> request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public IAsyncEnumerable<object?> CreateStream(object request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
}
