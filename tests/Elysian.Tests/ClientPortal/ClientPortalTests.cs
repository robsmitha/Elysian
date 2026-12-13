using Elysian.Application.Behaviors;
using Elysian.Application.Exceptions;
using Elysian.Application.Features.ClientPortal;
using Elysian.Application.Features.Contracts;
using Elysian.Application.Features.Invoices;
using Elysian.Application.Features.Studio.Commands;
using Elysian.Application.Features.Studio;
using Elysian.Application.Interfaces;
using Elysian.Domain.Constants;
using Elysian.Domain.Data;
using Elysian.Domain.Platforms;
using Elysian.Infrastructure.Settings;
using Finbuckle.MultiTenant.Abstractions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace Elysian.Tests.ClientPortal
{
    public class ClientPortalTests : IDisposable
    {
        private static readonly DateTimeOffset Now = new(2026, 12, 14, 15, 0, 0, TimeSpan.Zero);

        private readonly TestHost host = new();
        private readonly List<OutgoingEmail> sent = [];
        private readonly StudioContact ana;
        private readonly StudioContact ben;
        private DateTimeOffset now = Now;
        private bool human = true;

        public ClientPortalTests()
        {
            ana = new StudioContact { ContactId = Guid.NewGuid(), Name = "Ana Lima", Email = "ana@example.com", Status = StudioContactStatuses.Client, Source = "manual" };
            ben = new StudioContact { ContactId = Guid.NewGuid(), Name = "Ben Ortiz", Email = "ben@example.com", Status = StudioContactStatuses.Client, Source = "manual" };
            host.Context.StudioContacts.AddRange(ana, ben);
            host.Context.TenantDomains.Add(new TenantDomain { Host = "friend.example.com", Kind = TenantDomainKinds.Custom, Status = TenantDomainStatuses.Active, IsPrimary = true });
            host.Context.SaveChanges();
        }

        public void Dispose() => host.Dispose();

        [Fact]
        public void The_page_needs_the_studio_module_and_never_prints_a_token()
        {
            Assert.Equal(ModuleNames.Studio, RequestModules.For(typeof(RequestClientPortalLinkCommand)));
            Assert.Equal(ModuleNames.Studio, RequestModules.For(typeof(OpenClientPortalCommand)));
            Assert.DoesNotContain("tok", new OpenClientPortalCommand("tok-secret").ToString());
            Assert.DoesNotContain("ana@", new RequestClientPortalLinkCommand("ana@example.com", "t").ToString());
        }

        [Fact]
        public async Task Asking_always_answers_the_same_and_only_a_client_is_sent_a_link()
        {
            var validator = new RequestClientPortalLinkCommandValidator();
            Assert.False(validator.Validate(new RequestClientPortalLinkCommand("not an address", "t")).IsValid);
            Assert.False(validator.Validate(new RequestClientPortalLinkCommand("ana@example.com", "")).IsValid);
            // A bot that fills the hidden field is told it worked and nothing is checked
            Assert.True(validator.Validate(new RequestClientPortalLinkCommand("", "", "http://spam")).IsValid);

            Assert.True(await AskAsync("stranger@example.com"));
            Assert.True(await AskAsync("ana@example.com", website: "http://spam"));
            Assert.Empty(sent);

            Assert.True(await AskAsync(" Ana@Example.com "));
            var email = Assert.Single(sent);
            Assert.Equal(("ana@example.com", "Your link to Test App"), (email.To, email.Subject));
            Assert.Contains("works for 24 hours", email.TextBody);
            Assert.DoesNotContain(TokenIn(email), string.Join('|', await host.Context.ClientLinks.Select(l => l.TokenHash).ToListAsync()));
        }

        [Fact]
        public async Task Someone_who_is_not_shown_to_be_human_is_refused_and_nothing_is_sent()
        {
            human = false;
            await Assert.ThrowsAsync<CustomValidationException>(() => AskAsync("ana@example.com"));
            Assert.Empty(sent);
        }

        [Fact]
        public async Task An_address_is_sent_a_few_links_an_hour_at_most()
        {
            for (var i = 0; i < 6; i++)
            {
                await AskAsync("ana@example.com");
            }
            Assert.Equal(ClientPortals.MaxLinksAnHour, sent.Count);

            now = Now.AddMinutes(61);
            await AskAsync("ana@example.com");
            Assert.Equal(ClientPortals.MaxLinksAnHour + 1, sent.Count);
        }

        [Fact]
        public async Task The_page_shows_what_was_sent_to_that_client_and_nothing_else()
        {
            // Ana: a signed contract, one out, a draft, and one withdrawn; an invoice out and a draft
            var signed = await ContractAsync(ana, "Wedding agreement", send: true);
            await ContractAsync(ana, "Album agreement", send: true);
            await ContractAsync(ana, "Unsent draft", send: false);
            var withdrawn = await ContractAsync(ana, "Withdrawn agreement", send: true);
            await new VoidContractCommandHandler(host.Context, Clock()).Handle(new VoidContractCommand(withdrawn), CancellationToken.None);
            var invoice = await InvoiceAsync(ana, "Wedding photography", send: true);
            await InvoiceAsync(ana, "Draft invoice", send: false);
            // Ben has his own
            await ContractAsync(ben, "Ben's agreement", send: true);
            await InvoiceAsync(ben, "Ben's invoice", send: true);
            sent.Clear();

            await AskAsync("ana@example.com");
            var token = TokenIn(sent[0]);
            sent.Clear();
            var page = await OpenAsync(token);

            Assert.Equal(("Test App", "Ana Lima"), (page.SiteName, page.ClientName));
            Assert.Equal(["Album agreement", "Wedding agreement"], page.Contracts.Select(c => c.Title).Order());
            var theirs = Assert.Single(page.Invoices);
            Assert.Equal(("Wedding photography", 45000L, 0L, "2027-01-09"), (theirs.Title, theirs.Total, theirs.Paid, theirs.NextDueOn));

            // Each has a link that opens it, and only it
            var openedContract = await new OpenClientContractCommandHandler(host.Context, Accessor(), Clock())
                .Handle(new OpenClientContractCommand(page.Contracts.Single(c => c.Title == "Wedding agreement").Link), CancellationToken.None);
            Assert.Equal("Wedding agreement", openedContract.Title);
            var openedInvoice = await new OpenClientInvoiceCommandHandler(host.Context, Accessor(), Clock()).Handle(new OpenClientInvoiceCommand(theirs.Link), CancellationToken.None);
            Assert.Equal(invoice, (await host.Context.Invoices.SingleAsync(i => i.Number == openedInvoice.Number && i.Title == "Wedding photography")).InvoiceId);
            // A link to a contract is not a link to the page, nor the other way round
            await Assert.ThrowsAsync<NotFoundException>(() => OpenAsync(page.Contracts[0].Link));
            await Assert.ThrowsAsync<NotFoundException>(() => new OpenClientInvoiceCommandHandler(host.Context, Accessor(), Clock()).Handle(new OpenClientInvoiceCommand(token), CancellationToken.None));
            Assert.NotEqual(Guid.Empty, signed);
        }

        [Fact]
        public async Task A_link_stops_after_a_day_and_another_site_cannot_use_it()
        {
            await AskAsync("ana@example.com");
            var token = TokenIn(sent[0]);

            var other = new ElysianTenantInfo { Id = "tenant-2", Identifier = "other", Name = "Another Site" };
            var (theirs, _) = host.AsTenant(other);
            await Assert.ThrowsAsync<NotFoundException>(() => new OpenClientPortalCommandHandler(theirs, Accessor(other), Clock()).Handle(new OpenClientPortalCommand(token), CancellationToken.None));
            await Assert.ThrowsAsync<NotFoundException>(() => OpenAsync("nope"));

            now = Now.AddHours(ClientPortals.HoursLinkWorks).AddMinutes(1);
            await Assert.ThrowsAsync<NotFoundException>(() => OpenAsync(token));
        }

        [Fact]
        public async Task Links_that_stopped_working_are_cleared_away_by_the_sweep()
        {
            await AskAsync("ana@example.com");
            await OpenAsync(TokenIn(sent[0]));
            Assert.NotEmpty(await host.Context.ClientLinks.ToListAsync());

            now = Now.AddDays(3);
            await new RunStudioSweepCommandHandler(
                new StudioEmailSweep(host.Context, Emails(), Resend(), Accessor(), Clock(), NullLogger<StudioEmailSweep>.Instance), host.Context, Clock())
                .Handle(new RunStudioSweepCommand(), CancellationToken.None);

            Assert.Empty(await host.Context.ClientLinks.ToListAsync());
        }

        // ---- Helpers

        private TimeProvider Clock()
        {
            var clock = new Mock<TimeProvider>();
            clock.Setup(c => c.GetUtcNow()).Returns(() => now);
            return clock.Object;
        }

        private IEmailService Emails()
        {
            var emails = new Mock<IEmailService>();
            emails.Setup(e => e.SendAsync(It.IsAny<OutgoingEmail>(), It.IsAny<CancellationToken>()))
                .Returns((OutgoingEmail email, CancellationToken _) =>
                {
                    sent.Add(email);
                    return Task.FromResult<string?>("email-1");
                });
            return emails.Object;
        }

        private IHumanVerificationService Humans()
        {
            var humans = new Mock<IHumanVerificationService>();
            humans.Setup(h => h.VerifyAsync(It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>())).ReturnsAsync(() => human);
            return humans.Object;
        }

        private static ITenantSettings<ResendSettings> Resend()
        {
            var resend = new Mock<ITenantSettings<ResendSettings>>();
            resend.Setup(r => r.Value).Returns(new ResendSettings { ToEmailAddress = "owner@example.com" });
            return resend.Object;
        }

        private static IMultiTenantContextAccessor<ElysianTenantInfo> Accessor(ElysianTenantInfo? tenant = null)
        {
            var accessor = new Mock<IMultiTenantContextAccessor<ElysianTenantInfo>>();
            accessor.Setup(a => a.MultiTenantContext).Returns(() => new MultiTenantContext<ElysianTenantInfo>(tenant ?? TestHost.Tenant));
            return accessor.Object;
        }

        private static string TokenIn(OutgoingEmail email) => email.TextBody![(email.TextBody.IndexOf("/client#", StringComparison.Ordinal) + 8)..][..43];

        private Task<bool> AskAsync(string email, string? website = null) =>
            new RequestClientPortalLinkCommandHandler(host.Context, Humans(), Emails(), Resend(), Accessor(), Clock(), NullLogger<RequestClientPortalLinkCommandHandler>.Instance)
                .Handle(new RequestClientPortalLinkCommand(email, "turnstile", website), CancellationToken.None);

        private Task<ClientPortalModel> OpenAsync(string token) =>
            new OpenClientPortalCommandHandler(host.Context, Accessor(), Clock()).Handle(new OpenClientPortalCommand(token), CancellationToken.None);

        private async Task<Guid> ContractAsync(StudioContact contact, string title, bool send)
        {
            var draft = await new CreateContractCommandHandler(host.Context, Accessor(), Clock()).Handle(new CreateContractCommand(contact.ContactId, null, null, title), CancellationToken.None);
            await new UpdateContractCommandHandler(host.Context).Handle(new UpdateContractCommand(draft.ContractId, title, Elysian.Tests.RichText.Docs.Str("Words.")), CancellationToken.None);
            if (send)
            {
                await new SendContractCommandHandler(host.Context, Emails(), Resend(), Accessor(), Clock()).Handle(new SendContractCommand(draft.ContractId, "Rob Smith"), CancellationToken.None);
            }
            return draft.ContractId;
        }

        private async Task<Guid> InvoiceAsync(StudioContact contact, string title, bool send)
        {
            var draft = await new CreateInvoiceCommandHandler(host.Context).Handle(new CreateInvoiceCommand(contact.ContactId, null, title), CancellationToken.None);
            await new UpdateInvoiceCommandHandler(host.Context)
                .Handle(new UpdateInvoiceCommand(draft.InvoiceId, title, null, [new("Session", 1, 45000)], [new("2027-01-09", 45000)]), CancellationToken.None);
            if (send)
            {
                await new SendInvoiceCommandHandler(host.Context, Emails(), Resend(), Accessor(), Clock()).Handle(new SendInvoiceCommand(draft.InvoiceId), CancellationToken.None);
            }
            return draft.InvoiceId;
        }
    }
}
