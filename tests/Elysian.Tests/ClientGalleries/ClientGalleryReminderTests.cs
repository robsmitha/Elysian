using Elysian.Application.Exceptions;
using Elysian.Application.Features.ClientGalleries;
using Elysian.Application.Features.ClientGalleries.Commands;
using Elysian.Application.Features.ClientGalleries.Models;
using Elysian.Application.Features.Platform;
using Elysian.Domain.Constants;
using Elysian.Domain.Data;
using Elysian.Domain.Platforms;

namespace Elysian.Tests.ClientGalleries
{
    /// <summary>
    /// The reminder before a gallery closes: the setting, the window the job writes rows in, what the mail job
    /// sends and what it cancels, and that one site's reminders never touch another's
    /// </summary>
    public sealed class ClientGalleryReminderTests : IDisposable
    {
        private static readonly ElysianTenantInfo Other = new() { Id = "tenant-2", Identifier = "other", Name = "Other Site" };

        private readonly GalleryWorld world = new();
        private readonly TestHost host;
        private readonly GalleryKit kit;

        public ClientGalleryReminderTests()
        {
            host = new TestHost(clock: world.Clock);
            kit = GalleryKit.For(host, world);
            Address(kit, "smith.framenice.com");
        }

        public void Dispose() => host.Dispose();

        private static void Address(GalleryKit of, string hostName)
        {
            of.Context.TenantDomains.Add(new TenantDomain { Host = hostName, Kind = TenantDomainKinds.Subdomain, Status = TenantDomainStatuses.Active, IsPrimary = true });
            of.Context.SaveChanges();
        }

        /// <summary>A published gallery that closes in 90 days, with its contacts, and the clock left where they were added</summary>
        private async Task<(ClientGalleryDetailModel Gallery, List<ClientGalleryContactModel> Contacts)> Closing(int contacts = 2, GalleryKit? of = null,
            string title = "Smith Wedding", string? accessCode = null)
        {
            of ??= kit;
            var (gallery, _) = await of.Published(accessCode: accessCode, title: title);
            var added = new List<ClientGalleryContactModel>();
            for (var i = 1; i <= contacts; i++)
            {
                added.Add(await of.AddContact(gallery.Id, $"Person {i}", $"person{i}@example.com"));
            }
            return (gallery, added);
        }

        /// <summary>Moves the clock to a moment after the gallery's window opened (7 days before it closes)</summary>
        private void IntoWindow(ClientGalleryDetailModel gallery, TimeSpan? after = null) =>
            world.Clock.Now = gallery.ExpiresAt!.Value.AddDays(-7) + (after ?? TimeSpan.FromMinutes(1));

        private List<ClientGalleryEmail> Reminders() =>
            [.. host.Context.ClientGalleryEmails.Where(e => e.Kind == ClientGalleryEmailKinds.Reminder).OrderBy(e => e.ToEmail)];

        // ---- The setting

        [Fact]
        public async Task A_new_gallery_reminds_a_week_before_and_one_from_before_reminds_nobody()
        {
            var gallery = await kit.Create();

            Assert.Equal(new ClientGalleryReminder { Enabled = true, DaysBefore = 7 }, gallery.Reminder);

            // A gallery that existed before the column reads "{}" and is off; so is a row made any other way
            Assert.Equal(ClientGalleryReminder.Off, ClientGalleryReminder.FromJson("{}"));
            Assert.False(ClientGalleryReminder.FromJson("{}").Enabled);
            Assert.False(new ClientGallery().Reminder.Enabled);
        }

        [Fact]
        public async Task The_reminder_is_saved_with_the_gallery_and_moves_no_version_and_left_out_it_stays_as_it_is()
        {
            var (gallery, _) = await kit.Published();
            var row = host.Context.ClientGalleries.Single(g => g.GalleryId == gallery.Id);
            var before = (row.HeadVersion, row.ContentVersion, row.AccessVersion);
            var head = world.Edge.Values.Single();

            var saved = await kit.SetReminder(gallery.Id, true, 14);

            Assert.Equal(new ClientGalleryReminder { Enabled = true, DaysBefore = 14 }, saved.Reminder);
            Assert.Equal(before, (row.HeadVersion, row.ContentVersion, row.AccessVersion));
            Assert.Equal(head, world.Edge.Values.Single());

            // An admin app from before reminders sends none, and changes nothing
            saved = await kit.Update(await kit.Current(gallery.Id) with { Title = "Smith Wedding, the day", Reminder = null });
            Assert.Equal(14, saved.Reminder!.DaysBefore);

            Assert.False((await kit.SetReminder(gallery.Id, false, 14)).Reminder!.Enabled);
        }

        [Theory]
        [InlineData(0, false)]
        [InlineData(-1, false)]
        [InlineData(1, true)]
        [InlineData(30, true)]
        [InlineData(31, false)]
        public void The_days_before_are_1_to_30(int days, bool valid)
        {
            var command = new UpdateClientGalleryCommand(Guid.NewGuid(), "Smith Wedding", "smith", null, null, null,
                Reminder: new ClientGalleryReminder { Enabled = true, DaysBefore = days });

            var result = new UpdateClientGalleryCommandValidator().Validate(command);

            Assert.Equal(valid, result.IsValid);
            if (!valid)
            {
                Assert.Equal("Choose from 1 to 30 days before the gallery closes.", Assert.Single(result.Errors).ErrorMessage);
            }
            // Off is checked as well: a value saved now is the one used when it is switched on
            Assert.Equal(valid, new UpdateClientGalleryCommandValidator().Validate(command with { Reminder = command.Reminder! with { Enabled = false } }).IsValid);
        }

        [Fact]
        public async Task A_host_that_allows_fewer_days_refuses_more_and_says_how_many()
        {
            world.Settings.ReminderDaysMax = 10;
            var gallery = await kit.Create();

            var thrown = await Assert.ThrowsAsync<CustomValidationException>(() => kit.SetReminder(gallery.Id, true, 14));

            Assert.Equal(["Choose from 1 to 10 days before the gallery closes."], ((IReadOnlyDictionary<string, string[]>)thrown.Errors)["Reminder"]);
            Assert.Equal(7, (await kit.Get(gallery.Id)).Reminder!.DaysBefore);
            Assert.Equal(10, (await kit.SetReminder(gallery.Id, true, 10)).Reminder!.DaysBefore);

            // And it can never raise the standard ceiling
            world.Settings.ReminderDaysMax = 365;
            await Assert.ThrowsAsync<CustomValidationException>(() => kit.SetReminder(gallery.Id, true, 31));
        }

        // ---- The job that writes them

        [Fact]
        public void The_job_is_in_the_catalogue_for_sites_with_delivery_at_21_50_utc()
        {
            var job = TenantJobCatalog.Find("delivery-reminders")!;

            Assert.Equal((ModuleNames.Delivery, false), (job.Module, job.OnRequest));
            Assert.IsType<QueueClientGalleryRemindersCommand>(job.CreateRequest());
            Assert.Equal("0 50 21 * * *", TenantJobCatalog.DeliveryRemindersCron);
        }

        [Fact]
        public async Task Each_contact_gets_one_row_once_the_window_opens_and_never_a_second()
        {
            var (gallery, contacts) = await Closing();

            // Not yet: the window opens 7 days before it closes
            Assert.StartsWith("Wrote 0 reminders", await kit.Reminders());
            IntoWindow(gallery, TimeSpan.FromMinutes(-1));
            Assert.StartsWith("Wrote 0 reminders", await kit.Reminders());
            Assert.Empty(Reminders());

            IntoWindow(gallery);
            Assert.Equal("Wrote 2 reminders, 0 already written, 0 invited inside the window", await kit.Reminders());

            var rows = Reminders();
            Assert.Equal(["person1@example.com", "person2@example.com"], rows.Select(r => r.ToEmail));
            Assert.All(rows, r => Assert.Equal(("scheduled", world.Clock.Now, gallery.ExpiresAt, gallery.Id), (r.Status, r.DueAt, r.ReminderFor, r.GalleryId)));
            Assert.Equal([contacts[0].Id, contacts[1].Id], rows.Select(r => r.ContactId!.Value));
            // The wording as written, its tags filled only when it is sent
            Assert.All(rows, r => Assert.Equal("{{gallery_title}} closes on {{expiry_date}}", r.Subject));

            // Run again that day, and every day until it closes: nothing more
            Assert.Equal("Wrote 0 reminders, 2 already written, 0 invited inside the window", await kit.Reminders());
            world.Clock.Now = world.Clock.Now.AddDays(3);
            await kit.Reminders();
            Assert.Equal(2, Reminders().Count);
        }

        [Fact]
        public async Task Someone_invited_inside_the_window_is_not_reminded_and_neither_is_a_gallery_first_published_inside_it()
        {
            var (gallery, _) = await Closing(1);
            IntoWindow(gallery, TimeSpan.FromHours(1));
            await kit.AddContact(gallery.Id, "Late", "late@example.com");

            // Published three days before it closes: everyone was invited inside the window
            var late = await kit.Create("Jones Wedding");
            await kit.Update(await kit.Current(late.Id) with { ExpiresAt = world.Clock.Now.AddDays(3) });
            await kit.SetStatus(late.Id, "published");
            await kit.AddContact(late.Id, "Jones", "jones@example.com");

            Assert.Equal("Wrote 1 reminders, 0 already written, 2 invited inside the window", await kit.Reminders());
            Assert.Equal("person1@example.com", Assert.Single(Reminders()).ToEmail);
        }

        [Fact]
        public async Task A_gallery_that_is_off_a_draft_closed_or_never_closes_gets_no_reminder()
        {
            var (off, _) = await Closing(1, title: "Off");
            await kit.SetReminder(off.Id, false);
            var (draft, _) = await Closing(1, title: "Draft");
            await kit.SetStatus(draft.Id, "draft");
            var (never, _) = await Closing(1, title: "Never");
            await kit.Update(await kit.Current(never.Id) with { ExpiresAt = null });
            var (closed, _) = await Closing(1, title: "Closed");
            await kit.Update(await kit.Current(closed.Id) with { ExpiresAt = off.ExpiresAt!.Value.AddDays(-8) });

            IntoWindow(off);
            Assert.True(world.Clock.Now > (await kit.Get(closed.Id)).ExpiresAt);
            Assert.StartsWith("Wrote 0 reminders", await kit.Reminders());
            Assert.Empty(Reminders());
        }

        [Fact]
        public async Task The_window_follows_the_galleries_own_days_before()
        {
            var (gallery, _) = await Closing(1);
            await kit.SetReminder(gallery.Id, true, 2);

            IntoWindow(gallery);
            Assert.StartsWith("Wrote 0 reminders", await kit.Reminders());

            world.Clock.Now = gallery.ExpiresAt!.Value.AddDays(-2).AddMinutes(1);
            Assert.StartsWith("Wrote 1 reminders", await kit.Reminders());
        }

        // ---- What the mail job does with them

        [Fact]
        public async Task The_mail_job_sends_them_with_the_gallerys_button_and_one_line_in_its_feed()
        {
            var (gallery, _) = await Closing(accessCode: "ABC234");
            IntoWindow(gallery);
            await kit.Reminders();

            Assert.Equal("Sent 2, waiting 0, cancelled 0, failed 0, download-ready 0", await kit.MailJob());

            Assert.Equal(2, world.Email.Sent.Count);
            var email = world.Email.Sent.Single(e => e.To == "person1@example.com");
            Assert.StartsWith("Smith Wedding closes on ", email.Subject);
            Assert.Contains("Hi Person 1,", email.TextBody);
            Assert.Contains("Access code: ABC234", email.TextBody);
            Assert.Contains($"View gallery: https://smith.framenice.com/g/{gallery.Slug}#code=ABC234", email.TextBody);
            Assert.All(Reminders(), r => Assert.Equal("sent", r.Status));
            Assert.StartsWith("Smith Wedding closes on ", Reminders()[0].Subject);

            var line = Assert.Single(host.Context.ClientGalleryActivities, a => a.Kind == ClientGalleryActivityKinds.Reminded);
            Assert.Equal((gallery.Id, """{"count":2}"""), (line.GalleryId, line.Detail));
            Assert.DoesNotContain(host.Context.ClientGalleryActivities, a => a.Kind == ClientGalleryActivityKinds.Invited);

            // Sent once: the next runs of either job send and write nothing
            Assert.Equal("Sent 0, waiting 0, cancelled 0, failed 0, download-ready 0", await kit.MailJob());
            Assert.StartsWith("Wrote 0 reminders, 2 already written", await kit.Reminders());
            Assert.Equal(2, world.Email.Sent.Count);
        }

        [Fact]
        public async Task A_line_whose_tags_are_empty_is_left_out_and_nothing_typed_becomes_markup()
        {
            var (gallery, _) = await Closing(1, title: "<script>alert(1)</script> & Co");
            await kit.AddContact(gallery.Id, "<b>Jo</b>", "jo@example.com");
            // No access code and no PIN on this gallery
            var current = await kit.Current(gallery.Id);
            await kit.Update(current with { AccessCode = null, Downloads = current.Downloads! with { RequirePin = false } });
            IntoWindow(gallery);
            await kit.Reminders();

            await kit.MailJob();

            var email = world.Email.Sent.Single(e => e.To == "jo@example.com");
            Assert.DoesNotContain("Access code:", email.TextBody);
            Assert.DoesNotContain("Download PIN:", email.TextBody);
            Assert.DoesNotContain("<script", email.HtmlBody);
            Assert.DoesNotContain("<b>", email.HtmlBody);
            Assert.Contains("&lt;script&gt;", email.HtmlBody);
            Assert.Contains("&lt;b&gt;Jo&lt;/b&gt;", email.HtmlBody);
            Assert.DoesNotContain(email.Subject, c => char.IsControl(c));
        }

        [Fact]
        public async Task A_reminder_uses_the_share_invitations_use_and_waits_for_the_next_day()
        {
            world.Settings.DailyEmailShare = 3;
            world.Settings.DailyEmailReserve = 1;
            var (gallery, _) = await Closing(3);
            IntoWindow(gallery);
            await kit.Reminders();

            Assert.Equal("Sent 2, waiting 1, cancelled 0, failed 0, download-ready 0", await kit.MailJob());

            var waiting = Reminders().Single(r => r.Status == "scheduled");
            Assert.Equal(1, waiting.Attempts);
            Assert.Equal("{{gallery_title}} closes on {{expiry_date}}", waiting.Subject);
        }

        [Fact]
        public async Task A_reminder_is_cancelled_when_the_date_moves_reminders_go_off_the_gallery_closes_or_the_contact_goes()
        {
            var (moved, _) = await Closing(1, title: "Moved");
            var (off, _) = await Closing(1, title: "Off");
            var (draft, _) = await Closing(1, title: "Draft");
            var (gone, goneContacts) = await Closing(1, title: "Gone");
            IntoWindow(moved);
            Assert.StartsWith("Wrote 4 reminders", await kit.Reminders());

            // Moved a day later: still inside the window, but a different date
            await kit.Update(await kit.Current(moved.Id) with { ExpiresAt = moved.ExpiresAt!.Value.AddDays(1) });
            await kit.SetReminder(off.Id, false);
            await kit.SetStatus(draft.Id, "draft");
            host.Context.ClientGalleryContacts.Single(c => c.ContactId == goneContacts[0].Id).IsDeleted = true;
            await host.Context.SaveChangesAsync();

            Assert.Equal("Sent 0, waiting 0, cancelled 4, failed 0, download-ready 0", await kit.MailJob());

            var rows = host.Context.ClientGalleryEmails.ToList();
            string Why(Guid id) => rows.Single(r => r.GalleryId == id).Error!;
            Assert.Equal("The gallery's closing date changed.", Why(moved.Id));
            Assert.Equal("Reminders were switched off for this gallery.", Why(off.Id));
            Assert.Equal("The gallery was no longer open when this was due.", Why(draft.Id));
            Assert.Equal("The contact was removed before this was due.", Why(gone.Id));
            Assert.Empty(world.Email.Sent);

            // The new date has a reminder of its own, in its own window
            Assert.StartsWith("Wrote 0 reminders", await kit.Reminders());
            world.Clock.Now = world.Clock.Now.AddDays(1);
            Assert.StartsWith("Wrote 1 reminders", await kit.Reminders());
            var second = host.Context.ClientGalleryEmails.Single(r => r.GalleryId == moved.Id && r.Status == "scheduled");
            Assert.Equal(moved.ExpiresAt!.Value.AddDays(1), second.ReminderFor);
            Assert.Equal("Sent 1, waiting 0, cancelled 0, failed 0, download-ready 0", await kit.MailJob());
        }

        [Fact]
        public async Task A_reminder_whose_send_never_finished_is_not_written_or_sent_again()
        {
            var (gallery, _) = await Closing(1);
            IntoWindow(gallery);
            await kit.Reminders();
            // A run that took the row and stopped before it sent
            var row = Reminders().Single();
            Assert.True(await kit.Mailer.ClaimAsync(row, ClientGalleryEmailStatuses.Scheduled));

            Assert.StartsWith("Wrote 0 reminders, 1 already written", await kit.Reminders());
            Assert.Equal("Sent 0, waiting 0, cancelled 0, failed 0, download-ready 0", await kit.MailJob());
            Assert.Equal("failed", Reminders().Single().Status);
            Assert.Empty(world.Email.Sent);
        }

        [Fact]
        public async Task The_reminder_wording_is_the_sites_own_and_its_preview_opens_the_gallery()
        {
            var (gallery, contacts) = await Closing(1, accessCode: "ABC234");
            await kit.SaveTemplate("reminder", "Last days: {{gallery_title}}", "Hi {{client_name}}, until {{expiry_date}}.\nPIN: {{download_pin}}");

            var preview = await kit.Preview("reminder", galleryId: gallery.Id, contactId: contacts[0].Id);

            Assert.Equal("Last days: Smith Wedding", preview.Subject);
            Assert.Equal(("View gallery", $"https://smith.framenice.com/g/{gallery.Slug}#code=ABC234"), (preview.Button!.Label, preview.Button.Url));

            IntoWindow(gallery);
            await kit.Reminders();
            await kit.MailJob();
            Assert.Equal("Last days: Smith Wedding", Assert.Single(world.Email.Sent).Subject);
        }

        // ---- One site's reminders

        [Fact]
        public async Task Another_site_can_neither_set_nor_write_nor_send_a_sites_reminders()
        {
            var (gallery, _) = await Closing(1);
            var other = GalleryKit.For(host, world, Other);
            Address(other, "other.framenice.com");
            var (theirs, _) = await Closing(1, of: other, title: "Theirs");

            await Assert.ThrowsAsync<NotFoundException>(async () =>
                await other.Update((await kit.Current(gallery.Id)) with { Reminder = ClientGalleryReminder.Off }));
            Assert.True((await kit.Get(gallery.Id)).Reminder!.Enabled);

            IntoWindow(gallery);
            Assert.StartsWith("Wrote 1 reminders", await other.Reminders());
            Assert.Equal(theirs.Id, Assert.Single(other.Context.ClientGalleryEmails.Where(e => e.Kind == "reminder")).GalleryId);
            Assert.Empty(Reminders());
            Assert.StartsWith("Wrote 1 reminders", await kit.Reminders());

            Assert.Equal("Sent 1, waiting 0, cancelled 0, failed 0, download-ready 0", await other.MailJob());
            var sent = Assert.Single(world.Email.Sent);
            Assert.StartsWith("Theirs closes on", sent.Subject);
            Assert.Contains("https://other.framenice.com/g/", sent.TextBody);
            Assert.Equal("scheduled", host.Context.ClientGalleryEmails.Single(e => e.GalleryId == gallery.Id).Status);
        }
    }
}
