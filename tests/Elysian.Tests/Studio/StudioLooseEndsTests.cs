using Elysian.Application.Exceptions;
using Elysian.Application.Features.ClientPortal;
using Elysian.Application.Features.Contact.Commands;
using Elysian.Application.Features.Contracts;
using Elysian.Application.Features.Invoices;
using Elysian.Application.Features.MailingList;
using Elysian.Application.Features.Payments;
using Elysian.Application.Features.Platform;
using Elysian.Application.Features.Studio;
using Elysian.Application.Features.Studio.Commands;
using Elysian.Application.Interfaces;
using Elysian.Domain.Constants;
using Elysian.Domain.Data;
using Elysian.Domain.Platforms;
using Elysian.Infrastructure.Settings;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;

namespace Elysian.Tests.Studio
{
    /// <summary>
    /// The deposit paid at booking in an invoice's plan, the payments file, a client writing from their
    /// page, the contract that goes with a booking, the mailing list box on other forms, and an email to
    /// the list with a photo, set to go out later, or about a blog post
    /// </summary>
    public class StudioLooseEndsTests : IDisposable
    {
        private readonly TestHost host = new();
        private readonly List<OutgoingEmail> sent = [];
        private readonly Mock<IEmailService> email = new();
        private readonly Mock<ITenantSettings<ResendSettings>> resend = new();
        private readonly Mock<IPhotoStorage> photos = new();
        private readonly PlatformEmailSettings limits = new() { DailyListEmailsPerTenant = 10 };
        private readonly StudioContact ana;
        private DateTimeOffset now = new(2026, 12, 14, 15, 0, 0, TimeSpan.Zero);
        private Func<OutgoingEmail, Exception?> failing = _ => null;

        public StudioLooseEndsTests()
        {
            email.Setup(e => e.SendAsync(It.IsAny<OutgoingEmail>(), It.IsAny<CancellationToken>()))
                .Returns<OutgoingEmail, CancellationToken>((message, _) =>
                {
                    if (failing(message) is { } problem) throw problem;
                    sent.Add(message);
                    return Task.FromResult<string?>("id");
                });
            resend.Setup(r => r.Value).Returns(new ResendSettings { ToEmailAddress = "owner@example.com" });
            photos.Setup(p => p.GetPublicUrl(It.IsAny<string>())).Returns<string>(path => $"https://images.example.com/photos/{path}");
            ana = new StudioContact { ContactId = Guid.NewGuid(), Name = "Ana Lima", Email = "ana@example.com", Status = StudioContactStatuses.Client, Source = "manual" };
            host.Context.StudioContacts.Add(ana);
            host.Context.TenantDomains.Add(new TenantDomain { Host = "friend.example.com", Kind = TenantDomainKinds.Custom, Status = TenantDomainStatuses.Active, IsPrimary = true });
            host.Context.SaveChanges();
        }

        public void Dispose() => host.Dispose();

        private TimeProvider Clock()
        {
            var clock = new Mock<TimeProvider>();
            clock.Setup(c => c.GetUtcNow()).Returns(() => now);
            return clock.Object;
        }

        private SessionBooking Booking(int? depositCents = null, bool outside = false, string status = SessionBookingStatuses.Confirmed, int daysAhead = 20, string client = "Ana Lima",
            string address = "ana@example.com")
        {
            var start = now.AddDays(daysAhead);
            var booking = new SessionBooking
            {
                SessionBookingId = Guid.NewGuid(), ProductId = 7, SessionSlug = "family", SessionName = "Family Session", DurationMinutes = 60, Start = start,
                End = start.AddMinutes(60), ClientName = client, ClientEmail = address, Status = status, CalendarEventId = Guid.NewGuid().ToString("N"),
                DepositCents = depositCents, PaidOutsideAt = outside ? now.AddDays(-2) : null,
            };
            host.Context.SessionBookings.Add(booking);
            if (depositCents is { } cents && !outside)
            {
                host.Context.BookingPayments.Add(new BookingPayment
                {
                    BookingPaymentId = Guid.NewGuid(), SessionBookingId = booking.SessionBookingId, AmountCents = cents, Currency = "usd", CheckoutSessionId = $"cs_{Guid.NewGuid():N}",
                    PaymentId = "pi_deposit", Status = BookingPaymentStatuses.Paid, ExpiresAt = now, PaidAt = now.AddDays(-3),
                });
            }
            host.Context.SaveChanges();
            return booking;
        }

        // ---- The deposit paid at booking

        private Task<InvoiceModel> Create(Guid? bookingId, string title = "Family portraits") =>
            new CreateInvoiceCommandHandler(host.Context).Handle(new CreateInvoiceCommand(ana.ContactId, bookingId, title), CancellationToken.None);

        private Task<InvoiceModel> Update(Guid id, long total, params InvoicePaymentInput[] payments) =>
            new UpdateInvoiceCommandHandler(host.Context).Handle(new UpdateInvoiceCommand(id, "Family portraits", null, [new("Session", 1, total)], payments), CancellationToken.None);

        private Task<InvoiceModel> SendInvoice(Guid id) =>
            new SendInvoiceCommandHandler(host.Context, email.Object, resend.Object, host.TenantAccessor, Clock()).Handle(new SendInvoiceCommand(id), CancellationToken.None);

        [Fact]
        public async Task The_deposit_paid_at_booking_is_a_paid_row_of_the_plan_and_is_never_asked_for_twice()
        {
            var booking = Booking(depositCents: 10_000);
            var draft = await Create(booking.SessionBookingId);
            Assert.Equal(10_000L, draft.Deposit);
            // An invoice for no session, or a session with no deposit, is offered none
            Assert.Null((await Create(null)).Deposit);
            Assert.Null((await Create(Booking().SessionBookingId)).Deposit);

            // What the browser says the deposit was is never used
            var saved = await Update(draft.InvoiceId, 45_000, new InvoicePaymentInput(null, 1, true), new InvoicePaymentInput("2027-01-09", 35_000));
            var row = saved.Payments[0];
            Assert.Equal((10_000L, InvoicePaymentMethods.Deposit, now.AddDays(-3), "2026-12-11"), (row.Amount, row.Method, row.PaidAt!.Value, row.DueOn));
            Assert.Equal((10_000L, 2), (saved.Paid, saved.Payments.Count));
            Assert.Contains(new UpdateInvoiceCommandValidator().Validate(new UpdateInvoiceCommand(draft.InvoiceId, "T", null, [], [new(null, 0, true), new(null, 0, true)])).Errors,
                e => e.ErrorMessage == "A deposit is counted once.");

            // Another invoice for the same session can't count it as well
            var second = await Create(booking.SessionBookingId, "Album");
            Assert.Null(second.Deposit);
            var refused = await Assert.ThrowsAsync<ConflictException>(() => Update(second.InvoiceId, 20_000, new InvoicePaymentInput(null, 0, true), new InvoicePaymentInput("2027-01-09", 10_000)));
            Assert.Equal(UpdateInvoiceCommandHandler.NoDeposit, refused.Message);

            var outNow = await SendInvoice(draft.InvoiceId);
            Assert.Equal((InvoiceStatuses.Sent, 10_000L), (outNow.Status, outNow.Paid));
            Assert.Contains("$350.00, is due on", sent.Single().TextBody);
            // The client sees it as the deposit, paid
            var token = host.Context.NewLink(ClientLinkKinds.Invoice, draft.InvoiceId, now.AddDays(1));
            await host.Context.SaveChangesAsync();
            var theirs = await new OpenClientInvoiceCommandHandler(host.Context, host.TenantAccessor, Clock()).Handle(new OpenClientInvoiceCommand(token), CancellationToken.None);
            Assert.Equal((true, true, 10_000L), (theirs.Payments[0].Paid, theirs.Payments[0].Deposit, theirs.Paid));

            // It is the booking's record: it can't be taken back here, nor rewritten as cash
            var record = new RecordInvoicePaymentCommandHandler(host.Context, Clock());
            var undo = await Assert.ThrowsAsync<ConflictException>(() =>
                record.Handle(new RecordInvoicePaymentCommand(draft.InvoiceId, outNow.Payments[0].PaymentId, false, null, null), CancellationToken.None));
            Assert.Equal(RecordInvoicePaymentCommandHandler.PaidAtBooking, undo.Message);
            var again = await record.Handle(new RecordInvoicePaymentCommand(draft.InvoiceId, outNow.Payments[0].PaymentId, true, InvoicePaymentMethods.Cash, null), CancellationToken.None);
            Assert.Equal(InvoicePaymentMethods.Deposit, again.Payments[0].Method);

            // The rest paid: the invoice is paid
            var paid = await record.Handle(new RecordInvoicePaymentCommand(draft.InvoiceId, outNow.Payments[1].PaymentId, true, InvoicePaymentMethods.Bank, "Ref 88"), CancellationToken.None);
            Assert.Equal(InvoiceStatuses.Paid, paid.Status);
        }

        [Fact]
        public async Task A_deposit_paid_straight_to_the_photographer_counts_and_one_given_back_does_not()
        {
            var outside = Booking(depositCents: 5_000, outside: true);
            var draft = await Create(outside.SessionBookingId);
            Assert.Equal(5_000L, draft.Deposit);

            // A deposit that covers all of it: sending it leaves nothing to pay
            await Update(draft.InvoiceId, 5_000, new InvoicePaymentInput(null, 0, true));
            Assert.Equal(InvoiceStatuses.Paid, (await SendInvoice(draft.InvoiceId)).Status);

            // Part given back in Stripe: what is left counts. All of it: nothing does.
            var online = Booking(depositCents: 10_000);
            var payment = await host.Context.BookingPayments.SingleAsync(p => p.SessionBookingId == online.SessionBookingId);
            payment.RefundedCents = 4_000;
            await host.Context.SaveChangesAsync();
            Assert.Equal(6_000L, (await Create(online.SessionBookingId)).Deposit);
            payment.RefundedCents = 10_000;
            await host.Context.SaveChangesAsync();
            var none = await Create(online.SessionBookingId);
            Assert.Null(none.Deposit);
            await Assert.ThrowsAsync<ConflictException>(() => Update(none.InvoiceId, 20_000, new InvoicePaymentInput(null, 0, true)));

            // A hold that was never paid is no deposit
            Assert.Null((await Create(Booking(depositCents: 10_000, status: SessionBookingStatuses.PendingPayment).SessionBookingId)).Deposit);

            // A draft holding only the deposit can still be deleted: nothing was recorded here
            var other = Booking(depositCents: 2_000, outside: true);
            var throwaway = await Create(other.SessionBookingId);
            await Update(throwaway.InvoiceId, 9_000, new InvoicePaymentInput(null, 0, true), new InvoicePaymentInput("2027-01-09", 7_000));
            Assert.True(await new DeleteInvoiceCommandHandler(host.Context).Handle(new DeleteInvoiceCommand(throwaway.InvoiceId), CancellationToken.None));
        }

        [Fact]
        public async Task The_payments_file_lists_what_was_paid_and_how()
        {
            var booking = Booking(depositCents: 10_000);
            var draft = await Create(booking.SessionBookingId, "Family, portraits");
            await new UpdateInvoiceCommandHandler(host.Context).Handle(new UpdateInvoiceCommand(draft.InvoiceId, "Family, portraits", null, [new("Session", 1, 45_000)],
                [new(null, 0, true), new("2027-01-09", 35_000)]), CancellationToken.None);
            var sentInvoice = await SendInvoice(draft.InvoiceId);
            now = now.AddDays(1);
            await new RecordInvoicePaymentCommandHandler(host.Context, Clock())
                .Handle(new RecordInvoicePaymentCommand(draft.InvoiceId, sentInvoice.Payments[1].PaymentId, true, InvoicePaymentMethods.Check, "=1+1"), CancellationToken.None);
            // A draft's payments, and unpaid ones, are no part of it
            await Update((await Create(null)).InvoiceId, 9_000, new InvoicePaymentInput("2027-02-01", 9_000));

            var file = await new GetInvoicePaymentsFileQueryHandler(host.Context, Clock()).Handle(new GetInvoicePaymentsFileQuery(), CancellationToken.None);

            Assert.Equal("payments-2026-12-15.csv", file.FileName);
            Assert.Equal(
            [
                "Paid on,Invoice,Client,Email,For,Amount,How,Note,Refunded",
                "2026-12-11,1,Ana Lima,ana@example.com,\"Family, portraits\",100.00,\"Deposit, paid at booking\",,",
                // What a spreadsheet could read as a formula is made plain text
                "2026-12-15,1,Ana Lima,ana@example.com,\"Family, portraits\",350.00,Check,'=1+1,",
                "",
            ], file.Text.Split("\r\n"));
            Assert.Equal("Card, on the site", GetInvoicePaymentsFileQueryHandler.How(InvoicePaymentMethods.Online));
        }

        // ---- A client writing from their page

        private async Task<string> PortalToken(StudioContact contact)
        {
            var token = host.Context.NewLink(ClientLinkKinds.Portal, contact.ContactId, now.AddHours(1));
            await host.Context.SaveChangesAsync();
            return token;
        }

        private Task<bool> Write(string token, string? message, Guid? bookingId = null) =>
            new SendClientMessageCommandHandler(host.Context, email.Object, resend.Object, Clock(), NullLogger<SendClientMessageCommandHandler>.Instance)
                .Handle(new SendClientMessageCommand(token, message, bookingId), CancellationToken.None);

        [Fact]
        public async Task A_client_s_message_lands_in_the_inbox_and_the_photographer_is_emailed()
        {
            var token = await PortalToken(ana);
            Assert.False(new SendClientMessageCommandValidator().Validate(new SendClientMessageCommand(token, "  ")).IsValid);
            Assert.False(new SendClientMessageCommandValidator().Validate(new SendClientMessageCommand(token, new string('a', ClientPortals.MaxMessageLength + 1))).IsValid);
            Assert.DoesNotContain("tok", new SendClientMessageCommand("tok-secret", "Hello").ToString());

            Assert.True(await Write(token, "Could we add <b>my sister</b>?"));

            var inquiry = await host.Context.StudioInquiries.SingleAsync();
            Assert.Equal((ana.ContactId, "Ana Lima", "ana@example.com", "A message from their page", "Could we add <b>my sister</b>?", ClientPortals.MessageSource, false),
                (inquiry.ContactId!.Value, inquiry.Name, inquiry.Email, inquiry.Subject, inquiry.Message, inquiry.ReferralSource, inquiry.IsSpam));
            Assert.Equal(now, inquiry.OwnerEmailedAt);
            var told = Assert.Single(sent);
            Assert.Equal(("owner@example.com", "Ana Lima: A message from their page", "ana@example.com"), (told.To, told.Subject, told.ReplyTo));
            // What a client typed is text in the email, never markup
            Assert.Contains("&lt;b&gt;my sister&lt;/b&gt;", told.HtmlBody);
            Assert.DoesNotContain("<b>my sister", told.HtmlBody);

            // A link that isn't a page's opens nothing, and writes nothing
            await Assert.ThrowsAsync<NotFoundException>(() => Write("nope", "Hello"));
            var invoiceLink = host.Context.NewLink(ClientLinkKinds.Invoice, Guid.NewGuid(), now.AddHours(1));
            await host.Context.SaveChangesAsync();
            await Assert.ThrowsAsync<NotFoundException>(() => Write(invoiceLink, "Hello"));
            Assert.Equal(1, await host.Context.StudioInquiries.CountAsync());

            // The email failing loses nothing: the message is in the inbox
            failing = _ => new InvalidOperationException("down");
            Assert.True(await Write(token, "Second"));
            Assert.Equal(2, await host.Context.StudioInquiries.CountAsync());
            failing = _ => null;

            // A few a day, and no more
            for (var i = 2; i < ClientPortals.MaxMessagesADay; i++)
            {
                await Write(token, $"Message {i}");
            }
            var tooMany = await Assert.ThrowsAsync<ConflictException>(() => Write(token, "One more"));
            Assert.Equal(ClientPortals.TooManyMessages, tooMany.Message);
            now = now.AddDays(1).AddMinutes(1);
            Assert.True(await Write(await PortalToken(ana), "Tomorrow"));
        }

        [Fact]
        public async Task Asking_to_move_a_session_names_it_and_changes_nothing()
        {
            var token = await PortalToken(ana);
            var session = Booking();
            var before = (session.Start, session.Status);

            Assert.True(await Write(token, "Could we do the week after?", session.SessionBookingId));

            var inquiry = await host.Context.StudioInquiries.SingleAsync();
            Assert.StartsWith("Asked to move Family Session on January 3, 2027 at ", inquiry.Subject);
            Assert.Contains("Nothing has been changed", sent.Single().TextBody);
            var after = await host.Context.SessionBookings.AsNoTracking().SingleAsync(b => b.SessionBookingId == session.SessionBookingId);
            Assert.Equal(before, (after.Start, after.Status));

            // The page lists it with what names it, and as still to come
            var page = await new OpenClientPortalCommandHandler(host.Context, host.TenantAccessor, Clock()).Handle(new OpenClientPortalCommand(token), CancellationToken.None);
            Assert.Equal((session.SessionBookingId, true), (page.Sessions.Single().BookingId!.Value, page.Sessions.Single().Upcoming));

            // Someone else's session, one that has been, and one that isn't there: none can be asked about
            var bens = Booking(client: "Ben Ortiz", address: "ben@example.com");
            var past = Booking(daysAhead: -3);
            foreach (var id in new[] { bens.SessionBookingId, past.SessionBookingId, Guid.NewGuid() })
            {
                var refused = await Assert.ThrowsAsync<ConflictException>(() => Write(token, "Move it", id));
                Assert.Equal(ClientPortals.NoSession, refused.Message);
            }
            Assert.Equal(1, await host.Context.StudioInquiries.CountAsync());
        }

        // ---- The contract that goes with a booking

        private Task<string> SendBookingContracts() =>
            new SendBookingContractsCommandHandler(host.Context, email.Object, resend.Object, host.TenantAccessor, Clock(), NullLogger<SendBookingContractsCommandHandler>.Instance)
                .Handle(new SendBookingContractsCommand(), CancellationToken.None);

        private Task<ContractsModel> SetBookingContract(Guid? templateId, string? signAs) =>
            new SetBookingContractCommandHandler(host.Context, Clock()).Handle(new SetBookingContractCommand(templateId, signAs), CancellationToken.None);

        private ContractTemplate Template(string name, string body)
        {
            var template = new ContractTemplate { TemplateId = Guid.NewGuid(), Name = name, Body = body };
            host.Context.ContractTemplates.Add(template);
            host.Context.SaveChanges();
            return template;
        }

        private SessionBooking BookedAt(DateTimeOffset when, string client = "Ana Lima", string address = "ana@example.com", string status = SessionBookingStatuses.Confirmed)
        {
            var booking = Booking(client: client, address: address, status: status);
            // The clock the context stamps rows with is the real one; a booking is made when the test says
            booking.CreatedAt = when;
            host.Context.SaveChanges();
            return booking;
        }

        [Fact]
        public async Task A_session_booked_after_it_is_switched_on_is_sent_the_contract_once()
        {
            var template = Template("Session agreement (sample)", "## Agreement\n\n{{client_full_name}} books {{session_name}} on {{session_date}} with {{site_name}}.");
            Assert.Equal("no booking contract", await SendBookingContracts());
            BookedAt(now.AddDays(-1), "Early Bird", "early@example.com");

            // It needs the photographer's name: that is how each contract is signed for them
            Assert.Equal(SendContractCommandHandler.NoName, (await Assert.ThrowsAsync<ConflictException>(() => SetBookingContract(template.TemplateId, " "))).Message);
            var set = await SetBookingContract(template.TemplateId, "Rob Smith");
            Assert.Equal((true, "Rob Smith"), (set.Templates.Single().SendOnBooking, set.Templates.Single().SignAs));

            // Booked before it was switched on: no contract by itself
            Assert.Equal("no contracts to send", await SendBookingContracts());

            now = now.AddHours(1);
            var booked = BookedAt(now.AddMinutes(-5));
            BookedAt(now.AddMinutes(-4), "Held Only", "held@example.com", SessionBookingStatuses.PendingPayment);
            Assert.Equal("1 contract(s) sent, 0 left as drafts, 0 failed", await SendBookingContracts());

            var contract = await host.Context.Contracts.SingleAsync();
            Assert.Equal((booked.SessionBookingId, ana.ContactId, ContractStatuses.Sent, "Session agreement", "Rob Smith", "ana@example.com", now),
                (contract.BookingId!.Value, contract.ContactId, contract.Status, contract.Title, contract.OwnerName, contract.ClientEmail, contract.SentAt!.Value));
            Assert.Contains("Ana Lima books Family Session on Sunday, January 3, 2027 with Test App.", contract.Body);
            Assert.Equal(Elysian.Application.Features.Contracts.Contracts.Hash(contract.Body), contract.BodyHash);
            var letter = Assert.Single(sent);
            Assert.Equal(("ana@example.com", "Test App sent you a contract to sign"), (letter.To, letter.Subject));
            // The link in it opens that contract
            var token = letter.TextBody![(letter.TextBody.IndexOf("/client/contract#", StringComparison.Ordinal) + 17)..][..43];
            Assert.Equal("Session agreement", (await new OpenClientContractCommandHandler(host.Context, host.TenantAccessor, Clock())
                .Handle(new OpenClientContractCommand(token), CancellationToken.None)).Title);

            // Run again, any number of times: nobody is sent a second
            Assert.Equal("no contracts to send", await SendBookingContracts());
            Assert.Single(sent);

            // An email that never left leaves no record, and is tried again
            var later = BookedAt(now.AddMinutes(-1), "Cy Dunn", "cy@example.com");
            failing = _ => new InvalidOperationException("down");
            Assert.Equal("0 contract(s) sent, 0 left as drafts, 1 failed", await SendBookingContracts());
            Assert.Equal(1, await host.Context.Contracts.CountAsync());
            failing = _ => null;
            Assert.Equal("1 contract(s) sent, 0 left as drafts, 0 failed", await SendBookingContracts());
            Assert.Contains(host.Context.Contracts, c => c.BookingId == later.SessionBookingId && c.ClientEmail == "cy@example.com");

            // Switched off: nothing more goes out
            Assert.False((await SetBookingContract(null, null)).Templates.Single().SendOnBooking);
            BookedAt(now, "Di Ng", "di@example.com");
            Assert.Equal("no booking contract", await SendBookingContracts());
        }

        [Fact]
        public async Task Only_one_template_goes_with_bookings_and_the_sweep_sends_it()
        {
            var first = Template("First", "Words for {{client_full_name}}.");
            var second = Template("Second", "Other words.");
            await SetBookingContract(first.TemplateId, "Rob Smith");
            var chosen = await SetBookingContract(second.TemplateId, "Rob Smith");
            Assert.Equal(["Second"], chosen.Templates.Where(t => t.SendOnBooking).Select(t => t.Name));
            await Assert.ThrowsAsync<ConflictException>(() => SetBookingContract(Guid.NewGuid(), "Rob Smith"));

            now = now.AddHours(1);
            BookedAt(now.AddMinutes(-1));
            var sender = new Mock<ISender>();
            sender.Setup(s => s.Send(It.IsAny<SendBookingContractsCommand>(), It.IsAny<CancellationToken>())).Returns(SendBookingContracts);
            var sweep = new StudioEmailSweep(host.Context, email.Object, resend.Object, host.TenantAccessor, Clock(), NullLogger<StudioEmailSweep>.Instance);
            var said = await new RunStudioSweepCommandHandler(sweep, host.Context, Clock(), sender.Object).Handle(new RunStudioSweepCommand(), CancellationToken.None);

            Assert.EndsWith("; 1 contract(s) sent, 0 left as drafts, 0 failed", said);
            Assert.Equal("Other words.", Elysian.Tests.RichText.Docs.TextOf((await host.Context.Contracts.SingleAsync()).Body));
        }

        // ---- The mailing list box on another form

        private MailingListInvites Invites() =>
            new(host.Context, email.Object, resend.Object, host.TenantAccessor, Clock(), NullLogger<MailingListInvites>.Instance);

        private void ListOn(bool enabled = true)
        {
            var settings = host.Context.MailingListSettings.FirstOrDefault();
            if (settings == null)
            {
                settings = new MailingListSettings { Heading = "News", Text = "A few emails a year." };
                host.Context.MailingListSettings.Add(settings);
            }
            settings.Enabled = enabled;
            settings.PostalAddress = "12 Mill Lane\nSpringfield, IL 62701";
            host.Context.SaveChanges();
        }

        [Fact]
        public async Task A_ticked_box_sends_the_button_to_confirm_and_puts_nobody_on_the_list()
        {
            // A site whose list is off: the box does nothing
            await Invites().AskQuietlyAsync("jo@example.com", "Jo", MailingListInvites.FromContact, CancellationToken.None);
            Assert.Empty(sent);
            Assert.Empty(host.Context.Subscribers);

            ListOn();
            await Invites().AskQuietlyAsync(" Jo@Example.com ", "Jo Park", MailingListInvites.FromBooking, CancellationToken.None);
            var subscriber = await host.Context.Subscribers.SingleAsync();
            Assert.Equal(("jo@example.com", "Jo Park", SubscriberStatuses.Waiting, "booking", "A few emails a year."),
                (subscriber.Email, subscriber.Name, subscriber.Status, subscriber.Source, subscriber.ConsentText));
            Assert.Equal("Confirm your email for Test App", sent.Single().Subject);

            // Ticked again straight away: no second email
            await Invites().AskQuietlyAsync("jo@example.com", "Jo", MailingListInvites.FromContact, CancellationToken.None);
            Assert.Single(sent);

            // Whatever goes wrong, the form it came with is not failed by it
            failing = _ => new InvalidOperationException("down");
            await Invites().AskQuietlyAsync("ty@example.com", "Ty", MailingListInvites.FromContact, CancellationToken.None);
            failing = _ => null;
        }

        [Fact]
        public async Task The_contact_form_asks_only_when_the_box_is_ticked_and_the_message_is_not_a_pitch()
        {
            ListOn();
            var human = new Mock<IHumanVerificationService>();
            human.Setup(h => h.VerifyAsync(It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
            var pitch = new Mock<Elysian.Application.Features.Contact.IContactSpamFilter>();
            pitch.Setup(f => f.CheckAsync(It.IsAny<Elysian.Application.Features.Contact.ContactMessageText>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((Elysian.Application.Features.Contact.ContactMessageText text, CancellationToken _) =>
                    text.Message.Contains("SEO") ? new Elysian.Application.Features.Contact.ContactSpamVerdict(true, "A sales pitch", "rules") : Elysian.Application.Features.Contact.ContactSpamVerdict.NotChecked);
            Task<bool> Contact(string address, string message, bool subscribe) =>
                new SendContactMessageCommandHandler(human.Object, email.Object, resend.Object, NullLogger<SendContactMessageCommandHandler>.Instance, host.Context, pitch.Object,
                        null, Clock(), Invites())
                    .Handle(new SendContactMessageCommand("Sam Rivera", address, null, "Weddings", message, "token", null, Subscribe: subscribe), CancellationToken.None);

            await Contact("sam@example.com", "Hello", subscribe: false);
            Assert.Empty(host.Context.Subscribers);

            await Contact("sam@example.com", "Hello", subscribe: true);
            var asked = await host.Context.Subscribers.SingleAsync();
            Assert.Equal(("sam@example.com", SubscriberStatuses.Waiting, "contact"), (asked.Email, asked.Status, asked.Source));
            // The message still reached the owner
            Assert.Contains(sent, m => m.To == "owner@example.com" && m.Subject.StartsWith("New inquiry from Sam Rivera"));

            // A sales pitch is delivered, marked, and its sender is written to by nobody
            await Contact("seller@example.com", "We do SEO", subscribe: true);
            Assert.Contains(sent, m => m.Subject.StartsWith(SendContactMessageCommandHandler.SpamSubjectPrefix));
            Assert.DoesNotContain(host.Context.Subscribers, s => s.Email == "seller@example.com");
        }

        // ---- An email to the list: a photo, later, and about a post

        private IOptions<PlatformEmailSettings> Limits => Options.Create(limits);

        private void Join(string address)
        {
            host.Context.Subscribers.Add(new Subscriber
            {
                SubscriberId = Guid.NewGuid(), Email = address, Status = SubscriberStatuses.Confirmed, Source = "site", ConsentText = "News.",
                TokenHash = BookingLinkTokens.Hash(BookingLinkTokens.New()), ConfirmSentAt = now, ConfirmedAt = now,
            });
            host.Context.SaveChanges();
        }

        private Guid Photo(params int[] widths)
        {
            var id = Guid.NewGuid();
            host.Context.Photos.Add(new Photo
            {
                PhotoId = id, Category = "weddings", Status = PhotoStatus.Ready, Version = 2, Width = 2400, Height = 1600, VariantWidths = [.. widths],
                AltText = "Two people on a \"beach\"", OriginalBlobName = "o", OriginalFileName = "a.jpg",
            });
            host.Context.SaveChanges();
            return id;
        }

        private Task<MailingModel> Save(Guid? id = null, Guid? photoId = null) =>
            new SaveMailingCommandHandler(host.Context, photos.Object, host.TenantAccessor)
                .Handle(new SaveMailingCommand(id, "Spring dates", Elysian.Tests.RichText.Docs.Str("Hello there."), null, null, photoId), CancellationToken.None);

        private Task<MailingModel> Send(Guid id, DateTimeOffset? at = null) =>
            new SendMailingCommandHandler(host.Context, Limits, host.TenantAccessor, Clock(), NullLogger<SendMailingCommandHandler>.Instance)
                .Handle(new SendMailingCommand(id, at), CancellationToken.None);

        private Task<string> Deliver() =>
            new SendDueMailingsCommandHandler(host.Context, email.Object, resend.Object, Limits, host.TenantAccessor, Clock(), NullLogger<SendDueMailingsCommandHandler>.Instance)
                { Pause = TimeSpan.Zero }.Handle(new SendDueMailingsCommand(), CancellationToken.None);

        [Fact]
        public async Task An_email_shows_a_photo_from_the_site_s_own_library_at_an_address_the_backend_made()
        {
            ListOn();
            Join("ana@example.com");
            var photo = Photo(480, 1600, 960);

            var saved = await Save(photoId: photo);
            // The smallest rendition at least a thousand wide, at the photo's versioned address
            Assert.Equal((photo, $"https://images.example.com/photos/test/{photo}/v2/1600.webp"), (saved.PhotoId!.Value, saved.PhotoUrl));
            // A photo with only small renditions: the widest there is
            var small = await Save(photoId: Photo(480, 640));
            Assert.EndsWith("/v2/640.webp", small.PhotoUrl);

            // Not this site's, not ready, or deleted: refused, and the draft keeps what it had
            Assert.Equal(Mailings.NoPhoto, (await Assert.ThrowsAsync<ConflictException>(() => Save(saved.MailingId, Guid.NewGuid()))).Message);
            Assert.Equal(photo, (await host.Context.Mailings.AsNoTracking().SingleAsync(m => m.MailingId == saved.MailingId)).PhotoId);

            await Send(saved.MailingId);
            await Deliver();
            var copy = sent.Single();
            Assert.Contains($"<img src=\"https://images.example.com/photos/test/{photo}/v2/1600.webp\" width=\"560\" alt=\"Two people on a &quot;beach&quot;\"", copy.HtmlBody);

            // Cleared again
            var cleared = await Save(small.MailingId, null);
            Assert.Equal(((Guid?)null, (string?)null), (cleared.PhotoId, cleared.PhotoUrl));
        }

        [Fact]
        public async Task An_email_set_for_later_goes_to_whoever_is_on_the_list_when_its_time_comes()
        {
            ListOn();
            Join("ana@example.com");
            var draft = await Save();
            var at = now.AddDays(2);

            Assert.Equal(Mailings.BadTime, (await Assert.ThrowsAsync<ConflictException>(() => Send(draft.MailingId, now.AddDays(Mailing.MaxDaysAhead + 1)))).Message);
            var waiting = await Send(draft.MailingId, at);
            Assert.Equal((MailingStatuses.Scheduled, at, 0), (waiting.Status, waiting.SendAt!.Value, waiting.Recipients));
            Assert.Empty(host.Context.MailingRecipients);

            // It can't be changed while it waits, and nothing goes before its time
            Assert.Equal(Mailings.IsScheduled, (await Assert.ThrowsAsync<ConflictException>(() => Save(draft.MailingId))).Message);
            Assert.Equal("nothing to send", await Deliver());
            Assert.Empty(sent);

            // Someone joins and someone leaves in between: who gets it is who is there then
            Join("ben@example.com");
            (await host.Context.Subscribers.SingleAsync(s => s.Email == "ana@example.com")).Status = SubscriberStatuses.Left;
            await host.Context.SaveChangesAsync();

            now = at.AddMinutes(1);
            Assert.Equal("sent 1, skipped 0, failed 0", await Deliver());
            Assert.Equal("ben@example.com", sent.Single().To);
            var done = await host.Context.Mailings.AsNoTracking().SingleAsync();
            Assert.Equal((MailingStatuses.Sent, (DateTimeOffset?)null, 1), (done.Status, done.SendAt, done.Recipients));

            // Called off: a draft again
            var second = await Save();
            await Send(second.MailingId, now.AddDays(1));
            var cancel = new CancelMailingScheduleCommandHandler(host.Context);
            var back = await cancel.Handle(new CancelMailingScheduleCommand(second.MailingId), CancellationToken.None);
            Assert.Equal((MailingStatuses.Draft, (DateTimeOffset?)null), (back.Status, back.SendAt));
            Assert.Equal(Mailings.NotScheduled,
                (await Assert.ThrowsAsync<ConflictException>(() => cancel.Handle(new CancelMailingScheduleCommand(second.MailingId), CancellationToken.None))).Message);

            // Its time comes with nobody left on the list: it is a draft again, unsent
            await Send(second.MailingId, now.AddDays(1));
            (await host.Context.Subscribers.SingleAsync(s => s.Email == "ben@example.com")).Status = SubscriberStatuses.Left;
            await host.Context.SaveChangesAsync();
            now = now.AddDays(2);
            await Deliver();
            Assert.Equal(MailingStatuses.Draft, (await host.Context.Mailings.AsNoTracking().SingleAsync(m => m.MailingId == second.MailingId)).Status);
            Assert.Single(sent);
        }

        [Fact]
        public async Task The_sweep_queues_a_site_whose_email_has_come_due_and_not_one_still_waiting()
        {
            using var platform = new Elysian.Infrastructure.Context.PlatformContext(
                new DbContextOptionsBuilder<Elysian.Infrastructure.Context.PlatformContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
            platform.Tenants.Add(TestHost.Tenant with { });
            platform.Mailings.Add(Elysian.Infrastructure.Context.PlatformContext.Stamp(
                new Mailing { MailingId = Guid.NewGuid(), TenantId = TestHost.Tenant.Id!, Subject = "S", Body = "B", Status = MailingStatuses.Scheduled, SendAt = now.AddHours(1) }, "test", now));
            await platform.SaveChangesAsync();
            var queue = new Mock<ITenantJobQueue>();
            Task<Elysian.Application.Features.Platform.Commands.EnqueueTenantJobsResult> Sweep() =>
                new EnqueueDueMailingsCommandHandler(platform, queue.Object, NullLogger<EnqueueDueMailingsCommandHandler>.Instance, Clock())
                    .Handle(new EnqueueDueMailingsCommand(), CancellationToken.None);

            Assert.Equal(0, (await Sweep()).Queued);
            now = now.AddHours(2);
            Assert.Equal(1, (await Sweep()).Queued);
            queue.Verify(q => q.EnqueueAsync(new TenantJobMessage("test", TenantJobCatalog.MailingSend), It.IsAny<CancellationToken>()), Times.Once);
        }

        [Fact]
        public async Task A_published_post_starts_an_email_with_its_words_its_cover_and_a_button_to_it()
        {
            var cover = Photo(480, 1200);
            var post = new Post
            {
                PostId = Guid.NewGuid(), Slug = "spring-light", Title = "Spring light", Excerpt = "Three mornings in the orchard.", CoverPhotoId = cover, BlocksJson = "[]",
                Status = PostStatuses.Draft,
            };
            host.Context.Posts.Add(post);
            await host.Context.SaveChangesAsync();
            Task<MailingModel> FromPost(Guid id) =>
                new CreateMailingFromPostCommandHandler(host.Context, host.TenantAccessor, photos.Object).Handle(new CreateMailingFromPostCommand(id), CancellationToken.None);

            // A draft has nowhere for the button to lead
            Assert.Equal(Mailings.PostNotOut, (await Assert.ThrowsAsync<ConflictException>(() => FromPost(post.PostId))).Message);
            await Assert.ThrowsAsync<NotFoundException>(() => FromPost(Guid.NewGuid()));

            post.Status = PostStatuses.Published;
            post.PublishedAt = now;
            await host.Context.SaveChangesAsync();
            var draft = await FromPost(post.PostId);

            Assert.Equal((MailingStatuses.Draft, "Spring light", "Three mornings in the orchard.", "Read the post", "https://friend.example.com/blog/spring-light", post.PostId),
                (draft.Status, draft.Subject, Elysian.Tests.RichText.Docs.Text(draft.Body), draft.ButtonLabel, draft.ButtonUrl, draft.PostId!.Value));
            Assert.EndsWith("/v2/1200.webp", draft.PhotoUrl);
            // Nothing was sent: it is the photographer's to look over
            Assert.Empty(sent);
            Assert.Empty(host.Context.MailingRecipients);

            // A post with no summary and no cover still makes one
            post.Excerpt = null;
            post.CoverPhotoId = null;
            await host.Context.SaveChangesAsync();
            var plain = await FromPost(post.PostId);
            Assert.Equal(("There is a new post on Test App: Spring light.", (string?)null), (Elysian.Tests.RichText.Docs.Text(plain.Body), plain.PhotoUrl));
        }

        [Fact]
        public void A_link_is_https_except_to_a_site_on_a_developer_s_own_machine()
        {
            Assert.Equal("https://friend.example.com/blog/a", Mailings.OwnUrl("https://friend.example.com/blog/a"));
            Assert.Equal("http://lumen.sites.localhost:8789/blog/a", Mailings.OwnUrl("http://lumen.sites.localhost:8789/blog/a"));
            Assert.Equal("http://localhost:8789/blog/a", Mailings.OwnUrl("http://localhost:8789/blog/a"));
            // Any other plain http address is refused, however it is dressed
            Assert.Null(Mailings.OwnUrl("http://friend.example.com/blog/a"));
            Assert.Null(Mailings.OwnUrl("http://localhost.example.com/"));
            Assert.Null(Mailings.OwnUrl("http://user@localhost/"));
            Assert.Null(Mailings.OwnUrl("javascript:alert(1)"));
            Assert.Null(Mailings.OwnUrl(null));
        }
    }
}
