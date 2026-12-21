using System.Text.Json;
using System.Text.RegularExpressions;
using Elysian.Application.Exceptions;
using Elysian.Application.Features.Investments;
using Elysian.Application.Features.Scanners;
using Elysian.Application.Features.Scanners.Engine;
using Elysian.Domain.Data;
using Elysian.Infrastructure.Context;
using Elysian.Tests.Assistant;
using Microsoft.EntityFrameworkCore;

namespace Elysian.Tests.Scanners
{
    /// <summary>
    /// A person's own scanners (robsmitha.com docs/market-scanners-plan.md, "Custom scanners"): a rule saved as data,
    /// tried on the last 60 days without saving anything, changed by writing a new version, and archived without
    /// losing what it found. Stocks and bars are made up.
    /// </summary>
    public sealed class CustomScannerTests : ScanTestBase
    {
        /// <summary>The oversold rule under another name, as the form would send it: no names or explanations of its own</summary>
        private static string Rule(string name = "My dip rule", int rsiUnder = 10, string extra = "") => $$"""
            {
              "format": 1, "name": "{{name}}", "timeframe": "day", "direction": "up",
              "when": { "all": [
                { "left": { "ind": "close" }, "op": ">", "right": { "ind": "sma", "n": 200 } },
                { "left": { "ind": "rsi", "n": 2 }, "op": "<", "right": { "value": {{rsiUnder}} } }{{extra}}
              ] },
              "trigger": { "kind": "next_open" },
              "invalidation": { "kind": "atr_from_entry", "times": 2 },
              "target": { "kind": "atr_from_entry", "times": 1.5 },
              "horizon_bars": 5
            }
            """;

        private Task<ScannerPageModel> SaveAsync(string? key, string rule)
        {
            var sender = new QuerySender();
            sender.Handle(new GetScannerQueryHandler(Pages(), Backtests()));
            return new SaveScannerCommandHandler(host.Context, Pages(), sender, clock).Handle(new SaveScannerCommand(key, rule), default);
        }

        private Task<TryScannerModel> TryAsync(string rule) => new TryScannerQueryHandler(Pages(), Backtests()).Handle(new TryScannerQuery(rule), default);

        private Task<ScannerListModel> ArchiveAsync(string key) =>
            new ArchiveScannerCommandHandler(host.Context, Pages(), clock).Handle(new ArchiveScannerCommand(key), default);

        // ---- The form

        [Fact]
        public void The_form_offers_only_what_the_rule_reader_takes()
        {
            var form = ScannerForm.Model();

            Assert.Equal(ScanRuleFormat.IndicatorList.Keys.Order(), form.Indicators.Select(i => i.Key).Order());
            Assert.Equal(ScanRuleFormat.Operators.Order(), form.Operators.Select(o => o.Key).Order());
            Assert.Equal(ScanRuleFormat.MaxConditions, form.MaxConditions);
            Assert.All(form.Indicators, i => Assert.False(string.IsNullOrWhiteSpace(i.Label)));
            var sma = form.Indicators.Single(i => i.Key == "sma");
            Assert.Equal((true, null, 2, ScanRuleFormat.MaxLookBack), (sma.TakesN, sma.NDefault, sma.NMin, sma.NMax));
            Assert.Equal((true, 14), (form.Indicators.Single(i => i.Key == "atr").TakesN, form.Indicators.Single(i => i.Key == "atr").NDefault));
            Assert.False(form.Indicators.Single(i => i.Key == "close").TakesN);
            // Every limit it gives is one the reader holds to: a rule at each end is read, one past it is refused
            foreach (var indicator in form.Indicators.Where(i => i.TakesN))
            {
                string With(int n) => Rule().Replace("""{ "ind": "sma", "n": 200 }""",
                    indicator.Key == "return_vs" ? $$"""{ "ind": "return_vs", "n": {{n}}, "versus": "spy" }""" : $$"""{ "ind": "{{indicator.Key}}", "n": {{n}} }""");
                Assert.NotNull(ScanRuleFormat.Parse(With(indicator.NMin), out _));
                Assert.NotNull(ScanRuleFormat.Parse(With(indicator.NMax), out _));
                Assert.Null(ScanRuleFormat.Parse(With(indicator.NMax + 1), out _));
                Assert.Null(ScanRuleFormat.Parse(With(indicator.NMin - 1), out _));
            }
        }

        // ---- Trying one

        [Fact]
        public async Task Trying_a_rule_says_what_it_means_and_what_it_matched_and_saves_nothing()
        {
            TheWeekGoesOn();
            clock.Now = Evening(Wednesday);

            var tried = await TryAsync(Rule());

            Assert.Empty(tried.Errors);
            Assert.Equal(2, tried.Rules.Count);
            Assert.All(tried.Rules, sentence => Assert.False(string.IsNullOrWhiteSpace(sentence)));
            Assert.NotNull(tried.Trigger);
            Assert.Equal(5, tried.HorizonBars);
            Assert.Null(tried.CantTry);
            Assert.Equal((2, Wednesday), (tried.Stocks, tried.ThroughDay));
            // 60 market days for each of two stocks
            Assert.Equal(120, tried.StockDays);
            Assert.Equal(60, MarketCalendar.MarketDaysBetween(tried.FromDay!.Value, Wednesday) + 1);
            var match = Assert.Single(tried.Matches);
            Assert.Equal(("ACME", Monday, true, OutcomeStates.Closed, Outcomes.HitTarget, 0), (match.Symbol, match.FiredOn, match.Backtest, match.State, match.Outcome, match.SignalId));
            Assert.Equal((1, 1, 1), (tried.Record!.Signals, tried.Record.Closed, tried.Record.Hits));
            Assert.Equal(CustomWords.Tried, tried.Says);
            Assert.Equal(ScannerWords.Notice, tried.Notice);

            Assert.Empty(host.Context.Scanners);
            Assert.Empty(host.Context.Signals);
            Assert.Empty(host.Context.SignalOutcomes);
            Assert.Empty(host.Context.BacktestRuns);
        }

        [Fact]
        public async Task Trying_a_rule_that_can_t_be_read_says_what_to_change()
        {
            var unknown = await TryAsync(Rule().Replace("\"rsi\"", "\"magic\""));
            Assert.NotEmpty(unknown.Errors);
            Assert.Contains(unknown.Errors, e => e.Contains("magic"));
            Assert.Empty(unknown.Rules);
            Assert.Empty(unknown.Matches);

            Assert.NotEmpty((await TryAsync("not json")).Errors);
            Assert.NotEmpty((await TryAsync("""{ "format": 1, "name": "x", "run": "DROP TABLE Signal" }""")).Errors);
        }

        [Fact]
        public async Task A_rule_that_asks_about_filings_can_be_read_but_not_tried()
        {
            var tried = await TryAsync(Rule(extra: """, { "fact": "no_earnings_within", "bars": 5 }"""));

            Assert.Empty(tried.Errors);
            Assert.Equal(3, tried.Rules.Count);
            Assert.Equal(BacktestWords.UsesFacts, tried.CantTry);
            Assert.Empty(tried.Matches);
            Assert.Null(tried.Record);
        }

        // ---- Saving, changing, archiving

        [Fact]
        public async Task A_saved_rule_is_a_scanner_of_the_person_s_own_off_until_they_turn_it_on()
        {
            var page = await SaveAsync(null, Rule());

            var scanner = Assert.Single(host.Context.Scanners.AsNoTracking());
            Assert.Equal((Me, null, "My dip rule", false), (scanner.UserId, scanner.Key, scanner.Name, scanner.IsOn));
            var version = Assert.Single(host.Context.ScannerVersions.AsNoTracking());
            Assert.Equal((1, ScanRuleFormat.Hash(version.RuleJson), "up"), (version.Version, version.RuleHash, version.Direction));
            Assert.Equal(ScanRuleFormat.Canonical(Rule()), version.RuleJson);

            var key = ScannerKeys.Own + scanner.ScannerId;
            Assert.Equal((key, true, false, false, 1, "My dip rule", CustomWords.Why), (page.Scanner.Key, page.Scanner.Custom, page.Scanner.On, page.Scanner.Archived,
                page.Scanner.Version, page.Scanner.Name, page.Scanner.Why));
            Assert.Equal(version.RuleJson, page.Scanner.RuleJson);
            Assert.Equal(2, page.Scanner.Rules.Count);
            // Listed after the ready-made ones, which carry no rule to edit
            var list = await Pages().ScannersAsync(default);
            Assert.Equal(key, list[^1].Key);
            Assert.All(list.Where(s => !s.Custom), s => Assert.Null(s.RuleJson));

            // Off: the night's scan leaves it alone
            Assert.Equal(0, (await Scans().ScanAsync(Me, default)).NewSignals);
        }

        [Fact]
        public async Task Turned_on_it_is_scanned_backtested_and_shown_like_any_other()
        {
            var key = (await SaveAsync(null, Rule())).Scanner.Key;
            var list = await TurnAsync(key);
            Assert.True(list.Scanners.Single(s => s.Key == key).On);

            var counts = await Scans().ScanAsync(Me, default);

            Assert.Equal(1, counts.NewSignals);
            var signal = Assert.Single(Live()).Signal;
            Assert.Equal("ACME", signal.Symbol);
            var page = await PageAsync(key);
            Assert.Equal(1, page.Scanner.Record.Signals);
            Assert.Contains("My dip rule", Assert.Single(page.Signals).Line);
            // Its signal's page links back to it
            Assert.Equal(key, (await Pages().SignalAsync(signal.SignalId, default)).ScannerKey);

            var run = await RunAsync(key);
            Assert.Equal((BacktestRun.Done, 1), (run.State, run.Signals));
            Assert.Equal(1, (await PageAsync(key)).Backtest.Record.Signals);

            Assert.False((await TurnAsync(key, on: false)).Scanners.Single(s => s.Key == key).On);
        }

        [Fact]
        public async Task A_changed_rule_is_a_new_version_and_what_the_old_one_found_stays()
        {
            var key = (await SaveAsync(null, Rule())).Scanner.Key;
            await TurnAsync(key);
            await Scans().ScanAsync(Me, default);
            var before = JsonSerializer.Serialize(Live()[0].Signal);

            // The same rule again changes nothing
            Assert.Equal(1, (await SaveAsync(key, Rule())).Scanner.Version);
            Assert.Single(host.Context.ScannerVersions);

            clock.Now += TimeSpan.FromMinutes(10);
            var page = await SaveAsync(key, Rule(name: "My dip rule, stricter", rsiUnder: 5));

            Assert.Equal((2, "My dip rule, stricter", true), (page.Scanner.Version, page.Scanner.Name, page.Scanner.On));
            var versions = host.Context.ScannerVersions.AsNoTracking().OrderBy(v => v.Version).ToList();
            Assert.Equal([1, 2], versions.Select(v => v.Version));
            Assert.Equal(ScanRuleFormat.Canonical(Rule()), versions[0].RuleJson);
            Assert.NotEqual(versions[0].RuleHash, versions[1].RuleHash);
            // The signal is as it was written, under the version that found it, and is still on the scanner's page
            var signal = Assert.Single(Live()).Signal;
            Assert.Equal(before, JsonSerializer.Serialize(signal));
            Assert.Equal(versions[0].ScannerVersionId, signal.ScannerVersionId);
            Assert.Single(page.Signals);
            Assert.Equal(1, (await Pages().SignalAsync(signal.SignalId, default)).Version);
        }

        [Fact]
        public async Task A_rule_that_can_t_be_read_is_refused_with_what_to_change_and_nothing_is_kept()
        {
            var refused = await Assert.ThrowsAsync<CustomValidationException>(() => SaveAsync(null, Rule().Replace("\"horizon_bars\": 5", "\"horizon_bars\": 5000")));
            Assert.Contains(refused.Errors["Rule"], e => e.Contains("horizon_bars"));
            await Assert.ThrowsAsync<CustomValidationException>(() => SaveAsync(null, "{}"));
            Assert.Empty(host.Context.Scanners);

            // A ready-made scanner's rule isn't the person's to change, and a key that isn't theirs is nobody's
            var key = (await SaveAsync(null, Rule())).Scanner.Key;
            Assert.Equal(CustomWords.ReadyMade, (await Assert.ThrowsAsync<ConflictException>(() => SaveAsync(ScanKit.Oversold, Rule()))).Message);
            await Assert.ThrowsAsync<NotFoundException>(() => SaveAsync("mine-99999", Rule()));
            await Assert.ThrowsAsync<NotFoundException>(() => SaveAsync("mine-x", Rule()));
            await Assert.ThrowsAsync<CustomValidationException>(() => SaveAsync(key, "{}"));
            Assert.Single(host.Context.ScannerVersions);
        }

        [Fact]
        public async Task There_is_a_most_a_person_can_have()
        {
            for (var i = 0; i < Scanner.MaxPerPerson; i++)
            {
                host.Context.Scanners.Add(new Scanner { UserId = Me, Name = $"Made-up {i}", Lists = Scanner.AllLists, CreatedAt = clock.Now, UpdatedAt = clock.Now });
            }
            host.Context.SaveChanges();

            Assert.Equal(CustomWords.TooMany, (await Assert.ThrowsAsync<ConflictException>(() => SaveAsync(null, Rule()))).Message);

            // Archiving one makes room
            var one = host.Context.Scanners.First();
            one.ArchivedAt = clock.Now;
            host.Context.SaveChanges();
            Assert.True((await SaveAsync(null, Rule())).Scanner.Custom);
        }

        [Fact]
        public async Task Archiving_turns_it_off_and_takes_it_off_the_list_but_keeps_its_page_and_signals()
        {
            TheWeekGoesOn();
            clock.Now = Evening(Monday);
            var key = (await SaveAsync(null, Rule())).Scanner.Key;
            await TurnAsync(key);
            // Scanned on Monday's close only: Tuesday and Wednesday are still to come for it
            platform.MarketHistoryDays.RemoveRange(platform.MarketHistoryDays.Where(d => d.TradingDate > Monday));
            platform.SaveChanges();
            await Scans().ScanAsync(Me, default);
            Assert.Single(Live());

            var list = await ArchiveAsync(key);

            Assert.DoesNotContain(list.Scanners, s => s.Key == key);
            var scanner = host.Context.Scanners.AsNoTracking().Single();
            Assert.Equal((false, clock.Now), (scanner.IsOn, scanner.ArchivedAt));
            var page = await PageAsync(key);
            Assert.Equal((true, false), (page.Scanner.Archived, page.Scanner.On));
            Assert.Single(page.Signals);
            // It can't be turned back on or changed, and archiving again is no error
            await Assert.ThrowsAsync<NotFoundException>(() => TurnAsync(key));
            await Assert.ThrowsAsync<NotFoundException>(() => SaveAsync(key, Rule(rsiUnder: 5)));
            await ArchiveAsync(key);
            Assert.Equal(CustomWords.ReadyMade, (await Assert.ThrowsAsync<ConflictException>(() => ArchiveAsync(ScanKit.Oversold))).Message);

            // Its open signal is still followed to its outcome
            Saved(Tuesday);
            Saved(Wednesday);
            clock.Now = Evening(Wednesday);
            await Scans().ScanAsync(Me, default);
            Assert.Equal(Outcomes.HitTarget, Assert.Single(Live()).Outcome);
            Assert.Single(Live());
        }

        [Fact]
        public async Task A_person_s_own_scanners_are_theirs_alone()
        {
            var key = (await SaveAsync(null, Rule())).Scanner.Key;

            host.ClaimsPrincipalAccessor.Principal = TestHost.Principal(Them, "them@example.com");
            await Assert.ThrowsAsync<NotFoundException>(() => PageAsync(key));
            await Assert.ThrowsAsync<NotFoundException>(() => SaveAsync(key, Rule(rsiUnder: 5)));
            await Assert.ThrowsAsync<NotFoundException>(() => TurnAsync(key));
            await Assert.ThrowsAsync<NotFoundException>(() => ArchiveAsync(key));
            await Assert.ThrowsAsync<NotFoundException>(() => QueueAsync(key));
            Assert.DoesNotContain(await Pages().ScannersAsync(default), s => s.Custom);

            var (other, _) = host.AsTenant(new ElysianTenantInfo { Id = "tenant-2", Identifier = "other", Name = "Other" });
            Assert.Empty(other.Scanners);
            Assert.Single(host.Context.ScannerVersions);
        }

        // ---- Words

        [Fact]
        public void What_these_pages_say_promises_nothing()
        {
            var promises = new Regex(@"\b(will|won't|guarantee\w*|buy|buys|buying|sell|sells|selling|should|must|recommend\w*|profit\w*)\b", RegexOptions.IgnoreCase);
            var form = ScannerForm.Model();
            var words = form.Indicators.Select(i => i.Label).Concat(form.Operators.Select(o => o.Label))
                .Concat([CustomWords.Why, CustomWords.TooMany, CustomWords.ReadyMade, CustomWords.Tried, CustomWords.NothingToTryOn]).ToList();

            Assert.All(words, text => Assert.False(promises.IsMatch(text), text));
            Assert.Contains("Nothing was saved", CustomWords.Tried);
        }
    }
}
