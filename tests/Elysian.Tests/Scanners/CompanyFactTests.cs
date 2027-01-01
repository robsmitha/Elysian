using System.Text.RegularExpressions;
using Elysian.Application.Features.Investments;
using Elysian.Application.Features.Scanners;
using Elysian.Application.Features.Scanners.Engine;
using Elysian.Application.Interfaces;
using Elysian.Domain.Data;
using Microsoft.EntityFrameworkCore;

namespace Elysian.Tests.Scanners
{
    /// <summary>Short interest, results dates and SEC figures about made-up companies: nothing is asked of a provider</summary>
    internal sealed class MadeUpCompany : IMarketFacts, ICompanyFigures
    {
        public List<MarketShortInterest> Shorts { get; } = [];
        public List<MarketEarningsResult> Results { get; } = [];
        public List<MarketEarningsEstimate> Estimates { get; } = [];
        public Dictionary<string, Dictionary<string, IReadOnlyList<ConceptFact>>> Reports { get; } = new(StringComparer.Ordinal);
        public HashSet<string> Waiting { get; } = [];
        public List<(string Symbol, MarketCaller Caller)> Asked { get; } = [];

        public Task<CompanyConcepts> GetAsync(string symbol, IReadOnlyCollection<string> concepts, CancellationToken cancellationToken, MarketCaller caller = MarketCaller.Page)
        {
            Asked.Add((symbol, caller));
            var facts = Reports.GetValueOrDefault(symbol) ?? [];
            return Task.FromResult(new CompanyConcepts(true, 1, symbol, facts, Waiting.Contains(symbol) ? concepts.Take(1).ToHashSet() : [], null, false));
        }

        public Task<IReadOnlyDictionary<string, IReadOnlyList<MarketEarningsResult>>> GetResultsAsync(IReadOnlyCollection<string> symbols, DateOnly since, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyDictionary<string, IReadOnlyList<MarketEarningsResult>>>(Results.Where(r => symbols.Contains(r.Symbol) && r.ReportedOn >= since)
                .GroupBy(r => r.Symbol).ToDictionary(g => g.Key, g => (IReadOnlyList<MarketEarningsResult>)[.. g.OrderBy(r => r.ReportedOn)]));

        public Task<IReadOnlyList<MarketEarningsEstimate>> GetEstimatesAsync(string symbol, DateOnly since, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<MarketEarningsEstimate>>([.. Estimates.Where(e => e.Symbol == symbol && e.ReportDate >= since)]);

        public Task<IReadOnlyDictionary<string, IReadOnlyList<MarketShortInterest>>> GetShortInterestAsync(IReadOnlyCollection<string> symbols, DateOnly since, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyDictionary<string, IReadOnlyList<MarketShortInterest>>>(Shorts.Where(r => symbols.Contains(r.Symbol) && r.SettlementDate >= since)
                .GroupBy(r => r.Symbol).ToDictionary(g => g.Key, g => (IReadOnlyList<MarketShortInterest>)[.. g.OrderBy(r => r.SettlementDate)]));

        public Task<int> SaveCalendarsAsync(IReadOnlyDictionary<string, IReadOnlyList<EarningsDate>> calendars, DateOnly today, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<int> SaveFilingsAsync(IReadOnlyDictionary<string, IReadOnlyList<CompanyFiling>> filings, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<ResultsBackfill> BackfillResultsAsync(IReadOnlyCollection<string> stocks, CancellationToken cancellationToken) => throw new NotSupportedException();

        public static MarketShortInterest Short(string symbol, DateOnly settled, decimal? cover, DateOnly? seen = null) =>
            new() { Symbol = symbol, SettlementDate = settled, SharesShort = 1_000_000, DaysToCover = cover, FirstSeenOn = seen ?? settled.AddDays(10) };

        /// <summary>
        /// Nine quarters to Sep 30, 2026 the way a company files them: cash flows year to date, the last quarter of a year only
        /// inside its 10-K, each filed 35 days after its end
        /// </summary>
        /// <param name="last4">What the newest four quarters are multiplied by</param>
        public static Dictionary<string, IReadOnlyList<ConceptFact>> Company(decimal revenue = 100, decimal gross = 40, decimal income = 10, decimal cash = 12, decimal shares = 1000,
            decimal last4Revenue = 1.1m, decimal last4Gross = 1.1m, decimal last4Income = 1, decimal last4Cash = 1, decimal lastShares = 1)
        {
            var facts = CompanyFactRules.Concepts.ToDictionary(c => c, _ => (IReadOnlyList<ConceptFact>)[]);
            var by = new Dictionary<string, List<ConceptFact>>();
            void Add(string tag, DateOnly? start, DateOnly end, decimal value, string unit = "USD") =>
                (by.TryGetValue(tag, out var list) ? list : by[tag] = []).Add(new ConceptFact(unit, start, end, value, $"0000000001-{end:yy}-{end.DayNumber:000000}", end.Month == 12 ? "10-K" : "10-Q", end.AddDays(35)));
            var ends = Enumerable.Range(0, 9).Select(i => new DateOnly(2024, 10, 1).AddMonths(3 * i).AddDays(-1)).ToList();
            var totals = new Dictionary<string, decimal>();
            for (var i = 0; i < ends.Count; i++)
            {
                var (end, newest) = (ends[i], i >= 5);
                var (quarter, year) = (end.AddDays(1).AddMonths(-3), new DateOnly(end.Year, 1, 1));
                foreach (var (tag, value) in new[]
                {
                    ("us-gaap:Revenues", revenue * (newest ? last4Revenue : 1)), ("us-gaap:GrossProfit", gross * (newest ? last4Gross : 1)),
                    ("us-gaap:NetIncomeLoss", income * (newest ? last4Income : 1)), ("us-gaap:NetCashProvidedByUsedInOperatingActivities", cash * (newest ? last4Cash : 1)),
                })
                {
                    // 2024 starts with its third quarter here: its first half is put in as two quarters' worth
                    var before = end.Month == 3 ? 0 : totals.GetValueOrDefault(tag, end.Year == 2024 ? value * 2 : 0);
                    totals[tag] = before + value;
                    if (end.Month != 12 && !tag.Contains("Cash")) Add(tag, quarter, end, value);
                    if (end.Month != 3 || tag.Contains("Cash")) Add(tag, year, end, totals[tag]);
                }
                Add("dei:EntityCommonStockSharesOutstanding", null, end.AddDays(25), shares * (newest ? lastShares : 1), "shares");
            }
            foreach (var (tag, list) in by) facts[tag] = list;
            return facts;
        }
    }

    /// <summary>The rules (docs/market-daily-plan.md, Release 4)</summary>
    public class CompanyFactRuleTests
    {
        private static readonly DateOnly Monday = ScanKit.Monday;

        private static string Stance(bool up, params MarketShortInterest[] reports) => CompanyFactRules.ShortInterest(up, Monday, reports)?.Stance ?? "none";
        private static MarketShortInterest Short(int day, decimal? cover, int month = 11, DateOnly? seen = null) => MadeUpCompany.Short("ACME", new DateOnly(2026, month, day), cover, seen);

        // Fired Monday Dec 14, 2026: a report settled Nov 30 and seen Dec 10 is known; it was 14 days old

        [Fact]
        public void Many_days_to_cover_and_rising_points_against_up_and_never_for_anything()
        {
            Assert.Equal(Stances.Contradicts, Stance(true, Short(13, 4.9m), Short(30, 5m)));
            Assert.Equal(Stances.Neutral, Stance(true, Short(13, 5m), Short(30, 5m)));
            Assert.Equal(Stances.Neutral, Stance(true, Short(13, 3m), Short(30, 4.9m)));
            Assert.Equal(Stances.Neutral, Stance(true, Short(30, 9m)));
            Assert.Equal(Stances.Neutral, Stance(false, Short(13, 4m), Short(30, 9m)));
            Assert.Equal("Shares sold short came to 5.0 days of its usual volume as of Nov 30, up from 4.9 days in the report before.",
                CompanyFactRules.ShortInterest(true, Monday, [Short(13, 4.9m), Short(30, 5m)])!.Line);
        }

        [Fact]
        public void A_report_settled_over_thirty_days_ago_or_with_no_figure_says_nothing()
        {
            Assert.Equal("none", Stance(true, Short(13, 9m)));
            Assert.Equal("none", Stance(true, Short(13, 4m), Short(30, null)));
            Assert.Equal("none", Stance(true));
        }

        private static (string Stance, string Line)? Row(Dictionary<string, IReadOnlyList<ConceptFact>> company, bool up = true, DateOnly? day = null, params SplitFound[] splits) =>
            CompanyFactRules.QualityRow(up, day ?? Monday, company, splits) is { } row ? (row.Stance, row.Line) : null;

        [Fact]
        public void No_marks_supports_up_three_point_against_it_and_down_is_always_neutral()
        {
            Assert.Equal((Stances.Supports, "None of the 5 company checks that could be read counted against it."), Row(MadeUpCompany.Company()));

            var poor = MadeUpCompany.Company(last4Revenue: 0.9m, last4Gross: 0.8m, last4Cash: -1);
            var (stance, line) = Row(poor)!.Value;
            Assert.Equal(Stances.Contradicts, stance);
            Assert.Equal("4 of the 5 company checks that could be read counted against it: sales were lower than a year earlier; gross margin fell a point or more in a year; "
                + "operations used more cash than they brought in over four quarters; reported earnings weren't matched by cash over four quarters.", line);
            Assert.Equal(Stances.Neutral, Row(poor, up: false)!.Value.Stance);
            Assert.Equal(Stances.Neutral, Row(MadeUpCompany.Company(last4Revenue: 0.9m, last4Gross: 0.8m))!.Value.Stance);
        }

        [Fact]
        public void A_splits_new_shares_aren_t_dilution_and_an_unexplained_jump_isn_t_read()
        {
            bool? Diluted(decimal shares, params SplitFound[] splits) => CompanyFactRules.Quality(Monday, MadeUpCompany.Company(lastShares: shares), splits).Checks[^1].Mark;

            Assert.True(Diluted(1.03m));
            Assert.False(Diluted(1.02m));
            Assert.False(Diluted(4.04m, new SplitFound(new DateOnly(2025, 12, 1), 4)));
            Assert.Null(Diluted(4m));
        }

        [Fact]
        public void Under_three_readable_checks_say_so_and_nothing_filed_says_nothing()
        {
            var bank = MadeUpCompany.Company();
            foreach (var tag in new[] { "us-gaap:GrossProfit", "us-gaap:NetCashProvidedByUsedInOperatingActivities" }) bank[tag] = [];
            Assert.Equal((Stances.Neutral, "Only 2 of 5 company checks could be read from its reports, too few to say anything. That is common for banks and insurers."), Row(bank));
            Assert.Null(Row(CompanyFactRules.Concepts.ToDictionary(c => c, _ => (IReadOnlyList<ConceptFact>)[])));
            // Reports that stopped long ago aren't the company now
            Assert.Null(Row(MadeUpCompany.Company(), day: new DateOnly(2027, 9, 1)));
        }

        [Fact]
        public void Nothing_made_public_on_or_after_the_firing_day_changes_what_is_said_of_it()
        {
            var company = MadeUpCompany.Company(last4Gross: 1);
            var expected = Row(company);
            var shorts = new[] { Short(13, 4m), Short(30, 6m) };
            var expectedShort = CompanyFactRules.ShortInterest(true, Monday, shorts);

            // A worse quarter filed that very day, the next day and a month on, and every old figure corrected on each
            foreach (var filed in new[] { Monday, Monday.AddDays(1), Monday.AddDays(30) })
            {
                var later = company.ToDictionary(c => c.Key, c => (IReadOnlyList<ConceptFact>)[.. c.Value,
                    .. c.Value.Select(f => f with { Value = -f.Value * 7, Filed = filed, Accession = "9999999999-99-999999" }),
                    .. c.Value.TakeLast(1).Select(f => f with { Start = f.Start?.AddMonths(3), End = f.End.AddMonths(2), Value = -1, Filed = filed })]);
                Assert.Equal(expected, Row(later));

                var seen = filed;
                Assert.Equal(expectedShort, CompanyFactRules.ShortInterest(true, Monday, [.. shorts, Short(10, 99m, 12, seen)]));
            }
            // The day before, each does count
            Assert.NotEqual(expected, Row(company.ToDictionary(c => c.Key, c => (IReadOnlyList<ConceptFact>)[.. c.Value.Select(f => f with { Filed = Monday.AddDays(-1), Value = -f.Value })])));
            Assert.NotEqual(expectedShort, CompanyFactRules.ShortInterest(true, Monday, [.. shorts, Short(1, 99m, 12, Monday.AddDays(-1))]));
        }

        [Fact]
        public void The_words_promise_nothing_and_fit_where_they_are_saved()
        {
            var promises = new Regex(@"\b(will|won't|guarantee\w*|buy|buys|buying|sell|sells|selling|should|must|recommend\w*|profit\w*)\b", RegexOptions.IgnoreCase);
            var row = CompanyFactRules.QualityRow(true, Monday, MadeUpCompany.Company(last4Revenue: 0.5m, last4Gross: 0.1m, last4Cash: -3, lastShares: 1.2m), [])!;
            Assert.StartsWith("5 of the 5", row.Line);
            Assert.All(new[] { row.Line, FactSplitWords.Explain, BacktestWords.ByFact, BacktestWords.ResultsAsReported, CompanyFactRules.QualitySource, CompanyFactRules.ShortSource },
                text => Assert.False(promises.IsMatch(text), text));
            Assert.True(row.Line.Length <= 600 && CompanyFactRules.QualitySource.Length <= 60 && CompanyFactRules.ShortSource.Length <= 60);
        }

        // ---- When it may become a filter

        private static ScanRecordModel Closed(int closed, int hits) => ScannerPages.Record(Enumerable.Range(0, closed)
            .Select(i => (false, OutcomeStates.Closed, (string?)(i < hits ? Outcomes.HitTarget : Outcomes.Invalidated), (decimal?)0m)));

        [Fact]
        public void A_fact_needs_fifty_closed_on_each_side_and_ranges_apart()
        {
            Assert.StartsWith("Too early to say: 49 and 200 closed", FactSplitWords.Verdict(Closed(49, 5), Closed(200, 120)));
            Assert.Contains("overlap: no difference", FactSplitWords.Verdict(Closed(50, 20), Closed(50, 25)));
            Assert.Contains("don't overlap", FactSplitWords.Verdict(Closed(100, 20), Closed(100, 60)));
        }

        // ---- Results dates on past days

        private static MarketEarningsResult Result(DateOnly day, string? when) => new() { Symbol = "ACME", ReportedOn = day, When = when, EpsActual = 1 };

        [Fact]
        public void Results_dates_are_known_only_where_the_saved_ones_reach()
        {
            var (feb, may, nov) = (new DateOnly(2026, 2, 3), new DateOnly(2026, 5, 5), new DateOnly(2026, 11, 3));
            var past = new PastResults([Result(feb, "after-close"), Result(may, null), Result(nov, "during")], null);

            Assert.Null(past.At(feb.AddDays(-1)).EarningsDates);
            Assert.Equal([feb, may], past.At(feb.AddDays(60)).EarningsDates);
            Assert.Equal([feb.AddDays(1), may, may.AddDays(1)], past.At(feb).ResultsFirstDays);
            // August's report is missing, so most of the time between May and November can't be judged
            Assert.NotNull(past.At(may.AddDays(45)).EarningsDates);
            Assert.Null(past.At(may.AddDays(46)).EarningsDates);
            Assert.Null(past.At(nov.AddDays(46)).EarningsDates);

            var next = new PastResults([Result(nov, "during")], new MarketEarningsEstimate { Symbol = "ACME", ReportDate = nov.AddDays(91) });
            Assert.Equal([nov, nov.AddDays(91)], next.At(nov.AddDays(60)).EarningsDates);
        }
    }

    /// <summary>The split a backtest keeps, and the live one beside it</summary>
    public sealed class CompanyFactBacktestTests : ScanTestBase
    {
        private const string FirstDay = "earnings-gap-up";

        private async Task<Scanner> TurnAsync(string key)
        {
            await new SetScannerStateCommandHandler(host.Context, Pages(), clock).Handle(new SetScannerStateCommand(key, true), default);
            return await host.Context.Scanners.SingleAsync(s => s.UserId == Me && s.Key == key);
        }

        private async Task<BacktestRun> RunAsync(Scanner scanner)
        {
            var version = await host.Context.ScannerVersions.SingleAsync(v => v.ScannerId == scanner.ScannerId);
            host.Context.BacktestRuns.Add(new BacktestRun { UserId = Me, ScannerId = scanner.ScannerId, ScannerVersionId = version.ScannerVersionId, QueuedAt = clock.Now });
            await host.Context.SaveChangesAsync();
            await Backtests().RunQueuedAsync(Me, default);
            return await host.Context.BacktestRuns.AsNoTracking().OrderByDescending(r => r.BacktestRunId).FirstAsync();
        }

        private async Task<IReadOnlyList<BacktestFactSplit>> SplitAsync(Scanner scanner, string key) =>
            (await Backtests().ModelAsync(Me, scanner.ScannerId, ReadyMadeScanners.Find(key)!.RuleJson, default)).ByFact!;

        [Fact]
        public async Task Matches_are_split_by_what_was_public_that_day_and_no_signal_changes()
        {
            var scanner = await TurnAsync(ScanKit.Oversold);
            company.Shorts.AddRange([MadeUpCompany.Short("ACME", new DateOnly(2026, 11, 13), 4), MadeUpCompany.Short("ACME", new DateOnly(2026, 11, 30), 8)]);
            company.Reports["ACME"] = MadeUpCompany.Company();

            Assert.Equal(BacktestRun.Done, (await RunAsync(scanner)).State);
            var signals = await host.Context.Signals.AsNoTracking().OrderBy(s => s.SignalId).Select(s => s.RecordHash).ToListAsync();
            var split = await SplitAsync(scanner, ScanKit.Oversold);

            var match = Assert.Single(signals);
            Assert.Equal([(ContextKinds.ShortInterest, 1, 0, 0), (ContextKinds.Quality, 0, 1, 0)], split.Select(s => (s.Kind, s.Against.Signals, s.Without.Signals, s.NotRead)));
            Assert.All(company.Asked, a => Assert.Equal(MarketCaller.Job, a.Caller));
            Assert.Empty(host.Context.SignalContexts);

            // Run again: the same match, found before, is counted again and not changed
            await RunAsync(scanner);
            Assert.Equal(1, (await SplitAsync(scanner, ScanKit.Oversold))[0].Against.Signals);
            Assert.Equal([match], await host.Context.Signals.AsNoTracking().Select(s => s.RecordHash).ToListAsync());
        }

        [Fact]
        public async Task A_later_fact_changes_no_split_and_an_unread_one_is_counted_apart()
        {
            var scanner = await TurnAsync(ScanKit.Oversold);
            company.Shorts.Add(MadeUpCompany.Short("ACME", new DateOnly(2026, 11, 30), 8, seen: Monday));
            company.Reports["ACME"] = MadeUpCompany.Company();
            company.Waiting.Add("ACME");

            await RunAsync(scanner);

            Assert.All(await SplitAsync(scanner, ScanKit.Oversold), s => Assert.Equal((0, 0, 1), (s.Against.Signals, s.Without.Signals, s.NotRead)));
        }

        private const string AwayFromResults = """
            {
              "format": 1, "name": "Away from results", "timeframe": "day", "direction": "up",
              "when": { "all": [
                { "left": { "ind": "close" }, "op": ">", "right": { "ind": "sma", "n": 200 } },
                { "left": { "ind": "rsi", "n": 2 }, "op": "<", "right": { "value": 10 } },
                { "fact": "no_earnings_within", "bars": 5 }
              ] },
              "trigger": { "kind": "next_open" },
              "invalidation": { "kind": "atr_from_entry", "times": 2 },
              "target": { "kind": "atr_from_entry", "times": 1.5 },
              "horizon_bars": 5
            }
            """;

        [Fact]
        public async Task A_rule_about_results_dates_is_replayed_where_the_dates_reach_and_skipped_elsewhere()
        {
            Task<TryScannerModel> TryAsync() => new TryScannerQueryHandler(Pages(), Backtests()).Handle(new TryScannerQuery(AwayFromResults), default);

            // Nothing saved: the one matching day can't be judged, and says so
            var unread = await TryAsync();
            Assert.Null(unread.CantTry);
            Assert.Empty(unread.Matches);
            Assert.Contains(ScanEvaluator.ResultsUnread, unread.SkippedWhy.Keys);

            company.Results.Add(new MarketEarningsResult { Symbol = "ACME", ReportedOn = Monday.AddDays(-30), When = "before-open", EpsActual = 1 });
            Assert.Equal((Monday, "ACME"), Assert.Single((await TryAsync()).Matches.Select(m => (m.FiredOn, m.Symbol))));

            company.Results.Add(new MarketEarningsResult { Symbol = "ACME", ReportedOn = Monday.AddDays(-3), When = "after-close", EpsActual = 1 });
            company.Results.RemoveAt(0);
            var close = await TryAsync();
            Assert.Empty(close.Matches);
            Assert.DoesNotContain(ScanEvaluator.ResultsUnread, close.SkippedWhy.Keys);
        }

        [Fact]
        public async Task The_results_scanner_has_a_backtest_that_says_which_results_it_used()
        {
            Assert.False(ScanRuleFormat.CantReplay(ScanKit.Rule(FirstDay)));
            var scanner = await TurnAsync(FirstDay);

            Assert.Equal(BacktestRun.Done, (await RunAsync(scanner)).State);
            var model = await Backtests().ModelAsync(Me, scanner.ScannerId, ReadyMadeScanners.Find(FirstDay)!.RuleJson, default);
            Assert.Null(model.CantRun);
            Assert.Contains(BacktestWords.ResultsAsReported, model.Biases);
        }

        [Fact]
        public async Task Live_signals_are_split_the_same_way_where_the_fact_was_read()
        {
            var scanner = await TurnAsync(ScanKit.Oversold);
            Assert.Null(await Pages().ByFactAsync(scanner.ScannerId, default));
            onRecord.OnRecord["ACME"] = new ContextFacts(ShortInterest: [MadeUpCompany.Short("ACME", new DateOnly(2026, 11, 13), 4), MadeUpCompany.Short("ACME", new DateOnly(2026, 11, 30), 8)]);

            await Scans().ScanAsync(Me, default);

            var split = (await Pages().ByFactAsync(scanner.ScannerId, default))!;
            Assert.Equal([(ContextKinds.ShortInterest, 1, 0), (ContextKinds.Quality, 0, 0)], split.Select(s => (s.Kind, s.Against.Signals, s.Without.Signals)));
            Assert.StartsWith("Too early to say", split[0].Verdict);
        }
    }
}
