using Elysian.Application.Exceptions;
using Elysian.Application.Features.Briefings;
using Elysian.Application.Features.Briefings.Commands;
using Elysian.Application.Features.Briefings.Models;
using Elysian.Application.Features.Briefings.Queries;
using Elysian.Application.Features.Investments.Models;
using Elysian.Application.Interfaces;
using Elysian.Domain.Data;
using Elysian.Infrastructure.Services;
using Elysian.Infrastructure.Settings;
using Elysian.Tests.Assistant;
using Elysian.Tests.Investments;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using static Elysian.Tests.Briefings.BriefingKit;

namespace Elysian.Tests.Briefings
{
    /// <summary>
    /// Alerts (Phase 4): a serious 8-K or a big move in a stock the person holds, emailed within the hour by code; the
    /// day's most, one a stock a day, quiet hours, and nothing told twice between an alert and the digest. Made-up
    /// stocks and people only.
    /// </summary>
    public sealed class BriefingAlertTests : IDisposable
    {
        private const string Person = "person-1";
        private const string Address = "pat@example.com";
        private const string AcmeFiling = "000123456727000101";
        private const string BirchFiling = "000123456727000202";

        private readonly BriefingClock clock = new(At(10, 0));
        private readonly TestHost host;
        private readonly QuerySender sender = new();
        private readonly FakePersonScope scope;
        private readonly BriefingEmails emails = new();
        private readonly LineLogger log = new();
        private Func<GetBriefingAlertFactsQuery, BriefingAlertFacts> alertFacts;
        private Func<GetBriefingFactsQuery, BriefingFacts> digestFacts;

        public BriefingAlertTests()
        {
            host = new TestHost(clock: clock);
            scope = new FakePersonScope(sender);
            alertFacts = q => AlertFacts(q.Today, clock.Now);
            digestFacts = q => Facts(Portfolio(), q.Today);
            sender.Answer<GetBriefingAlertFactsQuery, BriefingAlertFacts>(q => alertFacts(q));
            sender.Answer<GetBriefingFactsQuery, BriefingFacts>(q => digestFacts(q));
        }

        public void Dispose() => host.Dispose();

        /// <summary>A time on a New York day (EST, UTC-5), in UTC</summary>
        private static DateTimeOffset At(int hour, int minute, DateOnly? day = null) =>
            new DateTimeOffset((day ?? Tuesday).ToDateTime(new TimeOnly(hour, minute)), TimeSpan.FromHours(-5)).ToUniversalTime();

        private static CompanyFiling EightK(string accession, DateOnly filed, DateTimeOffset? accepted, params string[] items) =>
            new("8-K", filed, items, $"https://www.sec.gov/Archives/edgar/data/1234567/{accession}/example-8k.htm", accepted);

        /// <summary>The market open, ACMT and BRCH held and priced at <paramref name="pricedAt"/>, SPY down 0.2%</summary>
        private static InvestmentsModel Open(DateTimeOffset pricedAt, decimal acme = -1.2m, decimal birch = 0.4m, decimal spy = -0.2m) => new()
        {
            Market = BriefingKit.Open(Tuesday),
            PricesAsOf = pricedAt,
            Holdings =
            [
                Held("ACMT", "Acme Tools Inc.", 100, 50m, 30m, acme) with { PriceAsOf = pricedAt },
                Held("BRCH", "Birch Foods Co.", 200, 20m, 20m, birch) with { PriceAsOf = pricedAt },
            ],
            Watch = [Watched("CDRW", "Cedarwood Labs", 12m, 15m)],
            Totals = new InvestmentTotalsModel { SpyChangePercent = spy },
        };

        private static BriefingAlertFacts AlertFacts(DateOnly today, DateTimeOffset now, InvestmentsModel? investments = null,
            Dictionary<string, IReadOnlyList<CompanyFiling>>? filings = null, Dictionary<string, IReadOnlyList<InsiderTrade>>? insiders = null,
            IReadOnlySet<string>? splitToday = null) => new()
        {
            Today = today,
            GatheredAt = now,
            Investments = investments ?? Open(now),
            SplitToday = splitToday ?? new HashSet<string>(),
            Filings = filings ?? [],
            Insiders = insiders ?? [],
        };

        private static readonly AlertRules Defaults = new(BriefingAlertKinds.Default, 3, new TimeOnly(21, 0), new TimeOnly(7, 0));
        private static readonly IReadOnlySet<string> NothingSkipped = new HashSet<string>();

        private async Task<BriefingSettings> PersonAsync(bool emailOn = true, int perDay = 3, string kinds = "filings,moves", int quietTo = 7,
            string? confirmed = Address)
        {
            var user = TestHost.User(1, Person, "pat");
            user.Email = Address;
            host.Context.Users.Add(user);
            var settings = new BriefingSettings
            {
                UserId = Person,
                On = true,
                EmailOn = emailOn,
                ConfirmedEmail = confirmed,
                Sections = BriefingSections.Join(BriefingSections.Default),
                AlertsOn = true,
                AlertKinds = kinds,
                AlertsPerDay = perDay,
                QuietTo = new TimeOnly(quietTo, 0),
            };
            host.Context.BriefingSettings.Add(settings);
            await host.Context.SaveChangesAsync();
            return settings;
        }

        private SendDueBriefingsCommandHandler Sweep()
        {
            var settings = new FixedTenantSettings<BriefingsSettings>(new BriefingsSettings
            {
                FromEmailAddress = "Example <briefings@example.com>",
                SiteUrl = "https://example.com",
            });
            var builder = new BriefingBuilder(host.Context, settings);
            return new SendDueBriefingsCommandHandler(host.Context, builder, scope, emails, Options.Create(new BriefingsSettings { Tenants = ["test"] }),
                host.TenantAccessor, clock, new Logger<SendDueBriefingsCommandHandler>(new LoggerFactory([log])));
        }

        private async Task<string> RunAsync(DateTimeOffset at)
        {
            clock.Now = at;
            return await Sweep().Handle(new SendDueBriefingsCommand(), default);
        }

        private Task<List<Briefing>> AlertsAsync() =>
            host.Context.Briefings.AsNoTracking().Where(b => b.Kind == BriefingKinds.Alert).OrderBy(b => b.CreatedAt).ToListAsync();

        // ---- Finding

        [Fact]
        public void A_serious_8k_in_a_held_stock_is_an_alert_that_says_when_EDGAR_took_it()
        {
            var now = At(14, 30);
            var facts = AlertFacts(Tuesday, now, filings: new() { ["ACMT"] = [EightK(AcmeFiling, Tuesday, At(14, 14), "1.03", "9.01")] });

            var line = Assert.Single(BriefingAlerts.Find(facts, Defaults, now, now - BriefingAlerts.OnTime, NothingTold, NothingSkipped));

            Assert.Equal("ACMT", line.Symbol);
            Assert.Equal($"8k:{AcmeFiling}", line.Line.Key);
            Assert.Equal("Filed an 8-K at 2:14 PM ET saying it went into bankruptcy or receivership (item 1.03).", line.Line.Text);
            Assert.Equal(At(14, 14), line.At);
        }

        [Fact]
        public void A_routine_or_amended_8k_an_old_one_or_one_in_a_watched_stock_isnt_an_alert()
        {
            var now = At(14, 30);
            var facts = AlertFacts(Tuesday, now, filings: new()
            {
                // Notable, not serious
                ["ACMT"] = [EightK(AcmeFiling, Tuesday, At(14, 10), "5.02")],
                // Serious, but accepted before the hour
                ["BRCH"] = [EightK(BirchFiling, Tuesday, At(13, 0), "4.02"), EightK("000123456727000303", Tuesday, At(14, 5), "1.03") with { Form = "8-K/A" }],
                // Serious, but only watched
                ["CDRW"] = [EightK("000123456727000404", Tuesday, At(14, 20), "1.05")],
            });

            Assert.Empty(BriefingAlerts.Find(facts, Defaults, now, now - BriefingAlerts.OnTime, NothingTold, NothingSkipped));
        }

        [Fact]
        public void An_8k_told_in_either_the_digest_or_an_alert_isnt_told_again_in_the_other()
        {
            var now = At(14, 30);
            var filing = EightK(AcmeFiling, Tuesday, At(14, 14), "1.03");
            var alert = Assert.Single(BriefingAlerts.Find(AlertFacts(Tuesday, now, filings: new() { ["ACMT"] = [filing] }), Defaults, now,
                now - BriefingAlerts.OnTime, NothingTold, NothingSkipped));

            // Told by the alert: Wednesday's digest has the same filing and leaves it out
            var digest = Facts(Portfolio(), Tuesday.AddDays(1)) with
            {
                Filings = new FilingListModel { Items = [Filing("ACMT", Tuesday, "1.03", "went into bankruptcy or receivership", accession: AcmeFiling)] },
            };
            var told = Told((alert.Line.Key, alert.Line.Hash, Tuesday));
            Assert.DoesNotContain(BriefingEvents.Find(digest, Rules(), Tuesday, told), l => l.Line.Kind == BriefingEventKinds.Filing);

            // Told by a digest: no alert
            var digestLine = BriefingEvents.Find(digest, Rules(), Tuesday, NothingTold).Single(l => l.Line.Kind == BriefingEventKinds.Filing);
            Assert.Equal(alert.Line.Key, digestLine.Line.Key);
            Assert.Equal(alert.Line.Hash, digestLine.Line.Hash);
            Assert.Empty(BriefingAlerts.Find(AlertFacts(Tuesday, now, filings: new() { ["ACMT"] = [filing] }), Defaults, now, now - BriefingAlerts.OnTime,
                Told((digestLine.Line.Key, digestLine.Line.Hash, Tuesday)), NothingSkipped));
        }

        [Theory]
        // Down 11.2% with SPY down 0.2%: an alert
        [InlineData(-11.2, -0.2, true)]
        // Up 8% exactly, SPY flat: an alert
        [InlineData(8.0, 0.0, true)]
        // Under 8%
        [InlineData(-7.9, -0.1, false)]
        // 9% on a day SPY fell 3.5%: not more than three times the market
        [InlineData(-9.0, -3.5, false)]
        public void A_move_is_8_percent_or_more_and_more_than_three_times_SPYs(double move, double spy, bool alerted)
        {
            var now = At(14, 30);
            var facts = AlertFacts(Tuesday, now, investments: Open(now.AddMinutes(-2), acme: (decimal)move, spy: (decimal)spy));

            var lines = BriefingAlerts.Find(facts, Defaults, now, now - BriefingAlerts.OnTime, NothingTold, NothingSkipped);

            Assert.Equal(alerted, lines.Count == 1);
            if (alerted)
            {
                Assert.Equal(BriefingAlerts.IntradayKey("ACMT", Tuesday), lines[0].Line.Key);
                Assert.StartsWith("At 2:28 PM ET it was ", lines[0].Line.Text);
                Assert.Equal("Finnhub quote, 2:28 PM ET.", lines[0].Line.Source);
            }
        }

        [Fact]
        public void A_move_isnt_an_alert_when_the_market_is_shut_the_price_is_old_the_stock_split_or_it_was_alerted_today()
        {
            var now = At(14, 30);
            BriefingAlertFacts Moved(DateTimeOffset pricedAt, bool open = true, IReadOnlySet<string>? split = null) =>
                AlertFacts(Tuesday, now, investments: Open(pricedAt, acme: -12m) with { Market = open ? BriefingKit.Open(Tuesday) : Closed(Tuesday) },
                    splitToday: split);
            List<AlertLine> Find(BriefingAlertFacts facts, IReadOnlyDictionary<string, ToldEvent>? told = null) =>
                BriefingAlerts.Find(facts, Defaults, now, now - BriefingAlerts.OnTime, told ?? NothingTold, NothingSkipped);

            Assert.Single(Find(Moved(now)));
            Assert.Empty(Find(Moved(now, open: false)));
            Assert.Empty(Find(Moved(now - BriefingAlerts.QuoteFreshFor - TimeSpan.FromMinutes(1))));
            Assert.Empty(Find(Moved(now, split: new HashSet<string> { "ACMT" })));
            Assert.Empty(Find(Moved(now), Told((BriefingAlerts.IntradayKey("ACMT", Tuesday), "any", Tuesday))));
        }

        [Fact]
        public void Kinds_turned_off_and_stocks_left_out_on_the_page_arent_alerted()
        {
            var now = At(14, 30);
            var facts = AlertFacts(Tuesday, now, investments: Open(now, acme: -12m),
                filings: new() { ["BRCH"] = [EightK(BirchFiling, Tuesday, At(14, 14), "1.03")] });

            var filingsOnly = Defaults with { Kinds = [BriefingAlertKinds.Filings] };
            Assert.Equal(["BRCH"], BriefingAlerts.Find(facts, filingsOnly, now, now.AddHours(-1), NothingTold, NothingSkipped).Select(l => l.Symbol));

            var muted = Defaults with { Muted = new HashSet<string> { BriefingMutes.Key(BriefingSections.Moves, "ACMT") } };
            Assert.Equal(["BRCH"], BriefingAlerts.Find(facts, muted, now, now.AddHours(-1), NothingTold, NothingSkipped).Select(l => l.Symbol));
        }

        [Fact]
        public void Several_insiders_buying_is_an_alert_only_when_its_kind_is_on()
        {
            var now = At(14, 30);
            var insiders = new Dictionary<string, IReadOnlyList<InsiderTrade>>
            {
                ["BRCH"] = [Purchase("Lee Rivera", Monday, 1_000, 20m, filed: Tuesday), Purchase("Sam Okafor", Monday.AddDays(-3), 500, 19m, filed: Monday)],
            };
            var facts = AlertFacts(Tuesday, now, insiders: insiders);

            Assert.Empty(BriefingAlerts.Find(facts, Defaults, now, now.AddHours(-1), NothingTold, NothingSkipped));
            var line = Assert.Single(BriefingAlerts.Find(facts, Defaults with { Kinds = [.. BriefingAlertKinds.All] }, now, now.AddHours(-1), NothingTold,
                NothingSkipped));
            Assert.Equal(BriefingEventKinds.InsidersSeveral, line.Line.Kind);
        }

        // ---- Quiet hours and the window

        [Theory]
        [InlineData(21, 0, true)]
        [InlineData(23, 59, true)]
        [InlineData(3, 0, true)]
        [InlineData(6, 59, true)]
        [InlineData(7, 0, false)]
        [InlineData(14, 0, false)]
        [InlineData(20, 59, false)]
        public void Quiet_hours_run_across_midnight(int hour, int minute, bool quiet) =>
            Assert.Equal(quiet, BriefingAlerts.IsQuiet(new TimeOnly(hour, minute), new TimeOnly(21, 0), new TimeOnly(7, 0)));

        [Fact]
        public void Right_after_quiet_hours_the_window_goes_back_to_their_start_only_when_no_digest_is_coming()
        {
            var now = At(7, 15);

            Assert.Equal(now - BriefingAlerts.OnTime, BriefingAlerts.Since(now, Defaults, digestComing: true));
            // 9 PM Monday in New York
            Assert.Equal(At(21, 0, Monday), BriefingAlerts.Since(now, Defaults, digestComing: false));
            // More than an hour after they ended: an hour back
            Assert.Equal(At(8, 30) - BriefingAlerts.OnTime, BriefingAlerts.Since(At(8, 30), Defaults, digestComing: false));
        }

        [Fact]
        public void The_check_is_once_a_quarter_hour_in_New_York()
        {
            var (start, period) = BriefingAlerts.Slot(At(14, 29));

            Assert.Equal(At(14, 15), start);
            Assert.Equal("2027-01-12T14:15", period);
        }

        // ---- What it says

        [Fact]
        public void Subjects_and_previews_say_what_happened_never_which_stock()
        {
            var now = At(14, 30);
            var facts = AlertFacts(Tuesday, now, investments: Open(now, acme: -11.2m),
                filings: new() { ["ACMT"] = [EightK(AcmeFiling, Tuesday, At(14, 14), "1.03")], ["BRCH"] = [EightK(BirchFiling, Tuesday, At(14, 20), "4.02")] });
            var all = BriefingAlerts.Find(facts, Defaults, now, now.AddHours(-1), NothingTold, NothingSkipped);

            var one = BriefingAlerts.Compose(facts, [.. all.Where(l => l.Symbol == "ACMT" && l.Line.Kind == BriefingEventKinds.Filing)], Defaults, now.AddHours(-1), now, 1);
            Assert.Equal("Alert · a serious filing in a stock you hold", one.Subject);
            Assert.Equal("A serious filing today.", one.Preview);
            Assert.Empty(one.Notes);

            var two = BriefingAlerts.Compose(facts, [.. all.Where(l => l.Symbol == "ACMT")], Defaults, now.AddHours(-1), now, 1);
            Assert.Equal("Alert · 2 things in a stock you hold", two.Subject);
            Assert.Equal("A serious filing and a large move, both today.", two.Preview);
            Assert.Equal([BriefingAlerts.SameDayLine], two.Notes);
            Assert.Equal("Acme Tools Inc., ACMT", Assert.Single(two.Items).Heading);
            Assert.Equal("you hold it, 30% of your portfolio", two.Items[0].Relation);
            // In the order they happened
            Assert.Equal([BriefingEventKinds.Filing, BriefingEventKinds.IntradayMove], two.Items[0].Lines.Select(l => l.Kind));
            Assert.Contains(two.Items[0].Links, l => l.Label == "The 8-K on sec.gov");

            var three = BriefingAlerts.Compose(facts, all, Defaults, now.AddHours(-1), now, 2);
            Assert.Equal("Alert · 3 things in 2 stocks you hold", three.Subject);
            Assert.Equal("This is alert 2 of your 3 a day.", System.Text.RegularExpressions.Regex.Match(three.Why!, "This is alert [^.]*\\.").Value);

            foreach (var content in new[] { one, two, three })
            {
                Assert.DoesNotContain("ACMT", content.Subject + content.Preview);
                Assert.DoesNotContain("Acme", content.Subject + content.Preview);
                Assert.DoesNotContain("BRCH", content.Subject + content.Preview);
            }
        }

        // ---- The sweep

        [Fact]
        public async Task An_alert_is_emailed_at_the_check_that_finds_it_once_and_what_it_told_is_kept()
        {
            await PersonAsync();
            var filings = new Dictionary<string, IReadOnlyList<CompanyFiling>> { ["ACMT"] = [EightK(AcmeFiling, Tuesday, At(14, 14), "1.03")] };
            alertFacts = q => AlertFacts(q.Today, clock.Now, filings: filings);

            await RunAsync(At(14, 16));
            await RunAsync(At(14, 21));
            await RunAsync(At(14, 31));

            var email = Assert.Single(emails.Sent);
            var alert = Assert.Single(await AlertsAsync());
            Assert.Equal(BriefingStates.Sent, alert.State);
            Assert.Equal("2027-01-12T14:15", alert.Period);
            Assert.Equal(Address, email.To);
            Assert.Equal("Alert · a serious filing in a stock you hold", email.Subject);
            Assert.Contains("Filed an 8-K at 2:14 PM ET saying it went into bankruptcy or receivership (item 1.03).", email.TextBody);
            Assert.Contains("Facts, not advice.", email.TextBody);
            Assert.Contains("Alert settings: https://example.com/markets/briefings#alerts", email.TextBody);
            Assert.Contains("Stop alerts: https://example.com/briefings/stop#t.", email.TextBody);
            Assert.StartsWith("<https://example.com/api/briefings/stop/", email.Headers!["List-Unsubscribe"]);
            Assert.Equal(BriefingKinds.Alert, (await host.Context.BriefingStopTokens.SingleAsync()).Kind);
            Assert.Equal(BriefingSendTold(), (await host.Context.BriefingSent.SingleAsync()).EventKey);
            Assert.Equal([Person, Person], scope.Subjects);
            // The log has counts only
            Assert.DoesNotContain(log.Lines, l => l.Contains("ACMT") || l.Contains("Acme") || l.Contains(Address));

            static string BriefingSendTold() => $"8k:{AcmeFiling}";
        }

        [Fact]
        public async Task The_days_most_are_emailed_and_the_rest_held_on_the_page_for_the_next_digest_to_note()
        {
            await PersonAsync(perDay: 1);
            var filings = new Dictionary<string, IReadOnlyList<CompanyFiling>> { ["ACMT"] = [EightK(AcmeFiling, Tuesday, At(10, 5), "1.03")] };
            alertFacts = q => AlertFacts(q.Today, clock.Now, filings: filings);
            await RunAsync(At(10, 6));

            filings["BRCH"] = [EightK(BirchFiling, Tuesday, At(10, 20), "4.02")];
            await RunAsync(At(10, 21));

            Assert.Single(emails.Sent);
            var alerts = await AlertsAsync();
            Assert.Equal([BriefingStates.Sent, BriefingStates.Skipped], alerts.Select(a => a.State));
            Assert.Equal(BriefingReasons.AlertCap, alerts[1].Reason);
            Assert.Equal("2027-01-12T10:15h", alerts[1].Period);
            var held = BriefingBuilder.Deserialize(alerts[1].Content)!;
            Assert.Equal("Not emailed: you'd had your 1 alert for today. Your next digest notes it.", held.HeldLine);
            // What it held is still to be told
            Assert.DoesNotContain(host.Context.BriefingSent, s => s.EventKey == $"8k:{BirchFiling}");

            // Wednesday's digest tells the held filing, and says an alert was held
            var wednesday = Tuesday.AddDays(1);
            digestFacts = q => Facts(Portfolio(), q.Today) with
            {
                Filings = new FilingListModel
                {
                    Items =
                    [
                        Filing("ACMT", Tuesday, "1.03", "went into bankruptcy or receivership", accession: AcmeFiling),
                        Filing("BRCH", Tuesday, "4.02", "said its earlier results can't be relied on", accession: BirchFiling),
                    ],
                },
            };
            await RunAsync(At(7, 1, wednesday));
            var digest = await host.Context.Briefings.AsNoTracking().SingleAsync(b => b.Kind == BriefingKinds.Digest);
            var content = BriefingBuilder.Deserialize(digest.Content)!;
            var filed = content.Items.SelectMany(i => i.Lines).Where(l => l.Kind == BriefingEventKinds.Filing).Select(l => l.Key).ToList();
            Assert.Equal([$"8k:{BirchFiling}"], filed);
            Assert.Contains("1 alert was held back since your last digest (the day's most were sent). It's on the Briefings page.", content.Notes);
        }

        [Fact]
        public async Task A_second_alert_about_a_stock_the_same_day_is_held()
        {
            await PersonAsync();
            var filings = new Dictionary<string, IReadOnlyList<CompanyFiling>> { ["ACMT"] = [EightK(AcmeFiling, Tuesday, At(10, 5), "1.03")] };
            var move = -1m;
            alertFacts = q => AlertFacts(q.Today, clock.Now, investments: Open(clock.Now, acme: move), filings: filings);
            await RunAsync(At(10, 6));

            move = -12m;
            await RunAsync(At(10, 21));

            Assert.Single(emails.Sent);
            var alerts = await AlertsAsync();
            Assert.Equal(BriefingReasons.SameStock, alerts[1].Reason);
            Assert.StartsWith("Not emailed: you'd already had an alert about ACMT today.", BriefingBuilder.Deserialize(alerts[1].Content)!.HeldLine);

            // Once a stock a day: a later check doesn't hold it again
            await RunAsync(At(10, 36));
            Assert.Equal(2, (await AlertsAsync()).Count);
        }

        [Fact]
        public async Task Nothing_is_checked_in_quiet_hours_and_after_them_what_happened_comes_once()
        {
            await PersonAsync(emailOn: false);
            var filings = new Dictionary<string, IReadOnlyList<CompanyFiling>> { ["ACMT"] = [EightK(AcmeFiling, Tuesday, At(6, 10), "1.03")] };
            alertFacts = q => AlertFacts(q.Today, clock.Now, investments: Open(clock.Now) with { Market = Closed(Monday) }, filings: filings);
            // The digest is for the page only: it has the 8-K too, and doesn't stop the alert
            digestFacts = q => Facts(Portfolio(), q.Today) with
            {
                Filings = new FilingListModel { Items = [Filing("ACMT", Tuesday, "1.03", "went into bankruptcy or receivership", accession: AcmeFiling)] },
            };

            await RunAsync(At(6, 31));
            Assert.Empty(await AlertsAsync());
            Assert.Null((await host.Context.BriefingSettings.AsNoTracking().SingleAsync()).AlertsCheckedAt);

            // No emailed digest today: the first check after quiet hours sends what happened in them
            await RunAsync(At(7, 1));
            Assert.Equal("Alert · a serious filing in a stock you hold", Assert.Single(emails.Sent).Subject);
            Assert.False((await host.Context.Briefings.AsNoTracking().SingleAsync(b => b.Kind == BriefingKinds.Digest)).ToEmail);
        }

        [Fact]
        public async Task With_an_emailed_digest_coming_what_happened_in_quiet_hours_waits_for_it()
        {
            await PersonAsync(emailOn: true);
            var filings = new Dictionary<string, IReadOnlyList<CompanyFiling>> { ["ACMT"] = [EightK(AcmeFiling, Tuesday, At(5, 10), "1.03")] };
            alertFacts = q => AlertFacts(q.Today, clock.Now, investments: Open(clock.Now) with { Market = Closed(Monday) }, filings: filings);

            await RunAsync(At(7, 1));

            Assert.Empty(await AlertsAsync());
        }

        [Fact]
        public async Task An_8k_in_a_digest_thats_built_and_waiting_isnt_alerted()
        {
            // Quiet hours end at 6, the digest is built at 7:01 for 7:30, and the 8-K came at 6:40
            await PersonAsync(quietTo: 6);
            alertFacts = q => AlertFacts(q.Today, clock.Now, investments: Open(clock.Now) with { Market = Closed(Monday) },
                filings: new() { ["ACMT"] = [EightK(AcmeFiling, Tuesday, At(6, 40), "1.03")] });
            digestFacts = q => Facts(Portfolio(), q.Today) with
            {
                Filings = new FilingListModel { Items = [Filing("ACMT", Tuesday, "1.03", "went into bankruptcy or receivership", accession: AcmeFiling)] },
            };

            await RunAsync(At(7, 1));

            Assert.Empty(await AlertsAsync());
            Assert.Equal(BriefingStates.Ready, (await host.Context.Briefings.AsNoTracking().SingleAsync()).State);
        }

        [Fact]
        public async Task An_alert_that_couldnt_be_sent_leaves_what_it_said_for_the_digest()
        {
            await PersonAsync();
            alertFacts = q => AlertFacts(q.Today, clock.Now, filings: new() { ["ACMT"] = [EightK(AcmeFiling, Tuesday, At(10, 5), "1.03")] });
            emails.Failures = 10;

            await RunAsync(At(10, 6));
            await RunAsync(At(10, 11));
            await RunAsync(At(10, 16));
            await RunAsync(At(11, 30));

            var alert = (await AlertsAsync())[0];
            Assert.Equal(BriefingStates.Unknown, alert.State);
            Assert.Empty(host.Context.BriefingSent);
            Assert.DoesNotContain(log.Lines, l => l.Contains("ACMT"));
        }

        [Fact]
        public async Task Alerts_turned_off_after_one_was_made_arent_sent()
        {
            var person = await PersonAsync();
            alertFacts = q => AlertFacts(q.Today, clock.Now, filings: new() { ["ACMT"] = [EightK(AcmeFiling, Tuesday, At(10, 5), "1.03")] });
            emails.Failures = 1;
            await RunAsync(At(10, 6));

            person.AlertsOn = false;
            await host.Context.SaveChangesAsync();
            await RunAsync(At(10, 30));

            Assert.Empty(emails.Sent);
            Assert.Equal(BriefingStates.Unknown, (await AlertsAsync())[0].State);
        }

        // ---- Settings and stop links

        private void SignIn() => host.ClaimsPrincipalAccessor.Principal = TestHost.Principal(Person, "pat");

        private BriefingPages Pages() =>
            new(host.Context, host.ClaimsPrincipalAccessor,
                new BriefingBuilder(host.Context, new FixedTenantSettings<BriefingsSettings>(new BriefingsSettings
                {
                    FromEmailAddress = "Example <briefings@example.com>",
                    SiteUrl = "https://example.com",
                })),
                Options.Create(new BriefingsSettings { Tenants = ["test"] }), host.TenantAccessor, clock);

        [Fact]
        public async Task Alerts_need_a_confirmed_address_and_their_choices_are_checked()
        {
            SignIn();
            var user = TestHost.User(1, Person, "pat");
            user.Email = Address;
            host.Context.Users.Add(user);
            await host.Context.SaveChangesAsync();
            Task<BriefingSettingsModel> Save(SaveBriefingSettingsCommand command) => new SaveBriefingSettingsCommandHandler(host.Context, Pages(), clock).Handle(command, default);

            var off = await Save(new SaveBriefingSettingsCommand(On: true));
            Assert.False(off.AlertsOn);
            Assert.Equal(BriefingAlertKinds.Default, off.AlertKinds);
            Assert.Equal(("21:00", "07:00", 3), (off.QuietFrom, off.QuietTo, off.AlertsPerDay));

            var refused = await Assert.ThrowsAsync<ConflictException>(() => Save(new SaveBriefingSettingsCommand(AlertsOn: true)));
            Assert.Equal(SaveBriefingSettingsCommandHandler.AlertsNeedAddress, refused.Message);

            var row = await host.Context.BriefingSettings.SingleAsync();
            row.ConfirmedEmail = Address;
            await host.Context.SaveChangesAsync();
            var on = await Save(new SaveBriefingSettingsCommand(AlertsOn: true, AlertKinds: [BriefingAlertKinds.Insiders, BriefingAlertKinds.Filings],
                AlertsPerDay: 5, QuietFrom: "22:00", QuietTo: "06:00"));
            Assert.True(on.AlertsOn);
            Assert.Equal([BriefingAlertKinds.Filings, BriefingAlertKinds.Insiders], on.AlertKinds);
            Assert.Equal(("22:00", "06:00", 5), (on.QuietFrom, on.QuietTo, on.AlertsPerDay));

            var validator = new SaveBriefingSettingsCommandValidator();
            Assert.True(validator.Validate(new SaveBriefingSettingsCommand(AlertKinds: ["moves"], AlertsPerDay: 1, QuietFrom: "18:00", QuietTo: "09:00")).IsValid);
            Assert.False(validator.Validate(new SaveBriefingSettingsCommand(AlertKinds: [])).IsValid);
            Assert.False(validator.Validate(new SaveBriefingSettingsCommand(AlertKinds: ["rumors"])).IsValid);
            Assert.False(validator.Validate(new SaveBriefingSettingsCommand(AlertsPerDay: 6)).IsValid);
            Assert.False(validator.Validate(new SaveBriefingSettingsCommand(QuietFrom: "17:00")).IsValid);
            Assert.False(validator.Validate(new SaveBriefingSettingsCommand(QuietTo: "07:30")).IsValid);
        }

        [Fact]
        public async Task An_alerts_stop_link_stops_alerts_and_a_digests_stops_only_the_digests_email()
        {
            await PersonAsync();
            string Token(string kind)
            {
                var token = BriefingTokens.NewStopToken();
                host.Context.BriefingStopTokens.Add(new BriefingStopToken { UserId = Person, TokenHash = BriefingTokens.HashStopToken(token), Kind = kind, CreatedAt = clock.Now });
                return token;
            }
            var alertToken = Token(BriefingKinds.Alert);
            var digestToken = Token(BriefingKinds.Digest);
            await host.Context.SaveChangesAsync();

            Assert.False((await new CheckBriefingStopQueryHandler(host.Context).Handle(new CheckBriefingStopQuery(alertToken), default)).Stopped);
            var stopped = await new StopBriefingsCommandHandler(host.Context, clock).Handle(new StopBriefingsCommand(alertToken), default);
            Assert.Equal(BriefingKinds.Alert, stopped.Kind);
            var row = await host.Context.BriefingSettings.AsNoTracking().SingleAsync();
            Assert.False(row.AlertsOn);
            Assert.True(row.EmailOn);
            Assert.True((await new CheckBriefingStopQueryHandler(host.Context).Handle(new CheckBriefingStopQuery(alertToken), default)).Stopped);
            Assert.False((await new CheckBriefingStopQueryHandler(host.Context).Handle(new CheckBriefingStopQuery(digestToken), default)).Stopped);

            var tracked = await host.Context.BriefingSettings.SingleAsync();
            tracked.AlertsOn = true;
            await host.Context.SaveChangesAsync();
            await new StopBriefingsCommandHandler(host.Context, clock).Handle(new StopBriefingsCommand(digestToken), default);
            row = await host.Context.BriefingSettings.AsNoTracking().SingleAsync();
            Assert.True(row.AlertsOn);
            Assert.False(row.EmailOn);
        }

        [Fact]
        public async Task An_alerts_page_lists_the_others_that_day()
        {
            await PersonAsync(perDay: 1);
            var filings = new Dictionary<string, IReadOnlyList<CompanyFiling>> { ["ACMT"] = [EightK(AcmeFiling, Tuesday, At(10, 5), "1.03")] };
            alertFacts = q => AlertFacts(q.Today, clock.Now, filings: filings);
            await RunAsync(At(10, 6));
            filings["BRCH"] = [EightK(BirchFiling, Tuesday, At(10, 20), "4.02")];
            await RunAsync(At(10, 21));
            var alerts = await AlertsAsync();

            SignIn();
            var page = await new GetBriefingQueryHandler(host.Context, host.ClaimsPrincipalAccessor, sender).Handle(new GetBriefingQuery(alerts[0].PublicId), default);

            Assert.Equal(BriefingKinds.Alert, page.Content.Kind);
            var other = Assert.Single(page.SameDay);
            Assert.Equal(alerts[1].PublicId, other.Id);
        }
    }
}
