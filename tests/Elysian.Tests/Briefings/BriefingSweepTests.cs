using Elysian.Application.Features.Briefings;
using Elysian.Application.Features.Briefings.Commands;
using Elysian.Application.Features.Briefings.Models;
using Elysian.Application.Features.Briefings.Queries;
using Elysian.Application.Features.Investments.Models;
using Elysian.Domain.Data;
using Elysian.Infrastructure.Assistant;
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
    public sealed class BriefingSweepTests : IDisposable
    {
        private const string Person = "person-1";
        private const string Address = "pat@example.com";

        /// <summary>7:01 AM in New York on the Tuesday: the sweep that builds the 7:30 digest</summary>
        private static readonly DateTimeOffset BuildTime = TuesdayDue.AddMinutes(-29);
        private static readonly DateTimeOffset SendTime = TuesdayDue.AddMinutes(1);

        private readonly BriefingClock clock = new(BuildTime);
        private readonly TestHost host;
        private readonly QuerySender sender = new();
        private readonly FakePersonScope scope;
        private readonly BriefingEmails emails = new();
        private readonly LineLogger log = new();
        private Func<GetBriefingFactsQuery, BriefingFacts> facts;

        public BriefingSweepTests()
        {
            host = new TestHost(clock: clock);
            scope = new FakePersonScope(sender);
            facts = q => Busy(q.Today);
            sender.Answer<GetBriefingFactsQuery, BriefingFacts>(q => facts(q));
        }

        public void Dispose() => host.Dispose();

        /// <summary>A serious 8-K filed on the digest's own day, a held stock's big move, and CPI</summary>
        private static BriefingFacts Busy(DateOnly today) => Facts(Portfolio(alerts: [new("ACMT", AlertKinds.BigMove, true, 50m, -4.2m, null, null, null)]), today) with
        {
            Filings = new FilingListModel { Items = [Filing("BRCH", Tuesday, "1.03", "went into bankruptcy or receivership")] },
            Economy = new EconomyModel { Inflation = new InflationModel(2.9m, new DateOnly(2026, 12, 1), Monday, 3.1m) },
        };

        private async Task<BriefingSettings> PersonAsync(bool emailOn = true, string? confirmed = Address)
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
            };
            host.Context.BriefingSettings.Add(settings);
            await host.Context.SaveChangesAsync();
            return settings;
        }

        /// <summary>The model that writes the digest's short text; with none, code writes everything</summary>
        private IAssistantModel? writing;

        private SendDueBriefingsCommandHandler Sweep(string tenant = "test", string? sender = "Example <briefings@example.com>")
        {
            var settings = new FixedTenantSettings<BriefingsSettings>(new BriefingsSettings
            {
                FromEmailAddress = sender,
                SiteUrl = "https://example.com",
            });
            var writer = writing == null ? null : new BriefingWriter(host.Context, writing, settings, clock, new Logger<BriefingWriter>(new LoggerFactory([log])));
            var builder = new BriefingBuilder(host.Context, settings, writer);
            return new SendDueBriefingsCommandHandler(host.Context, builder, scope, emails, Options.Create(new BriefingsSettings { Tenants = [tenant] }),
                host.TenantAccessor, clock, new Logger<SendDueBriefingsCommandHandler>(new LoggerFactory([log])));
        }

        private async Task RunAsync(DateTimeOffset at)
        {
            clock.Now = at;
            await Sweep().Handle(new SendDueBriefingsCommand(), default);
        }

        private Task<Briefing> RowAsync(DateOnly day) =>
            host.Context.Briefings.AsNoTracking().SingleAsync(b => b.Kind == BriefingKinds.Digest && b.Period == day.ToString("yyyy-MM-dd"));

        [Fact]
        public async Task Built_half_an_hour_early_as_the_person_and_emailed_once_at_its_time()
        {
            await PersonAsync();

            await RunAsync(BuildTime.AddMinutes(-5));
            Assert.Empty(host.Context.Briefings);

            await RunAsync(BuildTime);
            var built = await RowAsync(Tuesday);
            Assert.Equal(BriefingStates.Ready, built.State);
            Assert.True(built.ToEmail);
            Assert.Equal([Person], scope.Subjects);
            Assert.Empty(emails.Sent);

            await RunAsync(SendTime);
            await RunAsync(SendTime.AddMinutes(5));
            await RunAsync(SendTime.AddMinutes(10));

            var email = Assert.Single(emails.Sent);
            var sent = await RowAsync(Tuesday);
            Assert.Equal(BriefingStates.Sent, sent.State);
            Assert.Equal(Address, email.To);
            Assert.Equal("Example <briefings@example.com>", email.From);
            Assert.Equal($"briefing-{sent.PublicId}", email.IdempotencyKey);
            Assert.Equal("Market briefing · Tue, Jan 12 · 3 updates", email.Subject);
            Assert.StartsWith("<https://example.com/api/briefings/stop/", email.Headers!["List-Unsubscribe"]);
            Assert.Equal(1, await host.Context.BriefingStopTokens.CountAsync());
            // The 8-K, the move, being over the limit, and CPI
            Assert.Equal(4, await host.Context.BriefingSent.CountAsync());
        }

        [Fact]
        public async Task With_the_writer_on_the_assistants_version_is_emailed_and_the_cost_ledger_is_kept_as_long_as_the_briefings()
        {
            await PersonAsync();
            BriefingUsage Used(int daysAgo) => new()
            {
                UserId = Person,
                Kind = BriefingKinds.Digest,
                Model = "claude-opus-5-5",
                PromptVersion = BriefingWriter.PromptVersion,
                Outcome = BriefingUsageOutcomes.Written,
                Cost = 0.02m,
                CreatedAt = BuildTime.AddDays(-daysAgo),
            };
            host.Context.BriefingUsage.AddRange(Used(SendDueBriefingsCommandHandler.KeepBriefingDays + 1), Used(7));
            await host.Context.SaveChangesAsync();
            writing = new FakeAssistantModel();

            await RunAsync(BuildTime);
            await RunAsync(SendTime);

            var email = Assert.Single(emails.Sent);
            Assert.Contains("Sample: updates on ", email.TextBody);
            Assert.Contains(BriefingEmail.WrittenLine, email.TextBody);
            // The subject and what's emailed are code's, whoever wrote the text
            Assert.Equal("Market briefing · Tue, Jan 12 · 3 updates", email.Subject);
            var sent = await RowAsync(Tuesday);
            Assert.Equal(BriefingWriters.Assistant, BriefingBuilder.Deserialize(sent.Content)!.WrittenBy);

            var ledger = await host.Context.BriefingUsage.AsNoTracking().OrderBy(u => u.CreatedAt).ToListAsync();
            Assert.Equal([BuildTime.AddDays(-7), BuildTime], ledger.Select(u => u.CreatedAt));
            Assert.Equal(sent.PublicId, ledger[1].BriefingPublicId);
            Assert.Contains(log.Lines, l => l.StartsWith("Briefing writing: written, 1 call(s)", StringComparison.Ordinal));
        }

        [Fact]
        public async Task A_failed_send_is_tried_again_with_the_same_key_and_never_goes_twice()
        {
            await PersonAsync();
            await RunAsync(BuildTime);
            emails.Failures = 1;

            await RunAsync(SendTime);
            var sending = await RowAsync(Tuesday);
            Assert.Equal(BriefingStates.Sending, sending.State);
            Assert.Equal(1, sending.SendAttempts);

            // Another sweep within a few minutes leaves it to the one sending it
            await RunAsync(SendTime.AddMinutes(2));
            Assert.Equal(1, (await RowAsync(Tuesday)).SendAttempts);

            await RunAsync(SendTime.AddMinutes(5));
            var email = Assert.Single(emails.Sent);
            Assert.Equal($"briefing-{sending.PublicId}", email.IdempotencyKey);
            Assert.Equal(BriefingStates.Sent, (await RowAsync(Tuesday)).State);
            Assert.DoesNotContain(log.Lines, l => l.Contains("provider didn't answer", StringComparison.Ordinal));
        }

        [Fact]
        public async Task A_send_never_confirmed_is_unknown_and_what_it_said_comes_again_next_time()
        {
            await PersonAsync();
            await RunAsync(BuildTime);
            emails.Failures = 100;

            for (var minutes = 1; minutes <= 30; minutes += 5) await RunAsync(TuesdayDue.AddMinutes(minutes));

            var unknown = await RowAsync(Tuesday);
            Assert.Equal(BriefingStates.Unknown, unknown.State);
            Assert.Equal(SendDueBriefingsCommandHandler.MaxSendAttempts, unknown.SendAttempts);
            Assert.Empty(host.Context.BriefingSent);

            // Wednesday's covers from where Tuesday's started, so Tuesday's events are told then
            emails.Failures = 0;
            await RunAsync(BuildTime.AddDays(1));
            await RunAsync(SendTime.AddDays(1));
            var wednesday = await RowAsync(Tuesday.AddDays(1));
            Assert.Equal(BriefingStates.Sent, wednesday.State);
            Assert.Equal(unknown.CoversFrom, wednesday.CoversFrom);
            Assert.Equal(3, wednesday.ItemCount);
        }

        [Fact]
        public async Task Not_sent_by_its_send_by_time_is_late_and_stays_on_the_page()
        {
            await PersonAsync();
            await RunAsync(BuildTime);

            // The host was down from 7:30 until after 9:30
            await RunAsync(new DateTimeOffset(2027, 1, 12, 14, 31, 0, TimeSpan.Zero));

            var late = await RowAsync(Tuesday);
            Assert.Equal(BriefingStates.Late, late.State);
            Assert.Equal(BriefingReasons.TooLate, late.Reason);
            Assert.Empty(emails.Sent);
            Assert.Empty(host.Context.BriefingSent);
        }

        [Fact]
        public async Task Page_only_is_on_the_page_at_its_time_and_counts_as_told()
        {
            await PersonAsync(emailOn: false);

            await RunAsync(BuildTime);
            var built = await RowAsync(Tuesday);
            Assert.False(built.ToEmail);
            Assert.Equal(BriefingReasons.PageOnly, built.Reason);
            Assert.Null(built.HtmlBody);
            Assert.Empty(host.Context.BriefingStopTokens);

            await RunAsync(SendTime);
            Assert.Equal(BriefingStates.OnPage, (await RowAsync(Tuesday)).State);
            Assert.Empty(emails.Sent);
            Assert.Equal(4, await host.Context.BriefingSent.CountAsync());
        }

        [Fact]
        public async Task An_address_not_confirmed_or_changed_since_isnt_emailed()
        {
            var settings = await PersonAsync(confirmed: null);
            await RunAsync(BuildTime);
            Assert.Equal(BriefingReasons.NotConfirmed, (await RowAsync(Tuesday)).Reason);

            // Confirmed for an address that isn't the sign-in address any more
            settings.ConfirmedEmail = "old@example.com";
            await host.Context.SaveChangesAsync();
            facts = q => Busy(q.Today) with { Filings = new FilingListModel { Items = [Filing("BRCH", q.Today, "1.01", "signed a major agreement", accession: "000123456727000099")] } };
            await RunAsync(BuildTime.AddDays(1));
            Assert.Equal(BriefingReasons.AddressChanged, (await RowAsync(Tuesday.AddDays(1))).Reason);

            await RunAsync(SendTime.AddDays(1));
            Assert.Empty(emails.Sent);
        }

        [Fact]
        public async Task Without_a_sender_nothing_is_emailed()
        {
            await PersonAsync();
            clock.Now = BuildTime;
            await Sweep(sender: null).Handle(new SendDueBriefingsCommand(), default);

            Assert.Equal(BriefingReasons.NoSender, (await RowAsync(Tuesday)).Reason);
        }

        [Fact]
        public async Task A_quiet_day_sends_nothing_and_says_so_on_the_page()
        {
            await PersonAsync();
            var underTheLimit = Portfolio() with { Holdings = [Held("ACMT", "Acme Tools Inc.", 100, 50m, 20m), Held("BRCH", "Birch Foods Co.", 200, 20m, 20m)] };
            facts = q => Facts(underTheLimit, q.Today);

            await RunAsync(BuildTime);
            await RunAsync(SendTime);

            var quiet = await RowAsync(Tuesday);
            Assert.Equal(BriefingStates.Skipped, quiet.State);
            Assert.Equal(BriefingReasons.NothingNew, quiet.Reason);
            Assert.Empty(emails.Sent);
        }

        [Fact]
        public async Task Told_events_arent_told_again_the_next_day()
        {
            await PersonAsync();
            await RunAsync(BuildTime);
            await RunAsync(SendTime);
            Assert.Single(emails.Sent);

            // Wednesday: the same 8-K (filed Tuesday) is still in the list; nothing else is new
            facts = q => Facts(today: q.Today) with { Filings = new FilingListModel { Items = [Filing("BRCH", Tuesday, "1.03", "went into bankruptcy or receivership")] } };
            await RunAsync(BuildTime.AddDays(1));
            await RunAsync(SendTime.AddDays(1));

            Assert.Equal(BriefingReasons.NothingNew, (await RowAsync(Tuesday.AddDays(1))).Reason);
            Assert.Single(emails.Sent);
        }

        [Fact]
        public async Task A_corrected_insider_filing_is_kept_beside_the_item_it_corrects()
        {
            await PersonAsync();
            facts = q => Facts(today: q.Today) with { Insiders = new() { ["ACMT"] = [Purchase("Jordan Example", Monday, 5_000, 40m, filed: Tuesday)] } };
            await RunAsync(BuildTime);
            await RunAsync(SendTime);
            var tuesday = await RowAsync(Tuesday);

            // The filing now says 6,000 shares
            facts = q => Facts(today: q.Today) with { Insiders = new() { ["ACMT"] = [Purchase("Jordan Example", Monday, 6_000, 40m, filed: Tuesday)] } };
            await RunAsync(BuildTime.AddDays(1));
            await RunAsync(SendTime.AddDays(1));

            var wednesday = await RowAsync(Tuesday.AddDays(1));
            Assert.Equal(BriefingStates.Sent, wednesday.State);
            var content = BriefingBuilder.Deserialize(wednesday.Content)!;
            Assert.StartsWith("Corrected: an insider bought shares on the open market. Jordan Example bought 6,000 shares", BriefingEmail.Sentences(content.Items[0])[0]);
            var correction = await host.Context.BriefingCorrections.SingleAsync();
            Assert.Equal(tuesday.BriefingId, correction.BriefingId);
            Assert.Equal(wednesday.BriefingId, correction.CorrectedInBriefingId);
            Assert.Contains("Jordan Example bought 5,000 shares", correction.Was);
            Assert.Contains("Jordan Example bought 6,000 shares", correction.Now);
        }

        [Fact]
        public async Task Someone_who_lost_access_is_skipped_and_nothing_more_is_built_for_them()
        {
            var settings = await PersonAsync();
            sender.Policies = [];

            await RunAsync(BuildTime);

            var row = await RowAsync(Tuesday);
            Assert.Equal(BriefingStates.Skipped, row.State);
            Assert.Equal(BriefingReasons.NoAccess, row.Reason);
            await host.Context.Entry(settings).ReloadAsync();
            Assert.Equal(BriefingReasons.NoAccess, settings.PausedReason);

            await RunAsync(BuildTime.AddDays(1));
            Assert.Equal(1, await host.Context.Briefings.CountAsync());
        }

        [Fact]
        public async Task A_build_that_fails_is_tried_again_then_given_up_and_says_only_what_went_wrong()
        {
            await PersonAsync();
            facts = _ => throw new HttpRequestException("ACMT at pat@example.com");

            await RunAsync(BuildTime);
            Assert.Equal(BriefingStates.Building, (await RowAsync(Tuesday)).State);
            await RunAsync(BuildTime.AddMinutes(2));
            Assert.Equal(1, (await RowAsync(Tuesday)).Attempts);
            await RunAsync(BuildTime.AddMinutes(5));
            await RunAsync(BuildTime.AddMinutes(10));

            var failed = await RowAsync(Tuesday);
            Assert.Equal(BriefingStates.Failed, failed.State);
            Assert.Equal(BriefingReasons.Failed, failed.Reason);
            Assert.Equal(SendDueBriefingsCommandHandler.MaxBuildAttempts, failed.Attempts);
            Assert.Empty(host.Context.BriefingStopTokens);
            Assert.Contains(log.Lines, l => l.Contains(nameof(HttpRequestException), StringComparison.Ordinal));
            Assert.DoesNotContain(log.Lines, l => l.Contains("ACMT", StringComparison.Ordinal) || l.Contains("pat@", StringComparison.Ordinal));

            // The next day starts afresh
            facts = q => Busy(q.Today);
            await RunAsync(BuildTime.AddDays(1));
            await RunAsync(SendTime.AddDays(1));
            Assert.Equal(BriefingStates.Sent, (await RowAsync(Tuesday.AddDays(1))).State);
        }

        [Fact]
        public async Task Only_for_the_sites_listed()
        {
            await PersonAsync();
            clock.Now = BuildTime;

            Assert.Equal(SendDueBriefingsCommandHandler.NotListed, await Sweep(tenant: "another-site").Handle(new SendDueBriefingsCommand(), default));
            Assert.Empty(host.Context.Briefings);
        }

        [Fact]
        public async Task Turned_off_after_it_was_built_it_isnt_sent()
        {
            var settings = await PersonAsync();
            await RunAsync(BuildTime);
            settings.On = false;
            await host.Context.SaveChangesAsync();

            await RunAsync(SendTime);

            Assert.Equal(BriefingStates.Skipped, (await RowAsync(Tuesday)).State);
            Assert.Empty(emails.Sent);
        }

        [Fact]
        public async Task No_digest_on_a_market_holiday()
        {
            await PersonAsync();
            // Martin Luther King Jr. Day, 2027, at 7:01 and 7:31 AM
            await RunAsync(new DateTimeOffset(2027, 1, 18, 12, 1, 0, TimeSpan.Zero));
            await RunAsync(new DateTimeOffset(2027, 1, 18, 12, 31, 0, TimeSpan.Zero));

            Assert.Empty(host.Context.Briefings);
        }

        [Fact]
        public async Task The_logs_hold_counts_never_the_emails_words_or_the_stocks()
        {
            await PersonAsync();
            await RunAsync(BuildTime);
            emails.Failures = 1;
            await RunAsync(SendTime);
            await RunAsync(SendTime.AddMinutes(5));

            Assert.NotEmpty(log.Lines);
            foreach (var line in log.Lines)
            {
                foreach (var word in new[] { "ACMT", "BRCH", "Acme", "Birch", "bankruptcy", "Market briefing", Address, "CPI" })
                {
                    Assert.DoesNotContain(word, line);
                }
            }
        }

        [Fact]
        public async Task The_saved_email_is_cleared_two_days_after_it_was_sent()
        {
            await PersonAsync();
            await RunAsync(BuildTime);
            await RunAsync(SendTime);
            Assert.NotNull((await RowAsync(Tuesday)).HtmlBody);

            // The hourly tidy-up, two days and an hour later
            await RunAsync(new DateTimeOffset(2027, 1, 14, 13, 1, 0, TimeSpan.Zero));

            var row = await RowAsync(Tuesday);
            Assert.Null(row.HtmlBody);
            Assert.Null(row.TextBody);
            Assert.Null(row.EmailHeaders);
            Assert.NotNull(row.Content);
        }
    }
}
