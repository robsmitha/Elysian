using System.Reflection;
using System.Text.Json;
using Elysian.Application.Behaviors;
using Elysian.Application.Exceptions;
using Elysian.Application.Features.MailingList;
using Elysian.Application.Features.SiteContent;
using Elysian.Application.Features.Testimonials;
using Elysian.Application.Interfaces;
using Elysian.Domain.Constants;
using Elysian.Domain.Data;
using Elysian.Domain.Platforms;
using Elysian.Domain.Security;
using Elysian.Infrastructure.Context;
using Elysian.Infrastructure.Settings;
using Finbuckle.MultiTenant.Abstractions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace Elysian.Tests.MailingList
{
    public class MailingListTests : IDisposable
    {
        private static readonly DateTimeOffset Now = new(2026, 12, 12, 15, 0, 0, TimeSpan.Zero);
        private static readonly ElysianTenantInfo Site = TestHost.Tenant with { TemplateKey = "classic", TemplateVersion = 1 };
        private const string LiveContent = """{"theme":{"palette":"paper","accent":null,"font":"sans"},"text":{"home.heading":"Hello"},"links":{},"categories":[]}""";

        private readonly TestHost host = new();
        private readonly PlatformContext platform;
        private readonly Edge edge = new();
        private readonly List<OutgoingEmail> sent = [];
        private DateTimeOffset now = Now;
        private bool human = true;
        private bool emailFails;

        public MailingListTests()
        {
            platform = new PlatformContext(new DbContextOptionsBuilder<PlatformContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
            platform.Tenants.Add(Site with { });
            platform.SaveChanges();
            host.Context.TenantDomains.Add(new TenantDomain { Host = "www.example.com", Kind = TenantDomainKinds.Custom, Status = TenantDomainStatuses.Active, IsPrimary = true });
            host.Context.SiteContentVersions.Add(new SiteContentVersion { Version = 1, Json = LiveContent, TemplateKey = "classic", TemplateVersion = 1 });
            host.Context.SaveChanges();
        }

        public void Dispose()
        {
            host.Dispose();
            platform.Dispose();
        }

        [Fact]
        public void The_list_is_part_of_every_site_and_only_a_visitors_three_requests_are_open()
        {
            Assert.Null(RequestModules.For(typeof(SubscribeCommand)));

            var requests = typeof(SubscribeCommand).Assembly.GetTypes()
                .Where(t => t.Namespace == "Elysian.Application.Features.MailingList"
                    && t.GetInterfaces().Any(i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(MediatR.IRequest<>)))
                .ToDictionary(t => t.Name, t => t.GetCustomAttribute<AuthorizeAttribute>()?.Policy);

            // And the two jobs, which only the queue and the timer run
            Assert.Equal(["ConfirmSubscriptionCommand", "EnqueueDueMailingsCommand", "LeaveMailingListCommand", "SendDueMailingsCommand", "SubscribeCommand"],
                requests.Where(r => r.Value == null).Select(r => r.Key).Order());
            Assert.Equal(PolicyNames.SiteRead, requests["GetMailingListQuery"]);
            Assert.Equal(PolicyNames.SiteWrite, requests["SaveMailingListSettingsCommand"]);
            Assert.Equal(PolicyNames.SiteWrite, requests["RemoveSubscriberCommand"]);
        }

        [Fact]
        public async Task A_site_that_never_turned_it_on_publishes_what_it_always_did_and_takes_no_one()
        {
            Assert.Same(LiveContent, MailingLists.WithSignup(LiveContent, null));
            Assert.Same(LiveContent, await host.Context.WithExtrasAsync(LiveContent, CancellationToken.None));

            var model = await ListAsync();
            Assert.Equal((false, MailingListSettings.DefaultHeading, MailingListSettings.DefaultText), (model.Settings.Enabled, model.Settings.Heading, model.Settings.Text));
            Assert.True(model.OnSite);

            await Assert.ThrowsAsync<NotFoundException>(() => SubscribeAsync("ana@example.com"));
            Assert.Empty(sent);
        }

        [Fact]
        public async Task Turning_it_on_puts_the_invitation_on_the_live_site_and_turning_it_off_takes_it_away()
        {
            var on = await SaveAsync(true, "  Stay   in touch ", "News and open dates.");

            Assert.True(on.OnSite);
            Assert.Equal("Stay in touch", on.Settings.Heading);
            using (var document = JsonDocument.Parse(edge.Written[2]))
            {
                var signup = document.RootElement.GetProperty("signup");
                Assert.Equal(("Stay in touch", "News and open dates."), (signup.GetProperty("heading").GetString(), signup.GetProperty("text").GetString()));
                Assert.Equal("Hello", document.RootElement.GetProperty("text").GetProperty("home.heading").GetString());
            }

            // Saving the same again writes nothing
            await SaveAsync(true, "Stay in touch", "News and open dates.");
            Assert.Equal(2, edge.Written.Keys.Max());

            await SaveAsync(false, "Stay in touch", "News and open dates.");
            Assert.DoesNotContain("signup", edge.Written[3]);
        }

        [Fact]
        public async Task The_invitation_and_the_testimonials_ride_together()
        {
            host.Context.Testimonials.Add(new Testimonial { TestimonialId = Guid.NewGuid(), Quote = "Lovely.", Name = "Ana", Status = TestimonialStatuses.Shown, Source = TestimonialSources.Owner });
            await host.Context.SaveChangesAsync();
            await SaveAsync(true, "Stay in touch", "News.");

            Assert.Contains("\"testimonials\"", edge.Written[2]);
            Assert.Contains("\"signup\"", edge.Written[2]);
        }

        [Theory]
        [InlineData(" ", "News.")]
        [InlineData("Stay in touch", "")]
        [InlineData("Two\nlines", "News.")]
        public void Words_that_cannot_be_shown_are_refused(string heading, string text)
        {
            Assert.False(new SaveMailingListSettingsCommandValidator().Validate(new SaveMailingListSettingsCommand(true, heading, text)).IsValid);
        }

        [Fact]
        public async Task Nobody_is_on_the_list_until_they_press_the_button_in_the_email()
        {
            await SaveAsync(true, "Stay in touch", "News and open dates.");

            Assert.True(await SubscribeAsync(" Ana@Example.com ", "Ana Ruiz"));

            var email = Assert.Single(sent);
            Assert.Equal("ana@example.com", email.To);
            var token = Token(email);
            Assert.Contains($"https://www.example.com/subscribe#c.{token}", email.TextBody);
            var row = await host.Context.Subscribers.SingleAsync();
            Assert.Equal((SubscriberStatuses.Waiting, "News and open dates.", 64), (row.Status, row.ConsentText, row.TokenHash.Length));
            Assert.Equal((0, 1), ((await ListAsync()).Confirmed, (await ListAsync()).Waiting));

            Assert.Equal(SubscriberStatuses.Confirmed, (await ConfirmAsync(token)).Status);
            // Pressed twice, it is still fine
            Assert.Equal(SubscriberStatuses.Confirmed, (await ConfirmAsync(token)).Status);
            var list = await ListAsync();
            Assert.Equal((1, 0), (list.Confirmed, list.Waiting));
            Assert.Equal(Now, list.Subscribers.Single().ConfirmedAt);

            // Asking again once on the list sends nothing, and answers the same
            Assert.True(await SubscribeAsync("ana@example.com"));
            Assert.Single(sent);
        }

        [Fact]
        public async Task The_form_cannot_be_used_to_pester_an_address()
        {
            await SaveAsync(true, "Stay in touch", "News.");

            await SubscribeAsync("ana@example.com");
            await SubscribeAsync("ana@example.com");
            Assert.Single(sent);

            now = Now.AddMinutes(61);
            await SubscribeAsync("ana@example.com");
            now = Now.AddMinutes(122);
            await SubscribeAsync("ana@example.com");
            Assert.Equal(3, sent.Count);

            // Three is all an address that never confirms is ever sent
            now = Now.AddDays(30);
            await SubscribeAsync("ana@example.com");
            Assert.Equal(3, sent.Count);
            // Only the newest email's button works
            await Assert.ThrowsAsync<NotFoundException>(() => ConfirmAsync(Token(sent[0])));
        }

        [Fact]
        public async Task A_button_stops_working_after_seven_days_and_a_made_up_link_never_works()
        {
            await SaveAsync(true, "Stay in touch", "News.");
            await SubscribeAsync("ana@example.com");

            await Assert.ThrowsAsync<NotFoundException>(() => ConfirmAsync("not-a-token"));
            await Assert.ThrowsAsync<NotFoundException>(() => ConfirmAsync(new string('A', 43)));
            now = Now.AddDays(7);
            await Assert.ThrowsAsync<NotFoundException>(() => ConfirmAsync(Token(sent[0])));
            Assert.Equal(SubscriberStatuses.Waiting, (await host.Context.Subscribers.SingleAsync()).Status);
        }

        [Fact]
        public async Task Leaving_works_from_any_email_and_joining_again_means_confirming_again()
        {
            await SaveAsync(true, "Stay in touch", "News.");
            await SubscribeAsync("ana@example.com");
            var token = Token(sent[0]);
            await ConfirmAsync(token);

            now = Now.AddYears(2);
            Assert.Equal(SubscriberStatuses.Left, (await LeaveAsync(token)).Status);
            Assert.Equal(SubscriberStatuses.Left, (await LeaveAsync(token)).Status);
            Assert.Equal((0, 1), ((await ListAsync()).Confirmed, (await ListAsync()).Left));
            // The old button doesn't put them back
            await Assert.ThrowsAsync<NotFoundException>(() => ConfirmAsync(token));

            await SubscribeAsync("ana@example.com");
            Assert.Equal(2, sent.Count);
            Assert.Equal(SubscriberStatuses.Waiting, (await host.Context.Subscribers.SingleAsync()).Status);
            await ConfirmAsync(Token(sent[1]));
            Assert.Equal(1, (await ListAsync()).Confirmed);
        }

        [Fact]
        public async Task A_bot_and_a_failed_human_check_join_nothing()
        {
            await SaveAsync(true, "Stay in touch", "News.");

            Assert.True(await Handler().Handle(new SubscribeCommand("bot@example.com", null, null, Website: "https://spam.example"), CancellationToken.None));
            human = false;
            await Assert.ThrowsAsync<CustomValidationException>(() => SubscribeAsync("ana@example.com"));

            Assert.Empty(await host.Context.Subscribers.ToListAsync());
            Assert.Empty(sent);
            Assert.False(new SubscribeCommandValidator().Validate(new SubscribeCommand("nope", null, "t")).IsValid);
            Assert.False(new SubscribeCommandValidator().Validate(new SubscribeCommand("ana@example.com", null, null)).IsValid);
            Assert.True(new SubscribeCommandValidator().Validate(new SubscribeCommand("nope", null, null, Website: "x")).IsValid);
        }

        [Fact]
        public async Task An_email_that_fails_can_be_asked_for_again_at_once()
        {
            await SaveAsync(true, "Stay in touch", "News.");
            emailFails = true;
            Assert.True(await SubscribeAsync("ana@example.com"));
            emailFails = false;

            Assert.True(await SubscribeAsync("ana@example.com"));
            Assert.Single(sent);
            Assert.Equal(1, (await host.Context.Subscribers.SingleAsync()).ConfirmEmails);
        }

        [Fact]
        public async Task Another_site_cannot_use_a_link_or_see_the_list_and_the_owner_can_remove_someone()
        {
            await SaveAsync(true, "Stay in touch", "News.");
            await SubscribeAsync("ana@example.com");
            var token = Token(sent[0]);

            var (other, _) = host.AsTenant(new ElysianTenantInfo { Id = "tenant-2", Identifier = "other", Name = "Another Site" });
            await Assert.ThrowsAsync<NotFoundException>(() => new ConfirmSubscriptionCommandHandler(other, Clock()).Handle(new ConfirmSubscriptionCommand(token), CancellationToken.None));
            await Assert.ThrowsAsync<NotFoundException>(() => new LeaveMailingListCommandHandler(other, Clock()).Handle(new LeaveMailingListCommand(token), CancellationToken.None));
            Assert.Empty((await new GetMailingListQueryHandler(other).Handle(new GetMailingListQuery(), CancellationToken.None)).Subscribers);

            var id = (await ListAsync()).Subscribers.Single().SubscriberId;
            Assert.Empty((await new RemoveSubscriberCommandHandler(host.Context).Handle(new RemoveSubscriberCommand(id), CancellationToken.None)).Subscribers);
        }

        [Fact]
        public void An_address_and_a_token_are_never_in_a_request_log()
        {
            Assert.DoesNotContain("ana@example.com", new SubscribeCommand("ana@example.com", "Ana", "t").ToString());
            Assert.DoesNotContain("token-value", new ConfirmSubscriptionCommand("token-value").ToString());
            Assert.DoesNotContain("token-value", new LeaveMailingListCommand("token-value").ToString());
        }

        // ---- Helpers

        private TimeProvider Clock()
        {
            var clock = new Mock<TimeProvider>();
            clock.Setup(c => c.GetUtcNow()).Returns(() => now);
            return clock.Object;
        }

        private IMultiTenantContextAccessor<ElysianTenantInfo> Accessor()
        {
            var accessor = new Mock<IMultiTenantContextAccessor<ElysianTenantInfo>>();
            accessor.Setup(a => a.MultiTenantContext).Returns(() => new MultiTenantContext<ElysianTenantInfo>(Site));
            return accessor.Object;
        }

        private SiteExtrasPublisher Publisher() => new(host.Context, platform, edge, Accessor(), NullLogger<SiteExtrasPublisher>.Instance);

        private Task<MailingListModel> ListAsync() => new GetMailingListQueryHandler(host.Context, Publisher()).Handle(new GetMailingListQuery(), CancellationToken.None);

        private Task<MailingListModel> SaveAsync(bool enabled, string heading, string text) =>
            new SaveMailingListSettingsCommandHandler(host.Context, Publisher()).Handle(new SaveMailingListSettingsCommand(enabled, heading, text), CancellationToken.None);

        private SubscribeCommandHandler Handler()
        {
            var check = new Mock<IHumanVerificationService>();
            check.Setup(c => c.VerifyAsync(It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>())).ReturnsAsync(() => human);
            var emails = new Mock<IEmailService>();
            emails.Setup(e => e.SendAsync(It.IsAny<OutgoingEmail>(), It.IsAny<CancellationToken>()))
                .Returns((OutgoingEmail email, CancellationToken _) =>
                {
                    if (emailFails)
                    {
                        throw new InvalidOperationException("The email service could not be reached.");
                    }
                    sent.Add(email);
                    return Task.FromResult<string?>("email-1");
                });
            var resend = new Mock<ITenantSettings<ResendSettings>>();
            resend.Setup(r => r.Value).Returns(new ResendSettings { ToEmailAddress = "owner@example.com" });
            return new SubscribeCommandHandler(host.Context, check.Object, emails.Object, resend.Object, Accessor(), Clock(), NullLogger<SubscribeCommandHandler>.Instance);
        }

        private Task<bool> SubscribeAsync(string email, string? name = null) =>
            Handler().Handle(new SubscribeCommand(email, name, "turnstile-token"), CancellationToken.None);

        private Task<SubscriptionModel> ConfirmAsync(string token) =>
            new ConfirmSubscriptionCommandHandler(host.Context, Clock()).Handle(new ConfirmSubscriptionCommand(token), CancellationToken.None);

        private Task<SubscriptionModel> LeaveAsync(string token) =>
            new LeaveMailingListCommandHandler(host.Context, Clock()).Handle(new LeaveMailingListCommand(token), CancellationToken.None);

        private static string Token(OutgoingEmail email) => System.Text.RegularExpressions.Regex.Match(email.TextBody!, @"#c\.([A-Za-z0-9_-]{43})").Groups[1].Value;

        private sealed class Edge : ISiteContentEdge
        {
            public Dictionary<int, string> Written { get; } = [];

            public Task WriteVersionAsync(string tenantIdentifier, int version, string templateKey, int templateVersion, string json, CancellationToken cancellationToken)
            {
                Written[version] = json;
                return Task.CompletedTask;
            }

            public Task PointToVersionAsync(string tenantIdentifier, int version, CancellationToken cancellationToken) => Task.CompletedTask;
        }
    }
}
