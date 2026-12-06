using System.Text;
using System.Text.Json;
using Elysian.Application.Exceptions;
using Elysian.Application.Features.ClientGalleries;
using Elysian.Application.Features.ClientGalleries.Commands;
using Elysian.Application.Features.ClientGalleries.Models;
using Elysian.Application.Features.ClientGalleries.Queries;
using Elysian.Application.Features.Sites;
using Elysian.Application.Interfaces;
using Elysian.Domain.Constants;
using Elysian.Domain.Data;
using Elysian.Infrastructure.Context;
using Microsoft.EntityFrameworkCore;

namespace Elysian.Tests.ClientGalleries
{
    /// <summary>
    /// Delivery as a visitor and a photographer meet it: the address gate, wrong tries, contacts and their
    /// emailed code, the PIN, downloading a photo, the limit and gifts, and the lists the admin app reads.
    /// And that none of it reaches across to another site.
    /// </summary>
    public sealed class ClientGalleryDeliveryTests : IDisposable
    {
        private static readonly ElysianTenantInfo Other = new() { Id = "tenant-2", Identifier = "other", Name = "Other Site" };

        private readonly TestHost host = new();
        private readonly GalleryWorld world = new();
        private readonly GalleryKit kit;

        public ClientGalleryDeliveryTests()
        {
            kit = GalleryKit.For(host, world);
        }

        public void Dispose() => host.Dispose();

        private ClientGalleryGrants Grants(string? token, string tenant = "test") => world.Tokens.Read(tenant, token)!.Grants;

        private static ClientGalleryDownloadsModel NoPin(ClientGalleryDownloadsModel d) => d with { RequirePin = false };

        // ---- What a gallery keeps

        [Fact]
        public async Task A_new_gallery_has_downloads_on_behind_a_PIN_of_its_own_and_asks_nobody_for_an_address()
        {
            var gallery = await kit.Create();

            Assert.True(gallery.Downloads.Enabled);
            Assert.True(gallery.Downloads.RequirePin);
            Assert.Matches("^[0-9]{4}$", gallery.Downloads.Pin);
            Assert.False(gallery.Downloads.ContactsOnly);
            Assert.Null(gallery.Downloads.Limit);
            Assert.Equal(["original", "web"], gallery.Downloads.Photo.Sizes);
            Assert.Empty(gallery.Downloads.SetsOff!);
            Assert.False(gallery.Privacy.RequireEmail);
        }

        [Fact]
        public async Task A_save_that_sends_no_download_settings_leaves_them_and_the_PIN_as_they_were()
        {
            var gallery = await kit.Create();
            var command = await kit.Current(gallery.Id);

            var saved = await kit.Update(command with { Title = "Renamed", Downloads = null, Privacy = null });

            Assert.Equal(gallery.Downloads.Pin, saved.Downloads.Pin);
            Assert.True(saved.Downloads.RequirePin);
            Assert.Equal(1, host.Context.ClientGalleries.Single().AccessVersion);
        }

        [Fact]
        public async Task Changing_the_PIN_signs_every_visitor_out_and_starts_the_count_of_wrong_ones_again()
        {
            var (gallery, _) = await kit.Published();
            var row = host.Context.ClientGalleries.Single();
            var version = row.AccessVersion;
            Assert.False((await kit.Pin(gallery.Slug, "0000" == gallery.Downloads.Pin ? "1111" : "0000")).Granted);
            Assert.Equal(1, row.WrongPinCount);
            var token = (await kit.Pin(gallery.Slug, gallery.Downloads.Pin, address: "198.51.100.1")).Token;

            var command = await kit.Current(gallery.Id);
            var saved = await kit.Update(command with { Downloads = command.Downloads! with { Pin = "987654" } });

            Assert.Equal("987654", saved.Downloads.Pin);
            Assert.Equal(version + 1, row.AccessVersion);
            Assert.Equal(0, row.WrongPinCount);
            Assert.Null(row.WrongPinWindowStart);

            // The old token proves nothing now: a new visitor is made, with the PIN still to type
            var me = await kit.Me(gallery.Slug, token);
            Assert.NotNull(me.Token);
            Assert.Equal(["pin"], me.Me!.Downloads.Needs);

            // The same PIN saved again changes nothing
            await kit.Update(await kit.Current(gallery.Id));
            Assert.Equal(version + 1, row.AccessVersion);
        }

        [Fact]
        public async Task Asking_for_an_address_is_told_to_the_edge_and_signs_nobody_out()
        {
            var (gallery, _) = await kit.Published();
            var row = host.Context.ClientGalleries.Single();
            var (head, access) = (row.HeadVersion, row.AccessVersion);
            Assert.False((await kit.Head(gallery.Slug)).RequiresEmail);

            await kit.Update(await kit.Current(gallery.Id) with { Privacy = new ClientGalleryPrivacy(true) });

            Assert.Equal(head + 1, row.HeadVersion);
            Assert.Equal(access, row.AccessVersion);
            Assert.True((await kit.Head(gallery.Slug)).RequiresEmail);
            using var edge = JsonDocument.Parse(world.Edge.Values[$"gallery:test:{gallery.Slug}"]);
            Assert.True(edge.RootElement.GetProperty("requiresEmail").GetBoolean());
            Assert.DoesNotContain(gallery.Downloads.Pin!, world.Edge.Values[$"gallery:test:{gallery.Slug}"]);
        }

        [Fact]
        public async Task Switching_a_set_off_is_saved_on_the_set_and_only_this_gallerys_sets_can_be_named()
        {
            var gallery = await kit.Create();
            var second = await kit.AddSet(gallery.Id, "Reception");
            var other = await kit.Create("Jones Wedding");
            var row = host.Context.ClientGalleries.Single(g => g.GalleryId == gallery.Id);
            var content = row.ContentVersion;
            var command = await kit.Current(gallery.Id);

            var saved = await kit.Update(command with { Downloads = command.Downloads! with { SetsOff = [second.Id] } });

            Assert.Equal([second.Id], saved.Downloads.SetsOff);
            Assert.False(host.Context.ClientGallerySets.Single(s => s.SetId == second.Id).CanDownload);
            Assert.Equal(content + 1, row.ContentVersion);

            // Saved again as it is: nothing changed, nothing counted
            await kit.Update(await kit.Current(gallery.Id));
            Assert.Equal(content + 1, row.ContentVersion);

            var refused = await Assert.ThrowsAsync<CustomValidationException>(() =>
                kit.Update(command with { Downloads = command.Downloads! with { SetsOff = [other.Sets[0].Id] } }));
            Assert.Equal(ClientGalleryDownloadRules.UnknownSet, refused.Errors.Single().Value.Single());
            Assert.True(host.Context.ClientGallerySets.Single(s => s.SetId == other.Sets[0].Id).CanDownload);

            // Back on
            saved = await kit.Update(command with { Downloads = command.Downloads! with { SetsOff = [] } });
            Assert.Empty(saved.Downloads.SetsOff!);
            Assert.Equal(content + 2, row.ContentVersion);
        }

        // ---- Getting in

        [Fact]
        public async Task A_gallery_that_asks_for_an_address_shows_its_photos_to_whoever_gives_one()
        {
            var (gallery, _) = await kit.Published(requireEmail: true);

            Assert.Equal(["email"], (await kit.Media(gallery.Slug)).Requires);
            Assert.Equal(["email"], (await kit.Me(gallery.Slug)).Requires);
            Assert.Empty(host.Context.ClientGalleryDailyStats);

            var registered = await kit.Register(gallery.Slug, "  Jo@Example.COM ", " Jo Smith ");

            Assert.Empty(registered.Requires!);
            Assert.Equal(new ClientGalleryVisitorModel("jo@example.com", "Jo Smith", false), registered.Visitor);
            Assert.Equal(ClientGalleryGrants.Email, Grants(registered.Token));
            Assert.NotNull((await kit.Media(gallery.Slug, registered.Token)).List);

            var visitor = host.Context.ClientGalleryVisitors.Single();
            Assert.Equal(("jo@example.com", "Jo Smith", world.Clock.Now), (visitor.Email, visitor.Name, visitor.RegisteredAt));
            Assert.DoesNotContain(GalleryKit.Address, visitor.AddressHash);
            var activity = host.Context.ClientGalleryActivities.Single();
            Assert.Equal((ClientGalleryActivityKinds.Registered, "jo@example.com", visitor.VisitorId), (activity.Kind, activity.Email, activity.VisitorId));
        }

        [Fact]
        public async Task The_access_code_comes_before_the_address_and_the_answer_says_what_is_left()
        {
            var (gallery, _) = await kit.Published(accessCode: "ABC234", requireEmail: true);

            Assert.Equal(["code", "email"], (await kit.Media(gallery.Slug)).Requires);

            // The address form is behind the code screen
            var early = await kit.Register(gallery.Slug, "jo@example.com");
            Assert.Equal(["code", "email"], early.Requires);
            Assert.Null(early.Token);
            Assert.Empty(host.Context.ClientGalleryVisitors);

            var entered = await kit.Enter(gallery.Slug, "ABC234");
            Assert.True(entered.Granted);
            Assert.Equal(["email"], entered.Requires);
            Assert.Equal(["email"], (await kit.Media(gallery.Slug, entered.Token)).Requires);

            var registered = await kit.Register(gallery.Slug, "jo@example.com", token: entered.Token);
            Assert.Equal(ClientGalleryGrants.Code | ClientGalleryGrants.Email, Grants(registered.Token));
            Assert.Null((await kit.Media(gallery.Slug, registered.Token)).Requires);

            // A gallery that asks for no address says there is nothing left
            var (plain, _) = await kit.Published(accessCode: "ABC234", title: "Jones Wedding");
            Assert.Empty((await kit.Enter(plain.Slug, "ABC234")).Requires!);
        }

        [Fact]
        public async Task An_address_the_gallery_knows_is_the_same_visitor_from_any_browser()
        {
            var (gallery, _) = await kit.Published(requireEmail: true);
            var first = await kit.Register(gallery.Slug, "jo@example.com", "Jo");

            world.Clock.Now = world.Clock.Now.AddHours(2);
            var second = await kit.Register(gallery.Slug, "JO@example.com", null, address: "198.51.100.9");

            Assert.Equal(world.Tokens.Read("test", first.Token)!.VisitorId, world.Tokens.Read("test", second.Token)!.VisitorId);
            Assert.Equal("Jo", second.Visitor!.Name);
            Assert.Single(host.Context.ClientGalleryVisitors);
            Assert.Single(host.Context.ClientGalleryActivities, a => a.Kind == ClientGalleryActivityKinds.Registered);

            // Another address is another visitor, and what was proven of one address doesn't follow to it
            var third = await kit.Register(gallery.Slug, "sam@example.com", "Sam", token: first.Token);
            Assert.NotEqual(world.Tokens.Read("test", first.Token)!.VisitorId, world.Tokens.Read("test", third.Token)!.VisitorId);
            Assert.Equal(2, host.Context.ClientGalleryVisitors.Count());
            Assert.Equal("jo@example.com", host.Context.ClientGalleryVisitors.Single(v => v.Name == "Jo").Email);
        }

        [Fact]
        public async Task A_few_wrong_codes_in_a_row_make_that_visitor_wait_whatever_they_type_next()
        {
            var (gallery, _) = await kit.Published(accessCode: "ABC234");

            for (var i = 0; i < 5; i++)
            {
                Assert.False((await kit.Enter(gallery.Slug, "WRONG9", address: "203.0.113.7", userAgent: "A")).Granted);
            }

            var locked = await Assert.ThrowsAsync<TooManyRequestsException>(() => kit.Enter(gallery.Slug, "ABC234", address: "203.0.113.7", userAgent: "A"));
            Assert.Equal(ClientGalleryVisitors.Locked, locked.Message);
            Assert.Equal(world.Clock.Now.AddMinutes(15), locked.RetryAt);

            // Somebody else is not held up by it
            Assert.True((await kit.Enter(gallery.Slug, "ABC234", address: "203.0.113.8", userAgent: "A")).Granted);
            Assert.True((await kit.Enter(gallery.Slug, "ABC234", address: "203.0.113.7", userAgent: "B")).Granted);

            // Each wrong try is on the photographer's feed, without what was typed
            var tries = host.Context.ClientGalleryActivities.Where(a => a.Kind == ClientGalleryActivityKinds.WrongCode).ToList();
            Assert.Equal(5, tries.Count);
            Assert.All(tries, t => Assert.Null(t.Detail));
            Assert.DoesNotContain("WRONG9", JsonSerializer.Serialize(host.Context.ClientGalleryVisitors.ToList().Select(v => new { v.AddressHash, v.CodeHash, v.Name, v.Email })));
            Assert.Equal(5, host.Context.ClientGalleries.Single().WrongCodeCount);

            world.Clock.Now = world.Clock.Now.AddMinutes(15);
            Assert.True((await kit.Enter(gallery.Slug, "ABC234", address: "203.0.113.7", userAgent: "A")).Granted);
        }

        [Fact]
        public async Task A_right_code_forgives_the_wrong_ones_before_it()
        {
            var (gallery, _) = await kit.Published(accessCode: "ABC234");

            for (var round = 0; round < 3; round++)
            {
                for (var i = 0; i < 4; i++)
                {
                    Assert.False((await kit.Enter(gallery.Slug, "WRONG9", address: "203.0.113.7")).Granted);
                }
                Assert.True((await kit.Enter(gallery.Slug, "ABC234", address: "203.0.113.7")).Granted);
            }
            Assert.Equal(0, host.Context.ClientGalleryVisitors.Single().WrongTries);
        }

        // ---- Who am I

        [Fact]
        public async Task The_first_look_at_a_gallery_makes_the_visitor_and_counts_a_view_and_a_visitor_once_a_day()
        {
            var (gallery, _) = await kit.Published();

            var first = await kit.Me(gallery.Slug);

            Assert.NotNull(first.Token);
            Assert.Equal(world.Clock.Now.AddDays(world.Settings.VisitorDays), first.ExpiresAt);
            Assert.Equal(ClientGalleryGrants.None, Grants(first.Token));
            Assert.Equal(new ClientGalleryVisitorModel(null, null, false), first.Me!.Visitor);
            Assert.Equal(["original", "web"], first.Me.Downloads.Photo);
            Assert.Equal(["original", "web"], first.Me.Downloads.Gallery);
            Assert.Empty(first.Me.Downloads.SetsOff);
            Assert.Equal(["pin"], first.Me.Downloads.Needs);
            Assert.Equal((null, null, null), (first.Me.Downloads.Limit, first.Me.Downloads.Used, first.Me.Downloads.Left));

            var again = await kit.Me(gallery.Slug, first.Token);
            Assert.Null(again.Token);

            var stat = host.Context.ClientGalleryDailyStats.Single();
            Assert.Equal((new DateOnly(2026, 12, 4), 2, 1), (stat.Day, stat.Views, stat.Visitors));
            Assert.Equal(world.Tokens.Read("test", first.Token)!.VisitorId, host.Context.ClientGalleryVisitors.Single().VisitorId);

            // The next day they are a visitor of that day too
            world.Clock.Now = world.Clock.Now.AddDays(1);
            await kit.Me(gallery.Slug, first.Token);
            await kit.Me(gallery.Slug, first.Token);
            var next = host.Context.ClientGalleryDailyStats.Single(s => s.Day == new DateOnly(2026, 12, 5));
            Assert.Equal((2, 1), (next.Views, next.Visitors));
            Assert.Single(host.Context.ClientGalleryVisitors);
        }

        [Fact]
        public async Task What_a_visitor_is_told_follows_the_gallerys_settings()
        {
            var (gallery, _) = await kit.Published(d => d with
            {
                RequirePin = false,
                Limit = 3,
                Photo = new ClientGalleryDownloadKind { Sizes = ["web"] },
            });
            var off = await kit.AddSet(gallery.Id, "Getting ready");
            var command = await kit.Current(gallery.Id);
            await kit.Update(command with { Downloads = command.Downloads! with { SetsOff = [off.Id] } });

            var me = (await kit.Me(gallery.Slug)).Me!;

            Assert.Equal(["web"], me.Downloads.Photo);
            // A ZIP is not offered while a limit is set
            Assert.Empty(me.Downloads.Gallery);
            Assert.Equal([off.Id], me.Downloads.SetsOff);
            Assert.Equal(["email"], me.Downloads.Needs);
            Assert.Equal(3, me.Downloads.Limit);
            Assert.Null(me.Downloads.Used);

            await kit.Update(await kit.Current(gallery.Id) with { Downloads = command.Downloads! with { Enabled = false } });
            me = (await kit.Me(gallery.Slug)).Me!;
            Assert.Empty(me.Downloads.Photo);
            Assert.Empty(me.Downloads.Needs);
        }

        [Fact]
        public async Task A_gallery_that_is_full_of_visitors_still_shows_itself_and_counts_the_view()
        {
            var (gallery, _) = await kit.Published(requireEmail: false);
            world.Settings.MaxVisitorsPerGallery = 1;
            await kit.Me(gallery.Slug);

            var crowded = await kit.Me(gallery.Slug, address: "198.51.100.2");

            Assert.NotNull(crowded.Me);
            Assert.NotNull(crowded.Token);
            Assert.Single(host.Context.ClientGalleryVisitors);
            Assert.Equal((2, 1), (host.Context.ClientGalleryDailyStats.Single().Views, host.Context.ClientGalleryDailyStats.Single().Visitors));

            // And someone who needs a row to be remembered by is told plainly
            var full = await Assert.ThrowsAsync<TooManyRequestsException>(() => kit.Register(gallery.Slug, "jo@example.com", token: crowded.Token));
            Assert.Equal(ClientGalleryVisitors.Full, full.Message);
        }

        // ---- The PIN

        [Fact]
        public async Task The_PIN_is_asked_once_and_remembered_in_the_visitors_token()
        {
            var (gallery, photo) = await kit.Published();
            var pin = gallery.Downloads.Pin!;
            var me = await kit.Me(gallery.Slug);

            Assert.Equal("pin", (await kit.Download(gallery.Slug, photo.MediaId, token: me.Token)).Reason);

            var wrong = await kit.Pin(gallery.Slug, pin == "0000" ? "1111" : "0000", me.Token);
            Assert.False(wrong.Granted);
            Assert.Null(wrong.Token);
            var tried = host.Context.ClientGalleryActivities.Single(a => a.Kind == ClientGalleryActivityKinds.WrongPin);
            Assert.Null(tried.Detail);
            Assert.Equal(1, host.Context.ClientGalleries.Single().WrongPinCount);

            var right = await kit.Pin(gallery.Slug, $" {pin} ", me.Token);
            Assert.True(right.Granted);
            Assert.Equal(ClientGalleryGrants.Pin, Grants(right.Token));
            Assert.Equal(world.Tokens.Read("test", me.Token)!.VisitorId, world.Tokens.Read("test", right.Token)!.VisitorId);
            Assert.Equal(0, host.Context.ClientGalleryVisitors.Single().WrongTries);

            Assert.NotNull((await kit.Download(gallery.Slug, photo.MediaId, token: right.Token)).Link);
            Assert.Empty((await kit.Me(gallery.Slug, right.Token)).Me!.Downloads.Needs);
        }

        [Fact]
        public async Task Wrong_PINs_are_limited_for_the_visitor_and_for_the_gallery()
        {
            var (gallery, _) = await kit.Published();
            var pin = gallery.Downloads.Pin!;
            var wrong = pin == "0000" ? "1111" : "0000";
            var me = await kit.Me(gallery.Slug);

            for (var i = 0; i < 5; i++)
            {
                Assert.False((await kit.Pin(gallery.Slug, wrong, me.Token)).Granted);
            }
            var locked = await Assert.ThrowsAsync<TooManyRequestsException>(() => kit.Pin(gallery.Slug, pin, me.Token));
            Assert.Equal(world.Clock.Now.AddMinutes(15), locked.RetryAt);

            // Thirty in an hour from anyone, and nobody is let through until the hour is out
            var start = world.Clock.Now;
            for (var i = 5; i < 30; i++)
            {
                Assert.False((await kit.Pin(gallery.Slug, wrong, address: $"198.51.100.{i}")).Granted);
            }
            var ceiling = await Assert.ThrowsAsync<TooManyRequestsException>(() => kit.Pin(gallery.Slug, pin, address: "192.0.2.1"));
            Assert.Equal(start.AddHours(1), ceiling.RetryAt);
            Assert.Equal(30, host.Context.ClientGalleries.Single().WrongPinCount);

            world.Clock.Now = start.AddHours(1);
            Assert.True((await kit.Pin(gallery.Slug, pin, address: "192.0.2.1")).Granted);
            Assert.Equal(0, host.Context.ClientGalleries.Single().WrongPinCount);
        }

        [Fact]
        public async Task A_gallery_that_asks_for_no_PIN_says_so_and_one_that_is_closed_to_the_visitor_says_what_is_missing()
        {
            var (open, _) = await kit.Published(NoPin);
            var asked = await Assert.ThrowsAsync<ConflictException>(() => kit.Pin(open.Slug, "1234"));
            Assert.Equal(EnterClientGalleryPinCommandHandler.NoPin, asked.Message);
            Assert.Equal(0, host.Context.ClientGalleries.Single().WrongPinCount);

            var (closed, _) = await kit.Published(accessCode: "ABC234", title: "Jones Wedding");
            var early = await kit.Pin(closed.Slug, closed.Downloads.Pin);
            Assert.False(early.Granted);
            Assert.Equal(["code"], early.Requires);
        }

        // ---- Contacts

        [Fact]
        public async Task A_contact_proves_their_address_with_an_emailed_code_and_may_then_download()
        {
            var (gallery, photo) = await kit.Published(d => d with { RequirePin = false, ContactsOnly = true });
            await kit.AddContact(gallery.Id, "Jo Smith", "Jo@Example.com");
            var me = await kit.Me(gallery.Slug);

            Assert.Equal(["contact"], me.Me!.Downloads.Needs);
            Assert.Equal("contact", (await kit.Download(gallery.Slug, photo.MediaId, token: me.Token)).Reason);

            var asked = await kit.ContactCode(gallery.Slug, " JO@example.com ", me.Token);

            Assert.Equal(new ClientGalleryContactCodeResult(true), asked);
            var email = Assert.Single(world.Email.Sent);
            Assert.Equal("jo@example.com", email.To);
            var code = world.Email.LastCode;
            Assert.Equal($"{code} is your code for Smith Wedding", email.Subject);
            Assert.Contains(code, email.HtmlBody);
            Assert.Contains("15 minutes", email.TextBody);

            // What is kept: that an email went, never the code
            var kept = host.Context.ClientGalleryEmails.Single();
            Assert.Equal((ClientGalleryEmailKinds.Verification, ClientGalleryEmailStatuses.Sent, "jo@example.com", "Jo Smith"), (kept.Kind, kept.Status, kept.ToEmail, kept.ToName));
            Assert.Equal("...... is your code for Smith Wedding", kept.Subject);
            Assert.Equal(("provider-1", world.Clock.Now, 1, null, null), (kept.ProviderId, kept.SentAt, kept.Attempts, kept.Error, kept.Message));
            var row = host.Context.ClientGalleryVisitors.Single();
            Assert.Matches("^[0-9a-f]{64}$", row.CodeHash);
            Assert.Equal(world.Clock.Now.AddMinutes(15), row.CodeExpiresAt);
            Assert.Empty(host.Context.ClientGalleryActivities);

            Assert.False((await kit.ContactVerify(gallery.Slug, "jo@example.com", code == "000000" ? "000001" : "000000", me.Token)).Verified);

            var verified = await kit.ContactVerify(gallery.Slug, "jo@example.com", $"{code[..3]} {code[3..]}", me.Token);

            Assert.True(verified.Verified);
            Assert.Equal(new ClientGalleryVisitorModel("jo@example.com", null, true), verified.Visitor);
            Assert.Equal(ClientGalleryGrants.Email | ClientGalleryGrants.Contact, Grants(verified.Token));
            Assert.True(host.Context.ClientGalleryVisitors.Single().IsContact);
            Assert.Null(host.Context.ClientGalleryVisitors.Single().CodeHash);
            Assert.Single(host.Context.ClientGalleryActivities, a => a.Kind == ClientGalleryActivityKinds.Verified && a.Email == "jo@example.com");

            Assert.NotNull((await kit.Download(gallery.Slug, photo.MediaId, token: verified.Token)).Link);
            Assert.True((await kit.Me(gallery.Slug, verified.Token)).Me!.Visitor.Contact);

            // A code works once
            Assert.False((await kit.ContactVerify(gallery.Slug, "jo@example.com", code, me.Token)).Verified);
        }

        [Fact]
        public async Task Asking_for_a_code_says_the_same_for_an_address_that_is_not_a_contact_and_sends_nothing()
        {
            var (gallery, _) = await kit.Published(d => d with { RequirePin = false, ContactsOnly = true });
            await kit.AddContact(gallery.Id, "Jo Smith", "jo@example.com");
            var me = await kit.Me(gallery.Slug);

            var stranger = await kit.ContactCode(gallery.Slug, "stranger@example.com", me.Token);

            Assert.Equal(new ClientGalleryContactCodeResult(true), stranger);
            Assert.Empty(world.Email.Sent);
            Assert.Empty(host.Context.ClientGalleryEmails);
            Assert.False((await kit.ContactVerify(gallery.Slug, "stranger@example.com", "000000", me.Token)).Verified);

            // Asking again straight away is refused the same way for both
            var soon = await kit.ContactCode(gallery.Slug, "jo@example.com", me.Token);
            Assert.Equal(new ClientGalleryContactCodeResult(false, "wait", world.Clock.Now.AddSeconds(60)), soon);
            Assert.Empty(world.Email.Sent);

            world.Clock.Now = world.Clock.Now.AddSeconds(60);
            Assert.True((await kit.ContactCode(gallery.Slug, "jo@example.com", me.Token)).Sent);
            Assert.Single(world.Email.Sent);
        }

        [Fact]
        public async Task A_code_dies_after_five_wrong_tries_or_fifteen_minutes_and_proves_only_its_own_address()
        {
            var (gallery, _) = await kit.Published(d => d with { RequirePin = false, ContactsOnly = true });
            await kit.AddContact(gallery.Id, "Jo Smith", "jo@example.com");
            await kit.AddContact(gallery.Id, "Sam Smith", "sam@example.com");
            var me = await kit.Me(gallery.Slug);

            await kit.ContactCode(gallery.Slug, "jo@example.com", me.Token);
            var code = world.Email.LastCode;

            // Sent to Jo: it says nothing about Sam
            Assert.False((await kit.ContactVerify(gallery.Slug, "sam@example.com", code, me.Token)).Verified);
            var wrong = code == "000000" ? "000001" : "000000";
            for (var i = 0; i < 4; i++)
            {
                Assert.False((await kit.ContactVerify(gallery.Slug, "jo@example.com", wrong, me.Token)).Verified);
            }
            Assert.False((await kit.ContactVerify(gallery.Slug, "jo@example.com", code, me.Token)).Verified);

            world.Clock.Now = world.Clock.Now.AddMinutes(2);
            await kit.ContactCode(gallery.Slug, "jo@example.com", me.Token);
            code = world.Email.LastCode;
            world.Clock.Now = world.Clock.Now.AddMinutes(15);
            Assert.False((await kit.ContactVerify(gallery.Slug, "jo@example.com", code, me.Token)).Verified);

            // A new code makes the one before it worthless
            await kit.ContactCode(gallery.Slug, "jo@example.com", me.Token);
            var older = world.Email.LastCode;
            world.Clock.Now = world.Clock.Now.AddMinutes(2);
            await kit.ContactCode(gallery.Slug, "jo@example.com", me.Token);
            var newer = world.Email.LastCode;
            if (older != newer)
            {
                Assert.False((await kit.ContactVerify(gallery.Slug, "jo@example.com", older, me.Token)).Verified);
            }
            Assert.True((await kit.ContactVerify(gallery.Slug, "jo@example.com", newer, me.Token)).Verified);
        }

        [Fact]
        public async Task Someone_taken_off_the_list_stops_being_a_contact_at_once()
        {
            var (gallery, photo) = await kit.Published(d => d with { RequirePin = false, ContactsOnly = true });
            var contact = await kit.AddContact(gallery.Id, "Jo Smith", "jo@example.com");
            var me = await kit.Me(gallery.Slug);
            await kit.ContactCode(gallery.Slug, "jo@example.com", me.Token);
            var verified = await kit.ContactVerify(gallery.Slug, "jo@example.com", world.Email.LastCode, me.Token);
            Assert.NotNull((await kit.Download(gallery.Slug, photo.MediaId, token: verified.Token)).Link);

            await kit.DeleteContact(gallery.Id, contact.Id);

            Assert.Equal("contact", (await kit.Download(gallery.Slug, photo.MediaId, token: verified.Token)).Reason);
            var now = (await kit.Me(gallery.Slug, verified.Token)).Me!;
            Assert.False(now.Visitor.Contact);
            Assert.Equal(["contact"], now.Downloads.Needs);
            Assert.False(Assert.Single((await kit.VisitorList(gallery.Id)).Visitors).Contact);

            // A code that was on its way when they were removed proves the address and nothing more
            var sam = await kit.AddContact(gallery.Id, "Sam", "sam@example.com");
            var other = await kit.Me(gallery.Slug, address: "198.51.100.3");
            await kit.ContactCode(gallery.Slug, "sam@example.com", other.Token, "198.51.100.3");
            await kit.DeleteContact(gallery.Id, sam.Id);
            Assert.False((await kit.ContactVerify(gallery.Slug, "sam@example.com", world.Email.LastCode, other.Token, "198.51.100.3")).Verified);
        }

        [Fact]
        public async Task When_the_days_emails_are_used_up_everyone_is_told_so_whoever_they_ask_for()
        {
            var (gallery, _) = await kit.Published(d => d with { RequirePin = false, ContactsOnly = true });
            await kit.AddContact(gallery.Id, "Jo Smith", "jo@example.com");
            world.Settings.DailyEmailShare = 1;
            var me = await kit.Me(gallery.Slug);
            Assert.True((await kit.ContactCode(gallery.Slug, "jo@example.com", me.Token)).Sent);
            world.Clock.Now = world.Clock.Now.AddMinutes(2);
            var midnight = new DateTimeOffset(2026, 12, 5, 0, 0, 0, TimeSpan.Zero);

            Assert.Equal(new ClientGalleryContactCodeResult(false, "mail", midnight), await kit.ContactCode(gallery.Slug, "jo@example.com", me.Token));
            Assert.Equal(new ClientGalleryContactCodeResult(false, "mail", midnight), await kit.ContactCode(gallery.Slug, "stranger@example.com", me.Token));
            Assert.Single(world.Email.Sent);

            var quota = await kit.Mailer.QuotaAsync();
            Assert.Equal(new ClientGalleryMailQuota(1, 1, 0, 0, midnight), quota);

            // Tomorrow there is a day's worth again
            world.Clock.Now = midnight.AddMinutes(1);
            Assert.True((await kit.ContactCode(gallery.Slug, "jo@example.com", me.Token)).Sent);
            Assert.Equal(2, world.Email.Sent.Count);
        }

        [Fact]
        public async Task One_address_is_sent_only_so_many_codes_a_day_and_is_not_told_when_they_stop()
        {
            var (gallery, _) = await kit.Published(d => d with { RequirePin = false, ContactsOnly = true });
            await kit.AddContact(gallery.Id, "Jo Smith", "jo@example.com");
            world.Settings.ContactCodesPerEmailPerDay = 2;
            var me = await kit.Me(gallery.Slug);

            for (var i = 0; i < 4; i++)
            {
                Assert.True((await kit.ContactCode(gallery.Slug, "jo@example.com", me.Token)).Sent);
                world.Clock.Now = world.Clock.Now.AddMinutes(2);
            }

            Assert.Equal(2, world.Email.Sent.Count);
        }

        [Fact]
        public async Task An_email_that_is_refused_or_fails_is_recorded_as_that_and_the_site_limit_reads_as_no_mail_today()
        {
            var (gallery, _) = await kit.Published(d => d with { RequirePin = false, ContactsOnly = true }, title: "<b>Smith</b> & Jones");
            await kit.AddContact(gallery.Id, "Jo Smith", "jo@example.com");
            var me = await kit.Me(gallery.Slug);

            world.Email.Fails = new TooManyRequestsException("This site has sent its emails for today.", world.Clock.Now.AddHours(9));
            var refused = await kit.ContactCode(gallery.Slug, "jo@example.com", me.Token);
            Assert.Equal((false, "mail"), (refused.Sent, refused.Reason));
            var row = host.Context.ClientGalleryEmails.Single();
            Assert.Equal((ClientGalleryEmailStatuses.Refused, null, "Today's email limit was reached."), (row.Status, row.SentAt, row.Error));
            Assert.Null(host.Context.ClientGalleryVisitors.Single().CodeHash);

            // Anything else going wrong is ours to see, and tells the visitor nothing about the address
            world.Clock.Now = world.Clock.Now.AddMinutes(2);
            world.Email.Fails = new InvalidOperationException("smtp exploded for jo@example.com");
            Assert.True((await kit.ContactCode(gallery.Slug, "jo@example.com", me.Token)).Sent);
            var failed = host.Context.ClientGalleryEmails.OrderBy(e => e.CreatedAt).ToList().Last(e => e.Status == ClientGalleryEmailStatuses.Failed);
            Assert.Equal("The email could not be sent.", failed.Error);

            // A refused or failed email is not one of the day's
            Assert.Equal(0, (await kit.Mailer.QuotaAsync()).SentToday);

            world.Clock.Now = world.Clock.Now.AddMinutes(2);
            world.Email.Fails = null;
            await kit.ContactCode(gallery.Slug, "jo@example.com", me.Token);
            var sent = Assert.Single(world.Email.Sent);
            Assert.Contains("&lt;b&gt;Smith&lt;/b&gt; &amp; Jones", sent.HtmlBody);
            Assert.DoesNotContain("<b>Smith", sent.HtmlBody);
        }

        [Fact]
        public void The_days_share_of_emails_keeps_some_back_from_invitations()
        {
            var settings = new Elysian.Infrastructure.Settings.ClientGallerySettings();
            var reset = new DateTimeOffset(2026, 12, 5, 0, 0, 0, TimeSpan.Zero);

            Assert.Equal(new ClientGalleryMailQuota(30, 0, 30, 25, reset), ClientGalleryMailer.Quota(settings, 0, reset));
            Assert.Equal(new ClientGalleryMailQuota(30, 26, 4, 0, reset), ClientGalleryMailer.Quota(settings, 26, reset));
            Assert.Equal(new ClientGalleryMailQuota(30, 31, 0, 0, reset), ClientGalleryMailer.Quota(settings, 31, reset));
        }

        // ---- Downloading a photo

        [Fact]
        public async Task A_photo_is_handed_over_as_a_short_link_to_that_one_file_and_written_down()
        {
            var (gallery, photo) = await kit.Published(NoPin);

            var original = await kit.Download(gallery.Slug, photo.MediaId);

            var link = original.Link!;
            Assert.Null(original.Reason);
            Assert.Equal($"https://storage.example.com/gallery-originals/{photo.OriginalBlobName}?sig=read", link.Url);
            Assert.Equal(("DSC_0042.jpg", world.Clock.Now.AddMinutes(5), null), (link.FileName, link.ExpiresAt, link.Left));
            Assert.Equal(("gallery-originals", photo.OriginalBlobName, TimeSpan.FromMinutes(5), "DSC_0042.jpg", "application/octet-stream"), world.Storage.DownloadLinks.Single());

            var web = (await kit.Download(gallery.Slug, photo.MediaId, "web")).Link!;
            Assert.Equal("DSC_0042.jpg", web.FileName);
            Assert.Equal(("gallery-media", ClientGalleryPaths.WebJpeg("test", gallery.Id, photo.MediaId, 1), TimeSpan.FromMinutes(5), "DSC_0042.jpg", "image/jpeg"),
                world.Storage.DownloadLinks.Last());

            var rows = host.Context.ClientGalleryDownloads.OrderBy(d => d.DownloadId).ToList();
            Assert.Equal(2, rows.Count);
            Assert.All(rows, r => Assert.Equal((gallery.Id, "photo", photo.MediaId, photo.SetId, "DSC_0042.jpg", 1, world.Clock.Now),
                (r.GalleryId, r.Kind, (Guid)r.MediaId!, (Guid)r.SetId!, r.FileName, r.Photos, r.At)));
            Assert.Equal(["original", "web"], rows.Select(r => r.Size));
            Assert.Equal(5000, rows[0].Bytes);

            // One line a day on the feed for single photos, however many
            var line = host.Context.ClientGalleryActivities.Single();
            Assert.Equal((ClientGalleryActivityKinds.Downloaded, """{"kind":"photo"}"""), (line.Kind, line.Detail));
            world.Clock.Now = world.Clock.Now.AddDays(1);
            await kit.Download(gallery.Slug, photo.MediaId);
            Assert.Equal(2, host.Context.ClientGalleryActivities.Count());
        }

        [Fact]
        public async Task Only_a_photo_the_visitor_is_shown_can_be_downloaded()
        {
            var (gallery, photo) = await kit.Published(NoPin);
            var hiddenSet = await kit.AddSet(gallery.Id, "Private");
            var inHiddenSet = await kit.AddReadyPhoto(gallery.Id, hiddenSet.Id, "private.jpg");
            await kit.UpdateSet(gallery.Id, hiddenSet.Id, "Private", null, "hidden");
            var hidden = await kit.AddReadyPhoto(gallery.Id, gallery.Sets[0].Id, "hidden.jpg");
            hidden.IsHidden = true;
            var waiting = (await kit.Uploads(gallery.Id, gallery.Sets[0].Id, new ClientGalleryUploadFile("later.jpg", 10))).Uploads[0].MediaId;
            await host.Context.SaveChangesAsync();
            var (elsewhere, theirs) = await kit.Published(NoPin, title: "Jones Wedding");

            foreach (var id in new[] { inHiddenSet.MediaId, hidden.MediaId, waiting, theirs.MediaId, Guid.NewGuid() })
            {
                var refused = await Assert.ThrowsAsync<NotFoundException>(() => kit.Download(gallery.Slug, id));
                Assert.Equal(RequestClientGalleryDownloadCommandHandler.NoPhoto, refused.Message);
            }
            Assert.Empty(world.Storage.DownloadLinks);
            Assert.Empty(host.Context.ClientGalleryDownloads);
            Assert.NotNull((await kit.Download(gallery.Slug, photo.MediaId)).Link);
            Assert.NotNull((await kit.Download(elsewhere.Slug, theirs.MediaId)).Link);
        }

        [Fact]
        public async Task A_refused_download_says_why_and_hands_over_nothing()
        {
            var (gallery, photo) = await kit.Published(d => d with { RequirePin = false, Photo = new ClientGalleryDownloadKind { Sizes = ["web"] } }, accessCode: "ABC234");

            var closed = await kit.Download(gallery.Slug, photo.MediaId, "web");
            Assert.Equal(["code"], closed.Requires);
            Assert.Null(closed.Link);

            var token = (await kit.Enter(gallery.Slug, "ABC234")).Token;
            Assert.Equal("off", (await kit.Download(gallery.Slug, photo.MediaId, "original", token)).Reason);
            Assert.NotNull((await kit.Download(gallery.Slug, photo.MediaId, "web", token)).Link);

            var command = await kit.Current(gallery.Id);
            await kit.Update(command with { Downloads = command.Downloads! with { SetsOff = [gallery.Sets[0].Id] } });
            Assert.Equal("set-off", (await kit.Download(gallery.Slug, photo.MediaId, "web", token)).Reason);

            await kit.Update(command with { Downloads = command.Downloads! with { Enabled = false } });
            Assert.Equal("off", (await kit.Download(gallery.Slug, photo.MediaId, "web", token)).Reason);

            Assert.Single(world.Storage.DownloadLinks);
            Assert.Single(host.Context.ClientGalleryDownloads);
        }

        [Fact]
        public async Task A_limit_counts_each_photo_once_for_an_address_and_a_gift_adds_to_it()
        {
            var (gallery, a) = await kit.Published(d => d with { RequirePin = false, Limit = 2 });
            var set = gallery.Sets[0].Id;
            var b = await kit.AddReadyPhoto(gallery.Id, set, "b.jpg");
            var c = await kit.AddReadyPhoto(gallery.Id, set, "c.jpg");
            var d = await kit.AddReadyPhoto(gallery.Id, set, "d.jpg");
            var me = await kit.Me(gallery.Slug);

            // Counted by address, so one is needed first
            Assert.Equal("email", (await kit.Download(gallery.Slug, a.MediaId, token: me.Token)).Reason);
            var jo = (await kit.Register(gallery.Slug, "jo@example.com", token: me.Token)).Token;

            Assert.Equal(1, (await kit.Download(gallery.Slug, a.MediaId, token: jo)).Link!.Left);
            Assert.Equal(1, (await kit.Download(gallery.Slug, a.MediaId, "web", jo)).Link!.Left);
            Assert.Equal(0, (await kit.Download(gallery.Slug, b.MediaId, token: jo)).Link!.Left);

            var over = await kit.Download(gallery.Slug, c.MediaId, token: jo);
            Assert.Equal(("limit", null), (over.Reason, over.Link));
            // A photo already downloaded can be had again
            Assert.Equal(0, (await kit.Download(gallery.Slug, a.MediaId, token: jo)).Link!.Left);

            var told = (await kit.Me(gallery.Slug, jo)).Me!.Downloads;
            Assert.Equal((2, 2, 0), (told.Limit, told.Used, told.Left));

            // The same address on another device has the same count
            var phone = (await kit.Register(gallery.Slug, "jo@example.com", address: "198.51.100.4")).Token;
            Assert.Equal("limit", (await kit.Download(gallery.Slug, c.MediaId, token: phone)).Reason);

            var gift = await kit.Gift(gallery.Id, " Jo@Example.com ", 1, "Asked nicely");
            Assert.Equal(("jo@example.com", 1, "gift", "Asked nicely", 1), (gift.Email, gift.Count, gift.Source, gift.Note, gift.Left));
            Assert.Equal(0, (await kit.Download(gallery.Slug, c.MediaId, token: phone)).Link!.Left);
            Assert.Equal("limit", (await kit.Download(gallery.Slug, d.MediaId, token: jo)).Reason);

            // Taken back, what was downloaded stays downloaded and nothing more is allowed
            await kit.DeleteGrant(gallery.Id, gift.Id);
            Assert.Equal("limit", (await kit.Download(gallery.Slug, d.MediaId, token: jo)).Reason);
            Assert.NotNull((await kit.Download(gallery.Slug, c.MediaId, token: jo)).Link);

            // Someone else has their own
            var sam = (await kit.Register(gallery.Slug, "sam@example.com", address: "198.51.100.5")).Token;
            Assert.Equal(1, (await kit.Download(gallery.Slug, d.MediaId, token: sam)).Link!.Left);

            var listed = (await kit.VisitorList(gallery.Id)).Visitors.Single(v => v.Email == "jo@example.com");
            Assert.Equal((3, 2, 0, 0), (listed.Downloaded, listed.Limit, listed.Gifted, listed.Left));
        }

        [Fact]
        public async Task A_token_that_says_an_address_was_given_counts_for_nothing_without_the_row_to_back_it()
        {
            var (gallery, photo) = await kit.Published(d => d with { RequirePin = false, Limit = 2 });
            var jo = (await kit.Register(gallery.Slug, "jo@example.com")).Token;
            Assert.NotNull((await kit.Download(gallery.Slug, photo.MediaId, token: jo)).Link);

            // The photographer's records of the visitor are gone (say, erased on request)
            host.Context.ClientGalleryVisitors.RemoveRange(host.Context.ClientGalleryVisitors);
            await host.Context.SaveChangesAsync();

            Assert.Equal("email", (await kit.Download(gallery.Slug, photo.MediaId, token: jo)).Reason);
            Assert.Equal(["email"], (await kit.Me(gallery.Slug, jo)).Me!.Downloads.Needs);
        }

        // ---- The photographer's lists

        [Fact]
        public async Task Contacts_are_kept_by_address_one_each_and_up_to_two_hundred()
        {
            var gallery = await kit.Create();

            var jo = await kit.AddContact(gallery.Id, " Jo Smith ", " Jo@Example.COM ", " 555 0100 ", "Guest");
            var al = await kit.AddContact(gallery.Id, "Al Jones", "al@example.com");

            Assert.Equal(("Jo Smith", "jo@example.com", "555 0100", "guest"), (jo.Name, jo.Email, jo.Phone, jo.Role));
            Assert.Equal((null, "client"), (al.Phone, al.Role));
            Assert.Equal(["Al Jones", "Jo Smith"], (await kit.Contacts(gallery.Id)).Contacts.Select(c => c.Name));

            var twice = await Assert.ThrowsAsync<ConflictException>(() => kit.AddContact(gallery.Id, "Jo Again", "JO@example.com"));
            Assert.Equal("That email address is already on this gallery's contact list.", twice.Message);
            await Assert.ThrowsAsync<ConflictException>(() => kit.UpdateContact(gallery.Id, al.Id, "Al Jones", "jo@example.com"));

            var changed = await kit.UpdateContact(gallery.Id, al.Id, "Al J.", "Al.J@example.com", "555", "vendor");
            Assert.Equal(("Al J.", "al.j@example.com", "555", "vendor"), (changed.Name, changed.Email, changed.Phone, changed.Role));

            // The same address may be a contact of another gallery
            var second = await kit.Create("Jones Wedding");
            await kit.AddContact(second.Id, "Jo Smith", "jo@example.com");
            await Assert.ThrowsAsync<NotFoundException>(() => kit.UpdateContact(second.Id, jo.Id, "Jo", "jo@example.com"));
            await Assert.ThrowsAsync<NotFoundException>(() => kit.DeleteContact(second.Id, jo.Id));

            host.Context.ClientGalleryContacts.AddRange(Enumerable.Range(0, 198).Select(i => new ClientGalleryContact
            {
                ContactId = Guid.NewGuid(), GalleryId = gallery.Id, Name = $"Guest {i}", Email = $"guest{i}@example.com", Role = "guest",
            }));
            await host.Context.SaveChangesAsync();
            var full = await Assert.ThrowsAsync<ConflictException>(() => kit.AddContact(gallery.Id, "One More", "more@example.com"));
            Assert.Equal("A gallery can have up to 200 contacts. Remove one before adding another.", full.Message);

            // Removing one makes room, and the address can be added again
            Assert.True(await kit.DeleteContact(gallery.Id, jo.Id));
            Assert.Equal("jo@example.com", (await kit.AddContact(gallery.Id, "Jo Smith", "jo@example.com")).Email);
        }

        [Fact]
        public void A_contact_needs_a_name_a_real_address_and_a_role_we_know()
        {
            var validator = new CreateClientGalleryContactCommandValidator();
            var id = Guid.NewGuid();

            Assert.True(validator.Validate(new CreateClientGalleryContactCommand(id, "Jo", "jo@example.com", null, "vendor")).IsValid);
            Assert.Equal("Give the contact a name.", Assert.Single(validator.Validate(new CreateClientGalleryContactCommand(id, " ", "jo@example.com")).Errors).ErrorMessage);
            Assert.Equal(ClientGalleryEmailAddresses.Invalid, Assert.Single(validator.Validate(new CreateClientGalleryContactCommand(id, "Jo", "jo@")).Errors).ErrorMessage);
            Assert.Equal("Choose client, guest or vendor.", Assert.Single(validator.Validate(new CreateClientGalleryContactCommand(id, "Jo", "jo@example.com", null, "boss")).Errors).ErrorMessage);
            Assert.False(validator.Validate(new CreateClientGalleryContactCommand(id, "Jo", "jo@example.com", new string('5', 41))).IsValid);
            Assert.False(new UpdateClientGalleryContactCommandValidator().Validate(new UpdateClientGalleryContactCommand(id, id, new string('n', 161), "jo@example.com")).IsValid);

            var gift = new CreateClientGalleryGrantCommandValidator();
            Assert.True(gift.Validate(new CreateClientGalleryGrantCommand(id, "jo@example.com", 10000)).IsValid);
            Assert.Equal("Give between 1 and 10,000 downloads.", Assert.Single(gift.Validate(new CreateClientGalleryGrantCommand(id, "jo@example.com", 0)).Errors).ErrorMessage);
            Assert.False(gift.Validate(new CreateClientGalleryGrantCommand(id, "jo@example.com", 10001)).IsValid);
            Assert.False(gift.Validate(new CreateClientGalleryGrantCommand(id, "nobody", 1)).IsValid);
            Assert.False(gift.Validate(new CreateClientGalleryGrantCommand(id, "jo@example.com", 1, new string('n', 201))).IsValid);
        }

        [Fact]
        public async Task A_contact_shows_when_they_were_invited_proved_their_address_and_were_last_seen()
        {
            var (gallery, _) = await kit.Published(d => d with { RequirePin = false, ContactsOnly = true });
            var jo = await kit.AddContact(gallery.Id, "Jo Smith", "jo@example.com");
            var al = await kit.AddContact(gallery.Id, "Al Jones", "al@example.com");
            var invited = world.Clock.Now.AddDays(-2);
            host.Context.ClientGalleryEmails.AddRange(
                new ClientGalleryEmail { EmailId = Guid.NewGuid(), GalleryId = gallery.Id, Kind = "invitation", ToEmail = "jo@example.com", ContactId = jo.Id,
                    Subject = "Your photos", Status = "sent", SentAt = invited },
                new ClientGalleryEmail { EmailId = Guid.NewGuid(), GalleryId = gallery.Id, Kind = "invitation", ToEmail = "al@example.com", ContactId = al.Id,
                    Subject = "Your photos", Status = "scheduled", DueAt = world.Clock.Now.AddDays(1) });
            await host.Context.SaveChangesAsync();
            var me = await kit.Me(gallery.Slug);
            await kit.ContactCode(gallery.Slug, "jo@example.com", me.Token);
            await kit.ContactVerify(gallery.Slug, "jo@example.com", world.Email.LastCode, me.Token);

            var contacts = (await kit.Contacts(gallery.Id)).Contacts;

            Assert.Equal((invited, world.Clock.Now, world.Clock.Now), (contacts[1].InvitedAt, contacts[1].VerifiedAt, contacts[1].LastSeenAt));
            Assert.Equal((null, null, null), (contacts[0].InvitedAt, contacts[0].VerifiedAt, contacts[0].LastSeenAt));

            // Removing a contact cancels what was waiting to be sent to them, and nothing that was sent
            await kit.DeleteContact(gallery.Id, al.Id);
            await kit.DeleteContact(gallery.Id, jo.Id);
            Assert.Equal(["cancelled", "sent", "sent"], host.Context.ClientGalleryEmails.Select(e => e.Status).ToList().Order());
        }

        [Fact]
        public async Task The_visitor_list_is_everyone_who_gave_an_address_and_exports_as_a_file_a_spreadsheet_can_trust()
        {
            var (gallery, photo) = await kit.Published(NoPin);
            await kit.Me(gallery.Slug, address: "198.51.100.1");
            var jo = await kit.Register(gallery.Slug, "jo@example.com", "Jo \"JJ\" Smith, Jr", address: "198.51.100.2");
            await kit.Download(gallery.Slug, photo.MediaId, token: jo.Token);
            world.Clock.Now = world.Clock.Now.AddHours(1);
            await kit.Register(gallery.Slug, "eve@example.com", "=HYPERLINK(\"http://evil.example\")", address: "198.51.100.3");

            var visitors = (await kit.VisitorList(gallery.Id)).Visitors;

            Assert.Equal(["eve@example.com", "jo@example.com"], visitors.Select(v => v.Email));
            Assert.Equal((1, null, 0, null, false), (visitors[1].Downloaded, visitors[1].Limit, visitors[1].Gifted, visitors[1].Left, visitors[1].Contact));

            var file = await kit.VisitorExport(gallery.Id);

            Assert.Equal(($"{gallery.Slug}-visitors.csv", "text/csv; charset=utf-8"), (file.FileName, file.ContentType));
            Assert.Equal(new byte[] { 0xEF, 0xBB, 0xBF }, file.Content[..3]);
            var lines = Encoding.UTF8.GetString(file.Content[3..]).Split("\r\n");
            Assert.Equal("Email,Name,Contact,Registered,First seen,Last seen,Photos downloaded", lines[0]);
            Assert.Equal("eve@example.com,\"'=HYPERLINK(\"\"http://evil.example\"\")\",No,2026-12-04 16:00,2026-12-04 16:00,2026-12-04 16:00,0", lines[1]);
            Assert.Equal("jo@example.com,\"Jo \"\"JJ\"\" Smith, Jr\",No,2026-12-04 15:00,2026-12-04 15:00,2026-12-04 15:00,1", lines[2]);
            Assert.Equal(["", ""], [lines[3], string.Join("", lines[4..])]);
        }

        [Theory]
        [InlineData("=1+1", "'=1+1")]
        [InlineData("+1", "'+1")]
        [InlineData("-1", "'-1")]
        [InlineData("@SUM(A1)", "'@SUM(A1)")]
        [InlineData("\tx", "'\tx")]
        [InlineData("plain", "plain")]
        [InlineData("a,b", "\"a,b\"")]
        [InlineData("say \"hi\"", "\"say \"\"hi\"\"\"")]
        [InlineData("two\nlines", "\"two\nlines\"")]
        [InlineData(null, "")]
        public void A_cell_that_would_run_as_a_formula_is_written_as_text(string? value, string cell)
        {
            Assert.Equal(cell, GetClientGalleryVisitorsExportQueryHandler.Cell(value));
        }

        [Fact]
        public async Task Gifts_are_listed_newest_first_and_each_is_on_the_feed()
        {
            var (gallery, _) = await kit.Published(d => d with { RequirePin = false, Limit = 5 });

            var first = await kit.Gift(gallery.Id, "jo@example.com", 3);
            world.Clock.Now = world.Clock.Now.AddMinutes(1);
            var second = await kit.Gift(gallery.Id, "jo@example.com", 2, " For the album ");
            host.Context.ClientGalleryDownloadGrants.Single(g => g.GrantId == second.Id).CreatedAt = world.Clock.Now;
            host.Context.ClientGalleryDownloadGrants.Single(g => g.GrantId == first.Id).CreatedAt = world.Clock.Now.AddMinutes(-1);
            await host.Context.SaveChangesAsync();

            Assert.Equal((8, 10), (first.Left, second.Left));
            var grants = (await kit.Grants(gallery.Id)).Grants;
            Assert.Equal([second.Id, first.Id], grants.Select(g => g.Id));
            Assert.Equal("For the album", grants[0].Note);

            var feed = (await kit.Activity(gallery.Id)).Items;
            Assert.Equal(["gift", "gift"], feed.Select(i => i.Kind));
            Assert.Equal(2, feed[0].Detail!.Value.GetProperty("count").GetInt32());
            Assert.Equal("jo@example.com", feed[0].Email);

            Assert.True(await kit.DeleteGrant(gallery.Id, first.Id));
            Assert.Equal([second.Id], (await kit.Grants(gallery.Id)).Grants.Select(g => g.Id));
            await Assert.ThrowsAsync<NotFoundException>(() => kit.DeleteGrant(gallery.Id, first.Id));
        }

        [Fact]
        public async Task The_download_log_and_the_feed_are_read_a_page_at_a_time_newest_first()
        {
            var (gallery, photo) = await kit.Published(NoPin);
            for (var i = 0; i < 5; i++)
            {
                await kit.Download(gallery.Slug, photo.MediaId, i % 2 == 0 ? "original" : "web");
                await kit.Gift(gallery.Id, $"guest{i}@example.com", 1);
                world.Clock.Now = world.Clock.Now.AddMinutes(1);
            }

            var first = await kit.DownloadLog(gallery.Id, take: 2);
            var second = await kit.DownloadLog(gallery.Id, first.Next, 2);
            var last = await kit.DownloadLog(gallery.Id, second.Next, 2);

            Assert.Equal([2, 2, 1], new[] { first.Downloads.Count, second.Downloads.Count, last.Downloads.Count });
            Assert.Null(last.Next);
            var all = first.Downloads.Concat(second.Downloads).Concat(last.Downloads).ToList();
            Assert.Equal(all.OrderByDescending(d => d.At).Select(d => d.Id), all.Select(d => d.Id));
            Assert.Equal(5, all.Select(d => d.Id).Distinct().Count());
            Assert.Equal(("photo", "original", "DSC_0042.jpg", 1, 5000L), (all[0].Kind, all[0].Size, all[0].FileName, all[0].Photos, all[0].Bytes));
            Assert.Equal(first.Downloads[^1].Id, first.Next);

            // Fifty at a time when nothing is said; a cursor that is no cursor reads from the newest
            Assert.Equal(5, (await kit.DownloadLog(gallery.Id)).Downloads.Count);
            Assert.Equal(first.Downloads[0].Id, (await kit.DownloadLog(gallery.Id, "nonsense", 1)).Downloads.Single().Id);

            // The feed: five gifts and one line for the day's single photos
            var page = await kit.Activity(gallery.Id, take: 4);
            var rest = await kit.Activity(gallery.Id, page.Next, 200);
            Assert.Equal((4, 2, null), (page.Items.Count, rest.Items.Count, rest.Next));
            Assert.Equal("downloaded", rest.Items[^1].Kind);
            Assert.Equal("photo", rest.Items[^1].Detail!.Value.GetProperty("kind").GetString());

            var paging = new GetClientGalleryActivityQueryValidator();
            Assert.False(paging.Validate(new GetClientGalleryActivityQuery(gallery.Id, null, 0)).IsValid);
            Assert.False(paging.Validate(new GetClientGalleryActivityQuery(gallery.Id, null, 201)).IsValid);
            Assert.False(paging.Validate(new GetClientGalleryActivityQuery(gallery.Id, "-5")).IsValid);
            Assert.True(paging.Validate(new GetClientGalleryActivityQuery(gallery.Id, "12", 200)).IsValid);
            Assert.False(new GetClientGalleryDownloadsQueryValidator().Validate(new GetClientGalleryDownloadsQuery(gallery.Id, "x")).IsValid);
        }

        [Fact]
        public async Task The_numbers_are_given_for_each_day_asked_for_with_empty_days_as_zero()
        {
            var (gallery, photo) = await kit.Published(NoPin);
            var me = await kit.Me(gallery.Slug);
            await kit.Me(gallery.Slug, me.Token);
            await kit.Download(gallery.Slug, photo.MediaId, token: me.Token);
            world.Clock.Now = world.Clock.Now.AddDays(2);
            await kit.Me(gallery.Slug, me.Token);
            await kit.Register(gallery.Slug, "jo@example.com", token: me.Token);
            await kit.Download(gallery.Slug, photo.MediaId, token: me.Token);
            await kit.Download(gallery.Slug, photo.MediaId, "web", me.Token);

            var stats = await kit.Stats(gallery.Id, 4);

            Assert.Equal(
            [
                new ClientGalleryStatsDayModel(new DateOnly(2026, 12, 3), 0, 0, 0),
                new ClientGalleryStatsDayModel(new DateOnly(2026, 12, 4), 2, 1, 1),
                new ClientGalleryStatsDayModel(new DateOnly(2026, 12, 5), 0, 0, 0),
                new ClientGalleryStatsDayModel(new DateOnly(2026, 12, 6), 1, 1, 2),
            ], stats.Days);
            Assert.Equal(new ClientGalleryStatsTotalsModel(3, 2, 3, 1), stats.Totals);

            Assert.Equal(30, (await kit.Stats(gallery.Id)).Days.Count);
            Assert.Equal(new ClientGalleryStatsTotalsModel(1, 1, 2, 1), (await kit.Stats(gallery.Id, 1)).Totals);
            Assert.False(new GetClientGalleryStatsQueryValidator().Validate(new GetClientGalleryStatsQuery(gallery.Id, 0)).IsValid);
            Assert.False(new GetClientGalleryStatsQueryValidator().Validate(new GetClientGalleryStatsQuery(gallery.Id, 366)).IsValid);
        }

        // ---- One site never reaches another's

        [Fact]
        public async Task Another_tenant_can_reach_none_of_a_gallerys_people_or_records_through_any_admin_request()
        {
            var (gallery, photo) = await kit.Published(d => d with { RequirePin = false, Limit = 5 });
            var contact = await kit.AddContact(gallery.Id, "Jo Smith", "jo@example.com");
            var grant = await kit.Gift(gallery.Id, "jo@example.com", 2);
            var jo = await kit.Register(gallery.Slug, "jo@example.com", "Jo");
            await kit.Download(gallery.Slug, photo.MediaId, token: jo.Token);

            var other = GalleryKit.For(host, world, Other);

            var refused = new Func<Task>[]
            {
                () => other.Contacts(gallery.Id),
                () => other.AddContact(gallery.Id, "Theirs", "theirs@example.com"),
                () => other.UpdateContact(gallery.Id, contact.Id, "Taken over", "taken@example.com"),
                () => other.DeleteContact(gallery.Id, contact.Id),
                () => other.VisitorList(gallery.Id),
                () => other.VisitorExport(gallery.Id),
                () => other.Grants(gallery.Id),
                () => other.Gift(gallery.Id, "theirs@example.com", 100),
                () => other.DeleteGrant(gallery.Id, grant.Id),
                () => other.DownloadLog(gallery.Id),
                () => other.Activity(gallery.Id),
                () => other.Stats(gallery.Id),
            };
            foreach (var request in refused)
            {
                await Assert.ThrowsAsync<NotFoundException>(request);
            }

            // A gallery of their own doesn't let them name the first site's contact, gift or set either
            var theirs = await other.Create("Theirs");
            await Assert.ThrowsAsync<NotFoundException>(() => other.UpdateContact(theirs.Id, contact.Id, "Taken over", "taken@example.com"));
            await Assert.ThrowsAsync<NotFoundException>(() => other.DeleteContact(theirs.Id, contact.Id));
            await Assert.ThrowsAsync<NotFoundException>(() => other.DeleteGrant(theirs.Id, grant.Id));
            var command = await other.Current(theirs.Id);
            await Assert.ThrowsAsync<CustomValidationException>(() => other.Update(command with { Downloads = command.Downloads! with { SetsOff = [gallery.Sets[0].Id] } }));

            // And their own lists hold nothing of the first site's, even with the same address on both
            await other.AddContact(theirs.Id, "Jo Smith", "jo@example.com");
            Assert.Single((await other.Contacts(theirs.Id)).Contacts);
            Assert.Empty((await other.VisitorList(theirs.Id)).Visitors);
            Assert.Empty((await other.Grants(theirs.Id)).Grants);
            Assert.Empty((await other.DownloadLog(theirs.Id)).Downloads);
            Assert.Empty((await other.Activity(theirs.Id)).Items);
            Assert.Equal(new ClientGalleryStatsTotalsModel(0, 0, 0, 0), (await other.Stats(theirs.Id)).Totals);
            Assert.Equal(0, (await other.Mailer.QuotaAsync()).SentToday);

            // Nothing of the first site's changed
            var mine = Assert.Single((await kit.Contacts(gallery.Id)).Contacts);
            Assert.Equal((contact.Id, "Jo Smith", "jo@example.com"), (mine.Id, mine.Name, mine.Email));
            Assert.Equal(grant.Id, Assert.Single((await kit.Grants(gallery.Id)).Grants).Id);
            Assert.Single((await kit.VisitorList(gallery.Id)).Visitors);
            Assert.Single((await kit.DownloadLog(gallery.Id)).Downloads);
            Assert.True(host.Context.ClientGallerySets.Single(s => s.GalleryId == gallery.Id).CanDownload);
        }

        [Fact]
        public async Task Another_tenant_can_reach_nothing_of_a_gallery_through_any_of_the_visitors_requests()
        {
            var (gallery, photo) = await kit.Published(d => d with { ContactsOnly = true });
            await kit.AddContact(gallery.Id, "Jo Smith", "jo@example.com");
            var me = await kit.Me(gallery.Slug);
            await kit.ContactCode(gallery.Slug, "jo@example.com", me.Token);
            var code = world.Email.LastCode;
            var pin = gallery.Downloads.Pin!;
            var before = (host.Context.ClientGalleryVisitors.Count(), host.Context.ClientGalleryActivities.Count(), host.Context.ClientGalleryDailyStats.Single().Views);

            var other = GalleryKit.For(host, world, Other);

            var refused = new Func<Task>[]
            {
                () => other.Me(gallery.Slug, me.Token),
                () => other.Register(gallery.Slug, "jo@example.com", token: me.Token),
                () => other.ContactCode(gallery.Slug, "jo@example.com", me.Token),
                () => other.ContactVerify(gallery.Slug, "jo@example.com", code, me.Token),
                () => other.Pin(gallery.Slug, pin, me.Token),
                () => other.Download(gallery.Slug, photo.MediaId, token: me.Token),
            };
            foreach (var request in refused)
            {
                await Assert.ThrowsAsync<NotFoundException>(request);
            }

            // The same slug, PIN and contact on the other site: the first site's token, code and photo open nothing there
            var (theirs, theirPhoto) = await other.Published(d => d with { ContactsOnly = true, Pin = pin });
            await other.Update(await other.Current(theirs.Id) with { Slug = gallery.Slug });
            await other.AddContact(theirs.Id, "Jo Smith", "jo@example.com");

            var there = await other.Me(gallery.Slug, me.Token);
            Assert.NotNull(there.Token);
            Assert.NotEqual(world.Tokens.Read("test", me.Token)!.VisitorId, world.Tokens.Read("other", there.Token)!.VisitorId);
            Assert.False((await other.ContactVerify(gallery.Slug, "jo@example.com", code, me.Token)).Verified);
            Assert.False((await other.ContactVerify(gallery.Slug, "jo@example.com", code, there.Token)).Verified);
            await Assert.ThrowsAsync<NotFoundException>(() => other.Download(gallery.Slug, photo.MediaId, token: there.Token));

            // Proving everything on the first site proves nothing on the other
            var verified = await kit.ContactVerify(gallery.Slug, "jo@example.com", code, me.Token);
            var full = (await kit.Pin(gallery.Slug, pin, verified.Token)).Token;
            Assert.NotNull((await kit.Download(gallery.Slug, photo.MediaId, token: full)).Link);
            Assert.Equal("contact", (await other.Download(gallery.Slug, theirPhoto.MediaId, token: full)).Reason);
            Assert.Equal(["contact", "pin"], (await other.Me(gallery.Slug, full)).Me!.Downloads.Needs);

            // Each site's rows are its own
            Assert.Equal(before.Item1, host.Context.ClientGalleryVisitors.Count());
            Assert.Equal(before.Item3, host.Context.ClientGalleryDailyStats.Single().Views);
            Assert.All(host.Context.ClientGalleryVisitors.ToList(), v => Assert.Equal(gallery.Id, v.GalleryId));
            Assert.All(other.Context.ClientGalleryVisitors.ToList(), v => Assert.Equal(theirs.Id, v.GalleryId));
            Assert.All(other.Context.ClientGalleryDownloads.ToList(), d => Assert.Equal(theirs.Id, d.GalleryId));
            Assert.Empty(other.Context.ClientGalleryEmails);
        }

        [Fact]
        public async Task One_gallery_of_a_site_cant_be_used_to_reach_into_another_of_the_same_site()
        {
            var (first, photo) = await kit.Published(NoPin);
            var (second, _) = await kit.Published(NoPin, title: "Jones Wedding");
            var grant = await kit.Gift(first.Id, "jo@example.com", 1);
            var jo = await kit.Register(first.Slug, "jo@example.com");

            await Assert.ThrowsAsync<NotFoundException>(() => kit.DeleteGrant(second.Id, grant.Id));
            await Assert.ThrowsAsync<NotFoundException>(() => kit.Download(second.Slug, photo.MediaId, token: jo.Token));

            // A token of one gallery is no token in the other
            var there = await kit.Me(second.Slug, jo.Token);
            Assert.NotNull(there.Token);
            Assert.Null(there.Me!.Visitor.Email);
            Assert.Empty((await kit.VisitorList(second.Id)).Visitors);
        }

        // ---- Leaving

        [Fact]
        public async Task A_deleted_gallery_takes_its_people_and_records_with_it_and_leaves_every_other_gallerys()
        {
            var (gallery, photo) = await kit.Published(d => d with { RequirePin = false, ContactsOnly = false });
            var (kept, keptPhoto) = await kit.Published(NoPin, title: "Jones Wedding");
            var other = GalleryKit.For(host, world, Other);
            var (theirs, theirPhoto) = await other.Published(NoPin);

            foreach (var (k, g, p) in new[] { (kit, gallery, photo), (kit, kept, keptPhoto), (other, theirs, theirPhoto) })
            {
                var contact = await k.AddContact(g.Id, "Jo Smith", "jo@example.com");
                var gone = await k.AddContact(g.Id, "Removed", "removed@example.com");
                await k.DeleteContact(g.Id, gone.Id);
                var jo = await k.Register(g.Slug, "jo@example.com", "Jo");
                await k.Download(g.Slug, p.MediaId, token: jo.Token);
                await k.Gift(g.Id, "jo@example.com", 2);
                await k.Me(g.Slug, jo.Token);
                k.Context.ClientGalleryArchives.Add(new ClientGalleryArchive
                {
                    ArchiveId = Guid.NewGuid(), GalleryId = g.Id, Scope = "gallery", Size = "original", Status = "ready", FileName = "smith.zip",
                    ExpiresAt = world.Clock.Now.AddDays(7),
                });
                k.Context.ClientGalleryEmails.Add(new ClientGalleryEmail
                {
                    EmailId = Guid.NewGuid(), GalleryId = g.Id, Kind = "invitation", ToEmail = "jo@example.com", ContactId = contact.Id, Subject = "Your photos", Status = "sent",
                });
                await k.Context.SaveChangesAsync();
            }
            host.Context.ClientGalleryEmailTemplates.Add(new ClientGalleryEmailTemplate { Kind = "invitation", Subject = "Your photos", Message = "Here they are." });
            await host.Context.SaveChangesAsync();

            int[] Rows(ElysianContext context, Guid id) =>
            [
                context.ClientGalleryContacts.IgnoreQueryFilters().Count(r => r.GalleryId == id),
                context.ClientGalleryVisitors.IgnoreQueryFilters().Count(r => r.GalleryId == id),
                context.ClientGalleryDownloads.IgnoreQueryFilters().Count(r => r.GalleryId == id),
                context.ClientGalleryDownloadGrants.IgnoreQueryFilters().Count(r => r.GalleryId == id),
                context.ClientGalleryArchives.IgnoreQueryFilters().Count(r => r.GalleryId == id),
                context.ClientGalleryEmails.IgnoreQueryFilters().Count(r => r.GalleryId == id),
                context.ClientGalleryActivities.IgnoreQueryFilters().Count(r => r.GalleryId == id),
                context.ClientGalleryDailyStats.IgnoreQueryFilters().Count(r => r.GalleryId == id),
            ];
            var before = Rows(host.Context, gallery.Id);
            Assert.Equal([2, 1, 1, 1, 1, 1, 3, 1], before);

            // While the gallery is there, the job touches nothing
            var message = new ClientGalleryJobMessage("test", ClientGalleryJobNames.DeleteGallery, gallery.Id);
            Assert.Equal(RunClientGalleryJobCommandHandler.StillInUse, await kit.Run(message));
            Assert.Equal(before, Rows(host.Context, gallery.Id));

            // Nor does it when run for another site
            await kit.Delete(gallery.Id);
            await other.Run(message with { Tenant = "other" });
            Assert.Equal(before, Rows(host.Context, gallery.Id));

            await kit.Run(message);

            Assert.Equal([0, 0, 0, 0, 0, 0, 0, 0], Rows(host.Context, gallery.Id));
            Assert.Equal(before, Rows(host.Context, kept.Id));
            Assert.Equal(before, Rows(host.Context, theirs.Id));
            Assert.Single(host.Context.ClientGalleryEmailTemplates);

            // Run twice, as a queue may
            await kit.Run(message);
            Assert.Equal(before, Rows(host.Context, kept.Id));
        }

        [Fact]
        public async Task A_sites_export_holds_each_gallerys_contacts_registered_visitors_and_gifts_and_no_code_or_PIN()
        {
            var (gallery, _) = await kit.Published(accessCode: "ABC234");
            await kit.AddContact(gallery.Id, "Jo Smith", "jo@example.com", "555 0100", "guest");
            var entered = await kit.Enter(gallery.Slug, "ABC234", address: "198.51.100.7");
            await kit.Me(gallery.Slug, entered.Token, "198.51.100.7");
            await kit.Register(gallery.Slug, "sam@example.com", "Sam", (await kit.Enter(gallery.Slug, "ABC234")).Token);
            await kit.Gift(gallery.Id, "sam@example.com", 4, "Thanks");
            var other = GalleryKit.For(host, world, Other);
            var theirs = await other.Create("Theirs");
            await other.AddContact(theirs.Id, "Not Yours", "theirs@example.com");

            var export = await new ExportSiteQueryHandler(host.Context, host.TenantAccessor, world.Clock, null, world.Storage).Handle(new ExportSiteQuery(), default);

            var exported = Assert.Single(export.ClientGalleries!);
            Assert.Equal(new SiteExportClientGalleryContact("Jo Smith", "jo@example.com", "555 0100", "guest"), Assert.Single(exported.Contacts!));
            Assert.Equal(new SiteExportClientGalleryVisitor("sam@example.com", "Sam", world.Clock.Now, world.Clock.Now, world.Clock.Now), Assert.Single(exported.Visitors!));
            var gift = Assert.Single(exported.Gifts!);
            Assert.Equal(("sam@example.com", 4, "Thanks"), (gift.Email, gift.Count, gift.Note));

            var json = JsonSerializer.Serialize(export);
            Assert.DoesNotContain("ABC234", json);
            Assert.DoesNotContain($"\"{gallery.Downloads.Pin}\"", json);
            Assert.DoesNotContain("theirs@example.com", json);
            Assert.DoesNotContain("198.51.100.7", json);
        }

        [Fact]
        public void Every_delivery_table_is_kept_to_its_own_site_by_the_database()
        {
            string[] tables =
            [
                "ClientGalleryContact", "ClientGalleryVisitor", "ClientGalleryDownload", "ClientGalleryDownloadGrant", "ClientGalleryArchive",
                "ClientGalleryEmail", "ClientGalleryEmailTemplate", "ClientGalleryActivity", "ClientGalleryDailyStat",
                "ClientGalleryFavoriteList", "ClientGalleryFavorite", "ClientGalleryComment", "ClientGalleryPreset", "ClientGalleryFolder", "ClientGalleryWatermark",
            ];
            Assert.All(tables, table => Assert.Contains(table, RowLevelSecurity.ProtectedTables));

            // And none can be added later without it: every client-gallery table the model has is on the list
            var mapped = host.Context.Model.GetEntityTypes().Select(e => e.GetTableName()).Where(t => t != null && t.StartsWith("ClientGallery")).Distinct().ToList();
            Assert.Equal(18, mapped.Count);
            Assert.All(mapped, table => Assert.Contains(table, RowLevelSecurity.ProtectedTables));
            Assert.All(host.Context.Model.GetEntityTypes().Where(e => e.GetTableName()!.StartsWith("ClientGallery")),
                entity => Assert.NotNull(entity.FindProperty("TenantId")));
        }
    }
}
