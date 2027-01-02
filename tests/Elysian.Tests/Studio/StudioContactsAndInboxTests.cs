using Elysian.Application.Behaviors;
using Elysian.Application.Exceptions;
using Elysian.Application.Features.Contact;
using Elysian.Application.Features.Contact.Commands;
using Elysian.Application.Features.Studio;
using Elysian.Application.Features.Studio.Commands;
using Elysian.Application.Features.Studio.Queries;
using Elysian.Application.Interfaces;
using Elysian.Domain.Constants;
using Elysian.Domain.Data;
using Elysian.Domain.Platforms;
using Elysian.Domain.Security;
using Elysian.Infrastructure.Settings;
using FluentValidation;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using System.Reflection;

namespace Elysian.Tests.Studio
{
    public class StudioContactsAndInboxTests : IDisposable
    {
        private static readonly DateTimeOffset Now = new(2026, 12, 11, 15, 0, 0, TimeSpan.Zero);
        private static readonly ElysianTenantInfo OtherTenant = new() { Id = "tenant-2", Identifier = "other", Name = "Another Site" };
        private const string Owner = "owner@example.com";

        private readonly TestHost host = new();
        private readonly List<OutgoingEmail> sent = [];
        private bool emailFails;

        public void Dispose() => host.Dispose();

        // ---- The module and who may use it

        [Fact]
        public void The_module_is_known_offered_to_photography_sites_and_comes_with_Pro_alone()
        {
            Assert.Equal("studio", ModuleNames.Studio);
            Assert.Contains(ModuleNames.Studio, ModuleNames.All);
            Assert.Equal(ModuleNames.Studio, RequestModules.For(typeof(GetStudioInquiriesQuery)));
            Assert.Equal(ModuleNames.Studio, RequestModules.For(typeof(UpdateStudioContactCommand)));
            // The contact form itself stays open to every site
            Assert.Null(RequestModules.For(typeof(SendContactMessageCommand)));

            Assert.True(PlatformCatalog.Photography.Offers(ModuleNames.Studio));
            Assert.DoesNotContain(ModuleNames.Studio, PlatformCatalog.Photography.IncludedModules);
            Assert.Equal(SitePlanCatalog.Pro, Assert.Single(SitePlanCatalog.All, plan => plan.Modules.Contains(ModuleNames.Studio)));
        }

        [Fact]
        public void Every_request_needs_a_client_policy_to_match_what_it_does()
        {
            var requests = typeof(GetStudioInquiriesQuery).Assembly.GetTypes()
                .Where(t => t.Namespace?.StartsWith("Elysian.Application.Features.Studio.") == true
                    && t.GetInterfaces().Any(i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(MediatR.IRequest<>)))
                .ToDictionary(t => t.Name, t => t.GetCustomAttribute<AuthorizeAttribute>()?.Policy);

            // The quarter-hourly job is run by the host for a site, never by a person, and has no policy of its own
            Assert.Null(requests["RunStudioSweepCommand"]);
            requests.Remove("RunStudioSweepCommand");
            Assert.Equal(23, requests.Count);
            Assert.All(requests.Where(r => r.Key.StartsWith("Get")), r => Assert.Equal(PolicyNames.ClientRead, r.Value));
            Assert.All(requests.Where(r => r.Key.StartsWith("Delete")), r => Assert.Equal(PolicyNames.ClientDelete, r.Value));
            Assert.All(requests.Where(r => !r.Key.StartsWith("Get") && !r.Key.StartsWith("Delete")), r => Assert.Equal(PolicyNames.ClientWrite, r.Value));
        }

        [Fact]
        public void An_editor_and_an_owner_can_work_with_clients_and_a_signed_in_stranger_cannot()
        {
            string[] client = [PolicyNames.ClientRead, PolicyNames.ClientWrite, PolicyNames.ClientDelete];

            Assert.All(client, policy => Assert.Contains(policy, PolicyNames.GetDefaultPolicies([RoleNames.Editor])));
            Assert.All(client, policy => Assert.Contains(policy, PolicyNames.GetDefaultPolicies([RoleNames.Owner])));
            Assert.All(client, policy => Assert.DoesNotContain(policy, PolicyNames.GetDefaultPolicies([RoleNames.Authenticated])));
        }

        // ---- A contact from someone seen

        [Fact]
        public async Task The_same_person_seen_twice_is_one_contact_whatever_way_they_typed_their_address()
        {
            await host.Context.SeeContactAsync(Seen("Dana Castillo", " Dana@Example.com ", StudioContactSources.Inquiry, client: false, Now.AddDays(-3)));
            await host.Context.SeeContactAsync(Seen("dana c", "dana@example.com", StudioContactSources.Booking, client: true, Now, phone: "850 555 0100"));

            var contact = await host.OtherContext().StudioContacts.SingleAsync();
            Assert.Equal(("Dana Castillo", "dana@example.com", "850 555 0100"), (contact.Name, contact.Email, contact.Phone));
            // A lead who books is a client; where they first came from doesn't change
            Assert.Equal((StudioContactStatuses.Client, StudioContactSources.Inquiry, Now), (contact.Status, contact.Source, contact.LastHeardAt!.Value));
            Assert.Equal(TestHost.Tenant.Id, contact.TenantId);
        }

        [Fact]
        public async Task Being_seen_again_never_undoes_what_the_photographer_set()
        {
            var contact = await host.Context.SeeContactAsync(Seen("Dana Castillo", "dana@example.com", StudioContactSources.Booking, client: true, Now));
            contact.Phone = "850 555 0199";
            contact.Notes = "Prefers mornings";
            await host.Context.SaveChangesAsync();

            await host.Context.SeeContactAsync(Seen("Someone Else", "dana@example.com", StudioContactSources.Inquiry, client: false, Now.AddDays(-9), phone: "000 000 0000"));

            var after = await host.OtherContext().StudioContacts.SingleAsync();
            Assert.Equal(("Dana Castillo", "850 555 0199", "Prefers mornings"), (after.Name, after.Phone, after.Notes));
            Assert.Equal((StudioContactStatuses.Client, Now), (after.Status, after.LastHeardAt!.Value));
        }

        [Fact]
        public async Task A_contact_that_cannot_be_saved_fails_nothing_and_leaves_nothing_behind()
        {
            using var broken = new TestHost(interceptor: new FailingSaves());

            var id = await broken.Context.TrySeeContactAsync(Seen("Dana Castillo", "dana@example.com", StudioContactSources.Booking, client: true, Now),
                NullLogger.Instance);

            Assert.Null(id);
            Assert.Empty(broken.Context.ChangeTracker.Entries<StudioContact>());
        }

        [Fact]
        public async Task Another_site_never_sees_this_sites_contacts_or_messages()
        {
            await host.Context.SeeContactAsync(Seen("Dana Castillo", "dana@example.com", StudioContactSources.Booking, client: true, Now));
            var inquiry = await host.Context.StoreInquiryAsync(Message(), NullLogger.Instance);
            var (other, _) = host.AsTenant(OtherTenant);

            Assert.Empty(await other.StudioContacts.ToListAsync());
            Assert.Empty(await other.StudioInquiries.ToListAsync());
            Assert.Empty((await new GetStudioContactsQueryHandler(other).Handle(new GetStudioContactsQuery(), default)).Items);
            await Assert.ThrowsAsync<NotFoundException>(() => new GetStudioInquiryQueryHandler(other, Resend())
                .Handle(new GetStudioInquiryQuery(inquiry.InquiryId), default));
            await Assert.ThrowsAsync<NotFoundException>(() => new DeleteStudioInquiryCommandHandler(other)
                .Handle(new DeleteStudioInquiryCommand(inquiry.InquiryId), default));

            // The same address in the other site is a contact of its own
            await other.SeeContactAsync(Seen("Dana C", "dana@example.com", StudioContactSources.Inquiry, client: false, Now));
            Assert.Equal(2, await host.Context.StudioContacts.IgnoreQueryFilters().CountAsync());
            Assert.Equal("Dana Castillo", (await host.OtherContext().StudioContacts.SingleAsync()).Name);
        }

        // ---- The contact form

        [Fact]
        public async Task A_site_with_the_module_keeps_the_message_and_its_sender_and_still_emails_the_owner()
        {
            Assert.True(await Form(studio: true).Handle(Submission(), default));

            var inquiry = await host.OtherContext().StudioInquiries.SingleAsync();
            Assert.Equal(("Dana Castillo", "dana@example.com", "Fall photos", "Do you have\nweekends left?"), (inquiry.Name, inquiry.Email, inquiry.Subject, inquiry.Message));
            Assert.Equal((StudioInquiryStatuses.New, false, Now, Now), (inquiry.Status, inquiry.IsSpam, inquiry.ReceivedAt, inquiry.OwnerEmailedAt!.Value));

            var contact = await host.OtherContext().StudioContacts.SingleAsync();
            Assert.Equal((inquiry.ContactId, StudioContactStatuses.Lead, StudioContactSources.Inquiry), ((Guid?)contact.ContactId, contact.Status, contact.Source));

            Assert.Equal(Owner, sent.Single().To);
        }

        [Fact]
        public async Task A_site_without_the_module_keeps_nothing_and_emails_as_it_always_has()
        {
            Assert.True(await Form(studio: false).Handle(Submission(), default));

            Assert.Empty(await host.OtherContext().StudioInquiries.ToListAsync());
            Assert.Empty(await host.OtherContext().StudioContacts.ToListAsync());
            Assert.Equal("New inquiry from Dana Castillo: Fall photos", sent.Single().Subject);
        }

        [Fact]
        public async Task A_message_is_not_lost_when_the_email_about_it_fails()
        {
            emailFails = true;

            Assert.True(await Form(studio: true).Handle(Submission(), default));

            var inquiry = await host.OtherContext().StudioInquiries.SingleAsync();
            Assert.Null(inquiry.OwnerEmailedAt);
            Assert.False((await Inbox()).Items.Single().OwnerEmailed);
        }

        [Fact]
        public async Task Without_the_module_a_failed_email_is_still_an_error_because_nothing_else_has_the_message()
        {
            emailFails = true;

            await Assert.ThrowsAsync<InvalidOperationException>(() => Form(studio: false).Handle(Submission(), default));
        }

        [Fact]
        public async Task A_sales_pitch_is_kept_and_marked_and_its_sender_is_not_made_a_contact()
        {
            var filter = new Mock<IContactSpamFilter>();
            filter.Setup(f => f.CheckAsync(It.IsAny<ContactMessageText>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new ContactSpamVerdict(true, ContactSpamSources.Rules, "Offers SEO services"));

            await Form(studio: true, filter.Object).Handle(Submission(), default);

            var inquiry = await host.OtherContext().StudioInquiries.SingleAsync();
            Assert.Equal((true, "Offers SEO services", (Guid?)null), (inquiry.IsSpam, inquiry.SpamReason, inquiry.ContactId));
            Assert.Empty(await host.OtherContext().StudioContacts.ToListAsync());
            Assert.StartsWith(SendContactMessageCommandHandler.SpamSubjectPrefix, sent.Single().Subject);
        }

        [Fact]
        public async Task A_bot_is_neither_kept_nor_emailed()
        {
            await Form(studio: true).Handle(Submission() with { Website = "http://spam.example" }, default);

            Assert.Empty(await host.OtherContext().StudioInquiries.ToListAsync());
            Assert.Empty(sent);
        }

        // ---- The inbox

        [Fact]
        public async Task The_inbox_lists_one_status_newest_first_and_counts_them_all()
        {
            var first = await host.Context.StoreInquiryAsync(Message() with { Subject = "First", ReceivedAt = Now.AddHours(-2) }, NullLogger.Instance);
            await host.Context.StoreInquiryAsync(Message() with { Subject = "Second", ReceivedAt = Now.AddHours(-1), Message = new string('x', 400) }, NullLogger.Instance);
            await SetStatus(first.InquiryId, "Archived");

            var inbox = await Inbox();
            var listed = Assert.Single(inbox.Items);
            Assert.Equal("Second", listed.Subject);
            Assert.Equal(StudioInquiries.PreviewLength + 1, listed.Preview.Length);
            Assert.Equal((1, 0, 0, 1), (inbox.Counts["new"], inbox.Counts["replied"], inbox.Counts["booked"], inbox.Counts["archived"]));

            Assert.Equal("First", (await Inbox("archived")).Items.Single().Subject);
            // A status nobody knows is the inbox itself, not an error
            Assert.Equal("Second", (await Inbox("nonsense")).Items.Single().Subject);
        }

        [Fact]
        public async Task A_reply_goes_to_the_client_with_the_owner_to_answer_to_and_is_kept_with_the_message()
        {
            var inquiry = await host.Context.StoreInquiryAsync(Message(), NullLogger.Instance);

            var after = await Reply(inquiry.InquiryId, "  Yes! <b>Saturdays</b> in October are open.  ");

            var email = sent.Single();
            Assert.Equal(("dana@example.com", "Re: Fall photos", Owner), (email.To, email.Subject, email.ReplyTo));
            // What either person typed is text, never markup
            Assert.Contains("Yes! &lt;b&gt;Saturdays&lt;/b&gt; in October are open.", email.HtmlBody);
            Assert.DoesNotContain("<b>", email.HtmlBody);
            Assert.Contains("> Do you have\n> weekends left?", email.TextBody);

            Assert.Equal(StudioInquiryStatuses.Replied, after.Status);
            Assert.Equal("Yes! <b>Saturdays</b> in October are open.", after.Replies.Single().Body);
            Assert.Equal(Now, after.Replies.Single().SentAt);
        }

        [Fact]
        public async Task A_reply_that_could_not_be_sent_is_not_kept_and_the_message_stays_new()
        {
            var inquiry = await host.Context.StoreInquiryAsync(Message(), NullLogger.Instance);
            emailFails = true;

            await Assert.ThrowsAsync<InvalidOperationException>(() => Reply(inquiry.InquiryId, "Yes"));

            Assert.Empty(await host.OtherContext().StudioInquiryMessages.ToListAsync());
            Assert.Equal(StudioInquiryStatuses.New, (await host.OtherContext().StudioInquiries.SingleAsync()).Status);
        }

        [Fact]
        public async Task A_site_with_no_address_for_answers_cannot_reply_and_is_told_why()
        {
            var inquiry = await host.Context.StoreInquiryAsync(Message(), NullLogger.Instance);
            var handler = new ReplyToStudioInquiryCommandHandler(host.Context, Email(), Resend(inbox: ""), new FixedClock(Now));

            var refused = await Assert.ThrowsAsync<ConflictException>(() => handler.Handle(new ReplyToStudioInquiryCommand(inquiry.InquiryId, "Yes"), default));

            Assert.Equal(ReplyToStudioInquiryCommandHandler.NoAddress, refused.Message);
            Assert.Empty(sent);
            Assert.False((await new GetStudioInquiryQueryHandler(host.Context, Resend(inbox: "")).Handle(new GetStudioInquiryQuery(inquiry.InquiryId), default)).CanReply);
        }

        [Fact]
        public async Task Replying_to_a_message_that_was_filed_does_not_move_it()
        {
            var inquiry = await host.Context.StoreInquiryAsync(Message(), NullLogger.Instance);
            await SetStatus(inquiry.InquiryId, StudioInquiryStatuses.Booked);

            Assert.Equal(StudioInquiryStatuses.Booked, (await Reply(inquiry.InquiryId, "See you then")).Status);
        }

        [Theory]
        [InlineData(null, false)]
        [InlineData("   ", false)]
        [InlineData("Yes", true)]
        public void A_reply_needs_words(string? body, bool valid) =>
            Assert.Equal(valid, new ReplyToStudioInquiryCommandValidator().Validate(new ReplyToStudioInquiryCommand(Guid.NewGuid(), body)).IsValid);

        [Fact]
        public void Nothing_a_person_typed_reaches_a_log_through_a_request()
        {
            Assert.DoesNotContain("secret", new ReplyToStudioInquiryCommand(Guid.NewGuid(), "secret words").ToString());
            Assert.DoesNotContain("dana", new CreateStudioContactCommand("dana", "dana@example.com").ToString());
            Assert.DoesNotContain("dana", new UpdateStudioContactCommand(Guid.NewGuid(), "dana", "dana@example.com").ToString());
            Assert.DoesNotContain("dana", Seen("dana", "dana@example.com", StudioContactSources.Booking, true, Now).ToString());
            Assert.DoesNotContain("Dana", Message().ToString());
        }

        // ---- Contacts in the admin app

        [Fact]
        public async Task A_contact_added_by_hand_is_saved_clean_and_listed_by_name()
        {
            var handler = new CreateStudioContactCommandHandler(host.Context);
            await handler.Handle(new CreateStudioContactCommand(" Sam Ortega ", " SAM@Example.com", " 555 010 0142 ", "client", "  Wedding in June ",
                ["Weddings", " weddings ", "", "Referred by Priya"]), default);
            await handler.Handle(new CreateStudioContactCommand("Ana Lopez", "ana@example.com"), default);

            var list = await new GetStudioContactsQueryHandler(host.Context).Handle(new GetStudioContactsQuery(), default);
            Assert.Equal(["Ana Lopez", "Sam Ortega"], list.Items.Select(c => c.Name));
            Assert.Equal((2, 1, 1), (list.Total, list.Counts["lead"], list.Counts["client"]));

            var sam = list.Items[1];
            Assert.Equal(("sam@example.com", "555 010 0142", "client", "manual"), (sam.Email, sam.Phone, sam.Status, sam.Source));
            Assert.Equal(["Weddings", "Referred by Priya"], sam.Tags);
            Assert.Equal("Wedding in June", (await host.OtherContext().StudioContacts.SingleAsync(c => c.ContactId == sam.ContactId)).Notes);
        }

        [Fact]
        public async Task Two_contacts_cannot_share_an_address()
        {
            var handler = new CreateStudioContactCommandHandler(host.Context);
            var first = await handler.Handle(new CreateStudioContactCommand("Sam Ortega", "sam@example.com"), default);
            var second = await handler.Handle(new CreateStudioContactCommand("Ana Lopez", "ana@example.com"), default);

            var again = await Assert.ThrowsAsync<ConflictException>(() => handler.Handle(new CreateStudioContactCommand("Sam O", "Sam@Example.com"), default));
            Assert.Equal(StudioContacts.DuplicateEmail, again.Message);

            await Assert.ThrowsAsync<ConflictException>(() => new UpdateStudioContactCommandHandler(host.Context)
                .Handle(new UpdateStudioContactCommand(second.ContactId, "Ana Lopez", "sam@example.com"), default));
            // Saving someone with their own address is not a clash
            await new UpdateStudioContactCommandHandler(host.Context).Handle(new UpdateStudioContactCommand(first.ContactId, "Samuel Ortega", "sam@example.com"), default);
        }

        [Theory]
        [InlineData("", "sam@example.com", null, null, false)]
        [InlineData("Sam", "", null, null, false)]
        [InlineData("Sam", "not an address", null, null, false)]
        [InlineData("Sam", "a@example.com, b@example.com", null, null, false)]
        [InlineData("Sam", "sam@example.com", "abc", null, false)]
        [InlineData("Sam", "sam@example.com", null, "vip", false)]
        [InlineData("Sam", "sam@example.com", "555 010 0142", "Archived", true)]
        [InlineData("Sam", "sam@example.com", null, null, true)]
        public void A_contact_is_checked_before_it_is_saved(string name, string email, string? phone, string? status, bool valid) =>
            Assert.Equal(valid, new CreateStudioContactCommandValidator().Validate(new CreateStudioContactCommand(name, email, phone, status)).IsValid);

        [Fact]
        public void A_contact_has_a_limit_on_tags()
        {
            var validator = new CreateStudioContactCommandValidator();

            Assert.False(validator.Validate(new CreateStudioContactCommand("Sam", "sam@example.com", Tags: [.. Enumerable.Range(0, StudioContacts.MaxTags + 1).Select(i => $"t{i}")])).IsValid);
            Assert.False(validator.Validate(new CreateStudioContactCommand("Sam", "sam@example.com", Tags: [new string('x', StudioContacts.MaxTagLength + 1)])).IsValid);
        }

        [Fact]
        public async Task The_list_is_searched_by_name_address_or_phone_and_archived_people_are_out_of_the_way()
        {
            var handler = new CreateStudioContactCommandHandler(host.Context);
            await handler.Handle(new CreateStudioContactCommand("Sam Ortega", "sam@example.com", "555 010 0142"), default);
            await handler.Handle(new CreateStudioContactCommand("Ana Lopez", "ana@lopez.example"), default);
            await handler.Handle(new CreateStudioContactCommand("Old Client", "old@example.com", Status: "archived"), default);
            var list = new GetStudioContactsQueryHandler(host.Context);

            Assert.Equal(["Ana Lopez", "Sam Ortega"], (await list.Handle(new GetStudioContactsQuery(), default)).Items.Select(c => c.Name));
            Assert.Equal(["Sam Ortega"], (await list.Handle(new GetStudioContactsQuery("ORTEGA"), default)).Items.Select(c => c.Name));
            Assert.Equal(["Ana Lopez"], (await list.Handle(new GetStudioContactsQuery("lopez.example"), default)).Items.Select(c => c.Name));
            Assert.Equal(["Sam Ortega"], (await list.Handle(new GetStudioContactsQuery("010 0142"), default)).Items.Select(c => c.Name));
            Assert.Equal(["Old Client"], (await list.Handle(new GetStudioContactsQuery(Status: "archived"), default)).Items.Select(c => c.Name));
        }

        [Fact]
        public async Task A_contacts_history_is_what_they_wrote_what_they_booked_and_their_galleries()
        {
            await Form(studio: true).Handle(Submission(), default);
            var contact = await host.Context.StudioContacts.SingleAsync();
            host.Context.SessionBookings.AddRange(
                Booking("Dana@Example.com", "Family Session", SessionBookingStatuses.Confirmed, Now.AddDays(20)),
                Booking("dana@example.com", "Let go", SessionBookingStatuses.Expired, Now.AddDays(5)),
                Booking("someone@example.com", "Not hers", SessionBookingStatuses.Confirmed, Now.AddDays(7)));
            var gallery = new ClientGallery { GalleryId = Guid.NewGuid(), Title = "Castillo family", Slug = "abcdefghij" };
            host.Context.ClientGalleries.Add(gallery);
            host.Context.ClientGalleryContacts.Add(new ClientGalleryContact { ContactId = Guid.NewGuid(), GalleryId = gallery.GalleryId, Name = "Dana", Email = "dana@example.com" });
            await host.Context.SaveChangesAsync();

            var model = await new GetStudioContactQueryHandler(host.Context).Handle(new GetStudioContactQuery(contact.ContactId), default);

            Assert.Equal(["booking:Family Session", "gallery:Castillo family", "inquiry:Fall photos"],
                model.History.Select(h => $"{h.Kind}:{h.Title}").Order());
            Assert.Equal(gallery.GalleryId.ToString(), model.History.Single(h => h.Kind == "gallery").Id);
        }

        [Fact]
        public async Task Removing_a_contact_removes_their_messages_and_replies_and_leaves_their_bookings()
        {
            await Form(studio: true).Handle(Submission(), default);
            var inquiry = await host.Context.StudioInquiries.SingleAsync();
            await Reply(inquiry.InquiryId, "Yes");
            host.Context.SessionBookings.Add(Booking("dana@example.com", "Family Session", SessionBookingStatuses.Confirmed, Now.AddDays(20)));
            await host.Context.SaveChangesAsync();

            await new DeleteStudioContactCommandHandler(host.Context).Handle(new DeleteStudioContactCommand(inquiry.ContactId!.Value), default);

            using var after = host.OtherContext();
            Assert.Empty(await after.StudioContacts.IgnoreQueryFilters().ToListAsync());
            Assert.Empty(await after.StudioInquiries.IgnoreQueryFilters().ToListAsync());
            Assert.Empty(await after.StudioInquiryMessages.IgnoreQueryFilters().ToListAsync());
            Assert.Single(await after.SessionBookings.ToListAsync());
        }

        // ---- Helpers

        private static SeenContact Seen(string name, string email, string source, bool client, DateTimeOffset at, string? phone = null) =>
            new(name, email, phone, source, client, at);

        private static NewInquiry Message() =>
            new("Dana Castillo", "dana@example.com", null, "Fall photos", "Do you have\nweekends left?", null, null, false, null, Now);

        private static SendContactMessageCommand Submission() =>
            new("Dana Castillo", "dana@example.com", null, "Fall photos", "Do you have\nweekends left?", "token", null);

        private SendContactMessageCommandHandler Form(bool studio, IContactSpamFilter? filter = null)
        {
            var human = new Mock<IHumanVerificationService>();
            human.Setup(h => h.VerifyAsync(It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);

            var modules = new Mock<ITenantModuleService>();
            modules.Setup(m => m.GetActiveModulesAsync(It.IsAny<CancellationToken>()))
                .ReturnsAsync(new HashSet<string>(studio ? [ModuleNames.Studio] : [ModuleNames.Photos]));
            // Enforcement off says yes to everything; the inbox must go by what the site really has
            modules.Setup(m => m.IsEnabledAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);

            return new SendContactMessageCommandHandler(human.Object, Email(), Resend(), NullLogger<SendContactMessageCommandHandler>.Instance,
                host.Context, filter, modules.Object, new FixedClock(Now));
        }

        private IEmailService Email()
        {
            var email = new Mock<IEmailService>();
            email.Setup(s => s.SendAsync(It.IsAny<OutgoingEmail>(), It.IsAny<CancellationToken>()))
                .Returns<OutgoingEmail, CancellationToken>((outgoing, _) =>
                {
                    if (emailFails)
                    {
                        throw new InvalidOperationException("The email provider is down");
                    }

                    sent.Add(outgoing);
                    return Task.FromResult<string?>("email-1");
                });
            return email.Object;
        }

        private static ITenantSettings<ResendSettings> Resend(string inbox = Owner) => new FixedSettings(new ResendSettings { ToEmailAddress = inbox });

        private Task<Application.Features.Studio.Models.StudioInquiryListModel> Inbox(string? status = null) =>
            new GetStudioInquiriesQueryHandler(host.Context).Handle(new GetStudioInquiriesQuery(status), default);

        private Task<Application.Features.Studio.Models.StudioInquiryModel> SetStatus(Guid id, string status) =>
            new SetStudioInquiryStatusCommandHandler(host.Context, Resend()).Handle(new SetStudioInquiryStatusCommand(id, status), default);

        private Task<Application.Features.Studio.Models.StudioInquiryModel> Reply(Guid id, string body) =>
            new ReplyToStudioInquiryCommandHandler(host.Context, Email(), Resend(), new FixedClock(Now)).Handle(new ReplyToStudioInquiryCommand(id, body), default);

        private static SessionBooking Booking(string email, string session, string status, DateTimeOffset start) => new()
        {
            SessionBookingId = Guid.NewGuid(),
            ProductId = 7,
            SessionSlug = "family",
            SessionName = session,
            DurationMinutes = 60,
            Start = start,
            End = start.AddMinutes(60),
            ClientName = "Dana Castillo",
            ClientEmail = email,
            Status = status,
            CalendarEventId = Guid.NewGuid().ToString("N"),
        };

        private sealed class FixedSettings(ResendSettings value) : ITenantSettings<ResendSettings>
        {
            public ResendSettings Value => value;
        }

        private sealed class FixedClock(DateTimeOffset now) : TimeProvider
        {
            public override DateTimeOffset GetUtcNow() => now;
        }

        private sealed class FailingSaves : Microsoft.EntityFrameworkCore.Diagnostics.SaveChangesInterceptor
        {
            public override ValueTask<Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int>> SavingChangesAsync(
                Microsoft.EntityFrameworkCore.Diagnostics.DbContextEventData eventData,
                Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int> result, CancellationToken cancellationToken = default) =>
                throw new InvalidOperationException("The database is away");
        }
    }
}
