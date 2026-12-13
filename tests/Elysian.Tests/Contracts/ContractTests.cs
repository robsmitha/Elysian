using System.Reflection;
using System.Text.Json;
using Elysian.Application.Behaviors;
using Elysian.Application.Exceptions;
using Elysian.Application.Features.Contracts;
using Elysian.Application.Features.Studio;
using Elysian.Application.Features.Studio.Commands;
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
using Elysian.Tests.RichText;
using Moq;

namespace Elysian.Tests.Contracts
{
    using RichText = Elysian.Application.Features.RichText.RichText;

    public class ContractTests : IDisposable
    {
        private static readonly DateTimeOffset Now = new(2026, 12, 14, 15, 0, 0, TimeSpan.Zero);

        private readonly TestHost host = new();
        private readonly List<OutgoingEmail> sent = [];
        private readonly StudioContact contact;
        private DateTimeOffset now = Now;
        private bool emailDown;

        public ContractTests()
        {
            contact = new StudioContact { ContactId = Guid.NewGuid(), Name = "Ana Lima", Email = "ana@example.com", Status = StudioContactStatuses.Lead, Source = "manual" };
            host.Context.StudioContacts.Add(contact);
            host.Context.TenantDomains.Add(new TenantDomain { Host = "friend.example.com", Kind = TenantDomainKinds.Custom, Status = TenantDomainStatuses.Active, IsPrimary = true });
            host.Context.SaveChanges();
        }

        public void Dispose() => host.Dispose();

        [Fact]
        public void Contracts_need_the_studio_module_and_only_the_clients_two_requests_are_open()
        {
            Assert.Equal(ModuleNames.Studio, RequestModules.For(typeof(GetContractsQuery)));
            Assert.Equal(ModuleNames.Studio, RequestModules.For(typeof(SignClientContractCommand)));

            var open = typeof(GetContractsQuery).Assembly.GetTypes()
                .Where(t => t.Namespace == "Elysian.Application.Features.Contracts"
                    && t.GetInterfaces().Any(i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(MediatR.IRequest<>))
                    && t.GetCustomAttribute<AuthorizeAttribute>() == null)
                .Select(t => t.Name).Order();
            Assert.Equal([nameof(OpenClientContractCommand), nameof(SendBookingContractsCommand), nameof(SignClientContractCommand)], open);
            // Neither ever prints a token
            Assert.DoesNotContain("tok", new SignClientContractCommand("tok-secret", "A", true).ToString());
            Assert.DoesNotContain("tok", new OpenClientContractCommand("tok-secret").ToString());
        }

        [Fact]
        public async Task A_site_starts_with_a_sample_template_that_says_it_is_not_legal_advice()
        {
            var model = await new GetContractsQueryHandler(host.Context).Handle(new GetContractsQuery(), CancellationToken.None);

            var sample = Assert.Single(model.Templates);
            Assert.Contains("not legal advice", Docs.Text(sample.Body));
            Assert.Null(Elysian.Application.Features.Contracts.Contracts.BodyProblem(Docs.Stored(sample.Body), forTemplate: true));
            // It is a document that shows what one can hold: a title, headings, a list, and details to fill in
            Assert.Equal(Elysian.Application.Features.Contracts.Contracts.SampleBody, Docs.Stored(sample.Body));
            Assert.Equal(Elysian.Application.Features.Contracts.Contracts.SampleBody, (await host.Context.ContractTemplates.AsNoTracking().SingleAsync()).Body);
            Assert.Contains("heading", Docs.Types(sample.Body));
            Assert.Contains("bulletList", Docs.Types(sample.Body));
            Assert.Contains("{{client_full_name}}", Docs.Text(sample.Body));
            Assert.Contains("""{"type":"mergeTag","attrs":{"name":"client_full_name"}}""", Docs.Stored(sample.Body));
            // And it passes the same check a photographer's own template does
            Assert.True(new SaveContractTemplateCommandValidator().Validate(new SaveContractTemplateCommand(null, "Copy", sample.Body)).IsValid);

            // A contract made from it has the client's details as words, and its formatting
            var draft = await CreateAsync(sample.TemplateId);
            Assert.Contains("Ana Lima", Docs.Text(draft.Body));
            Assert.DoesNotContain("client_full_name", Docs.Stored(draft.Body));
            Assert.Contains("bulletList", Docs.Types(draft.Body));
            Assert.True(model.CanSend);
            Assert.Single((await new GetContractsQueryHandler(host.Context).Handle(new GetContractsQuery(), CancellationToken.None)).Templates);
        }

        [Fact]
        public async Task A_contract_is_made_from_a_template_with_the_clients_details_and_a_tag_with_nothing_to_say_is_left_to_see()
        {
            var template = await TemplateAsync("Hello {{client_full_name}} of {{site_name}}, on {{today}}.\n\n## {{session_name}}");

            var draft = await CreateAsync(template);

            Assert.Equal(ContractStatuses.Draft, draft.Status);
            Assert.Equal("Hello Ana Lima of Test App, on December 14, 2026.\n\n## {{session_name}}", Docs.Text(draft.Body));
            // What was filled in is words now; what couldn't be is still the tag
            Assert.Equal(Docs.Doc(Docs.P(Docs.T("Hello Ana Lima of Test App, on December 14, 2026.")), Docs.P(Docs.T("## "), Docs.Tag("session_name"))), Docs.Stored(draft.Body));
            // It can't go out with a tag still in it
            var refused = await Assert.ThrowsAsync<ConflictException>(() => SendAsync(draft.ContractId));
            Assert.Contains("{{session_name}} is still in the words", refused.Message);
            Assert.Empty(sent);

            // Nor with one typed as words in its place
            await new UpdateContractCommandHandler(host.Context).Handle(new UpdateContractCommand(draft.ContractId, "Agreement", Docs.Words("For {{session_name}}.")), CancellationToken.None);
            Assert.Contains("{{session_name}} is still in the words", (await Assert.ThrowsAsync<ConflictException>(() => SendAsync(draft.ContractId))).Message);
        }

        [Fact]
        public async Task A_template_holds_formatted_words_and_only_the_details_a_contract_can_fill()
        {
            var validator = new SaveContractTemplateCommandValidator();
            string[] Problems(JsonElement? body) => [.. validator.Validate(new SaveContractTemplateCommand(null, "Mine", body)).Errors
                .Where(e => e.PropertyName == nameof(SaveContractTemplateCommand.Body)).Select(e => e.ErrorMessage)];

            var body = Docs.Doc(Docs.H(2, Docs.T("Agreement")), Docs.P(Docs.T("Between "), Docs.Tag("client_full_name"), Docs.T(" and "), Docs.Tag("site_name"), Docs.T(".", "bold")),
                Docs.Ul(Docs.P(Docs.T("Be kind."))));
            Assert.Empty(Problems(Docs.Json(body)));
            Assert.Equal([Elysian.Application.Features.Contracts.Contracts.NoWords], Problems(null));
            Assert.Equal([Elysian.Application.Features.Contracts.Contracts.NoWords], Problems(Docs.Of(Docs.P())));
            Assert.Equal([RichText.UnknownTag("code")], Problems(Docs.Of(Docs.P(Docs.Tag("code")))));
            Assert.Equal([RichText.UnknownTag("nope")], Problems(Docs.Words("Dear {{nope}}")));
            Assert.Equal([RichText.TypedTag("site_name")], Problems(Docs.Words("From {{site_name}}")));
            Assert.Equal([RichText.Broken], Problems(Docs.Json("""{"type":"doc","content":[{"type":"paragraph","content":[{"type":"text","text":"x","marks":[{"type":"code"}]}]}]}""")));
            Assert.Equal([RichText.NotHere("A photo")], Problems(Docs.Of(Docs.Photo(Guid.NewGuid()))));
            Assert.Equal([RichText.TooLong(ContractTemplate.MaxBodyLength + 1, ContractTemplate.MaxBodyLength)], Problems(Docs.Words(new string('a', ContractTemplate.MaxBodyLength + 1))));

            // Kept in its one canonical form, and given back as it is kept
            var saved = await new SaveContractTemplateCommandHandler(host.Context).Handle(new SaveContractTemplateCommand(null, "Mine", Docs.Json(body)), CancellationToken.None);
            Assert.Equal(body, Docs.Stored(saved.Templates.Single(t => t.Name == "Mine").Body));
            Assert.Equal(body, (await host.Context.ContractTemplates.AsNoTracking().SingleAsync(t => t.Name == "Mine")).Body);

            // One written as plain words before there was an editor reads as paragraphs, its tags as tags
            var old = await host.Context.ContractTemplates.SingleAsync(t => t.Name == "Mine");
            old.Body = "Dear {{client_full_name}},\n\n<script>alert(1)</script>";
            await host.Context.SaveChangesAsync();
            var read = (await new GetContractsQueryHandler(host.Context).Handle(new GetContractsQuery(), CancellationToken.None)).Templates.Single(t => t.Name == "Mine");
            Assert.Equal(Docs.Doc(Docs.P(Docs.T("Dear "), Docs.Tag("client_full_name"), Docs.T(",")), Docs.P(Docs.T("<script>alert(1)</script>"))), Docs.Stored(read.Body));
        }

        [Fact]
        public async Task Sending_freezes_the_words_and_emails_a_link_whose_token_is_not_kept()
        {
            var draft = await DraftAsync("## Terms\n\nBe kind.");

            var out_ = await SendAsync(draft.ContractId);

            Assert.Equal((ContractStatuses.Sent, "Rob Smith", Now), (out_.Status, out_.OwnerName, out_.SentAt));
            // The fingerprint is of the stored words exactly: the document's canonical JSON, byte for byte
            var stored = (await host.Context.Contracts.AsNoTracking().SingleAsync()).Body;
            Assert.Equal(Docs.Doc(Docs.P(Docs.T("## Terms")), Docs.P(Docs.T("Be kind."))), stored);
            Assert.Equal(stored, Docs.Stored(out_.Body));
            Assert.Equal(Elysian.Application.Features.Contracts.Contracts.Hash(stored), out_.BodyHash);
            var email = Assert.Single(sent);
            Assert.Equal("ana@example.com", email.To);
            var token = TokenIn(email);
            Assert.DoesNotContain(token, string.Join('|', await host.Context.ClientLinks.Select(l => l.TokenHash).ToListAsync()));

            var frozen = await Assert.ThrowsAsync<ConflictException>(() => new UpdateContractCommandHandler(host.Context)
                .Handle(new UpdateContractCommand(draft.ContractId, "T", Docs.Words("Other words")), CancellationToken.None));
            Assert.Equal(UpdateContractCommandHandler.Frozen, frozen.Message);
            Assert.Equal(stored, (await host.Context.Contracts.AsNoTracking().SingleAsync()).Body);
            await Assert.ThrowsAsync<ConflictException>(() => new DeleteContractCommandHandler(host.Context).Handle(new DeleteContractCommand(draft.ContractId), CancellationToken.None));
        }

        [Fact]
        public async Task A_draft_typed_before_there_was_an_editor_is_sent_and_signed_as_the_document_it_reads_as()
        {
            var draft = await CreateAsync(null);
            var row = await host.Context.Contracts.SingleAsync();
            row.Body = "Terms\n\nBe <b>kind</b>.";
            await host.Context.SaveChangesAsync();
            var expected = Docs.Doc(Docs.P(Docs.T("Terms")), Docs.P(Docs.T("Be <b>kind</b>.")));
            Assert.Equal(expected, Docs.Stored((await new GetContractQueryHandler(host.Context).Handle(new GetContractQuery(draft.ContractId), CancellationToken.None)).Body));

            var out_ = await SendAsync(draft.ContractId);

            // What is frozen and fingerprinted is the document the client is shown, not the old text
            host.Context.ChangeTracker.Clear();
            var stored = (await host.Context.Contracts.AsNoTracking().SingleAsync()).Body;
            Assert.Equal(expected, stored);
            Assert.Equal(Elysian.Application.Features.Contracts.Contracts.Hash(expected), out_.BodyHash);
            Assert.Equal(expected, Docs.Stored((await OpenAsync(TokenIn(sent[0]))).Body));
            await SignAsync(TokenIn(sent[0]), "Ana Lima");
            Assert.Equal(out_.BodyHash, (await host.Context.ContractSignatures.SingleAsync()).BodyHash);
        }

        [Fact]
        public async Task A_contract_whose_email_never_left_is_still_a_draft()
        {
            var draft = await DraftAsync("Words.");
            emailDown = true;

            await Assert.ThrowsAsync<InvalidOperationException>(() => SendAsync(draft.ContractId));

            host.Context.ChangeTracker.Clear();
            Assert.Equal(ContractStatuses.Draft, (await host.Context.Contracts.SingleAsync()).Status);
            Assert.Empty(await host.Context.ClientLinks.ToListAsync());
        }

        [Fact]
        public async Task The_client_opens_reads_and_signs_and_what_they_did_is_recorded_once()
        {
            var draft = await DraftAsync("## Terms\n\nBe <b>kind</b>.");
            await SendAsync(draft.ContractId);
            var token = TokenIn(sent[0]);
            sent.Clear();

            now = Now.AddHours(2);
            var seen = await OpenAsync(token);
            Assert.Equal((ContractStatuses.Viewed, "Test App", "Ana Lima", "Rob Smith"), (seen.Status, seen.SiteName, seen.ClientName, seen.OwnerName));
            Assert.Null(seen.SignedName);

            var signer = new SignClientContractCommandValidator();
            Assert.False(signer.Validate(new SignClientContractCommand(token, "Ana Lima", false)).IsValid);
            Assert.False(signer.Validate(new SignClientContractCommand(token, " ", true)).IsValid);

            now = Now.AddHours(3);
            var signed = await SignAsync(token, "  Ana  M. Lima ");
            Assert.Equal((ContractStatuses.Signed, "Ana M. Lima", now), (signed.Status, signed.SignedName, signed.SignedAt));

            var record = await host.Context.ContractSignatures.SingleAsync();
            Assert.Equal(("ana@example.com", "203.0.113.9", "TestBrowser/1.0", Elysian.Application.Features.Contracts.Contracts.Consent),
                (record.Email, record.IpAddress, record.UserAgent, record.Consent));
            Assert.Equal(Elysian.Application.Features.Contracts.Contracts.Hash((await host.Context.Contracts.AsNoTracking().SingleAsync()).Body), record.BodyHash);
            Assert.Equal(Docs.Doc(Docs.P(Docs.T("## Terms")), Docs.P(Docs.T("Be <b>kind</b>."))), Docs.Stored(seen.Body));

            // A copy to each side, with the words as text and the record
            Assert.Equal(["ana@example.com", "owner@example.com"], sent.Select(e => e.To));
            Assert.All(sent, e => Assert.Contains("Fingerprint of the words signed (SHA-256): " + record.BodyHash, e.TextBody));
            Assert.All(sent, e => Assert.DoesNotContain("<b>kind</b>", e.HtmlBody));
            Assert.All(sent, e => Assert.Contains("Be <b>kind</b>.", e.TextBody));
            Assert.All(sent, e => Assert.DoesNotContain("\"type\"", e.TextBody + e.HtmlBody));

            // Signing again finds the first and records nothing new
            now = Now.AddHours(4);
            Assert.Equal(Now.AddHours(3), (await SignAsync(token, "Someone Else")).SignedAt);
            Assert.Equal(1, await host.Context.ContractSignatures.CountAsync());
            Assert.Equal(2, sent.Count);

            // The owner sees the record, and a signed contract can't be withdrawn or sent again
            var owner = await new GetContractQueryHandler(host.Context).Handle(new GetContractQuery(draft.ContractId), CancellationToken.None);
            Assert.Equal("Ana M. Lima", owner.Signature!.Name);
            await Assert.ThrowsAsync<ConflictException>(() => new VoidContractCommandHandler(host.Context, Clock()).Handle(new VoidContractCommand(draft.ContractId), CancellationToken.None));
            await Assert.ThrowsAsync<ConflictException>(() => SendAsync(draft.ContractId));
            // The link goes on opening the signed copy
            now = Now.AddDays(200);
            Assert.Equal(ContractStatuses.Signed, (await OpenAsync(token)).Status);
        }

        [Fact]
        public async Task The_signature_stands_when_the_copies_cannot_be_emailed()
        {
            var draft = await DraftAsync("Words.");
            await SendAsync(draft.ContractId);
            var token = TokenIn(sent[0]);
            emailDown = true;

            Assert.Equal(ContractStatuses.Signed, (await SignAsync(token, "Ana Lima")).Status);
            Assert.Equal(1, await host.Context.ContractSignatures.CountAsync());
        }

        [Fact]
        public async Task A_link_that_is_wrong_expired_or_withdrawn_opens_nothing()
        {
            var draft = await DraftAsync("Words.");
            await SendAsync(draft.ContractId);
            var token = TokenIn(sent[0]);

            await Assert.ThrowsAsync<NotFoundException>(() => OpenAsync("nope"));
            await Assert.ThrowsAsync<NotFoundException>(() => OpenAsync(new string('a', 43)));

            await new VoidContractCommandHandler(host.Context, Clock()).Handle(new VoidContractCommand(draft.ContractId), CancellationToken.None);
            await Assert.ThrowsAsync<NotFoundException>(() => OpenAsync(token));
            await Assert.ThrowsAsync<NotFoundException>(() => SignAsync(token, "Ana Lima"));

            var second = await DraftAsync("Words.");
            await SendAsync(second.ContractId);
            now = Now.AddDays(Contract.DaysToSign + 1);
            await Assert.ThrowsAsync<NotFoundException>(() => OpenAsync(TokenIn(sent[^1])));
        }

        [Fact]
        public async Task Another_site_cannot_open_this_sites_link_or_see_its_contracts()
        {
            var draft = await DraftAsync("Words.");
            await SendAsync(draft.ContractId);
            var token = TokenIn(sent[0]);

            var other = new ElysianTenantInfo { Id = "tenant-2", Identifier = "other", Name = "Another Site" };
            var (theirs, _) = host.AsTenant(other);
            await Assert.ThrowsAsync<NotFoundException>(() => new OpenClientContractCommandHandler(theirs, Accessor(other), Clock()).Handle(new OpenClientContractCommand(token), CancellationToken.None));
            await Assert.ThrowsAsync<NotFoundException>(() => new GetContractQueryHandler(theirs).Handle(new GetContractQuery(draft.ContractId), CancellationToken.None));
            // Nor make a contract for this site's contact
            await Assert.ThrowsAsync<ConflictException>(() => new CreateContractCommandHandler(theirs, Accessor(other), Clock())
                .Handle(new CreateContractCommand(contact.ContactId, null, null, "T"), CancellationToken.None));
        }

        [Fact]
        public async Task An_unsigned_contract_is_reminded_with_a_new_link_and_a_signed_one_is_not()
        {
            var steps = new SaveEmailStepCommandHandler(host.Context, Resend(), Clock());
            await steps.Handle(new SaveEmailStepCommand(null, EmailTriggers.ContractUnsigned, 2, true, "Please sign {{document_name}}", Docs.Str("Hi {{client_name}}")), CancellationToken.None);
            now = Now.AddMinutes(1);
            var first = await DraftAsync("Words.", "Wedding agreement");
            await SendAsync(first.ContractId);
            var second = await DraftAsync("Words.", "Portrait agreement");
            await SendAsync(second.ContractId);
            await SignAsync(TokenIn(sent[1]), "Ana Lima");
            sent.Clear();

            var sweep = new StudioEmailSweep(host.Context, Emails(), Resend(), Accessor(TestHost.Tenant), Clock(), NullLogger<StudioEmailSweep>.Instance);
            Assert.Equal(1, await sweep.PlanAsync(CancellationToken.None));
            now = Now.AddDays(2).AddMinutes(5);
            Assert.Equal("sent 1, skipped 0, waiting 0, failed 0", await sweep.SendDueAsync(CancellationToken.None));

            var reminder = Assert.Single(sent);
            Assert.Equal("Please sign Wedding agreement", reminder.Subject);
            // Its link is a new one, and it opens the same contract
            Assert.Equal("Wedding agreement", (await OpenAsync(TokenIn(reminder))).Title);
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
                    if (emailDown)
                    {
                        throw new InvalidOperationException("The email service could not be reached.");
                    }
                    sent.Add(email);
                    return Task.FromResult<string?>("email-1");
                });
            return emails.Object;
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

        private static string TokenIn(OutgoingEmail email) => email.TextBody![(email.TextBody.IndexOf("/client/contract#", StringComparison.Ordinal) + 17)..][..43];

        private async Task<Guid> TemplateAsync(string body) =>
            (await new SaveContractTemplateCommandHandler(host.Context).Handle(new SaveContractTemplateCommand(null, "Mine", Docs.Str(body)), CancellationToken.None))
                .Templates.Single(t => t.Name == "Mine").TemplateId;

        private Task<ContractModel> CreateAsync(Guid? templateId, string title = "Agreement") =>
            new CreateContractCommandHandler(host.Context, Accessor(), Clock()).Handle(new CreateContractCommand(contact.ContactId, templateId, null, title), CancellationToken.None);

        private async Task<ContractModel> DraftAsync(string body, string title = "Agreement")
        {
            var draft = await CreateAsync(null, title);
            return await new UpdateContractCommandHandler(host.Context).Handle(new UpdateContractCommand(draft.ContractId, title, Docs.Str(body)), CancellationToken.None);
        }

        private Task<ContractModel> SendAsync(Guid contractId) =>
            new SendContractCommandHandler(host.Context, Emails(), Resend(), Accessor(), Clock()).Handle(new SendContractCommand(contractId, " Rob  Smith "), CancellationToken.None);

        private Task<ClientContractModel> OpenAsync(string token) =>
            new OpenClientContractCommandHandler(host.Context, Accessor(), Clock()).Handle(new OpenClientContractCommand(token), CancellationToken.None);

        private Task<ClientContractModel> SignAsync(string token, string name) =>
            new SignClientContractCommandHandler(host.Context, Emails(), Resend(), Accessor(), Clock(), NullLogger<SignClientContractCommandHandler>.Instance)
                .Handle(new SignClientContractCommand(token, name, true) { RemoteIp = "203.0.113.9", UserAgent = "TestBrowser/1.0" }, CancellationToken.None);
    }
}
