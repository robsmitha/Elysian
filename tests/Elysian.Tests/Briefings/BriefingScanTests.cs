using System.Text.RegularExpressions;
using Elysian.Application.Exceptions;
using Elysian.Application.Features.Briefings;
using Elysian.Application.Features.Briefings.Commands;
using Elysian.Application.Features.Briefings.Models;
using Elysian.Application.Features.Briefings.Queries;
using Elysian.Application.Features.Scanners;
using Elysian.Application.Features.Scanners.Engine;
using Elysian.Domain.Data;
using Elysian.Infrastructure.Services;
using Elysian.Infrastructure.Services.Market;
using Elysian.Infrastructure.Settings;
using Elysian.Tests.Assistant;
using Elysian.Tests.Investments;
using Elysian.Tests.Scanners;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using static Elysian.Tests.Briefings.BriefingKit;

namespace Elysian.Tests.Briefings
{
    /// <summary>The night's scanner results by email (robsmitha.com docs/scanner-email-plan.md). Every stock and price is made up.</summary>
    public sealed partial class BriefingScanTests : IDisposable
    {
        private const string Person = "person-1";
        private const string Address = "pat@example.com";
        private static readonly IReadOnlySet<string> NoMutes = new HashSet<string>();
        private static readonly DateOnly Thursday = new(2027, 1, 7);

        private readonly BriefingClock clock = new(At(Monday, 20, 46));
        private readonly TestHost host;
        private readonly QuerySender sender = new();
        private readonly FakePersonScope scope;
        private readonly BriefingEmails emails = new();
        private readonly LineLogger log = new();
        private List<ScanSignalFact> signals = [Break(1)];

        public BriefingScanTests()
        {
            host = new TestHost(TestHost.Principal(Person, "pat"), clock: clock);
            scope = new FakePersonScope(sender);
            sender.Answer<GetScanBriefingFactsQuery, ScanBriefingFacts>(q => Night(q.Day, signals));
            sender.Answer<GetBriefingFactsQuery, BriefingFacts>(q => Facts(Portfolio(), q.Today));
        }

        public void Dispose() => host.Dispose();

        /// <summary>A New York time, in UTC</summary>
        private static DateTimeOffset At(DateOnly day, int hour, int minute = 0) => BriefingSchedule.At(day, new TimeOnly(hour, minute));

        // ---- Made-up signals

        private static ScanBriefingFacts Night(DateOnly day, IReadOnlyList<ScanSignalFact> found, int scanners = 6) => new(day, scanners, 74, 1,
            new Dictionary<string, int> { ["no bar that day"] = 1 }, new ScanRegime(600m, 560m, 590m, 1840, 2310), found);

        private static ScanRecordModel Record(int closed, int hits) => ScannerPages.Record(Enumerable.Range(0, closed)
            .Select(i => (false, OutcomeStates.Closed, (string?)(i < hits ? Outcomes.HitTarget : Outcomes.Invalidated), (decimal?)1m)));

        /// <summary>A held stock that broke its trend on the Monday, pointing down</summary>
        private static ScanSignalFact Break(int id, string symbol = "ACMT") => new()
        {
            SignalId = id, Symbol = symbol, Name = "Acme Tools", ScannerKey = "trend-break", Scanner = "Trend break", Up = false, FiredOn = Monday, Held = true, HasNote = true,
            Close = 96.20m, Wrong = 101.00m, Target = 89.00m, ValidBars = 1, HorizonBars = 20, State = OutcomeStates.Waiting, Record = Record(6, 3),
            Matched = [("Closed under its 200-day average", new Dictionary<string, double> { ["close"] = 96.2, ["sma_200"] = 98.1 }),
                ("Volume 1.5 times usual", new Dictionary<string, double> { ["volume"] = 3_600_000, ["volume_sma_50_1_ago"] = 3_000_000 })],
            Against = ["3 insiders bought shares in the last 30 days."],
            Coming = ["Results are due on Jan 28 after the close, inside this signal's window."],
        };

        /// <summary>A watched stock whose signal starts only above a price</summary>
        private static ScanSignalFact Pullback(int id, string symbol = "CDRW") => new()
        {
            SignalId = id, Symbol = symbol, Name = "Cedarwood Labs", ScannerKey = "uptrend-pullback", Scanner = "Uptrend pullback", FiredOn = Monday, Watching = true,
            Close = 51.85m, Trigger = 52.40m, Wrong = 49.60m, Target = 54.60m, ValidBars = 3, HorizonBars = 10, State = OutcomeStates.Waiting, Record = Record(31, 14),
        };

        private static ScanSignalFact Started(int id, string symbol, decimal last) => new()
        {
            SignalId = id, Symbol = symbol, ScannerKey = "uptrend-pullback", Scanner = "Uptrend pullback", FiredOn = new(2027, 1, 5), Close = 33m, Trigger = 33.20m,
            Wrong = 31.70m, Target = 36.00m, ValidBars = 3, HorizonBars = 10, State = OutcomeStates.Open, EntryDate = new(2027, 1, 6), EntryPrice = 33.20m, LastClose = last,
        };

        private static ScanSignalFact Done(int id, string symbol, string outcome, decimal? exit, bool up = true) => new()
        {
            SignalId = id, Symbol = symbol, ScannerKey = "new-high-volume", Scanner = "New high on strong volume", Up = up, FiredOn = new(2027, 1, 4), Close = 50m, HorizonBars = 20,
            State = OutcomeStates.Closed, Outcome = outcome, EntryDate = exit == null ? null : new(2027, 1, 5), EntryPrice = exit == null ? null : 50m,
            ExitDate = exit == null ? null : Monday, ExitPrice = exit, ClosedOn = Monday, MarketChangePercent = exit == null ? null : 0.8m,
        };

        private static BriefingContent? Compose(ScanBriefingFacts facts, Dictionary<string, ToldEvent>? told = null, DateOnly? last = null, IReadOnlySet<string>? muted = null,
            DateTimeOffset? due = null) => BriefingScans.Compose(facts, told ?? [], last, muted ?? NoMutes, due ?? At(facts.Day, 21), At(facts.Day, 20, 46));

        // ---- When

        [Fact]
        public void Nine_when_the_scan_is_done_by_then_at_once_until_eleven_and_otherwise_in_the_morning()
        {
            Assert.Equal(At(Monday, 21), BriefingScans.DueAt(Monday, At(Monday, 20, 41)));
            Assert.Equal(At(Monday, 21, 52), BriefingScans.DueAt(Monday, At(Monday, 21, 52)));
            Assert.Equal(At(Tuesday, 7), BriefingScans.DueAt(Monday, At(Monday, 23, 5)));
            Assert.Equal(At(Tuesday, 7), BriefingScans.DueAt(Monday, At(Tuesday, 3, 20)));
            Assert.Equal(At(Tuesday, 8, 10), BriefingScans.DueAt(Monday, At(Tuesday, 8, 10)));
            // Before the open, whatever day that is
            Assert.Equal(At(Tuesday, 9, 30), BriefingScans.SendBy(Monday));
            Assert.Equal(At(Monday, 9, 30), BriefingScans.SendBy(Friday));
            // In summer, 9 PM is an hour earlier in UTC
            Assert.Equal(new DateTimeOffset(2027, 7, 13, 1, 0, 0, TimeSpan.Zero), BriefingScans.DueAt(new(2027, 7, 12), new(2027, 7, 13, 0, 41, 0, TimeSpan.Zero)));
        }

        // ---- What it says

        [Fact]
        public void A_night_says_what_was_found_what_to_look_at_and_how_the_open_ones_stand()
        {
            var content = Compose(Night(Monday, [Pullback(2), Break(1), Started(3, "HRBF", 32.05m), Done(4, "LKSE", Outcomes.HitTarget, 53.1m), Done(5, "PNHL", Outcomes.Invalidated, 47.45m)]))!;
            var scan = content.Scan!;

            Assert.Equal("2 new signals, 1 on a stock you hold", content.Subject);
            Assert.Equal("ACMT broke its long uptrend. 2 signals closed.", content.Preview);
            Assert.Equal("Monday, January 11, 2027, from today's closing prices", scan.When);
            Assert.Null(scan.Quiet);
            Assert.Equal("Worth a look before Tuesday's 9:30 AM open", scan.LookTitle);
            Assert.Equal(["ACMT, which you hold, broke its long uptrend.", "HRBF is $0.35 from the price where its signal counts as wrong.", "CDRW's signal only starts above $52.40."],
                scan.Look.Select(l => l.Lead));
            Assert.Equal(["ACMT", null, null], scan.Look.Select(l => l.NoteSymbol));
            Assert.Equal("It closed at $51.85 and has until Thursday, Jan 14.", scan.Look[2].Detail);

            var (acme, cedar) = (scan.New[0], scan.New[1]);
            Assert.Equal(("ACMT", true, "Trend break, pointing down"), (acme.Symbol, acme.Held, acme.About));
            Assert.Equal("It closed under its 200-day average of $98.10 after 20 closes above it, on 1.8 times its usual volume.", acme.Found);
            // Pointing down, its target is the lower price
            Assert.Equal(["Target $89.00 down 7.5%", "Closed at $96.20 Jan 11", "Wrong at $101.00 up 5.0%"], acme.Levels.Select(l => $"{l.Label} {l.Price} {l.Note}"));
            Assert.Equal(60, acme.At);
            Assert.Equal(["At Tuesday's open. Runs to Feb 9 at the latest.", "3 insiders bought shares in the last 30 days.",
                "Results are due on Jan 28 after the close, inside this signal's window.", "6 closed so far, too few to say."], acme.Rows.Select(r => r.Text));
            Assert.Equal("Uptrend pullback, pointing up. On your watch list.", cedar.About);
            Assert.Equal(["Wrong at $49.60 down 5.3%", "Starts at $52.40 closed at $51.85", "Target $54.60 up 4.2%"], cedar.Levels.Select(l => $"{l.Label} {l.Price} {l.Note}"));
            Assert.Equal("Only if it trades above $52.40 by Thursday, Jan 14. Otherwise the signal is dropped.", cedar.Rows[0].Text);
            Assert.Equal(["Nothing found on record.", "Nothing scheduled that we know of."], cedar.Rows.Skip(1).Take(2).Select(r => r.Text));
            Assert.Matches(@"^14 of 31 reached the target \(45%\)\. The true rate could be \d+% to \d+%\.$", cedar.Rows[3].Text);

            var open = Assert.Single(scan.Open);
            // Started Wednesday the 6th: four of its ten days are gone
            Assert.Equal(("down 3.5%", "$33.20 to $32.05", "$0.35 from wrong", "Wrong at $31.70. 6 days left."), (open.Change, open.Prices, open.Stand, open.Detail));
            Assert.Equal("2 closed today", scan.ClosedTitle);
            Assert.Equal(["up 6.2%|S&P 500: up 0.8%|Reached its target", "down 5.1%|S&P 500: up 0.8%|Turned out wrong"], scan.Closed.Select(c => $"{c.Result}|{c.Market}|{c.What}"));
            Assert.Equal("The S&P 500 fund (SPY) closed above its 200-day average. 1,840 stocks and funds rose and 2,310 fell.", scan.Market);
            Assert.Equal("6 scanners checked 74 stocks after today's close. 1 check wasn't made: no bar that day (1).", scan.Checked);
            Assert.Equal(["signal:1:new", "signal:2:new", "signal:4:new", "signal:4:hit_target", "signal:5:new", "signal:5:invalidated"], scan.Keys);
        }

        [Fact]
        public void The_days_left_are_the_scanners_pages_own()
        {
            var signal = new Signal { FiredOn = new(2027, 1, 5), HorizonBars = 10 };
            var outcome = new SignalOutcome { Signal = signal, State = OutcomeStates.Open, EntryDate = new(2027, 1, 6), LastDay = Monday };
            Assert.Equal(6, ScannerWords.DaysLeft(signal, outcome, Monday));
        }

        [Fact]
        public void A_quiet_night_says_there_is_nothing_to_check_unless_something_is()
        {
            var quiet = Compose(Night(Monday, [Started(3, "HRBF", 34.40m)]))!;
            Assert.Equal(("No new signals tonight", "1 still open. None closed."), (quiet.Subject, quiet.Preview));
            Assert.Equal("No new signals tonight, and none closed. You don't need to check the site.", quiet.Scan!.Quiet);

            var near = Compose(Night(Monday, [Started(3, "HRBF", 32.05m)]))!.Scan!;
            Assert.Equal("No new signals tonight, and none closed.", near.Quiet);
            Assert.Single(near.Look);

            var closed = Compose(Night(Monday, [Done(4, "LKSE", Outcomes.NeverTriggered, null)]))!;
            Assert.Equal("No new signals tonight, 1 closed", closed.Subject);
            Assert.Null(closed.Scan!.Quiet);
            Assert.Equal(("No result", "Never started: the trigger price didn't trade"), (closed.Scan.Closed[0].Result, closed.Scan.Closed[0].What));

            // Every scanner off and nothing followed: there's nothing to say
            Assert.Null(Compose(Night(Monday, [], scanners: 0)));
            Assert.NotNull(Compose(Night(Monday, [Started(3, "HRBF", 34m)], scanners: 0)));
        }

        [Fact]
        public void In_the_morning_it_doesnt_say_tonight()
        {
            var content = Compose(Night(Monday, [Break(1), Done(4, "LKSE", Outcomes.Expired, 50m)]), due: At(Tuesday, 7))!;
            Assert.Equal("1 new signal from Monday, 1 on a stock you hold", content.Subject);
            Assert.Equal("Monday, January 11, 2027, from that day's closing prices", content.Scan!.When);
            Assert.Equal(("Open Monday's scan", "1 closed on Monday"), (content.Scan.OpenLabel, content.Scan.ClosedTitle));
            var words = BriefingEmail.RenderScan(content, "https://example.com", "t");
            Assert.DoesNotContain("tonight", words.Text, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("today", words.Text, StringComparison.OrdinalIgnoreCase);
        }

        [Fact]
        public void The_first_tells_only_its_own_night_and_later_ones_go_by_what_was_told()
        {
            var older = Break(7) with { FiredOn = Friday };
            Assert.Empty(Compose(Night(Monday, [older]))!.Scan!.New);
            Assert.Equal("7", Assert.Single(Compose(Night(Monday, [older]))!.Scan!.Open).SignalId.ToString());

            // Friday's email didn't go, so Monday's tells it, and says when it fired
            var caughtUp = Compose(Night(Monday, [older]), last: Thursday)!.Scan!;
            Assert.Equal("On the close of Friday, Jan 8.", Assert.Single(caughtUp.New).Rows[0].Text);
            // A digest told it meanwhile
            Assert.Empty(Compose(Night(Monday, [older]), Told((BriefingSignals.NewKey(7), "carried", Monday)), Thursday)!.Scan!.New);
            // Nothing from long before, even after a long gap
            Assert.Empty(Compose(Night(Monday, [older with { FiredOn = new(2026, 12, 30) }]), last: new DateOnly(2026, 12, 1))!.Scan!.New);
            Assert.Empty(Compose(Night(Monday, [Break(1)]), muted: new HashSet<string> { "signals:ACMT" })!.Scan!.New);
        }

        [Fact]
        public void A_busy_night_lists_the_held_ones_first_counts_the_rest_and_tells_them_all()
        {
            var many = Enumerable.Range(1, 10).Select(i => Pullback(i, $"ZZ{i:00}")).Append(Break(11)).ToList();
            var content = Compose(Night(Monday, many))!;
            Assert.Equal("ACMT", content.Scan!.New[0].Symbol);
            Assert.Equal((6, 5, 11), (content.Scan.New.Count, content.Scan.MoreNew, content.Scan.Keys.Count));
            Assert.StartsWith("11 new signals", content.Subject);
            Assert.Equal(BriefingScans.MostLooks, content.Scan.Look.Count);
        }

        [Fact]
        public void Every_ready_made_scanner_has_words_and_ones_the_person_made_say_what_matched()
        {
            Assert.All(ReadyMadeScanners.All, s => Assert.True(BriefingScans.Describes(s.Key), s.Key));
            Assert.All(ReadyMadeScanners.All, s =>
            {
                var found = Compose(Night(Monday, [Break(1) with { ScannerKey = s.Key, Matched = [] }]))!.Scan!.New[0].Found;
                Assert.DoesNotContain("{", found);
            });
            var own = Compose(Night(Monday, [Break(1) with { ScannerKey = null, Scanner = "My <dips>" }]))!;
            Assert.Equal("It matched: Closed under its 200-day average; Volume 1.5 times usual.", own.Scan!.New[0].Found);
            Assert.Equal("ACMT matched \"My <dips>\". None closed.", own.Preview);
            Assert.DoesNotContain("<dips>", BriefingEmail.RenderScan(own, "https://example.com", "t").Html);
        }

        [Fact]
        public void The_email_gives_facts_never_an_instruction_and_its_two_parts_say_the_same()
        {
            var content = Compose(Night(Monday, [Break(1), Pullback(2), Started(3, "HRBF", 32.05m), Done(4, "LKSE", Outcomes.HitTarget, 53.1m)]))!;
            var email = BriefingEmail.RenderScan(content, "https://example.com", "tok");
            var words = System.Net.WebUtility.HtmlDecode(Tags().Replace(email.Html, " "));

            foreach (var part in new[] { words, email.Text })
            {
                Assert.DoesNotMatch(new Regex(@"\b(buy|sell|should|recommend|guarantee\w*|opportunity)\b", RegexOptions.IgnoreCase), part);
                foreach (var said in new[] { "Scanner briefing", "ACMT, which you hold, broke its long uptrend.", "$101.00", "$0.35 from wrong", "Reached its target", "2 new signals",
                    BriefingScans.Notice, "1,840 stocks and funds rose" }) Assert.Contains(said, part);
            }
            foreach (var link in new[] { "https://example.com/markets/scanners", "https://example.com/markets/scanners/signals/1", "https://example.com/markets/stocks/ACMT",
                "https://example.com/markets/briefings#scanner-email", "https://example.com/briefings/stop#t.tok" })
            {
                Assert.Contains(link, email.Text);
                Assert.Contains($"href=\"{link}\"", email.Html);
            }
            Assert.DoesNotContain("<img", email.Html);
            Assert.DoesNotContain("flex", email.Html);
            Assert.Equal("<https://example.com/api/briefings/stop/tok>", email.Headers["List-Unsubscribe"]);
            // Mail apps cut an email off at about 100 KB
            var most = Compose(Night(Monday, [.. Enumerable.Range(1, 60).Select(i => Break(i, $"ZZ{i}")), .. Enumerable.Range(100, 60).Select(i => Started(i, $"YY{i}", 33m))]))!;
            Assert.InRange(BriefingEmail.RenderScan(most, "https://example.com", "tok").Html.Length, 10_000, 90_000);
        }

        // ---- The sweep

        private async Task<BriefingSettings> PersonAsync(bool scans = true, string? confirmed = Address)
        {
            var user = TestHost.User(1, Person, "pat");
            user.Email = Address;
            host.Context.Users.Add(user);
            var settings = host.Context.BriefingSettings.Add(new BriefingSettings
            {
                UserId = Person, On = true, EmailOn = true, ConfirmedEmail = confirmed, Sections = "signals", ScansOn = scans,
            }).Entity;
            await host.Context.SaveChangesAsync();
            return settings;
        }

        private async Task ScannedAsync(DateOnly day, DateTimeOffset? finished)
        {
            var run = await host.Context.ScanRuns.FirstOrDefaultAsync(r => r.TradingDate == day)
                ?? host.Context.ScanRuns.Add(new ScanRun { UserId = Person, TradingDate = day, StartedAt = At(day, 20, 37) }).Entity;
            run.FinishedAt = finished;
            await host.Context.SaveChangesAsync();
        }

        private static FixedTenantSettings<BriefingsSettings> Settings => new(new BriefingsSettings
        {
            FromEmailAddress = "Example <briefings@example.com>", SiteUrl = "https://example.com", Tenants = ["test"],
        });

        private async Task<string> RunAsync(DateTimeOffset at)
        {
            clock.Now = at;
            return await new SendDueBriefingsCommandHandler(host.Context, new BriefingBuilder(host.Context, Settings), scope, emails, Options.Create(Settings.Value), host.TenantAccessor,
                clock, new Logger<SendDueBriefingsCommandHandler>(new LoggerFactory([log]))).Handle(new SendDueBriefingsCommand(), default);
        }

        private Task<List<Briefing>> RowsAsync() => host.Context.Briefings.AsNoTracking().Where(b => b.Kind == BriefingKinds.Scan).OrderBy(b => b.Period).ToListAsync();

        [Fact]
        public async Task Built_when_the_scan_finishes_and_emailed_once_at_nine()
        {
            await PersonAsync();
            await ScannedAsync(Monday, null);
            await RunAsync(At(Monday, 20, 41));
            Assert.Empty(await RowsAsync());

            await ScannedAsync(Monday, At(Monday, 20, 43));
            await RunAsync(At(Monday, 20, 46));
            Assert.Equal(BriefingStates.Ready, Assert.Single(await RowsAsync()).State);
            Assert.Empty(emails.Sent);

            await RunAsync(At(Monday, 21, 1));
            await RunAsync(At(Monday, 21, 6));
            await RunAsync(At(Tuesday, 9, 1));

            var email = Assert.Single(emails.Sent);
            var row = Assert.Single(await RowsAsync());
            Assert.Equal((BriefingStates.Sent, "2027-01-11", At(Monday, 21)), (row.State, row.Period, row.DueAt));
            Assert.Equal((Address, "1 new signal, 1 on a stock you hold", $"briefing-{row.PublicId}"), (email.To, email.Subject, email.IdempotencyKey));
            Assert.Equal([Person], scope.Subjects.Distinct());
            Assert.Equal(["signal:1:new"], await host.Context.BriefingSent.Select(s => s.EventKey).ToListAsync());
            Assert.Equal(BriefingKinds.Scan, (await host.Context.BriefingStopTokens.SingleAsync()).Kind);
            // The log has counts, never a stock
            Assert.DoesNotContain(log.Lines, l => l.Contains("ACMT"));
        }

        [Fact]
        public async Task A_late_scan_is_emailed_late_and_one_past_the_open_not_at_all()
        {
            await PersonAsync();
            await ScannedAsync(Monday, null);
            await RunAsync(At(Monday, 21, 1));
            await RunAsync(At(Monday, 21, 31));
            Assert.Empty(emails.Sent);

            await ScannedAsync(Monday, At(Monday, 21, 40));
            await RunAsync(At(Monday, 21, 41));
            Assert.Single(emails.Sent);

            await ScannedAsync(Tuesday, At(Tuesday.AddDays(1), 2));
            await RunAsync(At(Tuesday.AddDays(1), 2, 1));
            Assert.Single(emails.Sent);
            await RunAsync(At(Tuesday.AddDays(1), 7, 1));
            Assert.Equal(2, emails.Sent.Count);

            await ScannedAsync(Tuesday.AddDays(1), At(Tuesday.AddDays(2), 10));
            await RunAsync(At(Tuesday.AddDays(2), 10, 1));
            Assert.Equal(2, (await RowsAsync()).Count);
        }

        [Fact]
        public async Task Nothing_is_made_while_its_off_unconfirmed_or_briefings_are_off_and_turning_it_off_stops_one_waiting()
        {
            var person = await PersonAsync(scans: false);
            await ScannedAsync(Monday, At(Monday, 20, 43));
            await RunAsync(At(Monday, 20, 46));
            (person.ScansOn, person.ConfirmedEmail) = (true, null);
            await host.Context.SaveChangesAsync();
            await RunAsync(At(Monday, 20, 51));
            (person.On, person.ConfirmedEmail) = (false, Address);
            await host.Context.SaveChangesAsync();
            await RunAsync(At(Monday, 20, 52));
            Assert.Empty(await RowsAsync());

            person.On = true;
            await host.Context.SaveChangesAsync();
            await RunAsync(At(Monday, 20, 56));
            person.ScansOn = false;
            await host.Context.SaveChangesAsync();
            await RunAsync(At(Monday, 21, 1));
            var row = Assert.Single(await RowsAsync());
            Assert.Equal((BriefingStates.Skipped, BriefingReasons.TurnedOff), (row.State, row.Reason));
            Assert.Empty(emails.Sent);
            Assert.Empty(host.Context.BriefingSent);
        }

        [Fact]
        public async Task The_digest_leaves_signals_to_the_email_and_brings_them_when_it_couldnt()
        {
            var person = await PersonAsync();
            BriefingFacts Digest(DateOnly day) => Facts(Portfolio(), day) with { Signals = new BriefingSignalFacts([new BriefingSignalFact(Line(1, "ACMT"), Monday, null, null, null)], false) };
            sender.Answer<GetBriefingFactsQuery, BriefingFacts>(q => Digest(q.Today));
            await ScannedAsync(Monday, At(Monday, 20, 43));
            emails.Failures = 100;
            for (var i = 0; i < 6; i++) await RunAsync(At(Monday, 21, 1 + i * 5));
            Assert.Equal(BriefingStates.Unknown, Assert.Single(await RowsAsync()).State);

            // It may not have arrived, so the morning's digest carries the signal
            emails.Failures = 0;
            await RunAsync(At(Tuesday, 7, 1));
            await RunAsync(At(Tuesday, 7, 31));
            Assert.Contains("New: ACMT", Assert.Single(emails.Sent).TextBody);

            // And the next scanner email doesn't tell it as new
            await ScannedAsync(Tuesday, At(Tuesday, 20, 43));
            await RunAsync(At(Tuesday, 20, 46));
            await RunAsync(At(Tuesday, 21, 1));
            Assert.Equal("No new signals tonight", emails.Sent[^1].Subject);
            Assert.True(person.ScansOn);
        }

        [Fact]
        public async Task A_digest_built_while_the_email_waits_says_nothing_of_signals()
        {
            var person = await PersonAsync();
            var user = await host.Context.Users.SingleAsync();
            await ScannedAsync(Monday, At(Monday, 20, 43));
            await RunAsync(At(Monday, 20, 46));
            var builder = new BriefingBuilder(host.Context, Settings);
            async Task<Briefing> DigestAsync(bool unfinished, string kind = BriefingKinds.Digest)
            {
                var row = new Briefing { UserId = Person, Kind = kind, Period = "2027-01-11", PublicId = "p", DueAt = At(Monday, 21) };
                await builder.BuildAsync(row, person, user, Monday, At(Monday, 21), clock.Now, (q, _) => Task.FromResult(Facts(Portfolio(), q.Today) with
                {
                    Signals = new BriefingSignalFacts([new BriefingSignalFact(Line(1, "ACMT"), Monday, null, null, null)], unfinished),
                }), default);
                return row;
            }
            Assert.Equal(BriefingStates.Skipped, (await DigestAsync(false)).State);

            // With the email off, the digest has them as before
            person.ScansOn = false;
            Assert.Contains("New: ACMT", (await DigestAsync(false)).TextBody);

            // A scan that hasn't finished is promised to the email it comes in. In a preview, which always has something to say
            person.ScansOn = true;
            clock.Now = At(Tuesday, 11);
            var waiting = BriefingBuilder.Deserialize((await DigestAsync(true, BriefingKinds.Preview)).Content)!.Signals!;
            Assert.Equal(BriefingSignals.UnfinishedEmailed, waiting.Note);
            // None of what a half-done scan has saved so far: the email tells it whole
            Assert.Empty(waiting.New);
            Assert.Empty(waiting.Keys);
        }

        private static SignalLineModel Line(int id, string symbol)
        {
            var signal = new Signal { SignalId = id, Symbol = symbol, ScannerId = 1, FiredOn = Monday, HorizonBars = 10, TriggerKind = "next_open", DetailJson = "{}" };
            return ScannerPages.Line(new SignalOutcome { SignalId = id, Signal = signal, State = OutcomeStates.Waiting, LastDay = Monday }, new Dictionary<int, string> { [1] = "Trend break" }, null);
        }

        [Fact]
        public async Task A_build_that_fails_is_tried_again_and_losing_access_pauses_briefings()
        {
            var person = await PersonAsync();
            await ScannedAsync(Monday, At(Monday, 20, 43));
            var tries = 0;
            sender.Answer<GetScanBriefingFactsQuery, ScanBriefingFacts>(q => ++tries == 1 ? throw new InvalidOperationException("ACMT") : Night(q.Day, signals));
            await RunAsync(At(Monday, 20, 46));
            await RunAsync(At(Monday, 20, 51));
            await RunAsync(At(Monday, 21, 1));
            Assert.Single(emails.Sent);
            Assert.Single(host.Context.BriefingStopTokens);

            sender.Answer<GetScanBriefingFactsQuery, ScanBriefingFacts>(_ => throw new ForbiddenAccessException());
            await ScannedAsync(Tuesday, At(Tuesday, 20, 43));
            await RunAsync(At(Tuesday, 20, 46));
            Assert.Equal(BriefingReasons.NoAccess, person.PausedReason);
            Assert.DoesNotContain(log.Lines, l => l.Contains("ACMT"));
        }

        // ---- The query

        private GetScanBriefingFactsQueryHandler Query(string tenant = "test") => new(host.Context, new ScannerPages(host.Context, host.ClaimsPrincipalAccessor,
            new MarketBarsReader(MarketTestKit.Platform()), Options.Create(new ScannersSettings { Tenants = [tenant] }), host.TenantAccessor));

        private void Saved(string who, int id, string symbol, string source = Signal.Live, string state = OutcomeStates.Waiting, DateTimeOffset? at = null)
        {
            var scanner = host.Context.Scanners.Local.FirstOrDefault(s => s.UserId == who)
                ?? host.Context.Scanners.Add(new Scanner { UserId = who, Key = ScanKit.TrendBreak, Name = "Trend break", IsOn = true, CreatedAt = clock.Now }).Entity;
            host.Context.SaveChanges();
            var version = host.Context.ScannerVersions.Local.FirstOrDefault(v => v.UserId == who)
                ?? host.Context.ScannerVersions.Add(new ScannerVersion { UserId = who, ScannerId = scanner.ScannerId, Version = 1, RuleJson = ReadyMadeScanners.Find(ScanKit.TrendBreak)!.RuleJson, RuleHash = "h" }).Entity;
            host.Context.SaveChanges();
            var signal = new Signal
            {
                SignalId = id, UserId = who, ScannerId = scanner.ScannerId, ScannerVersionId = version.ScannerVersionId, Source = source, Symbol = symbol, FiredOn = Monday, Direction = "down",
                TriggerKind = "next_open", HorizonBars = 20, ValidBars = 1, CloseAtFire = 96.2m, InvalidationLevel = 101m, TargetLevel = 89m, RecordHash = "h", CreatedAt = at ?? clock.Now,
                DetailJson = System.Text.Json.JsonSerializer.Serialize(new SignalDetail([new("Closed under", "", new Dictionary<string, double> { ["sma_200"] = 98.1 })], "", "", "", 1, null, null, true, 0, 0), ScanService.Json),
            };
            host.Context.SignalOutcomes.Add(new SignalOutcome { Signal = signal, UserId = who, State = state, LastDay = Monday, UpdatedAt = clock.Now, ClosedAt = state == OutcomeStates.Closed ? at ?? clock.Now : null });
            host.Context.SaveChanges();
        }

        [Fact]
        public async Task The_query_reads_the_persons_own_live_signals_with_what_was_on_record_and_only_a_finished_night()
        {
            Saved(Person, 1, "ACMT");
            Saved("person-2", 2, "SAMS");
            Saved(Person, 3, "TEST", Signal.Backtest);
            Saved(Person, 4, "OLDD", state: OutcomeStates.Closed, at: clock.Now.AddDays(-40));
            void Context(string stance, string line, bool due = false, string by = SignalContext.ByRule) => host.Context.SignalContexts.Add(new SignalContext
            {
                UserId = Person, SignalId = 1, Kind = "insiders", Stance = stance, Line = line, InWindow = due, By = by, Source = "s", CreatedAt = clock.Now,
            });
            Context(Stances.Contradicts, "against");
            Context(Stances.Supports, "for");
            Context(Stances.Neutral, "due", due: true);
            Context(Stances.Contradicts, "read by the assistant", by: SignalContext.ByModel);
            host.Context.WatchListItems.Add(new WatchListItem { UserId = Person, Symbol = "ACMT", Name = "Acme Tools", Kind = "stock", AddedAt = clock.Now });
            host.Context.StockNotes.Add(new StockNote { UserId = Person, Symbol = "ACMT", CurrentVersion = 1 });
            await host.Context.SaveChangesAsync();

            await ScannedAsync(Monday, null);
            Assert.Null(await Query().Handle(new GetScanBriefingFactsQuery(Monday), default));
            await ScannedAsync(Monday, clock.Now);
            Assert.Null(await Query("another").Handle(new GetScanBriefingFactsQuery(Monday), default));

            var signal = Assert.Single((await Query().Handle(new GetScanBriefingFactsQuery(Monday), default))!.Signals);
            Assert.Equal(("ACMT", "Acme Tools", "trend-break", false, true, false, true), (signal.Symbol, signal.Name, signal.ScannerKey, signal.Up, signal.Watching, signal.Held, signal.HasNote));
            Assert.Equal(["against"], signal.Against);
            Assert.Equal(["due"], signal.Coming);
            Assert.Equal(98.1, signal.Matched[0].Values["sma_200"]);
        }

        // ---- The settings, its page and the stop link

        private BriefingPages Pages() => new(host.Context, host.ClaimsPrincipalAccessor, new BriefingBuilder(host.Context, Settings), Options.Create(Settings.Value), host.TenantAccessor, clock,
            Options.Create(new ScannersSettings { Tenants = ["test"] }));

        private Task<BriefingSettingsModel> SaveAsync(SaveBriefingSettingsCommand command) => new SaveBriefingSettingsCommandHandler(host.Context, Pages(), clock).Handle(command, default);

        [Fact]
        public async Task It_needs_a_confirmed_address_and_another_save_leaves_it_alone()
        {
            var person = await PersonAsync(scans: false, confirmed: null);
            Assert.Equal(SaveBriefingSettingsCommandHandler.ScansNeedAddress,
                (await Assert.ThrowsAsync<ConflictException>(() => SaveAsync(new SaveBriefingSettingsCommand(ScansOn: true)))).Message);
            person.ConfirmedEmail = Address;
            Assert.True((await SaveAsync(new SaveBriefingSettingsCommand(ScansOn: true))).ScansOn);

            var after = await SaveAsync(new SaveBriefingSettingsCommand(Length: 5));
            Assert.Equal((true, true, false, false), (after.ScansOn, after.ScansAvailable, after.AnyScannerOn, after.AlertsOn));
        }

        [Fact]
        public async Task Its_stop_link_stops_only_it_and_its_page_shows_what_was_sent()
        {
            var person = await PersonAsync();
            await ScannedAsync(Monday, At(Monday, 20, 43));
            await RunAsync(At(Monday, 20, 46));
            await RunAsync(At(Monday, 21, 1));
            var row = Assert.Single(await RowsAsync());

            var page = await new GetBriefingQueryHandler(host.Context, host.ClaimsPrincipalAccessor, sender).Handle(new GetBriefingQuery(row.PublicId), default);
            Assert.Equal("ACMT", Assert.Single(page.Content.Scan!.New).Symbol);
            Assert.Contains((await Pages().SettingsAsync(default)).Past, p => p.Kind == BriefingKinds.Scan && p.Items == 1 && p.Date == Monday);
            Assert.Single(await new MarkBriefingItemCommandHandler(host.Context, host.ClaimsPrincipalAccessor, clock)
                .Handle(new MarkBriefingItemCommand(row.PublicId, BriefingBlocks.Signals, true), default));

            var token = Regex.Match(emails.Sent[0].TextBody, @"/briefings/stop#t\.(\S+)").Groups[1].Value;
            person.AlertsOn = true;
            await host.Context.SaveChangesAsync();
            Assert.False((await new CheckBriefingStopQueryHandler(host.Context).Handle(new CheckBriefingStopQuery(token), default)).Stopped);
            var stopped = await new StopBriefingsCommandHandler(host.Context, clock).Handle(new StopBriefingsCommand(token), default);
            Assert.Equal((BriefingKinds.Scan, true), (stopped.Kind, stopped.Stopped));
            Assert.Equal((false, true, true), (person.ScansOn, person.EmailOn, person.AlertsOn));
            // A second press changes nothing else
            await new StopBriefingsCommandHandler(host.Context, clock).Handle(new StopBriefingsCommand(token), default);
            Assert.True(person.EmailOn);
        }

        [GeneratedRegex("<[^>]+>")]
        private static partial Regex Tags();
    }
}
