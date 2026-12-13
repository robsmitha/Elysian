using System.Reflection;
using Elysian.Application.Behaviors;
using Elysian.Application.Exceptions;
using Elysian.Application.Features.Invoices;
using Elysian.Application.Features.Studio;
using Elysian.Application.Features.Studio.Commands;
using Elysian.Application.Interfaces;
using Elysian.Domain.Constants;
using Elysian.Domain.Data;
using Elysian.Domain.Platforms;
using Elysian.Domain.Security;
using Elysian.Infrastructure.Settings;
using Finbuckle.MultiTenant.Abstractions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace Elysian.Tests.Invoices
{
    public class InvoiceTests : IDisposable
    {
        private static readonly DateTimeOffset Now = new(2026, 12, 14, 15, 0, 0, TimeSpan.Zero);

        private readonly TestHost host = new();
        private readonly List<OutgoingEmail> sent = [];
        private readonly StudioContact contact;
        private DateTimeOffset now = Now;
        private bool emailDown;

        public InvoiceTests()
        {
            contact = new StudioContact { ContactId = Guid.NewGuid(), Name = "Ana Lima", Email = "ana@example.com", Status = StudioContactStatuses.Lead, Source = "manual" };
            host.Context.StudioContacts.Add(contact);
            host.Context.TenantDomains.Add(new TenantDomain { Host = "friend.example.com", Kind = TenantDomainKinds.Custom, Status = TenantDomainStatuses.Active, IsPrimary = true });
            host.Context.SaveChanges();
        }

        public void Dispose() => host.Dispose();

        [Fact]
        public void Invoices_need_the_studio_module_and_only_the_clients_page_is_open()
        {
            Assert.Equal(ModuleNames.Studio, RequestModules.For(typeof(GetInvoicesQuery)));
            Assert.Equal(ModuleNames.Studio, RequestModules.For(typeof(OpenClientInvoiceCommand)));

            var requests = typeof(GetInvoicesQuery).Assembly.GetTypes()
                .Where(t => t.Namespace == "Elysian.Application.Features.Invoices"
                    && t.GetInterfaces().Any(i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(MediatR.IRequest<>)))
                .ToDictionary(t => t.Name, t => t.GetCustomAttribute<AuthorizeAttribute>()?.Policy);
            // Open to a client by their link's token, and the job that asks Stripe, which only the queue runs
            Assert.Equal([nameof(CheckInvoiceRefundsCommand), nameof(OpenClientInvoiceCommand), nameof(SettleInvoicePaymentsCommand), nameof(StartClientInvoicePaymentCommand)],
                requests.Where(r => r.Value == null).Select(r => r.Key).Order());
            Assert.All(requests.Where(r => r.Key.StartsWith("Get")), r => Assert.Equal(PolicyNames.ClientRead, r.Value));
            Assert.Equal(PolicyNames.ClientDelete, requests[nameof(DeleteInvoiceCommand)]);
            Assert.DoesNotContain("tok", new OpenClientInvoiceCommand("tok-secret").ToString());
        }

        [Fact]
        public void Lines_and_a_plan_are_checked_before_they_are_kept()
        {
            Assert.Null(Elysian.Application.Features.Invoices.Invoices.LinesProblem([new("Session", 1, 45000)]));
            Assert.NotNull(Elysian.Application.Features.Invoices.Invoices.LinesProblem([new(" ", 1, 45000)]));
            Assert.NotNull(Elysian.Application.Features.Invoices.Invoices.LinesProblem([new("Session", 0, 45000)]));
            Assert.NotNull(Elysian.Application.Features.Invoices.Invoices.LinesProblem([new("Session", 1, -1)]));
            Assert.NotNull(Elysian.Application.Features.Invoices.Invoices.LinesProblem([.. Enumerable.Repeat(new InvoiceLineInput("x", 1, 1), Invoice.MaxLines + 1)]));

            Assert.Null(Elysian.Application.Features.Invoices.Invoices.PaymentsProblem([new("2027-01-09", 45000)]));
            Assert.NotNull(Elysian.Application.Features.Invoices.Invoices.PaymentsProblem([new("01/09/2027", 45000)]));
            Assert.NotNull(Elysian.Application.Features.Invoices.Invoices.PaymentsProblem([new("2027-01-09", 0)]));
        }

        [Fact]
        public async Task Invoices_are_numbered_from_one_and_a_draft_adds_up_its_lines()
        {
            var first = await CreateAsync();
            var second = await CreateAsync();
            Assert.Equal((1, 2), (first.Number, second.Number));

            var saved = await UpdateAsync(first.InvoiceId, [new("Portrait session", 1, 45000), new("Prints", 3, 2500)], [new("2027-02-01", 26250), new("2027-01-09", 26250)]);

            Assert.Equal((52500L, 0L, InvoiceStatuses.Draft), (saved.Total, saved.Paid, saved.Status));
            // The plan is kept in the order it falls due
            Assert.Equal(["2027-01-09", "2027-02-01"], saved.Payments.Select(p => p.DueOn));
        }

        [Fact]
        public async Task An_invoice_cannot_go_out_until_it_has_a_price_and_a_plan_that_adds_up()
        {
            var draft = await CreateAsync();
            Assert.Contains("at least one line", (await Assert.ThrowsAsync<ConflictException>(() => SendAsync(draft.InvoiceId))).Message);

            await UpdateAsync(draft.InvoiceId, [new("Session", 1, 45000)], []);
            Assert.Equal("Say when it is due.", (await Assert.ThrowsAsync<ConflictException>(() => SendAsync(draft.InvoiceId))).Message);

            await UpdateAsync(draft.InvoiceId, [new("Session", 1, 45000)], [new("2027-01-09", 20000), new("2027-02-09", 20000)]);
            Assert.Contains("add up to $400.00 and the invoice is for $450.00", (await Assert.ThrowsAsync<ConflictException>(() => SendAsync(draft.InvoiceId))).Message);
            Assert.Empty(sent);
        }

        [Fact]
        public async Task Sending_freezes_it_and_emails_a_link_and_one_whose_email_never_left_is_still_a_draft()
        {
            var draft = await DraftAsync();
            emailDown = true;
            await Assert.ThrowsAsync<InvalidOperationException>(() => SendAsync(draft.InvoiceId));
            host.Context.ChangeTracker.Clear();
            Assert.Equal(InvoiceStatuses.Draft, (await host.Context.Invoices.SingleAsync()).Status);
            Assert.Empty(await host.Context.ClientLinks.ToListAsync());

            emailDown = false;
            var out_ = await SendAsync(draft.InvoiceId);

            Assert.Equal((InvoiceStatuses.Sent, "Ana Lima", Now), (out_.Status, out_.ClientName, out_.SentAt));
            var email = Assert.Single(sent);
            Assert.Equal(("ana@example.com", "Invoice 1 from Test App"), (email.To, email.Subject));
            Assert.Contains("$450.00 is due on January 9, 2027.", email.TextBody);
            Assert.DoesNotContain(TokenIn(email), string.Join('|', await host.Context.ClientLinks.Select(l => l.TokenHash).ToListAsync()));

            var frozen = await Assert.ThrowsAsync<ConflictException>(() => UpdateAsync(draft.InvoiceId, [new("Other", 1, 1)], []));
            Assert.Equal(UpdateInvoiceCommandHandler.Frozen, frozen.Message);
            await Assert.ThrowsAsync<ConflictException>(() => new DeleteInvoiceCommandHandler(host.Context).Handle(new DeleteInvoiceCommand(draft.InvoiceId), CancellationToken.None));
        }

        [Fact]
        public async Task The_client_sees_what_they_owe_and_nothing_of_the_photographers_notes()
        {
            var draft = await DraftAsync([new("2027-01-09", 20000), new("2027-02-09", 25000)]);
            await SendAsync(draft.InvoiceId);
            var first = (await GetAsync(draft.InvoiceId)).Payments[0];
            await RecordAsync(draft.InvoiceId, first.PaymentId, true, InvoicePaymentMethods.Check, "Cheque 1042");

            now = Now.AddHours(2);
            var seen = await OpenAsync(TokenIn(sent[0]));

            Assert.Equal(("Test App", 1, "Ana Lima", 45000L, 20000L, InvoiceStatuses.Sent), (seen.SiteName, seen.Number, seen.ClientName, seen.Total, seen.Paid, seen.Status));
            Assert.Equal([true, false], seen.Payments.Select(p => p.Paid));
            Assert.DoesNotContain("1042", System.Text.Json.JsonSerializer.Serialize(seen));
            Assert.Equal(now, (await GetAsync(draft.InvoiceId)).ViewedAt);
        }

        [Fact]
        public async Task Recording_every_payment_marks_it_paid_and_taking_one_back_reopens_it()
        {
            var draft = await DraftAsync([new("2027-01-09", 20000), new("2027-02-09", 25000)]);
            // Nothing can be recorded on a draft
            var plan = (await GetAsync(draft.InvoiceId)).Payments;
            await Assert.ThrowsAsync<ConflictException>(() => RecordAsync(draft.InvoiceId, plan[0].PaymentId, true, InvoicePaymentMethods.Cash));
            await SendAsync(draft.InvoiceId);
            Assert.False(new RecordInvoicePaymentCommandValidator().Validate(new RecordInvoicePaymentCommand(draft.InvoiceId, plan[0].PaymentId, true, "barter", null)).IsValid);

            var part = await RecordAsync(draft.InvoiceId, plan[0].PaymentId, true, InvoicePaymentMethods.Cash);
            Assert.Equal((InvoiceStatuses.Sent, 20000L), (part.Status, part.Paid));
            Assert.Equal(25000, (await new GetInvoicesQueryHandler(host.Context).Handle(new GetInvoicesQuery(), CancellationToken.None)).Outstanding);

            now = Now.AddDays(1);
            var all = await RecordAsync(draft.InvoiceId, plan[1].PaymentId, true, InvoicePaymentMethods.Bank);
            Assert.Equal((InvoiceStatuses.Paid, 45000L, now), (all.Status, all.Paid, all.PaidAt));
            // Recording the first again keeps when it was first recorded
            Assert.Equal(Now, (await RecordAsync(draft.InvoiceId, plan[0].PaymentId, true, InvoicePaymentMethods.Cash)).Payments[0].PaidAt);
            // A paid invoice can't be withdrawn
            await Assert.ThrowsAsync<ConflictException>(() => new VoidInvoiceCommandHandler(host.Context, Clock()).Handle(new VoidInvoiceCommand(draft.InvoiceId), CancellationToken.None));

            var reopened = await RecordAsync(draft.InvoiceId, plan[1].PaymentId, false, null);
            Assert.Equal((InvoiceStatuses.Sent, 20000L), (reopened.Status, reopened.Paid));
            Assert.Null(reopened.PaidAt);
        }

        [Fact]
        public async Task A_withdrawn_invoices_link_opens_nothing_and_it_is_kept_if_money_was_recorded()
        {
            var draft = await DraftAsync([new("2027-01-09", 20000), new("2027-02-09", 25000)]);
            await SendAsync(draft.InvoiceId);
            var token = TokenIn(sent[0]);
            var plan = (await GetAsync(draft.InvoiceId)).Payments;
            await RecordAsync(draft.InvoiceId, plan[0].PaymentId, true, InvoicePaymentMethods.Cash);

            await new VoidInvoiceCommandHandler(host.Context, Clock()).Handle(new VoidInvoiceCommand(draft.InvoiceId), CancellationToken.None);

            await Assert.ThrowsAsync<NotFoundException>(() => OpenAsync(token));
            await Assert.ThrowsAsync<NotFoundException>(() => OpenAsync("nope"));
            await Assert.ThrowsAsync<ConflictException>(() => SendAsync(draft.InvoiceId));
            await Assert.ThrowsAsync<ConflictException>(() => new DeleteInvoiceCommandHandler(host.Context).Handle(new DeleteInvoiceCommand(draft.InvoiceId), CancellationToken.None));
        }

        [Fact]
        public async Task Another_site_cannot_open_this_sites_link_or_see_its_invoices()
        {
            var draft = await DraftAsync();
            await SendAsync(draft.InvoiceId);
            var token = TokenIn(sent[0]);

            var other = new ElysianTenantInfo { Id = "tenant-2", Identifier = "other", Name = "Another Site" };
            var (theirs, _) = host.AsTenant(other);
            await Assert.ThrowsAsync<NotFoundException>(() => new OpenClientInvoiceCommandHandler(theirs, Accessor(other), Clock()).Handle(new OpenClientInvoiceCommand(token), CancellationToken.None));
            await Assert.ThrowsAsync<NotFoundException>(() => new GetInvoiceQueryHandler(theirs).Handle(new GetInvoiceQuery(draft.InvoiceId), CancellationToken.None));
            Assert.Empty((await new GetInvoicesQueryHandler(theirs).Handle(new GetInvoicesQuery(), CancellationToken.None)).Items);
            await Assert.ThrowsAsync<ConflictException>(() => new CreateInvoiceCommandHandler(theirs).Handle(new CreateInvoiceCommand(contact.ContactId, null, "T"), CancellationToken.None));
            // Their own numbering starts at one
            theirs.StudioContacts.Add(new StudioContact { ContactId = Guid.NewGuid(), Name = "Bo", Email = "bo@example.com", Status = StudioContactStatuses.Lead, Source = "manual" });
            await theirs.SaveChangesAsync();
            var bo = await theirs.StudioContacts.SingleAsync();
            Assert.Equal(1, (await new CreateInvoiceCommandHandler(theirs).Handle(new CreateInvoiceCommand(bo.ContactId, null, "T"), CancellationToken.None)).Number);
        }

        [Fact]
        public async Task A_payment_is_reminded_before_it_is_due_and_after_and_not_once_it_is_paid()
        {
            var steps = new SaveEmailStepCommandHandler(host.Context, Resend(), Clock());
            await steps.Handle(new SaveEmailStepCommand(null, EmailTriggers.PaymentDue, 3, true, "{{amount}} is due on {{due_date}}", Elysian.Tests.RichText.Docs.Str("Hi {{client_name}}, for {{document_name}}")), CancellationToken.None);
            await steps.Handle(new SaveEmailStepCommand(null, EmailTriggers.PaymentLate, 2, true, "{{amount}} was due on {{due_date}}", Elysian.Tests.RichText.Docs.Str("Hi {{client_name}}")), CancellationToken.None);
            now = Now.AddMinutes(1);
            // Due in ten and in forty days
            var draft = await DraftAsync([new("2026-12-24", 20000), new("2027-01-23", 25000)]);
            await SendAsync(draft.InvoiceId);
            sent.Clear();
            var sweep = new StudioEmailSweep(host.Context, Emails(), Resend(), Accessor(TestHost.Tenant), Clock(), NullLogger<StudioEmailSweep>.Instance);

            // Three days before the first is due, at a civil hour
            now = new DateTimeOffset(2026, 12, 21, 16, 0, 0, TimeSpan.Zero);
            await sweep.PlanAsync(CancellationToken.None);
            await sweep.SendDueAsync(CancellationToken.None);
            var before = Assert.Single(sent);
            Assert.Equal(("ana@example.com", "$200.00 is due on December 24, 2026"), (before.To, before.Subject));
            Assert.Contains("for Portrait session", before.TextBody);
            Assert.Equal(1, (await OpenAsync(TokenIn(before))).Number);

            // It goes unpaid: two days after, the late one goes
            now = new DateTimeOffset(2026, 12, 26, 16, 0, 0, TimeSpan.Zero);
            await sweep.PlanAsync(CancellationToken.None);
            await sweep.SendDueAsync(CancellationToken.None);
            Assert.Equal("$200.00 was due on December 24, 2026", sent[^1].Subject);
            Assert.Equal(2, sent.Count);

            // The second is paid early: nothing more is sent about it
            var plan = (await GetAsync(draft.InvoiceId)).Payments;
            await RecordAsync(draft.InvoiceId, plan[1].PaymentId, true, InvoicePaymentMethods.Bank);
            now = new DateTimeOffset(2027, 1, 20, 16, 0, 0, TimeSpan.Zero);
            await sweep.PlanAsync(CancellationToken.None);
            await sweep.SendDueAsync(CancellationToken.None);
            now = new DateTimeOffset(2027, 1, 25, 16, 0, 0, TimeSpan.Zero);
            await sweep.PlanAsync(CancellationToken.None);
            await sweep.SendDueAsync(CancellationToken.None);
            Assert.Equal(2, sent.Count);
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

        private static string TokenIn(OutgoingEmail email) => email.TextBody![(email.TextBody.IndexOf("/client/invoice#", StringComparison.Ordinal) + 16)..][..43];

        private Task<InvoiceModel> CreateAsync() =>
            new CreateInvoiceCommandHandler(host.Context).Handle(new CreateInvoiceCommand(contact.ContactId, null, " Portrait  session "), CancellationToken.None);

        private Task<InvoiceModel> UpdateAsync(Guid invoiceId, InvoiceLineInput[] lines, InvoicePaymentInput[] payments) =>
            new UpdateInvoiceCommandHandler(host.Context).Handle(new UpdateInvoiceCommand(invoiceId, "Portrait session", "Thank you!", lines, payments), CancellationToken.None);

        private async Task<InvoiceModel> DraftAsync(InvoicePaymentInput[]? payments = null)
        {
            var draft = await CreateAsync();
            return await UpdateAsync(draft.InvoiceId, [new("Portrait session", 1, 45000)], payments ?? [new("2027-01-09", 45000)]);
        }

        private Task<InvoiceModel> GetAsync(Guid invoiceId) => new GetInvoiceQueryHandler(host.Context).Handle(new GetInvoiceQuery(invoiceId), CancellationToken.None);

        private Task<InvoiceModel> SendAsync(Guid invoiceId) =>
            new SendInvoiceCommandHandler(host.Context, Emails(), Resend(), Accessor(), Clock()).Handle(new SendInvoiceCommand(invoiceId), CancellationToken.None);

        private Task<InvoiceModel> RecordAsync(Guid invoiceId, Guid paymentId, bool paid, string? method, string? note = null) =>
            new RecordInvoicePaymentCommandHandler(host.Context, Clock()).Handle(new RecordInvoicePaymentCommand(invoiceId, paymentId, paid, method, note), CancellationToken.None);

        private Task<ClientInvoiceModel> OpenAsync(string token) =>
            new OpenClientInvoiceCommandHandler(host.Context, Accessor(), Clock()).Handle(new OpenClientInvoiceCommand(token), CancellationToken.None);
    }
}
