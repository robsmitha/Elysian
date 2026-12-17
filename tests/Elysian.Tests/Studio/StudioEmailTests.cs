using Elysian.Application.Behaviors;
using Elysian.Application.Exceptions;
using Elysian.Application.Features.Platform;
using Elysian.Application.Features.Studio;
using Elysian.Application.Features.Studio.Commands;
using Elysian.Application.Interfaces;
using Elysian.Domain.Constants;
using Elysian.Domain.Data;
using Elysian.Domain.Platforms;
using Elysian.Infrastructure.Context;
using Elysian.Infrastructure.Settings;
using Finbuckle.MultiTenant.Abstractions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Elysian.Tests.RichText;
using Elysian.Application.Features.RichText;
using Moq;

namespace Elysian.Tests.Studio
{
    using RichText = Elysian.Application.Features.RichText.RichText;

    public class StudioEmailTests : IDisposable
    {
        // 15:00 UTC is 10 am in New York, the zone the booking settings start with: inside sending hours
        private static readonly DateTimeOffset Now = new(2026, 12, 14, 15, 0, 0, TimeSpan.Zero);

        private readonly TestHost host;
        private readonly List<OutgoingEmail> sent = [];
        private DateTimeOffset now = Now;
        private Func<Exception?> failWith = () => null;

        // Rows are stamped by the test's clock, not today's date: a contact added "now" is added before a reminder
        // that falls later in the test, whatever day the tests run
        public StudioEmailTests() => host = new TestHost(clock: Clock());

        public void Dispose() => host.Dispose();

        [Fact]
        public void The_job_runs_for_sites_with_the_studio_module_and_every_request_is_guarded()
        {
            var job = TenantJobCatalog.Find(TenantJobCatalog.StudioSweep)!;
            Assert.Equal(ModuleNames.Studio, job.Module);
            Assert.IsType<RunStudioSweepCommand>(job.CreateRequest());
            Assert.Equal(ModuleNames.Studio, RequestModules.For(typeof(GetEmailStepsQuery)));
        }

        [Fact]
        public async Task A_site_starts_with_steps_that_are_all_off_so_nothing_is_sent()
        {
            var model = await StepsAsync();

            Assert.Equal(StudioEmails.Defaults.Count, model.Steps.Count);
            Assert.All(model.Steps, step => Assert.False(step.Enabled));
            Assert.All(model.Steps, step => Assert.Empty(StudioEmails.Problems(step.Trigger, step.Days, step.Subject, step.Message)));
            // A second look adds nothing
            Assert.Equal(model.Steps.Count, (await StepsAsync()).Steps.Count);

            Booking(Now.AddDays(1));
            Assert.Equal("planned 0; nothing due", await SweepAsync());
            Assert.Empty(sent);
        }

        [Fact]
        public async Task A_reminder_goes_once_at_its_time_with_its_tags_filled_and_never_as_markup()
        {
            var booking = Booking(Now.AddDays(3), name: "Ana <b>Lima</b>", session: "Mini & Me");
            await SaveAsync(EmailTriggers.SessionBefore, 1, "Tomorrow: {{session_name}}", "Hi {{client_name}},\nSee you {{session_date}} at {{session_time}}.\n{{site_name}}");

            Assert.StartsWith("planned 1;", await SweepAsync());
            Assert.Empty(sent);

            now = booking.Start.AddDays(-1).AddMinutes(1);
            Assert.Equal("planned 0; sent 1, skipped 0, waiting 0, failed 0", await SweepAsync());
            Assert.Equal("planned 0; nothing due", await SweepAsync());

            var email = Assert.Single(sent);
            Assert.Equal("ana@example.com", email.To);
            Assert.Equal("Tomorrow: Mini & Me", email.Subject);
            Assert.Contains("Hi Ana,", email.TextBody);
            Assert.Contains("Thursday, December 17, 2026 at 10:00 AM", email.TextBody);
            Assert.Contains("Test App", email.TextBody);
            Assert.DoesNotContain("<b>", email.HtmlBody);
            Assert.Equal("owner@example.com", email.ReplyTo);

            var row = await host.Context.StudioEmails.SingleAsync();
            Assert.Equal((StudioEmailStatuses.Sent, "Tomorrow: Mini & Me"), (row.Status, row.Subject));
        }

        [Fact]
        public async Task Turning_a_step_on_never_mails_about_the_past()
        {
            Booking(Now.AddHours(20));          // its "2 days before" went by before the step was on
            Booking(Now.AddDays(-3), id: 2);    // ended before the step was on
            Inquiry(Now.AddHours(-3));          // arrived before the step was on
            await SaveAsync(EmailTriggers.SessionBefore, 2, "s", "m");
            await SaveAsync(EmailTriggers.SessionAfter, 1, "s", "m");
            await SaveAsync(EmailTriggers.InquiryReceived, 0, "s", "m");

            Assert.Equal("planned 0; nothing due", await SweepAsync());
        }

        [Fact]
        public async Task A_reminder_is_let_go_when_its_booking_is_no_longer_confirmed_or_its_step_is_turned_off()
        {
            var first = Booking(Now.AddDays(3));
            Booking(Now.AddDays(3), id: 2, email: "ben@example.com");
            var step = (await SaveAsync(EmailTriggers.SessionBefore, 1, "s", "m")).Steps.Single(s => s.Enabled);
            await SweepAsync();

            (await host.Context.SessionBookings.SingleAsync(b => b.SessionBookingId == first.SessionBookingId)).Status = SessionBookingStatuses.Declined;
            await host.Context.SaveChangesAsync();
            now = first.Start.AddDays(-1).AddMinutes(1);
            Assert.Equal("planned 0; sent 1, skipped 1, waiting 0, failed 0", await SweepAsync());
            Assert.Equal("ben@example.com", Assert.Single(sent).To);
            Assert.Contains(await host.Context.StudioEmails.ToListAsync(), e => e.Status == StudioEmailStatuses.Skipped && e.Note == StudioEmailSweep.ReasonGone);

            // Deleting a step lets go of what was waiting for it
            Booking(now.AddDays(5), id: 3);
            await SweepAsync();
            await new DeleteEmailStepCommandHandler(host.Context, Resend()).Handle(new DeleteEmailStepCommand(step.StepId), CancellationToken.None);
            Assert.DoesNotContain(await host.Context.StudioEmails.ToListAsync(), e => e.Status == StudioEmailStatuses.Pending);
        }

        [Fact]
        public async Task Reminders_wait_for_the_morning_and_a_reply_to_an_inquiry_does_not()
        {
            // 03:00 UTC is 10 pm in New York
            now = new DateTimeOffset(2026, 12, 15, 3, 0, 0, TimeSpan.Zero);
            await SaveAsync(EmailTriggers.SessionAfter, 0, "Thank you", "m");
            await SaveAsync(EmailTriggers.InquiryReceived, 0, "Got it", "Hi {{client_name}}");
            now = now.AddMinutes(30);
            Booking(now.AddHours(-2), end: now.AddMinutes(-10));
            Inquiry(now.AddMinutes(-5));

            Assert.Equal("planned 2; sent 1, skipped 0, waiting 0, failed 0", await SweepAsync());
            Assert.Equal("Got it", Assert.Single(sent).Subject);

            now = new DateTimeOffset(2026, 12, 15, 14, 5, 0, TimeSpan.Zero);
            await SweepAsync();
            Assert.Equal(["Got it", "Thank you"], sent.Select(e => e.Subject));
        }

        [Fact]
        public async Task An_inquiry_the_owner_already_answered_gets_no_automatic_reply()
        {
            await SaveAsync(EmailTriggers.InquiryReceived, 0, "Got it", "m");
            now = now.AddMinutes(1);
            var inquiry = Inquiry(now);
            host.Context.StudioInquiryMessages.Add(new StudioInquiryMessage { MessageId = Guid.NewGuid(), InquiryId = inquiry.InquiryId, Body = "Hello", SentAt = now });
            host.Context.SaveChanges();

            Assert.Equal("planned 1; sent 0, skipped 1, waiting 0, failed 0", await SweepAsync());
            Assert.Equal(StudioEmailSweep.AlreadyAnswered, (await host.Context.StudioEmails.SingleAsync()).Note);
        }

        [Fact]
        public async Task When_the_days_email_is_used_up_the_rest_wait_and_nothing_is_dropped()
        {
            await SaveAsync(EmailTriggers.InquiryReceived, 0, "Got it", "m");
            now = now.AddMinutes(1);
            Inquiry(now);
            Inquiry(now, email: "ben@example.com");

            failWith = () => new TooManyRequestsException("Full for today.", now.AddHours(9));
            Assert.Equal("planned 2; sent 0, skipped 0, waiting 1, failed 0", await SweepAsync());
            Assert.All(await host.Context.StudioEmails.ToListAsync(), e => Assert.Equal(StudioEmailStatuses.Pending, e.Status));

            failWith = () => null;
            now = now.AddHours(20);
            await SweepAsync();
            Assert.Equal(2, sent.Count);
        }

        [Fact]
        public async Task A_send_that_fails_is_marked_and_not_tried_again_by_itself()
        {
            await SaveAsync(EmailTriggers.InquiryReceived, 0, "Got it", "m");
            now = now.AddMinutes(1);
            Inquiry(now);
            failWith = () => new InvalidOperationException("down");

            Assert.Equal("planned 1; sent 0, skipped 0, waiting 0, failed 1", await SweepAsync());
            failWith = () => null;
            Assert.Equal("planned 0; nothing due", await SweepAsync());
            Assert.Equal(StudioEmailSweep.CouldNotSend, (await host.Context.StudioEmails.SingleAsync()).Note);
        }

        [Fact]
        public async Task Wording_is_checked_before_it_is_saved()
        {
            var m = Docs.Str("m");
            // A detail this kind of email can't fill is refused, as the tag it is or typed as words
            Assert.Equal(RichText.UnknownTag("gallery_link"), StudioEmails.Problems(EmailTriggers.SessionBefore, 1, "s", Docs.Str("See {{gallery_link}}"))["message"]);
            Assert.Equal(RichText.UnknownTag("gallery_link"), StudioEmails.Problems(EmailTriggers.SessionBefore, 1, "s", Docs.Of(Docs.P(Docs.Tag("gallery_link"))))["message"]);
            // One it can fill, typed as words inside a document, would go out as braces: say so
            Assert.Equal(RichText.TypedTag("client_name"), StudioEmails.Problems(EmailTriggers.SessionBefore, 1, "s", Docs.Words("Hi {{client_name}}"))["message"]);
            Assert.Empty(StudioEmails.Problems(EmailTriggers.SessionBefore, 1, "s", Docs.Of(Docs.H(2, Docs.T("Soon")), Docs.P(Docs.T("Hi "), Docs.Tag("client_name"), Docs.T(", see "), Docs.T("this", "bold", "https://example.com")))));
            Assert.Equal(RichText.NotHere("A photo"), StudioEmails.Problems(EmailTriggers.SessionBefore, 1, "s", Docs.Of(Docs.Photo(Guid.NewGuid())))["message"]);
            Assert.Equal(RichText.TooLong(EmailStep.MaxMessageLength + 1, EmailStep.MaxMessageLength),
                StudioEmails.Problems(EmailTriggers.SessionBefore, 1, "s", Docs.Words(new string('a', EmailStep.MaxMessageLength + 1)))["message"]);
            Assert.Equal("Write a message.", StudioEmails.Problems(EmailTriggers.SessionBefore, 1, "s", Docs.Of(Docs.P()))["message"]);
            Assert.True(StudioEmails.Problems(EmailTriggers.InquiryReceived, 0, "{{session_name}}", m).ContainsKey("subject"));
            Assert.True(StudioEmails.Problems(EmailTriggers.SessionBefore, 0, "s", m).ContainsKey("days"));
            Assert.True(StudioEmails.Problems(EmailTriggers.SessionAfter, 366, "s", m).ContainsKey("days"));
            Assert.True(StudioEmails.Problems("nope", 1, "s", m).ContainsKey("trigger"));
            Assert.True(StudioEmails.Problems(EmailTriggers.SessionAfter, 1, "a\nb", Docs.Str(" ")).Count == 2);
            Assert.False(new SaveEmailStepCommandValidator().Validate(new SaveEmailStepCommand(null, EmailTriggers.SessionBefore, 1, true, "", m)).IsValid);
            // The validator puts what is wrong with the words under the message
            var failure = Assert.Single(new SaveEmailStepCommandValidator().Validate(new SaveEmailStepCommand(null, EmailTriggers.SessionBefore, 1, true, "s", Docs.Words("Hi {{nope}}"))).Errors);
            Assert.Equal(("message", RichText.UnknownTag("nope")), (failure.PropertyName.ToLowerInvariant(), failure.ErrorMessage));

            await Assert.ThrowsAsync<NotFoundException>(() => new SaveEmailStepCommandHandler(host.Context, Resend(), Clock())
                .Handle(new SaveEmailStepCommand(Guid.NewGuid(), EmailTriggers.SessionAfter, 1, true, "s", m), CancellationToken.None));
        }

        [Fact]
        public async Task A_steps_words_are_kept_as_a_document_and_sent_with_their_formatting_and_nothing_typed_as_markup()
        {
            var booking = Booking(Now.AddDays(3), name: "<script>alert(1)</script> Lima", session: "Mini & Me");
            var message = Docs.Doc(Docs.H(2, Docs.T("See you soon")),
                Docs.P(Docs.T("Hi "), Docs.Tag("client_name"), Docs.T(", <img src=x onerror=alert(1)> is only words.")),
                Docs.P(Docs.T("It is "), Docs.T("tomorrow", "bold"), Docs.T(". "), Docs.T("Directions", "https://example.com/map?a=1&b=2")),
                Docs.Ul(Docs.P(Docs.T("Bring "), Docs.Tag("session_name"))));
            var steps = await new SaveEmailStepCommandHandler(host.Context, Resend(), Clock())
                .Handle(new SaveEmailStepCommand(null, EmailTriggers.SessionBefore, 1, true, "Tomorrow", Docs.Json(message)), CancellationToken.None);

            // Kept in its canonical form and given back as kept
            Assert.Equal(message, Docs.Stored(steps.Steps.Single(s => s.Enabled).Message));
            Assert.Equal(message, (await host.Context.EmailSteps.AsNoTracking().SingleAsync(s => s.Enabled)).Message);

            await SweepAsync();
            now = booking.Start.AddDays(-1).AddMinutes(1);
            await SweepAsync();
            var email = Assert.Single(sent);

            // The name is filled in first and encoded after, so what a visitor typed can never be markup
            Assert.Contains("Hi &lt;script&gt;alert(1)&lt;/script&gt;, &lt;img src=x onerror=alert(1)&gt; is only words.", email.HtmlBody);
            Assert.DoesNotContain("<script", email.HtmlBody);
            Assert.DoesNotContain("<img", email.HtmlBody);
            Assert.Contains("<strong>tomorrow</strong>", email.HtmlBody);
            Assert.Contains("href=\"https://example.com/map?a=1&amp;b=2\"", email.HtmlBody);
            Assert.Contains("Bring Mini &amp; Me", email.HtmlBody);
            Assert.Contains("<li", email.HtmlBody);
            // No detail goes out as braces, and none as a document
            Assert.DoesNotContain("{{", email.HtmlBody + email.TextBody);
            Assert.DoesNotContain("mergeTag", email.HtmlBody + email.TextBody);
            Assert.Contains("Hi <script>alert(1)</script>, <img src=x onerror=alert(1)> is only words.\n\nIt is tomorrow.", email.TextBody);
            Assert.Contains("Bring Mini & Me", email.TextBody);

            // A line that is only a detail with nothing to say is left out, not sent as a gap
            var doc = RichText.Read(Docs.Doc(Docs.P(Docs.T("Hi "), Docs.Tag("client_name"), Docs.T(",")), Docs.P(Docs.Tag("session_name")), Docs.P(Docs.Tag("site_name"))),
                RichTextPreset.Email, StudioEmails.Trigger(EmailTriggers.SessionBefore)!.Tags);
            var built = StudioEmails.Build("ana@example.com", "s", doc, new Dictionary<string, string> { ["client_name"] = "Ana", ["session_name"] = " ", ["site_name"] = "Test App" }, null, null);
            Assert.Contains("Hi Ana,\n\nTest App", built.TextBody);
            Assert.Equal(2, System.Text.RegularExpressions.Regex.Matches(built.HtmlBody!, "<p[ >]").Count);
        }

        [Fact]
        public async Task A_step_written_before_there_was_an_editor_reads_and_sends_as_it_did()
        {
            var booking = Booking(Now.AddDays(3));
            host.Context.EmailSteps.Add(new EmailStep { StepId = Guid.NewGuid(), Trigger = EmailTriggers.SessionBefore, Days = 1, Enabled = true, EnabledAt = Now.AddMinutes(-1), Subject = "Tomorrow", Message = "Hi {{client_name}},\n\nSee you <soon>.\n{{site_name}}" });
            await host.Context.SaveChangesAsync();

            var read = (await StepsAsync()).Steps.Single(s => s.Enabled);
            Assert.Equal(Docs.Doc(Docs.P(Docs.T("Hi "), Docs.Tag("client_name"), Docs.T(",")),
                Docs.P(Docs.T("See you <soon>."), Docs.Break, Docs.Tag("site_name"))), Docs.Stored(read.Message));
            Assert.Empty(StudioEmails.Problems(read.Trigger, read.Days, read.Subject, read.Message));

            await SweepAsync();
            now = booking.Start.AddDays(-1).AddMinutes(1);
            await SweepAsync();
            var email = Assert.Single(sent);
            Assert.Contains("Hi Ana,\n\nSee you <soon>.\nTest App", email.TextBody);
            Assert.Contains("See you &lt;soon&gt;.", email.HtmlBody);
            Assert.DoesNotContain("{{", email.HtmlBody + email.TextBody);
        }

        [Fact]
        public async Task A_test_goes_only_to_the_owner_with_made_up_values()
        {
            var handler = new SendTestEmailStepCommandHandler(host.Context, Emails(), Resend(), Accessor(), Clock());
            await handler.Handle(new SendTestEmailStepCommand(EmailTriggers.PaymentLate, 3, "{{amount}} late", Docs.Str("Hi {{client_name}}, {{document_name}} was due {{due_date}}.")), CancellationToken.None);

            var email = Assert.Single(sent);
            Assert.Equal("owner@example.com", email.To);
            Assert.Equal("[Test] $250.00 late", email.Subject);
            Assert.Contains("Hi Alex, Portrait session agreement was due December 17, 2026.", email.TextBody);
            Assert.Contains("sent only to you", email.TextBody);

            var none = new SendTestEmailStepCommandHandler(host.Context, Emails(), Resend(owner: null), Accessor(), Clock());
            await Assert.ThrowsAsync<ConflictException>(() => none.Handle(new SendTestEmailStepCommand(EmailTriggers.SessionAfter, 1, "s", Docs.Str("m")), CancellationToken.None));
        }

        [Fact]
        public async Task A_reminder_to_choose_goes_to_a_gallerys_contacts_who_have_not_sent_a_list()
        {
            Assert.True(StudioEmails.Problems(EmailTriggers.ChoicesDue, 0, "s", Docs.Str("m")).ContainsKey("days"));
            await SaveAsync(EmailTriggers.ChoicesDue, 3, "Choose by {{choose_by}}", "Hi {{client_name}}, {{gallery_name}} is waiting.");
            now = now.AddMinutes(1);

            // Choices asked for by the 20th: the reminder's moment is noon on the 17th
            var gallery = new ClientGallery
            {
                GalleryId = Guid.NewGuid(), Title = "Castillo family", Slug = "abcdefghij", Status = ClientGalleryStatus.Published, PublishedAt = now.AddDays(-1),
                Favorites = ClientGalleryFavorites.ForNewGallery with { Enabled = true, Included = 25, ChooseBy = new DateOnly(2026, 12, 20) },
            };
            // A gallery with no day asks nobody
            var open = new ClientGallery { GalleryId = Guid.NewGuid(), Title = "No day", Slug = "klmnopqrst", Status = ClientGalleryStatus.Published, PublishedAt = now.AddDays(-1),
                Favorites = ClientGalleryFavorites.ForNewGallery with { Enabled = true } };
            host.Context.ClientGalleries.AddRange(gallery, open);
            host.Context.TenantDomains.Add(new TenantDomain { Host = "friend.example.com", Kind = TenantDomainKinds.Custom, Status = TenantDomainStatuses.Active, IsPrimary = true });
            host.Context.ClientGalleryContacts.AddRange(
                new ClientGalleryContact { ContactId = Guid.NewGuid(), GalleryId = gallery.GalleryId, Name = "Mia Castillo", Email = "mia@example.com", Role = "client" },
                new ClientGalleryContact { ContactId = Guid.NewGuid(), GalleryId = gallery.GalleryId, Name = "Leo Castillo", Email = "leo@example.com", Role = "client" },
                new ClientGalleryContact { ContactId = Guid.NewGuid(), GalleryId = open.GalleryId, Name = "Sam Hill", Email = "sam@example.com", Role = "client" });
            // Leo has sent his list; someone who registered themselves is never written to
            var leo = new ClientGalleryVisitor { VisitorId = Guid.NewGuid(), GalleryId = gallery.GalleryId, Email = "leo@example.com", FirstSeenAt = now, LastSeenAt = now };
            var guest = new ClientGalleryVisitor { VisitorId = Guid.NewGuid(), GalleryId = gallery.GalleryId, Email = "guest@example.com", FirstSeenAt = now, LastSeenAt = now };
            host.Context.ClientGalleryVisitors.AddRange(leo, guest);
            host.Context.ClientGalleryFavoriteLists.Add(new ClientGalleryFavoriteList { ListId = Guid.NewGuid(), GalleryId = gallery.GalleryId, VisitorId = leo.VisitorId, Name = "Album", SubmittedAt = now });
            host.Context.SaveChanges();

            Assert.Equal("planned 1; nothing due", await SweepAsync());
            now = new DateTimeOffset(2026, 12, 17, 15, 0, 0, TimeSpan.Zero);
            Assert.Equal("planned 0; sent 1, skipped 0, waiting 0, failed 0", await SweepAsync());
            var email = Assert.Single(sent);
            Assert.Equal(("mia@example.com", "Choose by December 20, 2026"), (email.To, email.Subject));
            Assert.Contains("Hi Mia, Castillo family is waiting.", email.TextBody);
            Assert.Contains("https://friend.example.com/g/abcdefghij", email.TextBody);

            // Planned again for a day that moved; let go when they have chosen by the time it is due
            var kept = await host.Context.ClientGalleries.SingleAsync(g => g.GalleryId == gallery.GalleryId);
            kept.Favorites = kept.Favorites with { ChooseBy = new DateOnly(2026, 12, 28) };
            var mia = new ClientGalleryVisitor { VisitorId = Guid.NewGuid(), GalleryId = gallery.GalleryId, Email = "mia@example.com", FirstSeenAt = now, LastSeenAt = now };
            host.Context.ClientGalleryVisitors.Add(mia);
            host.Context.SaveChanges();
            Assert.Equal("planned 1; nothing due", await SweepAsync());
            host.Context.ClientGalleryFavoriteLists.Add(new ClientGalleryFavoriteList { ListId = Guid.NewGuid(), GalleryId = gallery.GalleryId, VisitorId = mia.VisitorId, Name = "Album", SubmittedAt = now });
            host.Context.SaveChanges();
            now = new DateTimeOffset(2026, 12, 25, 15, 0, 0, TimeSpan.Zero);
            Assert.Equal("planned 0; sent 0, skipped 1, waiting 0, failed 0", await SweepAsync());
            Assert.Single(sent);
            Assert.Equal(StudioEmailReasons.AlreadyChosen, (await host.Context.StudioEmails.SingleAsync(e => e.Status == StudioEmailStatuses.Skipped)).Note);
        }

        [Fact]
        public async Task A_step_kept_to_one_kind_of_session_goes_to_nobody_elses()
        {
            var portrait = Booking(Now.AddDays(3), id: 1);
            Booking(Now.AddDays(3), id: 2, name: "Ben Ortiz", email: "ben@example.com", session: "Wedding");
            var saved = await SaveAsync(EmailTriggers.SessionBefore, 1, "Tomorrow", "Hi {{client_name}}");
            // A kind of session the site doesn't have is not kept
            Assert.Null(saved.Steps.Single().SessionId);
            var step = await host.Context.EmailSteps.SingleAsync();
            step.SessionProductId = 1;
            host.Context.SaveChanges();

            Assert.StartsWith("planned 1;", await SweepAsync());
            now = portrait.Start.AddDays(-1).AddMinutes(1);
            Assert.Equal("planned 0; sent 1, skipped 0, waiting 0, failed 0", await SweepAsync());
            Assert.Equal("ana@example.com", Assert.Single(sent).To);
        }

        [Fact]
        public async Task Another_site_sees_none_of_this_sites_steps_or_emails()
        {
            await SaveAsync(EmailTriggers.InquiryReceived, 0, "Got it", "m");
            now = now.AddMinutes(1);
            Inquiry(now);
            await SweepAsync();

            var (other, _) = host.AsTenant(new ElysianTenantInfo { Id = "tenant-2", Identifier = "other", Name = "Another Site" });
            Assert.Empty(await other.EmailSteps.ToListAsync());
            Assert.Empty(await other.StudioEmails.ToListAsync());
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
                    if (failWith() is { } failure)
                    {
                        throw failure;
                    }
                    sent.Add(email);
                    return Task.FromResult<string?>("email-1");
                });
            return emails.Object;
        }

        private static ITenantSettings<ResendSettings> Resend(string? owner = "owner@example.com")
        {
            var resend = new Mock<ITenantSettings<ResendSettings>>();
            resend.Setup(r => r.Value).Returns(new ResendSettings { ToEmailAddress = owner! });
            return resend.Object;
        }

        private static IMultiTenantContextAccessor<ElysianTenantInfo> Accessor()
        {
            var accessor = new Mock<IMultiTenantContextAccessor<ElysianTenantInfo>>();
            accessor.Setup(a => a.MultiTenantContext).Returns(() => new MultiTenantContext<ElysianTenantInfo>(TestHost.Tenant));
            return accessor.Object;
        }

        private Task<EmailStepsModel> StepsAsync() => new GetEmailStepsQueryHandler(host.Context, Resend()).Handle(new GetEmailStepsQuery(), CancellationToken.None);

        private Task<EmailStepsModel> SaveAsync(string trigger, int days, string subject, string message) =>
            new SaveEmailStepCommandHandler(host.Context, Resend(), Clock()).Handle(new SaveEmailStepCommand(null, trigger, days, true, subject, Docs.Str(message)), CancellationToken.None);

        private Task<string> SweepAsync() =>
            new RunStudioSweepCommandHandler(new StudioEmailSweep(host.Context, Emails(), Resend(), Accessor(), Clock(), NullLogger<StudioEmailSweep>.Instance,
                Booking()), host.Context, Clock()).Handle(new RunStudioSweepCommand(), CancellationToken.None);

        private static ITenantSettings<BookingSettings> Booking()
        {
            var settings = new Mock<ITenantSettings<BookingSettings>>();
            settings.Setup(s => s.Value).Returns(new BookingSettings());
            return settings.Object;
        }

        private SessionBooking Booking(DateTimeOffset start, int id = 1, string name = "Ana Lima", string email = "ana@example.com", string session = "Classic Portrait",
            DateTimeOffset? end = null)
        {
            var booking = new SessionBooking
            {
                SessionBookingId = Guid.NewGuid(), ProductId = id, SessionSlug = "classic", SessionName = session, DurationMinutes = 60, Start = start,
                End = end ?? start.AddHours(1), ClientName = name, ClientEmail = email, Status = SessionBookingStatuses.Confirmed, CalendarEventId = $"e{id}",
            };
            host.Context.SessionBookings.Add(booking);
            host.Context.SaveChanges();
            // The clock the context stamps rows with is the real one; a booking is made when the test says
            booking.CreatedAt = Now.AddDays(-30);
            host.Context.SaveChanges();
            return booking;
        }

        private StudioInquiry Inquiry(DateTimeOffset received, string email = "ana@example.com")
        {
            var inquiry = new StudioInquiry
            {
                InquiryId = Guid.NewGuid(), Name = "Ana Lima", Email = email, Subject = "Hello", Message = "Hi", Status = "new", ReceivedAt = received,
            };
            host.Context.StudioInquiries.Add(inquiry);
            host.Context.SaveChanges();
            return inquiry;
        }
    }
}
