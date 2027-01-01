using Elysian.Application.Features.Briefings;
using Elysian.Application.Features.Briefings.Models;
using Elysian.Application.Features.Investments.Queries;
using Elysian.Domain.Data;
using Elysian.Infrastructure.Services;
using Elysian.Infrastructure.Settings;
using static Elysian.Tests.Briefings.BriefingKit;

namespace Elysian.Tests.Briefings
{
    /// <summary>The digest's block about the person's own checks: told once, and not again within 10 market days of a price crossing back (docs/market-daily-plan.md, Release 2)</summary>
    public sealed class BriefingOwnReasonsTests
    {
        private static StockReasonFact Price(DateOnly since) => new("BOLT", "reason:1:abc", "BOLT: a check you set was met. The price closes below $40.00. Closed at $38.10 on Jan 11.", since, true);
        private static StockReasonFact Look => new("BOLT", "reason:1:look:2027-01-12", "BOLT: you asked to look at your reasons again on Jan 12.", Tuesday, false);

        private static ReasonsBlockModel? Block(StockReasonFact fact, DateOnly today, DateOnly? toldOn = null, DateOnly? toldSince = null, BriefingRules? rules = null) =>
            BriefingOwnReasons.Block([fact], rules ?? Rules("reasons"), today, toldOn is DateOnly on
                ? Told((fact.Key, (toldSince ?? on).ToString("yyyy-MM-dd"), on)) : NothingTold);

        [Fact]
        public void A_check_is_told_when_met_and_not_again_while_it_stays_met()
        {
            Assert.Single(Block(Price(Monday), Tuesday)!.Items);
            Assert.Null(Block(Price(Monday), Tuesday.AddDays(1), Tuesday, Monday));
            Assert.Null(Block(Price(Monday), Tuesday.AddDays(60), Tuesday, Monday));
        }

        [Fact]
        public void A_price_that_crosses_back_and_forth_is_told_again_only_after_ten_market_days()
        {
            // Told Tuesday Jan 12; it left the level and came back on the 14th
            var back = Price(new DateOnly(2027, 1, 14));
            Assert.Null(Block(back, new DateOnly(2027, 1, 15), Tuesday, Monday));
            Assert.Null(Block(back, new DateOnly(2027, 1, 22), Tuesday, Monday));
            Assert.NotNull(Block(back, new DateOnly(2027, 1, 29), Tuesday, Monday));
        }

        [Fact]
        public void A_day_to_look_again_is_told_once_and_a_mute_or_the_section_off_says_nothing()
        {
            Assert.NotNull(Block(Look, Tuesday));
            Assert.Null(Block(Look, Tuesday.AddDays(40), Tuesday, Tuesday));
            Assert.Null(Block(Look, Tuesday, rules: Rules("filings")));
            Assert.Null(Block(Look, Tuesday, rules: Rules("reasons") with { Muted = new HashSet<string> { "reasons:BOLT" } }));
        }

        [Fact]
        public async Task A_quiet_day_with_a_check_met_sends_a_digest_that_records_it()
        {
            var clock = new BriefingClock(TuesdayDue);
            using var host = new TestHost(TestHost.Principal("person-1", "pat@example.com"), clock: clock);
            var person = new BriefingSettings { UserId = "person-1", On = true, EmailOn = true, ConfirmedEmail = "pat@example.com", Sections = "reasons" };
            var user = TestHost.User(1, "person-1", "pat");
            user.Email = "pat@example.com";
            var builder = new BriefingBuilder(host.Context, new FixedTenantSettings<BriefingsSettings>(new BriefingsSettings
            {
                FromEmailAddress = "Example <briefings@example.com>", SiteUrl = "https://example.com",
            }));
            var row = new Briefing { UserId = "person-1", Kind = BriefingKinds.Digest, Period = "2027-01-12", PublicId = "p", DueAt = TuesdayDue };
            var facts = Facts(Portfolio()) with { Reasons = [Price(Monday), Look] };

            await builder.BuildAsync(row, person, user, Tuesday, TuesdayDue, TuesdayDue.AddMinutes(-30), (_, _) => Task.FromResult(facts), default);
            await builder.MarkToldAsync(row, TuesdayDue, default);
            await host.Context.SaveChangesAsync();

            Assert.Equal("Market briefing · Tue, Jan 12 · 2 checks of yours", row.Subject);
            Assert.Contains("https://example.com/markets/stocks/BOLT", row.TextBody);
            Assert.Contains("Closed at $38.10", row.HtmlBody);
            Assert.Equal(["2027-01-11", "2027-01-12"], host.Context.BriefingSent.OrderBy(s => s.EventKey).Select(s => s.FactsHash).ToList());
            Assert.DoesNotContain("check you set", BriefingWriter.FactsJson(BriefingBuilder.Deserialize(row.Content)!));
        }
    }
}
