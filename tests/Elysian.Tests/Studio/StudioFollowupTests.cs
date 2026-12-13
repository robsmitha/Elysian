using Elysian.Application.Exceptions;
using Elysian.Application.Features.Blog;
using Elysian.Application.Features.ClientGalleries.Commands;
using Elysian.Application.Features.Contracts;
using Elysian.Application.Features.Invoices;
using Elysian.Application.Features.Studio.Commands;
using Elysian.Application.Features.Studio.Queries;
using Elysian.Domain.Constants;
using Elysian.Domain.Data;
using Elysian.Domain.Platforms;
using Microsoft.EntityFrameworkCore;
using Moq;

namespace Elysian.Tests.Studio
{
    /// <summary>Saved replies, bringing contacts in and out, merging two, tax on an invoice, a drawn signature, and a scheduled post</summary>
    public class StudioFollowupTests : IDisposable
    {
        private readonly TestHost host = new();
        private DateTimeOffset now = new(2026, 12, 14, 15, 0, 0, TimeSpan.Zero);

        public void Dispose() => host.Dispose();

        private TimeProvider Clock()
        {
            var clock = new Mock<TimeProvider>();
            clock.Setup(c => c.GetUtcNow()).Returns(() => now);
            return clock.Object;
        }

        [Fact]
        public async Task A_site_keeps_replies_by_name_and_another_site_sees_none()
        {
            var validator = new SaveSavedReplyCommandValidator();
            Assert.False(validator.Validate(new SaveSavedReplyCommand(null, " ", "Words")).IsValid);
            Assert.False(validator.Validate(new SaveSavedReplyCommand(null, "Name", "")).IsValid);
            Assert.DoesNotContain("Words", new SaveSavedReplyCommand(null, "Name", "Words").ToString());

            var save = new SaveSavedReplyCommandHandler(host.Context);
            await save.Handle(new SaveSavedReplyCommand(null, "Pricing", " From $450. "), CancellationToken.None);
            var two = await save.Handle(new SaveSavedReplyCommand(null, "Availability", "I have dates in spring."), CancellationToken.None);
            Assert.Equal(["Availability", "Pricing"], two.Items.Select(i => i.Name));
            Assert.Equal("From $450.", two.Items[1].Body);

            var changed = await save.Handle(new SaveSavedReplyCommand(two.Items[1].SavedReplyId, "Prices", "From $500."), CancellationToken.None);
            Assert.Equal(("Prices", "From $500."), (changed.Items[1].Name, changed.Items[1].Body));

            var (other, _) = host.AsTenant(new ElysianTenantInfo { Id = "tenant-2", Identifier = "other", Name = "Another Site" });
            Assert.Empty((await new GetSavedRepliesQueryHandler(other).Handle(new GetSavedRepliesQuery(), CancellationToken.None)).Items);
            await Assert.ThrowsAsync<NotFoundException>(() => new DeleteSavedReplyCommandHandler(other).Handle(new DeleteSavedReplyCommand(two.Items[0].SavedReplyId), CancellationToken.None));

            Assert.Single((await new DeleteSavedReplyCommandHandler(host.Context).Handle(new DeleteSavedReplyCommand(two.Items[0].SavedReplyId), CancellationToken.None)).Items);
        }

        [Fact]
        public async Task Contacts_go_out_as_a_file_that_a_spreadsheet_cannot_run()
        {
            host.Context.StudioContacts.AddRange(
                new StudioContact { ContactId = Guid.NewGuid(), Name = "=HYPERLINK(\"http://x\")", Email = "bad@example.com", Status = "lead", Source = "inquiry", Notes = "Line one\nLine \"two\"" },
                new StudioContact { ContactId = Guid.NewGuid(), Name = "Ana Lima", Email = "ana@example.com", Status = "client", Source = "manual", Tags = "wedding\n2027", Phone = "+1 555 0100" });
            host.Context.SaveChanges();

            var file = await new GetStudioContactsFileQueryHandler(host.Context, Clock()).Handle(new GetStudioContactsFileQuery(), CancellationToken.None);
            Assert.Equal("contacts-2026-12-14.csv", file.FileName);
            var lines = file.Text.Split("\r\n");
            Assert.Equal("Name,Email,Phone,Status,Tags,Notes,Source,Last heard from,Added", lines[0]);
            Assert.StartsWith("\"'=HYPERLINK(\"\"http://x\"\")\",bad@example.com,,lead,,\"Line one", lines[1]);
            Assert.Contains("Ana Lima,ana@example.com,'+1 555 0100,client,wedding; 2027,,manual,,", file.Text);
            Assert.Equal("'@x", StudioContactFiles.Cell("@x"));
        }

        [Fact]
        public async Task A_file_adds_new_people_and_never_changes_one_already_there()
        {
            host.Context.StudioContacts.Add(new StudioContact { ContactId = Guid.NewGuid(), Name = "Ana Lima", Email = "ana@example.com", Status = "client", Source = "manual", Notes = "Kept" });
            host.Context.SaveChanges();
            Assert.False(new ImportStudioContactsCommandValidator().Validate(new ImportStudioContactsCommand([])).IsValid);
            Assert.False(new ImportStudioContactsCommandValidator().Validate(new ImportStudioContactsCommand([.. Enumerable.Repeat(new StudioContactImportRow("a", "a@b.co"), 1001)])).IsValid);

            var result = await new ImportStudioContactsCommandHandler(host.Context).Handle(new ImportStudioContactsCommand(
            [
                new("Someone Else", " ANA@example.com "),
                new("Ben Ortiz", "ben@example.com", "555-010-0100", ["Family", " ", "x"]),
                new("", "cy@example.com"),
                new("No Address", ""),
                new("Bad", "not an address"),
                new("Ben Again", "ben@example.com"),
            ]), CancellationToken.None);

            Assert.Equal((2, 2), (result.Added, result.Known));
            Assert.Equal([(4, "No email address."), (5, "The email address isn't valid.")], result.Skipped.Select(s => (s.Row, s.Why)));
            var all = await host.Context.StudioContacts.AsNoTracking().OrderBy(c => c.Email).ToListAsync();
            Assert.Equal(("Ana Lima", "Kept"), (all[0].Name, all[0].Notes));
            Assert.Equal(("Ben Ortiz", "import", "lead"), (all[1].Name, all[1].Source, all[1].Status));
            Assert.Equal(["Family", "x"], Elysian.Application.Features.Studio.StudioContacts.SplitTags(all[1].Tags));
            Assert.Equal("cy", all[2].Name);
        }

        [Fact]
        public async Task Two_records_of_one_person_become_one_with_everything_filed_under_it()
        {
            var keep = new StudioContact { ContactId = Guid.NewGuid(), Name = "Ana Lima", Email = "ana@example.com", Status = "lead", Source = "inquiry", Tags = "wedding", Notes = "First" };
            var other = new StudioContact { ContactId = Guid.NewGuid(), Name = "Ana L.", Email = "ana.work@example.com", Status = "client", Source = "booking", Tags = "Wedding\nvip", Notes = "Second",
                Phone = "555 0100", LastHeardAt = now };
            host.Context.StudioContacts.AddRange(keep, other);
            host.Context.StudioInquiries.Add(new StudioInquiry { InquiryId = Guid.NewGuid(), ContactId = other.ContactId, Name = "Ana", Email = other.Email, Subject = "Hi", Status = "new", ReceivedAt = now });
            host.Context.Invoices.Add(new Invoice { InvoiceId = Guid.NewGuid(), ContactId = other.ContactId, Number = 1, Title = "T", LinesJson = "[]", Status = InvoiceStatuses.Draft });
            host.Context.SaveChanges();

            var handler = new MergeStudioContactsCommandHandler(host.Context);
            await Assert.ThrowsAsync<ConflictException>(() => handler.Handle(new MergeStudioContactsCommand(keep.ContactId, keep.ContactId), CancellationToken.None));
            var merged = await handler.Handle(new MergeStudioContactsCommand(keep.ContactId, other.ContactId), CancellationToken.None);

            Assert.Equal(("Ana Lima", "ana@example.com", "555 0100", "client", "First\n\nSecond"), (merged.Name, merged.Email, merged.Phone, merged.Status, merged.Notes));
            Assert.Equal(["wedding", "vip"], merged.Tags);
            Assert.Contains(merged.History, h => h.Kind == "inquiry");
            Assert.Equal(keep.ContactId, (await host.Context.Invoices.AsNoTracking().SingleAsync()).ContactId);
            Assert.Single(await host.Context.StudioContacts.AsNoTracking().ToListAsync());

            // A record of another site's can be neither kept nor folded in
            var (theirs, _) = host.AsTenant(new ElysianTenantInfo { Id = "tenant-2", Identifier = "other", Name = "Another Site" });
            var stranger = new StudioContact { ContactId = Guid.NewGuid(), Name = "Stranger", Email = "s@example.com", Status = "lead", Source = "manual" };
            theirs.StudioContacts.Add(stranger);
            theirs.SaveChanges();
            await Assert.ThrowsAsync<NotFoundException>(() => handler.Handle(new MergeStudioContactsCommand(keep.ContactId, stranger.ContactId), CancellationToken.None));
        }

        [Fact]
        public async Task An_invoice_for_a_session_says_its_day_in_the_site_s_own_time()
        {
            var contact = new StudioContact { ContactId = Guid.NewGuid(), Name = "Ana Lima", Email = "ana@example.com", Status = "client", Source = "manual" };
            // Half past eight in the evening in New York on the 9th is already the 10th in UTC
            var start = new DateTimeOffset(2027, 1, 10, 1, 30, 0, TimeSpan.Zero);
            var booking = new SessionBooking
            {
                SessionBookingId = Guid.NewGuid(), ProductId = 7, SessionSlug = "family", SessionName = "Family Session", DurationMinutes = 60, Start = start,
                End = start.AddMinutes(60), ClientName = "Ana Lima", ClientEmail = "ana@example.com", Status = SessionBookingStatuses.Confirmed,
                CalendarEventId = Guid.NewGuid().ToString("N"),
            };
            host.Context.StudioContacts.Add(contact);
            host.Context.SessionBookings.Add(booking);
            host.Context.SaveChanges();
            var settings = new Mock<Elysian.Application.Interfaces.ITenantSettings<Elysian.Infrastructure.Settings.BookingSettings>>();
            settings.Setup(x => x.Value).Returns(new Elysian.Infrastructure.Settings.BookingSettings());

            var draft = await new CreateInvoiceCommandHandler(host.Context, settings.Object).Handle(new CreateInvoiceCommand(contact.ContactId, booking.SessionBookingId, "Family"), CancellationToken.None);
            Assert.Equal(("2027-01-09", "Family Session"), (draft.SessionOn, draft.SessionName));

            // One for no session, or for one that was declined, has no day to count from
            var loose = await new CreateInvoiceCommandHandler(host.Context, settings.Object).Handle(new CreateInvoiceCommand(contact.ContactId, null, "Prints"), CancellationToken.None);
            Assert.Null(loose.SessionOn);
            booking.Status = SessionBookingStatuses.Declined;
            host.Context.SaveChanges();
            Assert.Null((await new GetInvoiceQueryHandler(host.Context, settings.Object).Handle(new GetInvoiceQuery(draft.InvoiceId), CancellationToken.None)).SessionOn);
        }

        [Fact]
        public async Task Extra_photos_in_a_list_become_a_draft_invoice_at_the_gallerys_price()
        {
            var now = new DateTimeOffset(2026, 12, 14, 15, 0, 0, TimeSpan.Zero);
            var clock = new Mock<TimeProvider>();
            clock.Setup(c => c.GetUtcNow()).Returns(now);
            var counted = ClientGalleryFavorites.ForNewGallery with { Enabled = true, Included = 2, ExtrasAllowed = true, ExtraPriceCents = 1500 };
            Assert.Equal(1500, counted.ExtraPriceShown);
            // A price means nothing where a list can't go past the number
            Assert.Null((counted with { ExtrasAllowed = false }).ExtraPriceShown);
            Assert.Null((counted with { Included = null }).ExtraPriceShown);
            Assert.Null(ClientGalleryFavoriteRules.Check(counted));
            Assert.Equal(ClientGalleryFavoriteRules.ExtraPrice, ClientGalleryFavoriteRules.Check(counted with { ExtraPriceCents = 0 }));
            Assert.Equal(ClientGalleryFavoriteRules.ExtraPrice, ClientGalleryFavoriteRules.Check(counted with { ExtraPriceCents = 100_001 }));
            // A gallery saved before there was a price reads and writes as it did
            Assert.DoesNotContain("extraPrice", (counted with { ExtraPriceCents = null }).ToJson(), StringComparison.OrdinalIgnoreCase);

            var gallery = new ClientGallery { GalleryId = Guid.NewGuid(), Title = "Castillo family", Slug = "abcdefghij", Status = ClientGalleryStatus.Published, PublishedAt = now, Favorites = counted };
            var mia = new ClientGalleryVisitor { VisitorId = Guid.NewGuid(), GalleryId = gallery.GalleryId, Email = "mia@example.com", Name = "Mia Castillo", FirstSeenAt = now, LastSeenAt = now };
            var nobody = new ClientGalleryVisitor { VisitorId = Guid.NewGuid(), GalleryId = gallery.GalleryId, FirstSeenAt = now, LastSeenAt = now };
            var list = new ClientGalleryFavoriteList { ListId = Guid.NewGuid(), GalleryId = gallery.GalleryId, VisitorId = mia.VisitorId, Name = "Album", SubmittedAt = now };
            var small = new ClientGalleryFavoriteList { ListId = Guid.NewGuid(), GalleryId = gallery.GalleryId, VisitorId = mia.VisitorId, Name = "Prints" };
            var unnamed = new ClientGalleryFavoriteList { ListId = Guid.NewGuid(), GalleryId = gallery.GalleryId, VisitorId = nobody.VisitorId, Name = "Mine" };
            host.Context.ClientGalleries.Add(gallery);
            host.Context.ClientGalleryVisitors.AddRange(mia, nobody);
            host.Context.ClientGalleryFavoriteLists.AddRange(list, small, unnamed);
            var setId = Guid.NewGuid();
            for (var i = 0; i < 5; i++)
            {
                var media = new ClientGalleryMedia
                {
                    MediaId = Guid.NewGuid(), GalleryId = gallery.GalleryId, SetId = setId, OriginalFileName = $"{i}.jpg",
                    OriginalBlobName = $"t/{gallery.GalleryId:N}/{i}/original.jpg", Status = ClientGalleryMediaStatus.Ready,
                };
                host.Context.ClientGalleryMedia.Add(media);
                host.Context.ClientGalleryFavorites.Add(new ClientGalleryFavorite { GalleryId = gallery.GalleryId, ListId = list.ListId, MediaId = media.MediaId });
                host.Context.ClientGalleryFavorites.Add(new ClientGalleryFavorite { GalleryId = gallery.GalleryId, ListId = unnamed.ListId, MediaId = media.MediaId });
                if (i < 2)
                {
                    host.Context.ClientGalleryFavorites.Add(new ClientGalleryFavorite { GalleryId = gallery.GalleryId, ListId = small.ListId, MediaId = media.MediaId });
                }
            }
            host.Context.SaveChanges();
            var handler = new CreateExtrasInvoiceCommandHandler(host.Context, clock.Object);

            // Five chosen, two included: three extras at $15
            var invoice = await handler.Handle(new CreateExtrasInvoiceCommand(gallery.GalleryId, list.ListId), CancellationToken.None);
            Assert.Equal(("draft", "Extra photos: Castillo family", 4500L, "Mia Castillo", "mia@example.com"), (invoice.Status, invoice.Title, invoice.Total, invoice.ClientName, invoice.ClientEmail));
            var line = Assert.Single(invoice.Lines);
            Assert.Equal(("Extra photos", 3, 1500L), (line.Description, line.Quantity, line.UnitAmount));
            Assert.Empty(invoice.Payments);
            // Whoever sent the list is now a contact, as a client
            var contact = Assert.Single(host.Context.StudioContacts.ToList());
            Assert.Equal(("mia@example.com", StudioContactStatuses.Client, StudioContactSources.Gallery), (contact.Email, contact.Status, contact.Source));

            // Nothing to invoice, nobody to invoice, no price, no such list
            Assert.Equal(CreateExtrasInvoiceCommandHandler.NoExtras,
                (await Assert.ThrowsAsync<ConflictException>(() => handler.Handle(new CreateExtrasInvoiceCommand(gallery.GalleryId, small.ListId), CancellationToken.None))).Message);
            Assert.Equal(CreateExtrasInvoiceCommandHandler.NoEmail,
                (await Assert.ThrowsAsync<ConflictException>(() => handler.Handle(new CreateExtrasInvoiceCommand(gallery.GalleryId, unnamed.ListId), CancellationToken.None))).Message);
            await Assert.ThrowsAsync<NotFoundException>(() => handler.Handle(new CreateExtrasInvoiceCommand(gallery.GalleryId, Guid.NewGuid()), CancellationToken.None));
            host.Context.ClientGalleries.Single().Favorites = counted with { ExtraPriceCents = null };
            host.Context.SaveChanges();
            Assert.Equal(CreateExtrasInvoiceCommandHandler.NoPrice,
                (await Assert.ThrowsAsync<ConflictException>(() => handler.Handle(new CreateExtrasInvoiceCommand(gallery.GalleryId, list.ListId), CancellationToken.None))).Message);

            // Another site's gallery and list are not there to invoice
            var (theirs, _) = host.AsTenant(new ElysianTenantInfo { Id = "tenant-2", Identifier = "other", Name = "Another Site" });
            await Assert.ThrowsAsync<NotFoundException>(() =>
                new CreateExtrasInvoiceCommandHandler(theirs, clock.Object).Handle(new CreateExtrasInvoiceCommand(gallery.GalleryId, list.ListId), CancellationToken.None));
        }

        [Fact]
        public async Task Tax_is_added_to_the_lines_at_the_rate_typed()
        {
            Assert.Equal(0, Elysian.Application.Features.Invoices.Invoices.TaxOf(45000, 0));
            Assert.Equal(3713, Elysian.Application.Features.Invoices.Invoices.TaxOf(45000, 825));
            // A half cent goes up
            Assert.Equal(1, Elysian.Application.Features.Invoices.Invoices.TaxOf(10, 500));
            Assert.False(new UpdateInvoiceCommandValidator().Validate(new UpdateInvoiceCommand(Guid.NewGuid(), "T", null, [new("Session", 1, 100)], [new("2027-01-09", 100)], 2501)).IsValid);

            var contact = new StudioContact { ContactId = Guid.NewGuid(), Name = "Ana Lima", Email = "ana@example.com", Status = "client", Source = "manual" };
            host.Context.StudioContacts.Add(contact);
            host.Context.SaveChanges();
            var draft = await new CreateInvoiceCommandHandler(host.Context).Handle(new CreateInvoiceCommand(contact.ContactId, null, "Portraits"), CancellationToken.None);
            var saved = await new UpdateInvoiceCommandHandler(host.Context)
                .Handle(new UpdateInvoiceCommand(draft.InvoiceId, "Portraits", null, [new("Session", 1, 45000)], [new("2027-01-09", 48713)], 825), CancellationToken.None);
            Assert.Equal((45000L, 825, 3713L, 48713L), (saved.Subtotal, saved.TaxBasisPoints, saved.Tax, saved.Total));

            // With no rate, the total is the lines, as before
            var plain = await new UpdateInvoiceCommandHandler(host.Context)
                .Handle(new UpdateInvoiceCommand(draft.InvoiceId, "Portraits", null, [new("Session", 1, 45000)], [new("2027-01-09", 45000)]), CancellationToken.None);
            Assert.Equal((45000L, 0, 0L, 45000L), (plain.Subtotal, plain.TaxBasisPoints, plain.Tax, plain.Total));
        }

        [Fact]
        public void A_drawn_signature_is_only_ever_numbers_inside_the_canvas()
        {
            Assert.Null(ContractDrawings.Problem(null));
            Assert.Null(ContractDrawings.Problem([]));
            Assert.Null(ContractDrawings.Problem([[0, 0, 600, 200], [10, 20]]));
            Assert.Equal(ContractDrawings.Unreadable, ContractDrawings.Problem([[0, 0, 601, 10]]));
            Assert.Equal(ContractDrawings.Unreadable, ContractDrawings.Problem([[0, 0, 10, 201]]));
            Assert.Equal(ContractDrawings.Unreadable, ContractDrawings.Problem([[1, 2, 3]]));
            Assert.Equal(ContractDrawings.Unreadable, ContractDrawings.Problem([[-1, 2]]));
            Assert.Equal(ContractDrawings.Unreadable, ContractDrawings.Problem([.. Enumerable.Repeat<IReadOnlyList<int>>([1, 1], 101)]));

            var packed = ContractDrawings.Pack([[0, 0, 600, 200], [10, 20]]);
            Assert.Equal("0 0 600 200|10 20", packed);
            Assert.Equal([[0, 0, 600, 200], [10, 20]], ContractDrawings.Unpack(packed));
            Assert.Null(ContractDrawings.Pack([]));
            Assert.Null(ContractDrawings.Unpack(null));
            // Whatever is kept, only numbers come back out
            Assert.Equal([[1, 2]], ContractDrawings.Unpack("1 <script> 2|x"));
            Assert.False(new SignClientContractCommandValidator().Validate(new SignClientContractCommand("t", "Ana Lima", true, [[0, 0, 9999, 0]])).IsValid);
        }

        [Fact]
        public async Task A_scheduled_post_goes_on_the_site_when_its_time_comes()
        {
            var post = await new CreatePostCommandHandler(host.Context).Handle(new CreatePostCommand("Spring sessions"), CancellationToken.None);
            var set = new SetPostStatusCommandHandler(host.Context, Clock());
            // Nothing in it yet, no time, or a time that has gone
            await new UpdatePostCommandHandler(host.Context).Handle(new UpdatePostCommand(post.PostId, "Spring sessions", post.Slug, null, null, Elysian.Tests.RichText.Docs.Words("Hello")), CancellationToken.None);
            Assert.Equal(SetPostStatusCommandHandler.NoTime, (await Assert.ThrowsAsync<ConflictException>(() => set.Handle(new SetPostStatusCommand(post.PostId, PostStatuses.Scheduled), CancellationToken.None))).Message);
            await Assert.ThrowsAsync<ConflictException>(() => set.Handle(new SetPostStatusCommand(post.PostId, PostStatuses.Scheduled, now.AddMinutes(-1)), CancellationToken.None));

            var at = now.AddDays(2);
            var scheduled = await set.Handle(new SetPostStatusCommand(post.PostId, PostStatuses.Scheduled, at), CancellationToken.None);
            Assert.Equal((PostStatuses.Scheduled, at, (DateTimeOffset?)null), (scheduled.Status, scheduled.PublishAt, scheduled.PublishedAt));
            Assert.Empty((await host.Context.PublishedAsync(CancellationToken.None)).Posts);

            var job = new PublishDuePostsCommandHandler(host.Context, Clock());
            Assert.Equal("Published 0 posts", await job.Handle(new PublishDuePostsCommand(), CancellationToken.None));
            now = at.AddMinutes(1);
            Assert.Equal("Published 1 posts", await job.Handle(new PublishDuePostsCommand(), CancellationToken.None));
            Assert.Equal("Published 0 posts", await job.Handle(new PublishDuePostsCommand(), CancellationToken.None));
            var live = Assert.Single((await host.Context.PublishedAsync(CancellationToken.None)).Posts);
            Assert.Equal(at, live.PublishedAt);

            // Taking it back to a draft clears its time
            var draft = await set.Handle(new SetPostStatusCommand(post.PostId, PostStatuses.Draft), CancellationToken.None);
            Assert.Equal((PostStatuses.Draft, (DateTimeOffset?)null), (draft.Status, draft.PublishAt));
            Assert.Equal(ModuleNames.Photos, Elysian.Application.Features.Platform.TenantJobCatalog.Find("blog-publish")!.Module);
        }
    }
}
