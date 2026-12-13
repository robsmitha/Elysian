using System.Text.Json;
using Elysian.Tests.RichText;
using Elysian.Application.Exceptions;
using Elysian.Application.Features.MailingList;
using Elysian.Application.Features.RichText;
using Elysian.Application.Features.Payments;
using Elysian.Application.Features.Platform;
using Elysian.Application.Interfaces;
using Elysian.Domain.Constants;
using Elysian.Domain.Data;
using Elysian.Domain.Platforms;
using Elysian.Infrastructure.Context;
using Elysian.Infrastructure.Settings;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;

namespace Elysian.Tests.MailingList
{
    using RichText = Elysian.Application.Features.RichText.RichText;

    /// <summary>Writing to a site's mailing list: who gets it, how many a day, the way off it in every copy, and never twice</summary>
    public class MailingTests : IDisposable
    {
        private readonly TestHost host = new();
        private readonly List<OutgoingEmail> sent = [];
        private readonly Mock<IEmailService> email = new();
        private readonly Mock<ITenantSettings<ResendSettings>> resend = new();
        private readonly PlatformEmailSettings limits = new() { DailyListEmailsPerTenant = 3 };
        private readonly RecordingQueue queue = new();
        private DateTimeOffset now = new(2026, 12, 14, 15, 0, 0, TimeSpan.Zero);
        private Func<OutgoingEmail, Exception?> failing = _ => null;

        public MailingTests()
        {
            email.Setup(e => e.SendAsync(It.IsAny<OutgoingEmail>(), It.IsAny<CancellationToken>()))
                .Returns<OutgoingEmail, CancellationToken>((message, _) =>
                {
                    if (failing(message) is { } problem) throw problem;
                    sent.Add(message);
                    return Task.FromResult<string?>("id");
                });
            resend.Setup(r => r.Value).Returns(new ResendSettings { ToEmailAddress = "owner@example.com" });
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

        private IOptions<PlatformEmailSettings> Limits => Options.Create(limits);

        private Subscriber Join(string address, string status = SubscriberStatuses.Confirmed)
        {
            var subscriber = new Subscriber
            {
                SubscriberId = Guid.NewGuid(), Email = address, Status = status, Source = "site", ConsentText = "News.",
                TokenHash = BookingLinkTokens.Hash(BookingLinkTokens.New()), ConfirmSentAt = now, ConfirmedAt = status == SubscriberStatuses.Waiting ? null : now.AddMinutes(host.Context.Subscribers.Count()),
            };
            host.Context.Subscribers.Add(subscriber);
            host.Context.SaveChanges();
            return subscriber;
        }

        private Task<MailingModel> Save(Guid? id = null, string subject = "Spring dates", string body = "Hello,\n\nMy <spring> dates are open.", string? label = null, string? url = null, JsonElement? doc = null) =>
            new SaveMailingCommandHandler(host.Context).Handle(new SaveMailingCommand(id, subject, doc ?? Docs.Str(body), label, url), CancellationToken.None);

        private Task<MailingsModel> Address(string address = "12 Mill Lane\nSpringfield, IL 62701") =>
            new SaveMailingAddressCommandHandler(host.Context, Limits, Clock()).Handle(new SaveMailingAddressCommand(address), CancellationToken.None);

        private Task<MailingModel> Send(Guid id) =>
            new SendMailingCommandHandler(host.Context, Limits, host.TenantAccessor, Clock(), NullLogger<SendMailingCommandHandler>.Instance, queue)
                .Handle(new SendMailingCommand(id), CancellationToken.None);

        private Task<string> Run() =>
            new SendDueMailingsCommandHandler(host.Context, email.Object, resend.Object, Limits, host.TenantAccessor, Clock(),
                NullLogger<SendDueMailingsCommandHandler>.Instance, queue) { Pause = TimeSpan.Zero }.Handle(new SendDueMailingsCommand(), CancellationToken.None);

        private Task<MailingsModel> All() => new GetMailingsQueryHandler(host.Context, Limits, Clock()).Handle(new GetMailingsQuery(), CancellationToken.None);

        [Fact]
        public async Task A_draft_is_checked_kept_changed_and_deleted_and_says_nothing_to_a_log()
        {
            var validator = new SaveMailingCommandValidator();
            Assert.False(validator.Validate(new SaveMailingCommand(null, " ", Docs.Str("Body"), null, null)).IsValid);
            Assert.False(validator.Validate(new SaveMailingCommand(null, "Subject", Docs.Str(" "), null, null)).IsValid);
            Assert.False(validator.Validate(new SaveMailingCommand(null, "Subject", Docs.Str(new string('x', Mailing.MaxBodyLength + 1)), null, null)).IsValid);
            // A button needs both halves, and leads only to an https address
            Assert.False(validator.Validate(new SaveMailingCommand(null, "Subject", Docs.Str("Body"), "Book now", null)).IsValid);
            Assert.False(validator.Validate(new SaveMailingCommand(null, "Subject", Docs.Str("Body"), null, "https://example.com")).IsValid);
            foreach (var bad in new[] { "http://example.com", "javascript:alert(1)", "example.com", "https://localhost", "https://user@example.com/", "https://exa mple.com" })
            {
                Assert.False(validator.Validate(new SaveMailingCommand(null, "Subject", Docs.Str("Body"), "Book now", bad)).IsValid, bad);
            }
            Assert.True(validator.Validate(new SaveMailingCommand(null, "Subject", Docs.Str("Body"), "Book now", "https://example.com/book")).IsValid);
            Assert.True(validator.Validate(new SaveMailingCommand(null, "Subject", Docs.Str("Body"), null, null)).IsValid);
            Assert.DoesNotContain("Subject", new SaveMailingCommand(null, "Subject", Docs.Str("Body"), null, null).ToString());

            var draft = await Save(subject: "  Spring\n dates ", label: " Book now ", url: "https://example.com/book");
            Assert.Equal(("Spring dates", MailingStatuses.Draft, "Book now", "https://example.com/book"), (draft.Subject, draft.Status, draft.ButtonLabel, draft.ButtonUrl));
            var changed = await Save(draft.MailingId, "Summer dates", "Now summer.");
            Assert.Equal(("Summer dates", "Now summer.", (string?)null), (changed.Subject, Docs.Text(changed.Body), changed.ButtonUrl));
            Assert.Single((await All()).Items);

            // Another site sees none of it and can change none of it
            var (other, _) = host.AsTenant(new ElysianTenantInfo { Id = "tenant-2", Identifier = "other", Name = "Another Site" });
            Assert.Empty((await new GetMailingsQueryHandler(other, Limits, Clock()).Handle(new GetMailingsQuery(), CancellationToken.None)).Items);
            await Assert.ThrowsAsync<NotFoundException>(() => new SaveMailingCommandHandler(other).Handle(new SaveMailingCommand(draft.MailingId, "Theirs", Docs.Str("x"), null, null), CancellationToken.None));
            await Assert.ThrowsAsync<NotFoundException>(() => new DeleteMailingCommandHandler(other, Limits, Clock()).Handle(new DeleteMailingCommand(draft.MailingId), CancellationToken.None));

            Assert.Empty((await new DeleteMailingCommandHandler(host.Context, Limits, Clock()).Handle(new DeleteMailingCommand(draft.MailingId), CancellationToken.None)).Items);
        }

        [Fact]
        public async Task An_emails_words_are_kept_as_a_document_and_sent_with_their_formatting_and_nothing_typed_as_markup()
        {
            var validator = new SaveMailingCommandValidator();
            string[] Problems(JsonElement? body) => [.. validator.Validate(new SaveMailingCommand(null, "Subject", body, null, null)).Errors
                .Select(e => { Assert.Equal(nameof(SaveMailingCommand.Body), e.PropertyName); return e.ErrorMessage; })];
            Assert.Equal(["Write your message."], Problems(null));
            Assert.Equal(["Write your message."], Problems(Docs.Of(Docs.P())));
            Assert.Equal([RichText.Broken], Problems(Docs.Json("""{"type":"doc","content":[{"type":"html","html":"<b>"}]}""")));
            Assert.Equal([RichText.NotHere("A photo")], Problems(Docs.Of(Docs.Photo(Guid.NewGuid()))));
            Assert.Equal([RichText.UnknownTag("client_name")], Problems(Docs.Of(Docs.P(Docs.Tag("client_name")))));
            Assert.Equal([RichText.LinkRule(RichTextPreset.Email.Links)], Problems(Docs.Of(Docs.P(Docs.T("x", "javascript:alert(1)")))));
            Assert.Equal([RichText.TooLong(Mailing.MaxBodyLength + 1, Mailing.MaxBodyLength)], Problems(Docs.Words(new string('x', Mailing.MaxBodyLength + 1))));
            // Braces are only words in an email to the list: nothing fills anything in
            Assert.Empty(Problems(Docs.Words("Use {{braces}} freely.")));

            var body = Docs.Doc(Docs.H(2, Docs.T("Spring dates")), Docs.P(Docs.T("My "), Docs.T("<spring>", "bold"), Docs.T(" dates are "), Docs.T("open", "https://example.com/book?a=1&b=2"), Docs.T(".")),
                Docs.Ul(Docs.P(Docs.T("<script>alert(1)</script>"))));
            var draft = await Save(doc: Docs.Json(body));
            Assert.Equal(body, Docs.Stored(draft.Body));
            Assert.Equal(body, (await host.Context.Mailings.AsNoTracking().SingleAsync()).Body);

            Join("ana@example.com");
            await Address();
            await Send(draft.MailingId);
            await Run();
            var email = Assert.Single(sent);
            Assert.Contains("<strong>&lt;spring&gt;</strong>", email.HtmlBody);
            Assert.Contains("href=\"https://example.com/book?a=1&amp;b=2\"", email.HtmlBody);
            Assert.Contains("&lt;script&gt;alert(1)&lt;/script&gt;", email.HtmlBody);
            Assert.DoesNotContain("<script", email.HtmlBody);
            Assert.DoesNotContain("\"type\"", email.HtmlBody + email.TextBody);
            Assert.Contains("Spring dates\n\nMy <spring> dates are open (https://example.com/book?a=1&b=2).\n\n- <script>alert(1)</script>", email.TextBody);
        }

        [Fact]
        public async Task A_draft_written_before_there_was_an_editor_reads_as_paragraphs()
        {
            var id = Guid.NewGuid();
            host.Context.Mailings.Add(new Mailing { MailingId = id, Subject = "Old", Body = "Hello,\n\nMy <b>spring</b> dates\nare open.", Status = MailingStatuses.Draft });
            await host.Context.SaveChangesAsync();

            var read = await new GetMailingQueryHandler(host.Context).Handle(new GetMailingQuery(id), CancellationToken.None);

            Assert.Equal(Docs.Doc(Docs.P(Docs.T("Hello,")), Docs.P(Docs.T("My <b>spring</b> dates"), Docs.Break, Docs.T("are open."))), Docs.Stored(read.Body));
        }

        [Fact]
        public async Task Nothing_is_sent_without_a_postal_address_a_site_address_and_someone_on_the_list()
        {
            var draft = await Save();
            Join("ana@example.com");

            Assert.Equal(Mailings.NoAddress, (await Assert.ThrowsAsync<ConflictException>(() => Send(draft.MailingId))).Message);

            var address = new SaveMailingAddressCommandValidator();
            Assert.False(address.Validate(new SaveMailingAddressCommand(" ")).IsValid);
            Assert.False(address.Validate(new SaveMailingAddressCommand("1\n2\n3\n4\n5\n6")).IsValid);
            Assert.False(address.Validate(new SaveMailingAddressCommand(new string('x', MailingListSettings.MaxPostalAddressLength + 1))).IsValid);
            var saved = await Address();
            Assert.Equal(("12 Mill Lane\nSpringfield, IL 62701", 1, 3, 0, true), (saved.PostalAddress, saved.OnList, saved.DailyLimit, saved.SentToday, saved.CanSend));
            // Giving an address doesn't turn the invitation on
            Assert.False((await host.Context.MailingListSettings.SingleAsync()).Enabled);

            // Switched off for every site
            limits.DailyListEmailsPerTenant = 0;
            Assert.Equal(Mailings.NotToday, (await Assert.ThrowsAsync<ConflictException>(() => Send(draft.MailingId))).Message);
            limits.DailyListEmailsPerTenant = 3;

            // Nobody who confirmed
            var only = await host.Context.Subscribers.SingleAsync();
            only.Status = SubscriberStatuses.Left;
            await host.Context.SaveChangesAsync();
            Assert.Equal(Mailings.NobodyOnList, (await Assert.ThrowsAsync<ConflictException>(() => Send(draft.MailingId))).Message);
            only.Status = SubscriberStatuses.Confirmed;

            // No address for the way off the list to lead to
            host.Context.TenantDomains.RemoveRange(host.Context.TenantDomains);
            await host.Context.SaveChangesAsync();
            Assert.False((await All()).CanSend);
            Assert.Equal(Mailings.NoSite, (await Assert.ThrowsAsync<ConflictException>(() => Send(draft.MailingId))).Message);

            Assert.Empty(sent);
            Assert.Empty(queue.Messages);
            Assert.Equal(MailingStatuses.Draft, (await host.Context.Mailings.SingleAsync()).Status);
        }

        [Fact]
        public async Task It_goes_to_everyone_who_confirmed_once_each_with_their_own_way_off_the_list()
        {
            await Address();
            var ana = Join("ana@example.com");
            var ben = Join("ben@example.com");
            Join("waiting@example.com", SubscriberStatuses.Waiting);
            Join("left@example.com", SubscriberStatuses.Left);
            var draft = await Save(label: "Book now", url: "https://example.com/book?a=1&b=2");

            var sending = await Send(draft.MailingId);
            Assert.Equal((MailingStatuses.Sending, 2, 0, 2), (sending.Status, sending.Recipients, sending.Sent, sending.Waiting));
            Assert.Equal(new TenantJobMessage("test", TenantJobCatalog.MailingSend), Assert.Single(queue.Messages));

            // Its words are frozen, and it can't be sent again or deleted
            await Assert.ThrowsAsync<ConflictException>(() => Save(draft.MailingId, "Changed", "Changed"));
            await Assert.ThrowsAsync<ConflictException>(() => Send(draft.MailingId));
            await Assert.ThrowsAsync<ConflictException>(() => new DeleteMailingCommandHandler(host.Context, Limits, Clock()).Handle(new DeleteMailingCommand(draft.MailingId), CancellationToken.None));

            Assert.Equal("sent 2, skipped 0, failed 0", await Run());
            Assert.Equal(["ana@example.com", "ben@example.com"], sent.Select(s => s.To));
            var first = sent[0];
            Assert.Equal(("Spring dates", "owner@example.com"), (first.Subject, first.ReplyTo));
            // What the photographer typed is text, and the button's address is encoded as an attribute
            Assert.Contains("My &lt;spring&gt; dates are open.", first.HtmlBody);
            Assert.DoesNotContain("<spring>", first.HtmlBody);
            Assert.Contains("href=\"https://example.com/book?a=1&amp;b=2\"", first.HtmlBody);
            Assert.Contains("You are getting this because you joined the mailing list of Test App.", first.TextBody);
            Assert.Contains("Test App · 12 Mill Lane, Springfield, IL 62701", first.TextBody);
            // Nothing that reports an open
            Assert.DoesNotContain("<img", first.HtmlBody);

            // Each copy's way off the list is its own, in the page's link and in the header a mail app uses
            var tokens = sent.Select(s => s.Headers!["List-Unsubscribe"]["<https://friend.example.com/api/subscribe/leave/".Length..^1]).ToList();
            Assert.Equal(2, tokens.Distinct().Count());
            Assert.All(tokens, t => Assert.True(BookingLinkTokens.IsWellFormed(t)));
            Assert.Contains($"https://friend.example.com/subscribe#l.{tokens[0]}", first.TextBody);
            Assert.Equal("List-Unsubscribe=One-Click", first.Headers!["List-Unsubscribe-Post"]);

            var done = await new GetMailingQueryHandler(host.Context).Handle(new GetMailingQuery(draft.MailingId), CancellationToken.None);
            Assert.Equal((MailingStatuses.Sent, 2, 0, 0, now), (done.Status, done.Sent, done.Waiting, done.Failed, done.FinishedAt));

            // Run again, by the sweep or a message delivered twice: nobody gets a second copy
            Assert.Equal("nothing to send", await Run());
            Assert.Equal(2, sent.Count);

            // Ben presses the link in his copy, however much later: he is off the list, and Ana is not
            var leave = new LeaveMailingListCommandHandler(host.Context, Clock());
            Assert.Equal(SubscriberStatuses.Left, (await leave.Handle(new LeaveMailingListCommand(tokens[1]), CancellationToken.None)).Status);
            Assert.Equal(SubscriberStatuses.Left, (await leave.Handle(new LeaveMailingListCommand(tokens[1]), CancellationToken.None)).Status);
            Assert.Equal(SubscriberStatuses.Left, (await host.Context.Subscribers.SingleAsync(s => s.SubscriberId == ben.SubscriberId)).Status);
            Assert.Equal(SubscriberStatuses.Confirmed, (await host.Context.Subscribers.SingleAsync(s => s.SubscriberId == ana.SubscriberId)).Status);
            await Assert.ThrowsAsync<NotFoundException>(() => leave.Handle(new LeaveMailingListCommand(BookingLinkTokens.New()), CancellationToken.None));
            // A link from this site's email does nothing on another site
            var (other, _) = host.AsTenant(new ElysianTenantInfo { Id = "tenant-2", Identifier = "other", Name = "Another Site" });
            await Assert.ThrowsAsync<NotFoundException>(() => new LeaveMailingListCommandHandler(other, Clock()).Handle(new LeaveMailingListCommand(tokens[0]), CancellationToken.None));

            // The next email goes only to who is on the list now
            var next = await Save(subject: "Summer");
            Assert.Equal(1, (await Send(next.MailingId)).Recipients);
        }

        [Fact]
        public async Task A_long_list_goes_out_over_days_and_never_past_the_day_s_number()
        {
            await Address();
            for (var i = 0; i < 7; i++) Join($"p{i}@example.com");
            var draft = await Save();
            await Send(draft.MailingId);
            queue.Messages.Clear();

            Assert.Equal("sent 3, skipped 0, failed 0", await Run());
            // The day's number is used: nothing asks for another run, and another run sends nothing
            Assert.Empty(queue.Messages);
            Assert.Equal("sent 0, skipped 0, failed 0", await Run());
            var first = await All();
            Assert.Equal((3, 4, 3, MailingStatuses.Sending), (first.Items[0].Sent, first.Items[0].Waiting, first.SentToday, first.Items[0].Status));

            // A second email the same day waits its turn behind the first
            var second = await Save(subject: "Second");
            await Send(second.MailingId);
            Assert.Equal("sent 0, skipped 0, failed 0", await Run());

            now = now.AddDays(1);
            Assert.Equal("sent 3, skipped 0, failed 0", await Run());
            now = now.AddDays(1);
            // The last of the first, then the second begins, inside the same day's number
            Assert.Equal("sent 3, skipped 0, failed 0", await Run());
            Assert.Equal(7, sent.Count(s => s.Subject == "Spring dates"));
            Assert.Equal(2, sent.Count(s => s.Subject == "Second"));
            Assert.Equal(7, sent.Where(s => s.Subject == "Spring dates").Select(s => s.To).Distinct().Count());
            Assert.Equal(MailingStatuses.Sent, (await host.Context.Mailings.SingleAsync(m => m.MailingId == draft.MailingId)).Status);

            // With room left in a day, a run that sent some asks for the next at once
            limits.DailyListEmailsPerTenant = 100;
            now = now.AddDays(1);
            queue.Messages.Clear();
            Assert.Equal("sent 5, skipped 0, failed 0", await Run());
            Assert.Empty(queue.Messages);
            Assert.Equal(MailingStatuses.Sent, (await host.Context.Mailings.SingleAsync(m => m.MailingId == second.MailingId)).Status);
        }

        [Fact]
        public async Task Someone_who_leaves_before_their_copy_goes_out_gets_none_and_a_copy_that_fails_is_tried_three_times()
        {
            await Address();
            var ana = Join("ana@example.com");
            Join("ben@example.com");
            Join("cy@example.com");
            var draft = await Save();
            await Send(draft.MailingId);

            // Ana leaves, and Ben is removed by the owner, between Send and the job
            ana.Status = SubscriberStatuses.Left;
            host.Context.Subscribers.Remove(await host.Context.Subscribers.SingleAsync(s => s.Email == "ben@example.com"));
            await host.Context.SaveChangesAsync();
            failing = _ => new InvalidOperationException("provider down");

            Assert.Equal("sent 0, skipped 2, failed 1", await Run());
            Assert.Equal("sent 0, skipped 0, failed 1", await Run());
            Assert.Equal(MailingStatuses.Sending, (await host.Context.Mailings.SingleAsync()).Status);
            Assert.Equal("sent 0, skipped 0, failed 1", await Run());
            // Given up on: the email is finished, and says one couldn't be sent
            var done = (await All()).Items.Single();
            Assert.Equal((MailingStatuses.Sent, 0, 0, 1), (done.Status, done.Sent, done.Waiting, done.Failed));
            Assert.Empty(sent);
            // A copy that never went isn't counted against the day
            Assert.Equal(0, (await All()).SentToday);
        }

        [Fact]
        public async Task The_site_s_whole_allowance_running_out_stops_the_list_until_tomorrow_without_using_a_try()
        {
            await Address();
            Join("ana@example.com");
            Join("ben@example.com");
            var draft = await Save();
            await Send(draft.MailingId);
            queue.Messages.Clear();
            failing = message => message.To == "ben@example.com" ? new TooManyRequestsException("Tomorrow.", now.AddDays(1)) : null;

            Assert.Equal("sent 1, skipped 0, failed 0, stopped for today", await Run());
            Assert.Empty(queue.Messages);
            var waiting = await host.Context.MailingRecipients.SingleAsync(r => r.Status == MailingRecipientStatuses.Queued);
            Assert.Equal((0, (DateTimeOffset?)null), (waiting.Attempts, waiting.SentAt));

            failing = _ => null;
            now = now.AddDays(1);
            Assert.Equal("sent 1, skipped 0, failed 0", await Run());
            Assert.Equal(["ana@example.com", "ben@example.com"], sent.Select(s => s.To));
        }

        [Fact]
        public async Task A_test_goes_only_to_the_photographer_and_takes_no_one_off_the_list()
        {
            Join("ana@example.com");
            var draft = await Save();

            Assert.True(await new SendMailingTestCommandHandler(host.Context, email.Object, resend.Object, host.TenantAccessor)
                .Handle(new SendMailingTestCommand(draft.MailingId), CancellationToken.None));

            var test = Assert.Single(sent);
            Assert.Equal(("owner@example.com", "[Test] Spring dates"), (test.To, test.Subject));
            Assert.Null(test.Headers);
            Assert.DoesNotContain("#l.", test.TextBody);
            Assert.Equal(MailingStatuses.Draft, (await host.Context.Mailings.SingleAsync()).Status);
            Assert.Empty(await host.Context.MailingRecipients.ToListAsync());

            resend.Setup(r => r.Value).Returns(new ResendSettings { ToEmailAddress = "" });
            await Assert.ThrowsAsync<ConflictException>(() => new SendMailingTestCommandHandler(host.Context, email.Object, resend.Object, host.TenantAccessor)
                .Handle(new SendMailingTestCommand(draft.MailingId), CancellationToken.None));
        }

        [Fact]
        public async Task The_sweep_queues_only_sites_with_an_email_still_going_out()
        {
            using var platform = new PlatformContext(new DbContextOptionsBuilder<PlatformContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
            platform.Tenants.Add(TestHost.Tenant with { });
            platform.Tenants.Add(new ElysianTenantInfo { Id = "tenant-2", Identifier = "other", Name = "Another Site" });
            Mailing Row(string tenant, string status) => PlatformContext.Stamp(new Mailing { MailingId = Guid.NewGuid(), TenantId = tenant, Subject = "s", Body = "b", Status = status }, "test", now);
            platform.Mailings.AddRange(Row("tenant-1", MailingStatuses.Draft), Row("tenant-2", MailingStatuses.Sent));
            await platform.SaveChangesAsync();
            var sweep = new EnqueueDueMailingsCommandHandler(platform, queue, NullLogger<EnqueueDueMailingsCommandHandler>.Instance);

            Assert.Equal(0, (await sweep.Handle(new EnqueueDueMailingsCommand(), CancellationToken.None)).Queued);
            Assert.Empty(queue.Messages);

            platform.Mailings.AddRange(Row("tenant-1", MailingStatuses.Sending), Row("tenant-1", MailingStatuses.Sending));
            await platform.SaveChangesAsync();
            Assert.Equal(1, (await sweep.Handle(new EnqueueDueMailingsCommand(), CancellationToken.None)).Queued);
            Assert.Equal(new TenantJobMessage("test", TenantJobCatalog.MailingSend), Assert.Single(queue.Messages));

            // The job is part of every site, and only ever queued for one
            var job = TenantJobCatalog.All.Single(j => j.Key == TenantJobCatalog.MailingSend);
            Assert.Null(job.Module);
            Assert.True(job.OnRequest);
            Assert.IsType<SendDueMailingsCommand>(job.CreateRequest());
        }

        private sealed class RecordingQueue : ITenantJobQueue
        {
            public List<TenantJobMessage> Messages { get; } = [];

            public Task EnqueueAsync(TenantJobMessage message, CancellationToken cancellationToken = default)
            {
                Messages.Add(message);
                return Task.CompletedTask;
            }
        }
    }
}
