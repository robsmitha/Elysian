using Elysian.Application.Exceptions;
using Elysian.Application.Features.Briefings;
using Elysian.Application.Features.Briefings.Models;
using Elysian.Application.Features.Briefings.Queries;
using Elysian.Application.Features.Investments.Models;
using Elysian.Application.Features.Investments.Queries;
using Elysian.Application.Interfaces;
using Elysian.Domain.Data;
using Elysian.Infrastructure.Services;
using Elysian.Infrastructure.Settings;
using Elysian.Tests.Assistant;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using static Elysian.Tests.Briefings.BriefingKit;

namespace Elysian.Tests.Briefings
{
    public sealed class BriefingRequestTests : IDisposable
    {
        private const string Person = "person-1";
        private const string Address = "pat@example.com";

        /// <summary>10:00 AM in New York on the Tuesday</summary>
        private readonly BriefingClock clock = new(new DateTimeOffset(2027, 1, 12, 15, 0, 0, TimeSpan.Zero));
        private readonly TestHost host;
        private readonly BriefingEmails emails = new();
        private readonly QuerySender sender = new();

        public BriefingRequestTests()
        {
            host = new TestHost(TestHost.Principal(Person, "pat"), clock: clock);
            var user = TestHost.User(1, Person, "pat");
            user.Email = "Pat@Example.com";
            host.Context.Users.Add(user);
            var other = TestHost.User(2, "person-2", "sam");
            other.Email = "sam@example.com";
            host.Context.Users.Add(other);
            host.Context.SaveChanges();
            sender.Answer<GetBriefingFactsQuery, BriefingFacts>(q => Facts(Portfolio(alerts: [new("ACMT", AlertKinds.BigMove, true, 50m, -4.2m, null, null, null)]), q.Today));
        }

        public void Dispose() => host.Dispose();

        private BriefingBuilder Builder(string? from = "Example <briefings@example.com>") =>
            new(host.Context, new FixedTenantSettings<BriefingsSettings>(new BriefingsSettings { FromEmailAddress = from, SiteUrl = "https://example.com" }));

        private BriefingPages Pages(string tenant = "test", string? from = "Example <briefings@example.com>") =>
            new(host.Context, host.ClaimsPrincipalAccessor, Builder(from), Options.Create(new BriefingsSettings { Tenants = [tenant] }), host.TenantAccessor, clock);

        private Task<BriefingSettingsModel> SaveAsync(SaveBriefingSettingsCommand command) =>
            new SaveBriefingSettingsCommandHandler(host.Context, Pages(), clock).Handle(command, default);

        private Task<BriefingSettingsModel> SendCodeAsync(string? from = "Example <briefings@example.com>") =>
            new SendBriefingCodeCommandHandler(host.Context, Pages(from: from), Builder(from), emails, host.TenantAccessor, clock).Handle(new SendBriefingCodeCommand(), default);

        private Task<BriefingSettingsModel> ConfirmAsync(string code) =>
            new ConfirmBriefingAddressCommandHandler(host.Context, Pages(), host.TenantAccessor, clock).Handle(new ConfirmBriefingAddressCommand(code), default);

        private static string CodeIn(OutgoingEmail email) => System.Text.RegularExpressions.Regex.Match(email.TextBody, "[0-9]{6}").Value;

        [Fact]
        public async Task A_save_changes_only_what_it_was_given()
        {
            await SaveAsync(new SaveBriefingSettingsCommand(On: true, Days: ["mon", "wed"], SendAt: "06:45", HoldingMovePercent: 4m));
            var saved = await SaveAsync(new SaveBriefingSettingsCommand(Length: 5));

            Assert.True(saved.On);
            Assert.Equal(["mon", "wed"], saved.Days);
            Assert.Equal("06:45", saved.SendAt);
            Assert.Equal(4m, saved.HoldingMovePercent);
            Assert.Equal(5, saved.Length);
            Assert.False(saved.EmailOn);
            // Wednesday at 6:45 AM in New York
            Assert.Equal(new DateTimeOffset(2027, 1, 13, 11, 45, 0, TimeSpan.Zero), saved.NextDueAt);
        }

        [Fact]
        public async Task Turning_them_on_again_clears_a_pause()
        {
            await SaveAsync(new SaveBriefingSettingsCommand(On: true));
            var row = await host.Context.BriefingSettings.SingleAsync();
            row.PausedReason = BriefingReasons.NoAccess;
            await host.Context.SaveChangesAsync();

            Assert.Null((await SaveAsync(new SaveBriefingSettingsCommand(Length: 5))).NextDueAt);
            var resumed = await SaveAsync(new SaveBriefingSettingsCommand(On: true));

            Assert.Null(resumed.PausedReason);
            Assert.NotNull(resumed.NextDueAt);
        }

        [Fact]
        public void Times_days_sections_and_limits_are_checked()
        {
            var validator = new SaveBriefingSettingsCommandValidator();

            Assert.True(validator.Validate(new SaveBriefingSettingsCommand(SendAt: "07:30", Days: ["fri"], Sections: [BriefingSections.Filings], Length: 8)).IsValid);
            Assert.False(validator.Validate(new SaveBriefingSettingsCommand(SendAt: "07:31")).IsValid);
            Assert.False(validator.Validate(new SaveBriefingSettingsCommand(SendAt: "03:00")).IsValid);
            Assert.False(validator.Validate(new SaveBriefingSettingsCommand(Days: ["sat"])).IsValid);
            Assert.False(validator.Validate(new SaveBriefingSettingsCommand(Sections: ["gossip"])).IsValid);
            Assert.False(validator.Validate(new SaveBriefingSettingsCommand(Length: 6)).IsValid);
            Assert.False(validator.Validate(new SaveBriefingSettingsCommand(HoldingMovePercent: 0.5m)).IsValid);
            Assert.False(validator.Validate(new SaveBriefingSettingsCommand(StockLimitPercent: 101m)).IsValid);
        }

        [Fact]
        public async Task Not_on_for_this_site_nothing_can_be_saved()
        {
            var pages = Pages(tenant: "another-site");

            Assert.False((await pages.SettingsAsync(default)).Available);
            var refused = await Assert.ThrowsAsync<ConflictException>(() =>
                new SaveBriefingSettingsCommandHandler(host.Context, pages, clock).Handle(new SaveBriefingSettingsCommand(On: true), default));
            Assert.Equal(BriefingPages.NotAvailable, refused.Message);
        }

        [Fact]
        public async Task The_code_goes_to_the_sign_in_address_and_confirms_it()
        {
            var waiting = await SendCodeAsync();

            var email = Assert.Single(emails.Sent);
            Assert.Equal("Pat@Example.com", email.To);
            Assert.Equal("Example <briefings@example.com>", email.From);
            Assert.NotNull(waiting.CodeExpiresAt);
            var row = await host.Context.BriefingSettings.SingleAsync();
            Assert.DoesNotContain(CodeIn(email), row.CodeHash);

            var confirmed = await ConfirmAsync(CodeIn(email));

            Assert.True(confirmed.Confirmed);
            Assert.True(confirmed.EmailOn);
            Assert.Null(confirmed.CodeExpiresAt);
            Assert.Equal(Address, (await host.Context.BriefingSettings.SingleAsync()).ConfirmedEmail);
        }

        [Fact]
        public async Task A_wrong_code_says_how_many_tries_are_left_and_five_end_it()
        {
            await SendCodeAsync();
            var wrong = CodeIn(emails.Sent[0]) == "000000" ? "111111" : "000000";

            var first = await Assert.ThrowsAsync<ConflictException>(() => ConfirmAsync(wrong));
            Assert.Equal("That code isn't right. 4 tries left.", first.Message);
            for (var i = 0; i < 3; i++) await Assert.ThrowsAsync<ConflictException>(() => ConfirmAsync(wrong));
            var last = await Assert.ThrowsAsync<ConflictException>(() => ConfirmAsync(wrong));
            Assert.Equal(ConfirmBriefingAddressCommandHandler.TooManyTries, last.Message);

            // Even the right one is refused now
            var right = await Assert.ThrowsAsync<ConflictException>(() => ConfirmAsync(CodeIn(emails.Sent[0])));
            Assert.Equal(ConfirmBriefingAddressCommandHandler.TooManyTries, right.Message);
        }

        [Fact]
        public async Task A_code_lasts_fifteen_minutes()
        {
            await SendCodeAsync();
            clock.Now += TimeSpan.FromMinutes(16);

            var expired = await Assert.ThrowsAsync<ConflictException>(() => ConfirmAsync(CodeIn(emails.Sent[0])));
            Assert.Equal(ConfirmBriefingAddressCommandHandler.Expired, expired.Message);
        }

        [Fact]
        public async Task A_code_for_an_address_that_changed_since_doesnt_confirm_the_new_one()
        {
            await SendCodeAsync();
            var user = await host.Context.Users.SingleAsync(u => u.ExternalUserId == Person);
            user.Email = "someone-else@example.com";
            await host.Context.SaveChangesAsync();

            var changed = await Assert.ThrowsAsync<ConflictException>(() => ConfirmAsync(CodeIn(emails.Sent[0])));
            Assert.Equal(ConfirmBriefingAddressCommandHandler.AddressChanged, changed.Message);
        }

        [Fact]
        public async Task Codes_are_one_a_minute_and_five_a_day()
        {
            await SendCodeAsync();
            await Assert.ThrowsAsync<TooManyRequestsException>(() => SendCodeAsync());

            for (var i = 0; i < 4; i++)
            {
                clock.Now += TimeSpan.FromMinutes(2);
                await SendCodeAsync();
            }
            clock.Now += TimeSpan.FromMinutes(2);
            await Assert.ThrowsAsync<TooManyRequestsException>(() => SendCodeAsync());
            Assert.Equal(5, emails.Sent.Count);

            // The next day in New York
            clock.Now = new DateTimeOffset(2027, 1, 13, 15, 0, 0, TimeSpan.Zero);
            await SendCodeAsync();
            Assert.Equal(6, emails.Sent.Count);
        }

        [Fact]
        public async Task Without_a_sender_no_code_is_sent()
        {
            var refused = await Assert.ThrowsAsync<ConflictException>(() => SendCodeAsync(from: null));

            Assert.Equal(SendBriefingCodeCommandHandler.CantSend, refused.Message);
            Assert.Empty(emails.Sent);
            Assert.False((await Pages(from: null).SettingsAsync(default)).CanEmail);
        }

        [Fact]
        public void A_code_or_a_stop_token_is_never_in_a_requests_text()
        {
            Assert.Equal(nameof(ConfirmBriefingAddressCommand), new ConfirmBriefingAddressCommand("123456").ToString());
            Assert.Equal(nameof(StopBriefingsCommand), new StopBriefingsCommand("secret-token").ToString());
            Assert.Equal(nameof(CheckBriefingStopQuery), new CheckBriefingStopQuery("secret-token").ToString());
        }

        [Fact]
        public async Task A_preview_is_on_the_page_and_tells_nothing()
        {
            var handler = new BuildBriefingPreviewCommandHandler(host.Context, Pages(), Builder(), sender, clock);

            var preview = await handler.Handle(new BuildBriefingPreviewCommand(), default);

            Assert.NotNull(preview.Id);
            Assert.Equal(BriefingKinds.Preview, preview.Kind);
            Assert.Equal(BriefingStates.OnPage, preview.State);
            Assert.Empty(host.Context.BriefingSent);
            Assert.Empty(host.Context.BriefingStopTokens);
            Assert.Empty(emails.Sent);

            for (var i = 1; i < BuildBriefingPreviewCommandHandler.MostADay; i++)
            {
                clock.Now += TimeSpan.FromSeconds(1);
                await handler.Handle(new BuildBriefingPreviewCommand(), default);
            }
            await Assert.ThrowsAsync<TooManyRequestsException>(() => handler.Handle(new BuildBriefingPreviewCommand(), default));
        }

        [Fact]
        public async Task A_briefing_is_its_owners_and_anyone_elses_is_not_found()
        {
            var preview = await new BuildBriefingPreviewCommandHandler(host.Context, Pages(), Builder(), sender, clock).Handle(new BuildBriefingPreviewCommand(), default);
            sender.Answer<GetInvestmentsQuery, InvestmentsModel>(_ => Portfolio());

            var page = await new GetBriefingQueryHandler(host.Context, host.ClaimsPrincipalAccessor, sender).Handle(new GetBriefingQuery(preview.Id!), default);
            Assert.Equal(preview.Id, page.Id);
            Assert.Contains(page.Content.Items, i => i.Symbol == "ACMT");
            Assert.Contains(page.Now!.Prices, p => p.Symbol == "ACMT" && p.Price == 50m);

            host.ClaimsPrincipalAccessor.Principal = TestHost.Principal("person-2", "sam");
            await Assert.ThrowsAsync<NotFoundException>(() =>
                new GetBriefingQueryHandler(host.Context, host.ClaimsPrincipalAccessor, sender).Handle(new GetBriefingQuery(preview.Id!), default));
            await Assert.ThrowsAsync<NotFoundException>(() =>
                new GetBriefingQueryHandler(host.Context, host.ClaimsPrincipalAccessor, sender).Handle(new GetBriefingQuery("not an id"), default));
        }

        [Fact]
        public async Task Prices_now_are_left_out_when_they_cant_be_had()
        {
            var preview = await new BuildBriefingPreviewCommandHandler(host.Context, Pages(), Builder(), sender, clock).Handle(new BuildBriefingPreviewCommand(), default);
            sender.Answer<GetInvestmentsQuery, InvestmentsModel>(_ => throw new HttpRequestException("down"));

            var page = await new GetBriefingQueryHandler(host.Context, host.ClaimsPrincipalAccessor, sender).Handle(new GetBriefingQuery(preview.Id!), default);

            Assert.Null(page.Now);
            Assert.NotEmpty(page.Content.Items);
        }

        [Fact]
        public async Task Opening_a_stop_link_stops_nothing_and_its_button_stops_the_email()
        {
            await SaveAsync(new SaveBriefingSettingsCommand(On: true, EmailOn: true));
            var token = BriefingTokens.NewStopToken();
            host.Context.BriefingStopTokens.Add(new BriefingStopToken { UserId = Person, TokenHash = BriefingTokens.HashStopToken(token), Kind = BriefingKinds.Digest, CreatedAt = clock.Now });
            await host.Context.SaveChangesAsync();

            var check = await new CheckBriefingStopQueryHandler(host.Context).Handle(new CheckBriefingStopQuery(token), default);
            Assert.False(check.Stopped);
            Assert.True((await host.Context.BriefingSettings.AsNoTracking().SingleAsync()).EmailOn);

            var stop = await new StopBriefingsCommandHandler(host.Context, clock).Handle(new StopBriefingsCommand(token), default);
            Assert.True(stop.Stopped);
            var row = await host.Context.BriefingSettings.AsNoTracking().SingleAsync();
            Assert.False(row.EmailOn);
            Assert.True(row.On);

            // A second press is fine
            Assert.True((await new StopBriefingsCommandHandler(host.Context, clock).Handle(new StopBriefingsCommand(token), default)).Stopped);
        }

        [Fact]
        public async Task A_stop_link_thats_wrong_or_gone_says_so_and_changes_nothing()
        {
            var unknown = await Assert.ThrowsAsync<NotFoundException>(() =>
                new StopBriefingsCommandHandler(host.Context, clock).Handle(new StopBriefingsCommand(BriefingTokens.NewStopToken()), default));
            Assert.Equal(BriefingPages.LinkGone, unknown.Message);
            await Assert.ThrowsAsync<NotFoundException>(() => new CheckBriefingStopQueryHandler(host.Context).Handle(new CheckBriefingStopQuery("short"), default));
            await Assert.ThrowsAsync<NotFoundException>(() => new CheckBriefingStopQueryHandler(host.Context).Handle(new CheckBriefingStopQuery(null), default));
        }
    }
}
