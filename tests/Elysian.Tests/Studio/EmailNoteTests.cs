using Elysian.Application.Exceptions;
using Elysian.Application.Features.Studio;
using Elysian.Application.Features.Studio.Commands;
using Elysian.Application.Interfaces;
using Elysian.Infrastructure.Services;
using Elysian.Domain.Constants;
using Elysian.Domain.Data;
using Elysian.Domain.Platforms;
using Elysian.Infrastructure.Settings;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace Elysian.Tests.Studio
{
    /// <summary>The owner's own words on the emails their site always sends</summary>
    public class EmailNoteTests : IDisposable
    {
        private readonly TestHost host = new();
        private readonly List<OutgoingEmail> sent = [];
        private readonly HashSet<string> active = [ModuleNames.Studio, ModuleNames.Shop, ModuleNames.Services];
        private readonly Guid cabin = Guid.NewGuid();
        private readonly Guid loft = Guid.NewGuid();
        private string platform = PlatformNames.Stays;

        public EmailNoteTests()
        {
            host.Context.StayProperties.AddRange(new StayProperty { StayPropertyId = cabin, Slug = "cabin", Name = "The Lake Cabin", TimeZone = "America/New_York", Status = StayPropertyStatuses.Listed },
                new StayProperty { StayPropertyId = loft, Slug = "loft", Name = "The Loft", TimeZone = "America/New_York", SortOrder = 1, Status = StayPropertyStatuses.Listed });
            host.Context.TenantModules.Add(new TenantModule { ModuleKey = ModuleNames.Studio, Status = TenantModuleStatus.Active });
            host.Context.SaveChanges();
        }

        public void Dispose() => host.Dispose();

        [Fact]
        public async Task Each_kind_lists_the_emails_it_always_sends_and_a_photographers_none()
        {
            Assert.Equal([NotedEmails.StayConfirmed], (await Read()).Emails.Select(e => e.Key).OfType<string>());
            Assert.Equal(["The Lake Cabin", "The Loft"], (await Read()).Places.Select(p => p.Name));

            platform = PlatformNames.Shop;
            Assert.Equal([NotedEmails.OrderReceived, NotedEmails.OrderReady, NotedEmails.AppointmentBooked, NotedEmails.AppointmentReminder], (await Read()).Emails.Select(e => e.Key).OfType<string>());
            active.Remove(ModuleNames.Services);
            Assert.Equal([NotedEmails.OrderReceived, NotedEmails.OrderReady], (await Read()).Emails.Select(e => e.Key).OfType<string>());

            platform = PlatformNames.Photography;
            Assert.Empty((await Read()).Emails);
            await Assert.ThrowsAsync<ConflictException>(() => Save(NotedEmails.StayConfirmed, null, "x"));
        }

        [Fact]
        public async Task A_note_is_kept_changed_and_taken_away_and_a_place_has_its_own()
        {
            await Save(NotedEmails.StayConfirmed, null, " Bring wood. \r\nIt is cold. ");
            await Save(NotedEmails.StayConfirmed, loft, "Third floor.");
            Assert.Equal("Bring wood. \nIt is cold.", (await For(cabin))[NotedEmails.StayConfirmed]);
            Assert.Equal("Third floor.", (await For(loft))[NotedEmails.StayConfirmed]);

            await Save(NotedEmails.StayConfirmed, null, "Bring socks.");
            await Save(NotedEmails.StayConfirmed, loft, "  ");
            Assert.Equal("Bring socks.", (await For(loft))[NotedEmails.StayConfirmed]);
            Assert.Single((await Read()).Notes);
            await Assert.ThrowsAsync<ConflictException>(() => Save(NotedEmails.StayConfirmed, Guid.NewGuid(), "x"));
            await Assert.ThrowsAsync<ConflictException>(() => Save(NotedEmails.OrderReady, null, "x"));
        }

        [Fact]
        public async Task A_site_without_the_clients_area_adds_no_note_and_one_that_cannot_be_read_stops_nothing()
        {
            await Save(NotedEmails.StayConfirmed, null, "Hello");
            (await host.Context.TenantModules.SingleAsync()).Status = TenantModuleStatus.Suspended;
            await host.Context.SaveChangesAsync();
            Assert.Empty(await For(cabin));

            var broken = host.OtherContext();
            await broken.DisposeAsync();
            Assert.Empty(await broken.ForPlaceAsync(cabin, NullLogger.Instance, default));
        }

        [Fact]
        public void A_note_is_plain_words_of_a_sensible_length()
        {
            Assert.Null(EmailNotes.Problem(new string('a', 500)));
            Assert.Null(EmailNotes.Problem(null));
            Assert.Equal("Keep it to 500 characters.", EmailNotes.Problem(new string('a', 501)));
            Assert.NotNull(EmailNotes.Problem("Hi {{guest_name}}"));
            Assert.NotNull(EmailNotes.Problem("a\u0007b"));
        }

        [Theory]
        [InlineData(PlatformNames.Stays, NotedEmails.StayConfirmed)]
        [InlineData(PlatformNames.Shop, NotedEmails.OrderReceived)]
        [InlineData(PlatformNames.Shop, NotedEmails.OrderReady)]
        [InlineData(PlatformNames.Shop, NotedEmails.AppointmentBooked)]
        [InlineData(PlatformNames.Shop, NotedEmails.AppointmentReminder)]
        public async Task A_test_shows_the_note_as_words_and_goes_to_the_owner(string kind, string email)
        {
            platform = kind;
            await new SendTestEmailNoteCommandHandler(host.Context, Site(), Emails(), Resend(), new FixedTenantSettings<BookingSettings>(new BookingSettings()), TestHost.InSandbox(kind),
                TimeProvider.System).Handle(new SendTestEmailNoteCommand(email, null, "Park <b>here</b> & wave"), default);

            var test = Assert.Single(sent);
            Assert.Equal("owner@example.com", test.To);
            Assert.StartsWith("[Test] ", test.Subject);
            Assert.Contains("A note from Test App", test.HtmlBody);
            Assert.Contains("Park &lt;b&gt;here&lt;/b&gt; &amp; wave", test.HtmlBody);
            Assert.Contains("A note from Test App:\nPark <b>here</b> & wave", test.TextBody.ReplaceLineEndings("\n"));
        }

        private Task<IReadOnlyDictionary<string, string>> For(Guid place) => host.OtherContext().ForPlaceAsync(place, NullLogger.Instance, default);

        private EmailNoteSite Site()
        {
            var modules = new Mock<ITenantModuleService>();
            modules.Setup(m => m.GetActiveModulesAsync(It.IsAny<CancellationToken>())).ReturnsAsync(active);
            return new EmailNoteSite(host.Context, new StudioEmailSite(host.Context, TestHost.InSandbox(platform), modules.Object), modules.Object, Resend());
        }

        private Task<EmailNotesModel> Read() => new GetEmailNotesQueryHandler(Site()).Handle(new GetEmailNotesQuery(), default);

        private Task<EmailNotesModel> Save(string email, Guid? place, string? text) => new SaveEmailNoteCommandHandler(host.Context, Site()).Handle(new SaveEmailNoteCommand(email, place, text), default);

        private static ITenantSettings<ResendSettings> Resend() => new FixedTenantSettings<ResendSettings>(new ResendSettings { ToEmailAddress = "owner@example.com" });

        private IEmailService Emails()
        {
            var emails = new Mock<IEmailService>();
            emails.Setup(e => e.SendAsync(It.IsAny<OutgoingEmail>(), It.IsAny<CancellationToken>())).Callback<OutgoingEmail, CancellationToken>((e, _) => sent.Add(e)).ReturnsAsync("1");
            return emails.Object;
        }
    }
}
