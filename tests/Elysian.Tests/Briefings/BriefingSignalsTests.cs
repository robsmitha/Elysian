using Elysian.Application.Features.Briefings;
using Elysian.Application.Features.Briefings.Models;
using Elysian.Application.Features.Briefings.Queries;
using Elysian.Application.Features.Scanners;
using Elysian.Application.Features.Scanners.Engine;
using Elysian.Domain.Data;
using Elysian.Infrastructure.Services;
using Elysian.Infrastructure.Services.Market;
using Elysian.Infrastructure.Settings;
using Elysian.Tests.Investments;
using Elysian.Tests.Scanners;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using static Elysian.Tests.Briefings.BriefingKit;

namespace Elysian.Tests.Briefings
{
    /// <summary>Scanner signals in the digest: found once, told once, and never sent to the writer (docs/market-daily-plan.md, Release 1)</summary>
    public sealed class BriefingSignalsTests : IDisposable
    {
        private const string Person = "person-1";
        private const string Other = "person-2";
        private readonly BriefingClock clock = new(TuesdayDue);
        private readonly TestHost host;
        private readonly BriefingSettings person = new() { UserId = Person, On = true, EmailOn = true, ConfirmedEmail = "pat@example.com", Sections = "filings,signals" };
        private readonly User user = TestHost.User(1, Person, "pat");
        private List<string> listed = ["test"];

        public BriefingSignalsTests()
        {
            host = new TestHost(TestHost.Principal(Person, "pat@example.com"), clock: clock);
            user.Email = "pat@example.com";
        }

        public void Dispose() => host.Dispose();

        // ---- The block

        private static BriefingSignalFact Fact(int id, string symbol, DateOnly found, DateOnly? closed = null, int disagrees = 0, ScanRecordModel? record = null)
        {
            var signal = new Signal { SignalId = id, Symbol = symbol, ScannerId = 1, FiredOn = found, HorizonBars = 10, TriggerKind = "above_high", TriggerLevel = 51.85m, DetailJson = "{}" };
            var outcome = closed == null ? new SignalOutcome { SignalId = id, Signal = signal, State = OutcomeStates.Waiting, LastDay = found }
                : new SignalOutcome { SignalId = id, Signal = signal, State = OutcomeStates.Closed, Outcome = Outcomes.HitTarget, ExitDate = closed, ResultPercent = 4.1m, LastDay = closed.Value };
            var line = ScannerPages.Line(outcome, new Dictionary<int, string> { [1] = "Uptrend pullback" }, null, null, new Dictionary<int, int> { [id] = disagrees });
            return new BriefingSignalFact(line, found, closed, closed == null ? null : 1.2m, record);
        }

        private static ScanRecordModel Record(int closed, int hits) => ScannerPages.Record(Enumerable.Range(0, closed)
            .Select(i => (false, OutcomeStates.Closed, (string?)(i < hits ? Outcomes.HitTarget : Outcomes.Invalidated), (decimal?)1m)));

        private static SignalsBlockModel? Block(IReadOnlyList<BriefingSignalFact> facts, bool unfinished = false, Dictionary<string, ToldEvent>? told = null, BriefingRules? rules = null) =>
            BriefingSignals.Block(new BriefingSignalFacts(facts, unfinished), Portfolio(), rules ?? Rules("signals"), Monday, told ?? []);

        [Fact]
        public void Each_line_says_where_the_signal_stands_and_what_its_scanner_has_done()
        {
            var block = Block([Fact(1, "OTHR", Monday, disagrees: 1, record: Record(4, 2)), Fact(2, "BOLT", Friday, Monday)])!;

            Assert.Equal("OTHR · Uptrend pullback · up · 10 days · trigger $51.85 not yet traded · 1 thing disagrees. This scanner: 4 closed, too few to say.", Assert.Single(block.New).Text);
            Assert.Equal("BOLT · Uptrend pullback · reached its target on Jan 11, +4.1% (S&P 500 +1.2%).", Assert.Single(block.Closed).Text);
            Assert.Equal("This scanner: 31 of 80 closed signals reached the target.", BriefingSignals.Record(Record(80, 31)));
            Assert.Equal("This scanner: 5 of 12 closed signals reached the target (early).", BriefingSignals.Record(Record(12, 5)));
            Assert.Equal("This scanner: none closed yet.", BriefingSignals.Record(null));
        }

        [Fact]
        public void Five_of_each_with_what_the_person_holds_first_and_the_rest_counted_and_told()
        {
            var held = Portfolio().Holdings[0].Symbol!;
            var facts = Enumerable.Range(1, 6).Select(i => Fact(i, $"ZZ{i}", Monday, disagrees: i == 6 ? 1 : 0)).Append(Fact(7, held, Monday)).ToList();

            var block = Block(facts)!;

            Assert.Equal([held, "ZZ6", "ZZ1", "ZZ2", "ZZ3"], block.New.Select(s => s.Symbol));
            Assert.Equal((2, 7, 7), (block.MoreNew, block.Count, block.Keys.Count));
        }

        [Fact]
        public void The_first_digest_starts_where_it_covers_from_and_later_ones_go_by_what_was_told()
        {
            var old = Fact(1, "OLDR", Friday.AddDays(-3));
            Assert.Null(Block([old]));

            // A scan that ran late, after a digest that had told others
            var told = Told((BriefingSignals.NewKey(9), "carried", Friday));
            Assert.Single(Block([old], told: told)!.New);
            Assert.Null(Block([old], told: Told((BriefingSignals.NewKey(1), "carried", Friday))));
        }

        [Fact]
        public void One_found_and_closed_since_is_told_once_as_closed_and_a_mute_leaves_the_stock_out()
        {
            var block = Block([Fact(1, "BOLT", Monday, Monday)])!;
            Assert.Empty(block.New);
            Assert.Equal(["signal:1:new", "signal:1:hit_target"], block.Keys);

            var muted = Rules("signals") with { Muted = new HashSet<string> { "signals:BOLT" } };
            Assert.Null(Block([Fact(1, "BOLT", Monday)], rules: muted));
            Assert.Null(Block([Fact(1, "BOLT", Monday)], rules: Rules("filings")));
        }

        // ---- In a digest

        private BriefingBuilder Builder(BriefingWriter? writer = null) => new(host.Context, new FixedTenantSettings<BriefingsSettings>(new BriefingsSettings
        {
            FromEmailAddress = "Example <briefings@example.com>", SiteUrl = "https://example.com",
        }), writer);

        private async Task<Briefing> DigestAsync(BriefingFacts facts, DateOnly day)
        {
            var due = BriefingSchedule.At(day, new TimeOnly(7, 30));
            var row = new Briefing { UserId = Person, Kind = BriefingKinds.Digest, Period = day.ToString("yyyy-MM-dd"), PublicId = Guid.NewGuid().ToString("N"), DueAt = due };
            var builder = Builder();
            await builder.BuildAsync(row, person, user, day, due, due.AddMinutes(-30), (_, _) => Task.FromResult(facts with { Today = day }), default);
            if (row.State != BriefingStates.Ready) return row;
            host.Context.Briefings.Add(row);
            row.State = BriefingStates.Sent;
            await host.Context.SaveChangesAsync();
            await builder.MarkToldAsync(row, due, default);
            await host.Context.SaveChangesAsync();
            return row;
        }

        private static BriefingFacts Nothing => Facts(Portfolio());

        [Fact]
        public async Task A_quiet_day_with_a_new_signal_still_sends_and_the_next_day_doesn_t_tell_it_again()
        {
            person.Sections = "signals";
            var facts = Nothing with { Signals = new BriefingSignalFacts([Fact(1, "OTHR", Monday)], false) };

            var tuesday = await DigestAsync(facts, Tuesday);
            var wednesday = await DigestAsync(facts, Tuesday.AddDays(1));

            Assert.Equal("Market briefing · Tue, Jan 12 · 1 scanner signal", tuesday.Subject);
            Assert.Contains("New: OTHR", tuesday.TextBody);
            Assert.Contains("OTHR", tuesday.HtmlBody);
            Assert.Contains("https://example.com/markets/scanners", tuesday.TextBody);
            Assert.Contains(ScannerWords.Notice, tuesday.TextBody);
            Assert.Equal(BriefingStates.Skipped, wednesday.State);
        }

        [Fact]
        public async Task A_signal_that_only_closed_or_a_scan_not_finished_doesn_t_send_a_digest_by_itself()
        {
            person.Sections = "signals";
            var closed = Nothing with { Signals = new BriefingSignalFacts([Fact(1, "OTHR", Friday, Monday)], false) };
            Assert.Equal(BriefingStates.Skipped, (await DigestAsync(closed, Tuesday)).State);
            Assert.Equal(BriefingStates.Skipped, (await DigestAsync(Nothing with { Signals = new BriefingSignalFacts([], true) }, Tuesday)).State);
        }

        [Fact]
        public void Signals_are_never_in_what_the_writer_is_sent()
        {
            var facts = Facts(Portfolio()) with { Filings = new() { Items = [Filing("BRCH", Tuesday, "1.03", "went into bankruptcy or receivership")] } };
            var rules = Rules("filings", "signals");
            var content = BriefingComposer.Compose(facts, BriefingEvents.Find(facts, rules, Monday, NothingTold),
                new ComposeContext(BriefingKinds.Digest, Tuesday, TuesdayDue.AddDays(-1), TuesdayDue, TuesdayDue, rules, 5, false, Monday, false))!;
            var with = BriefingBuilder.WithBlocks(content, [], Block([Fact(1, "SECRETSIG", Monday)]));

            Assert.NotNull(with.Signals);
            Assert.DoesNotContain("SECRETSIG", BriefingWriter.FactsJson(with));
            Assert.Equal(BriefingWriter.FactsJson(content), BriefingWriter.FactsJson(with));
            Assert.EndsWith("2 updates", with.Subject);
        }

        [Fact]
        public void A_saved_digest_from_before_reads_the_same_and_its_block_survives_saving()
        {
            Assert.Null(BriefingBuilder.Deserialize("""{"version":1,"kind":"digest","items":[]}""")!.Signals);
            var content = new BriefingContent { Signals = Block([Fact(1, "OTHR", Monday)]) };
            Assert.Equal(content.Signals!.New, BriefingBuilder.Deserialize(BriefingBuilder.Serialize(content))!.Signals!.New);
        }

        // ---- The query

        private GetBriefingSignalsQueryHandler Query() => new(host.Context, new ScannerPages(host.Context, host.ClaimsPrincipalAccessor, new MarketBarsReader(MarketTestKit.Platform()),
            Options.Create(new ScannersSettings { Tenants = listed }), host.TenantAccessor));

        private void Saved(string who, int id, string symbol, string source = Signal.Live, DateTimeOffset? at = null)
        {
            var scanner = host.Context.Scanners.Local.FirstOrDefault(s => s.UserId == who)
                ?? host.Context.Scanners.Add(new Scanner { UserId = who, Key = ScanKit.Oversold, Name = "Oversold", IsOn = true, TurnedOnAt = clock.Now.AddDays(-30), CreatedAt = clock.Now }).Entity;
            host.Context.SaveChanges();
            var version = host.Context.ScannerVersions.Local.FirstOrDefault(v => v.UserId == who)
                ?? host.Context.ScannerVersions.Add(new ScannerVersion { UserId = who, ScannerId = scanner.ScannerId, Version = 1, RuleJson = ReadyMadeScanners.All.First(s => s.Key == ScanKit.Oversold).RuleJson, RuleHash = "h" }).Entity;
            host.Context.SaveChanges();
            var signal = new Signal
            {
                SignalId = id, UserId = who, ScannerId = scanner.ScannerId, ScannerVersionId = version.ScannerVersionId, Source = source, Symbol = symbol, FiredOn = Monday,
                TriggerKind = "next_open", HorizonBars = 5, DetailJson = "{}", RecordHash = "h", CreatedAt = at ?? clock.Now.AddHours(-11),
            };
            host.Context.SignalOutcomes.Add(new SignalOutcome { Signal = signal, UserId = who, State = OutcomeStates.Waiting, LastDay = Monday, UpdatedAt = clock.Now });
            host.Context.SaveChanges();
        }

        [Fact]
        public async Task Only_the_persons_own_live_signals_are_read_and_only_where_scanners_are_on()
        {
            Saved(Person, 1, "MINE");
            Saved(Person, 2, "TEST", Signal.Backtest);
            Saved(Person, 3, "OLDR", at: clock.Now.AddDays(-20));
            Saved(Other, 4, "THRS");

            var found = (await Query().Handle(new GetBriefingSignalsQuery(Tuesday), default))!;

            var mine = Assert.Single(found.Signals);
            Assert.Equal(("MINE", Monday), (mine.Line.Symbol, mine.FoundOn));
            listed = [];
            Assert.Null(await Query().Handle(new GetBriefingSignalsQuery(Tuesday), default));
        }

        [Fact]
        public async Task A_scan_that_should_be_done_and_isn_t_is_said()
        {
            Saved(Person, 1, "MINE");
            Assert.True((await Query().Handle(new GetBriefingSignalsQuery(Tuesday), default))!.Unfinished);

            host.Context.ScanRuns.Add(new ScanRun { UserId = Person, TradingDate = Monday, StartedAt = clock.Now.AddHours(-11), FinishedAt = clock.Now.AddHours(-11) });
            host.Context.SaveChanges();
            Assert.False((await Query().Handle(new GetBriefingSignalsQuery(Tuesday), default))!.Unfinished);
        }
    }
}
