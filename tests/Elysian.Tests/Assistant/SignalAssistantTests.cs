using System.Text.Json;
using Elysian.Application.Features.Assistant;
using Elysian.Application.Features.Scanners;
using Elysian.Application.Features.Scanners.Engine;
using Elysian.Domain.Data;
using Elysian.Infrastructure.Assistant;
using Elysian.Infrastructure.Context;
using Elysian.Tests.Investments;
using Elysian.Tests.Scanners;
using static Elysian.Tests.Financial.PlaidTestKit;
using static Elysian.Tests.Investments.MarketTestKit;

namespace Elysian.Tests.Assistant
{
    /// <summary>One open signal on made-up ACME fired Dec 14, 2026, and three closed: two reached the target</summary>
    internal static class SignalSeeds
    {
        public static void Add(ElysianContext context, DateTimeOffset now, string headline)
        {
            var scanner = new Scanner { UserId = Me, Key = ScanKit.Oversold, Name = "Oversold in an uptrend", IsOn = true, Lists = Scanner.AllLists, CreatedAt = now, UpdatedAt = now };
            context.Scanners.Add(scanner);
            context.SaveChanges();
            var rule = ReadyMadeScanners.Find(ScanKit.Oversold)!.RuleJson;
            var version = new ScannerVersion { UserId = Me, ScannerId = scanner.ScannerId, Version = 1, RuleJson = rule, RuleHash = "h", Engine = 1, Timeframe = "day", Direction = "up", CreatedAt = now };
            context.ScannerVersions.Add(version);
            context.SaveChanges();
            Signal Fired(DateOnly day, string state, string? outcome, decimal? percent)
            {
                var signal = new Signal
                {
                    UserId = Me, ScannerId = scanner.ScannerId, ScannerVersionId = version.ScannerVersionId, Symbol = "ACME", FiredOn = day, CloseAtFire = 140.10m, Atr = 2,
                    TriggerKind = "next_open", ValidBars = 1, InvalidationLevel = 136.10m, TargetLevel = 143.10m, HorizonBars = 5, Engine = 1, RecordHash = "h", CreatedAt = now,
                    DetailJson = JsonSerializer.Serialize(new SignalDetail([], "the next open", "2 times its usual daily range below", "1.5 times above", 0.75m, null, null, true, 0, 0), ScanService.Json),
                };
                context.SignalOutcomes.Add(new SignalOutcome
                {
                    Signal = signal, UserId = Me, State = state, Outcome = outcome, LastDay = day, UpdatedAt = now, ResultPercent = percent, ResultR = percent / 2,
                    EntryDate = percent == null ? null : day.AddDays(1), EntryPrice = percent == null ? null : 140.10m, ExitDate = percent == null ? null : day.AddDays(3), ExitPrice = percent == null ? null : percent > 0 ? 143.10m : 136.10m,
                });
                return signal;
            }
            var open = Fired(new DateOnly(2026, 12, 14), OutcomeStates.Waiting, null, null);
            Fired(new DateOnly(2026, 11, 2), OutcomeStates.Closed, Outcomes.HitTarget, 2.14m);
            Fired(new DateOnly(2026, 10, 5), OutcomeStates.Closed, Outcomes.HitTarget, 2.14m);
            Fired(new DateOnly(2026, 9, 8), OutcomeStates.Closed, Outcomes.Invalidated, -2.86m);
            SignalContext On(string kind, string by, string line) => new()
            {
                Signal = open, UserId = Me, Kind = kind, By = by, Stance = Stances.Contradicts, Line = line, Source = "Made Up Wire", SourceDate = new(2026, 12, 11), FoundOn = open.FiredOn, CreatedAt = now,
            };
            context.SignalContexts.AddRange(
                On(ContextKinds.ShortInterest, SignalContext.ByRule, "Shares sold short came to 6.1 days of its usual volume as of Nov 30, up from 4.2 days in the report before."),
                On(ScanReader.HeadlineRow, SignalContext.ByModel, headline));
            context.SaveChanges();
        }

        public static Signal Open(ElysianContext context) => context.SignalOutcomes.Where(o => o.State != OutcomeStates.Closed).Select(o => o.Signal).Single();
    }

    /// <summary>get_signals, get_signal and get_scanner_record against the scanner pages' own queries</summary>
    public sealed class SignalToolTests : IDisposable
    {
        private readonly TestHost host = new(TestHost.Principal(Me, "me@example.com"));
        private readonly FakeClock clock = new(AfterTheClose);
        private readonly PlatformContext platform = Platform();
        private readonly FakeFinnhub finnhub = new();
        private readonly QuerySender sender;
        private readonly AssistantTools tools;

        public SignalToolTests()
        {
            sender = QuerySender.ForMarkets(host, platform, finnhub, new FakeMassive(), new NoFilings(), clock);
            tools = new AssistantTools(host.Context, null!, null!, null!, null!, clock, null, null, sender, new MarketToolTests.MarketModules());
            SignalSeeds.Add(host.Context, clock.Now, "A headline: \u201cAcme trims its outlook\u201d");
        }

        public void Dispose()
        {
            platform.Dispose();
            host.Dispose();
        }

        private async Task<(ToolOutcome Outcome, List<MarketFact> Facts)> Run(string tool, string input)
        {
            var r = await tools.RunAsync(Me, new DateOnly(2026, 12, 14), new ModelToolCall("toolu_1", tool, JsonDocument.Parse(input).RootElement), default);
            var facts = new List<MarketFact>();
            using var doc = JsonDocument.Parse(r.Json);
            AnswerChecks.CollectFacts(doc.RootElement, "toolu_1", facts);
            return (r, facts);
        }

        [Fact]
        public async Task Signals_are_found_by_stock_scanner_state_and_day()
        {
            async Task<int> Matching(string input)
            {
                var (r, _) = await Run("get_signals", input);
                Assert.False(r.IsError, r.Json);
                return JsonDocument.Parse(r.Json).RootElement.GetProperty("matching").GetInt32();
            }

            Assert.Equal(4, await Matching("{}"));
            Assert.Equal(1, await Matching("""{ "symbol": "acme", "state": "open" }"""));
            Assert.Equal(3, await Matching("""{ "scanner": "oversold-in-uptrend", "state": "closed" }"""));
            Assert.Equal(1, await Matching("""{ "from": "2026-10-01", "to": "2026-10-31" }"""));
            Assert.Equal(0, await Matching("""{ "symbol": "OTHR" }"""));
            Assert.True((await Run("get_signals", """{ "scanner": "no-such" }""")).Outcome.IsError);
            Assert.True((await Run("get_signals", """{ "state": "winning" }""")).Outcome.IsError);
        }

        [Fact]
        public async Task A_signal_gives_its_levels_as_facts_and_what_was_against_it()
        {
            var id = SignalSeeds.Open(host.Context).SignalId;

            var (r, facts) = await Run("get_signal", $$"""{ "signal_id": {{id}} }""");

            Assert.False(r.IsError, r.Json);
            Assert.Contains(facts, f => f.Label == "Target level" && f.Value == 143.10m && f.Unit == "usd" && f.Date == "2026-12-14");
            Assert.Contains("6.1 days of its usual volume", r.Json);
            Assert.Contains("Acme trims its outlook", r.Json);
            Assert.Contains($"/markets/scanners/signals/{id}", r.Json);
            Assert.True(AnswerChecks.IsAppRoute($"/markets/scanners/signals/{id}"));
            Assert.True(AnswerChecks.IsAppRoute("/markets/scanners"));
            Assert.False(AnswerChecks.IsAppRoute("/markets/scanners/signals/x"));
            Assert.True((await Run("get_signal", """{ "signal_id": 9999 }""")).Outcome.IsError);
            Assert.True((await Run("get_signal", "{}")).Outcome.IsError);
        }

        [Fact]
        public async Task Under_ten_closed_there_are_counts_and_no_rate()
        {
            var (r, facts) = await Run("get_scanner_record", """{ "scanner": "oversold-in-uptrend" }""");

            Assert.Contains("\"too_few\":true", r.Json);
            Assert.Contains(facts, f => f.Label == "Closed after an entry" && f.Value == 3);
            Assert.DoesNotContain(facts, f => f.Unit is "percent" or "ratio");

            var scanner = host.Context.Scanners.Single();
            var version = host.Context.ScannerVersions.Single();
            for (var i = 0; i < 7; i++)
            {
                host.Context.SignalOutcomes.Add(new SignalOutcome
                {
                    UserId = Me, State = OutcomeStates.Closed, Outcome = i < 3 ? Outcomes.HitTarget : Outcomes.Expired, LastDay = new(2026, 8, 3), ResultR = 0,
                    Signal = new Signal { UserId = Me, ScannerId = scanner.ScannerId, ScannerVersionId = version.ScannerVersionId, Symbol = $"MU{i}", FiredOn = new(2026, 8, 3), RecordHash = "h" },
                });
            }
            host.Context.SaveChanges();
            (r, facts) = await Run("get_scanner_record", """{ "scanner": "oversold-in-uptrend" }""");
            Assert.Contains("\"too_few\":false", r.Json);
            Assert.Contains(facts, f => f.Label == "Reached the target" && f.Value == 50 && f.Unit == "percent");
            Assert.Contains(facts, f => f.Label == "The true rate, low end" && f.Value < 30);
        }

        [Fact]
        public async Task A_stocks_page_gives_the_report_ahead_with_what_is_expected()
        {
            platform.MarketEarningsEstimates.Add(new MarketEarningsEstimate { Symbol = "ACME", ReportDate = new(2026, 12, 21), Hour = "after-close", EpsEstimate = 1.23m, RevenueEstimate = 5_000_000_000m, SeenOn = new(2026, 12, 14) });
            platform.SaveChanges();
            finnhub.Quotes["ACME"] = MarketTestKit.Quote(140.10m, 141.20m);
            finnhub.Profiles["ACME"] = new() { Name = "Acme Example Corp", Exchange = "NASDAQ NMS - GLOBAL MARKET", Industry = "Technology", Ticker = "ACME" };
            finnhub.Calendars["ACME"] = [new() { Symbol = "ACME", Date = "2026-12-21", Hour = "amc", EpsEstimate = 1.23m }];

            var (r, facts) = await Run("get_stock", """{ "symbol": "ACME" }""");

            Assert.False(r.IsError, r.Json);
            Assert.Contains("\"stage\":\"before\"", r.Json);
            Assert.Contains(facts, f => f.Label == "EPS expected" && f.Value == 1.23m && f.Provider == "finnhub" && f.Date == "2026-12-21");
            Assert.Contains(facts, f => f.Label == "Revenue expected" && f.Value == 5_000_000_000m);
        }

        [Fact]
        public async Task The_tools_only_read_and_another_persons_signals_aren_t_found()
        {
            var before = (host.Context.Signals.Count(), host.Context.SignalMarks.Count(), host.Context.AssistantActions.Count());
            var id = SignalSeeds.Open(host.Context).SignalId;
            foreach (var row in host.Context.SignalOutcomes.ToList()) row.UserId = "someone-else";
            host.Context.SaveChanges();

            Assert.Contains("\"matching\":0", (await Run("get_signals", "{}")).Outcome.Json);
            Assert.True((await Run("get_signal", $$"""{ "signal_id": {{id}} }""")).Outcome.IsError);
            Assert.Equal(before, (host.Context.Signals.Count(), host.Context.SignalMarks.Count(), host.Context.AssistantActions.Count()));
            Assert.DoesNotContain(AssistantTools.DefinitionsWithMarkets, d => d.Name.StartsWith("propose_s", StringComparison.Ordinal) && d.Name.Contains("signal"));
        }
    }
}
