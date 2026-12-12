using System.Text;
using System.Text.Json;
using Elysian.Application.Exceptions;
using Elysian.Application.Features.ClientGalleries;
using Elysian.Application.Features.ClientGalleries.Commands;
using Elysian.Application.Features.ClientGalleries.Models;
using Elysian.Application.Features.Sites;
using Elysian.Domain.Constants;
using Elysian.Domain.Data;
using Elysian.Infrastructure.Context;
using Microsoft.EntityFrameworkCore;

namespace Elysian.Tests.ClientGalleries
{
    /// <summary>
    /// Favorites and comments as a visitor and a photographer meet them: the heart, lists, notes, sending a
    /// list and what that locks, a conversation about a photo, and what the admin app reads. And that none of
    /// it reaches another visitor, another gallery or another site.
    /// </summary>
    public sealed class ClientGalleryProofingTests : IDisposable
    {
        private static readonly ElysianTenantInfo Other = new() { Id = "tenant-2", Identifier = "other", Name = "Other Site" };

        private readonly GalleryWorld world = new();
        private readonly TestHost host;
        private readonly GalleryKit kit;

        public ClientGalleryProofingTests()
        {
            // Rows are stamped by the test's clock, so "fifteen minutes after it was written" can be reached
            host = new TestHost(clock: world.Clock);
            kit = GalleryKit.For(host, world);
        }

        public void Dispose() => host.Dispose();

        /// <summary>A published gallery with favorites and comments on, and as many ready photos as asked for</summary>
        private async Task<(ClientGalleryDetailModel Gallery, List<Guid> Photos)> Proofed(int photos = 3, Func<ClientGalleryFavorites, ClientGalleryFavorites>? favorites = null,
            GalleryKit? on = null, string title = "Smith Wedding")
        {
            on ??= kit;
            var (gallery, photo) = await on.Published(title: title);
            var ids = new List<Guid> { photo.MediaId };
            for (var i = 1; i < photos; i++)
            {
                ids.Add((await on.AddReadyPhoto(gallery.Id, gallery.Sets[0].Id, $"DSC_{i:0000}.jpg")).MediaId);
            }
            gallery = await on.SetFavorites(gallery.Id, favorites);
            return (gallery, ids);
        }

        private async Task<string> Visitor(string slug, string email = "jo@example.com", string? name = "Jo", GalleryKit? on = null) =>
            (await (on ?? kit).Register(slug, email, name)).Token!;

        private List<ClientGalleryActivity> Activity(string kind) => [.. host.Context.ClientGalleryActivities.Where(a => a.Kind == kind).OrderBy(a => a.ActivityId)];

        private async Task Minutes(int minutes) => world.Clock.Now = await Task.FromResult(world.Clock.Now.AddMinutes(minutes));

        // ---- The settings

        [Fact]
        public async Task A_new_gallery_has_favorites_on_and_comments_off_and_a_save_without_them_changes_nothing()
        {
            var gallery = await kit.Create();
            Assert.Equal(ClientGalleryFavorites.ForNewGallery, gallery.Favorites);
            Assert.True(gallery.Favorites.Enabled);
            Assert.False(gallery.Favorites.Comments);

            var row = host.Context.ClientGalleries.Single();
            var before = (row.HeadVersion, row.AccessVersion, row.ContentVersion);
            var set = new ClientGalleryFavorites { Enabled = true, Comments = true, ContactsOnly = true, MaxPerList = 30, MaxLists = 2, Notes = false, LockOnSubmit = false };

            var saved = await kit.Update(await kit.Current(gallery.Id) with { Favorites = set });
            Assert.Equal(set, saved.Favorites);
            Assert.Equal(set, (await kit.Get(gallery.Id)).Favorites);

            // Nothing the edge draws and nobody's token: no version moves
            Assert.Equal(before, (row.HeadVersion, row.AccessVersion, row.ContentVersion));

            // An admin app from before favorites sends none
            var older = await kit.Update(await kit.Current(gallery.Id) with { Title = "Renamed", Favorites = null });
            Assert.Equal(set, older.Favorites);

            var refused = await Assert.ThrowsAsync<CustomValidationException>(async () =>
            {
                var command = await kit.Current(gallery.Id) with { Favorites = set with { MaxLists = 11 } };
                var result = new UpdateClientGalleryCommandValidator().Validate(command);
                throw new CustomValidationException(result.Errors);
            });
            Assert.Equal(ClientGalleryFavoriteRules.MaxLists, refused.Errors.Single().Value.Single());
        }

        [Fact]
        public async Task The_page_is_told_whether_there_are_favorites_and_what_the_visitor_still_has_to_do()
        {
            var (gallery, _) = await Proofed(1, f => f with { Comments = false });

            var stranger = await kit.Me(gallery.Slug);
            Assert.Equal(new ClientGalleryMyProofingModel(true, false, ["email"]), stranger.Me!.Proofing, Same);

            var known = await kit.Me(gallery.Slug, await Visitor(gallery.Slug));
            Assert.Equal(new ClientGalleryMyProofingModel(true, false, []), known.Me!.Proofing, Same);

            await kit.SetFavorites(gallery.Id, f => f with { ContactsOnly = true });
            Assert.Equal(["contact", "email"], (await kit.Me(gallery.Slug)).Me!.Proofing.Needs);

            await kit.SetFavorites(gallery.Id, _ => new ClientGalleryFavorites());
            Assert.Equal(new ClientGalleryMyProofingModel(false, false, []), (await kit.Me(gallery.Slug)).Me!.Proofing, Same);
        }

        private static bool Same(ClientGalleryMyProofingModel a, ClientGalleryMyProofingModel b) =>
            a.Favorites == b.Favorites && a.Comments == b.Comments && a.Needs.SequenceEqual(b.Needs);

        // ---- The heart

        [Fact]
        public async Task The_first_heart_makes_the_visitors_first_list_and_tells_the_photographer_once()
        {
            var (gallery, photos) = await Proofed();
            var jo = await Visitor(gallery.Slug);

            // Nothing yet
            var none = await kit.Favorites(gallery.Slug, jo);
            Assert.Empty(none.Favorites!.Lists);
            Assert.Equal((2000, 5, true, true), (none.Favorites.MaxPerList, none.Favorites.MaxLists, none.Favorites.Notes, none.Favorites.LockOnSubmit));

            var first = await kit.Favorite(gallery.Slug, jo, add: [photos[0]]);

            Assert.Null(first.Reason);
            Assert.Empty(first.Skipped!);
            Assert.Equal(("My favorites", true, 1, 1, false), (first.List!.Name, first.List.IsDefault, first.List.Version, first.List.Count, first.List.Locked));
            Assert.Null(first.List.Photos);
            var line = Assert.Single(Activity("favorited"));
            Assert.Equal(("jo@example.com", """{"list":"My favorites"}"""), (line.Email, line.Detail));

            // More hearts go to the same list, and say nothing more
            var second = await kit.Favorite(gallery.Slug, jo, add: [photos[1], photos[2]]);
            Assert.Equal((first.List.Id, 2, 3), (second.List!.Id, second.List.Version, second.List.Count));
            Assert.Single(Activity("favorited"));
            Assert.Single(host.Context.ClientGalleryFavoriteLists);

            var taken = await kit.Favorite(gallery.Slug, jo, remove: [photos[1]]);
            Assert.Equal((3, 2), (taken.List!.Version, taken.List.Count));

            var read = await kit.Favorites(gallery.Slug, jo);
            var list = Assert.Single(read.Favorites!.Lists);
            Assert.Equal([photos[0], photos[2]], list.Photos);
            Assert.Empty(list.Notes!);
            Assert.Equal((first.List.Id, 3, 2, true), (list.Id, list.Version, list.Count, list.IsDefault));
        }

        [Fact]
        public async Task The_same_change_sent_twice_gives_the_same_list_and_does_not_move_its_version()
        {
            var (gallery, photos) = await Proofed();
            var jo = await Visitor(gallery.Slug);
            var once = await kit.Favorite(gallery.Slug, jo, add: [photos[0], photos[1]], remove: [photos[2]]);

            var twice = await kit.Favorite(gallery.Slug, jo, once.List!.Id, add: [photos[0], photos[1]], remove: [photos[2]]);
            var again = await kit.Favorite(gallery.Slug, jo, add: [photos[1], photos[1]]);

            Assert.Equal(once.List, twice.List);
            Assert.Equal(once.List, again.List);
            Assert.Equal((1, 2), (twice.List!.Version, twice.List.Count));
            Assert.Equal(2, host.Context.ClientGalleryFavorites.Count());
            Assert.Single(Activity("favorited"));

            // Taking out what is not there, with no list at all, makes no list
            var sam = await Visitor(gallery.Slug, "sam@example.com", "Sam");
            var nothing = await kit.Favorite(gallery.Slug, sam, remove: [photos[0]]);
            Assert.Null(nothing.List);
            Assert.Null(nothing.Reason);
            Assert.Single(host.Context.ClientGalleryFavoriteLists);
        }

        [Fact]
        public async Task An_id_that_is_not_a_photo_the_visitor_is_listed_is_skipped_whatever_it_is()
        {
            var (gallery, photos) = await Proofed();
            var (elsewhere, theirs) = await Proofed(1, title: "Jones Wedding");
            var hidden = host.Context.ClientGalleryMedia.Single(m => m.MediaId == photos[1]);
            hidden.IsHidden = true;
            var privately = host.Context.ClientGalleryMedia.Single(m => m.MediaId == photos[2]);
            privately.IsClientPrivate = true;
            await host.Context.SaveChangesAsync();
            var unknown = Guid.NewGuid();
            var jo = await Visitor(gallery.Slug);

            var changed = await kit.Favorite(gallery.Slug, jo, add: [photos[0], photos[1], photos[2], theirs[0], unknown]);

            // Hidden, the photographer's own, another gallery's and one that never existed: one answer for all
            Assert.Equal([photos[1], photos[2], theirs[0], unknown], changed.Skipped);
            Assert.Equal(1, changed.List!.Count);
            Assert.Equal(photos[0], host.Context.ClientGalleryFavorites.Single().MediaId);

            // Nothing but skipped ids: the list is as it was
            var none = await kit.Favorite(gallery.Slug, jo, add: [unknown]);
            Assert.Equal(([unknown], 1, 1), (none.Skipped!.ToArray(), none.List!.Version, none.List.Count), Skips);
        }

        private static bool Skips((Guid[], int, int) a, (Guid[], int, int) b) => a.Item1.SequenceEqual(b.Item1) && a.Item2 == b.Item2 && a.Item3 == b.Item3;

        [Fact]
        public async Task Favoriting_changes_nothing_that_every_visitor_shares()
        {
            var (gallery, photos) = await Proofed();
            var jo = await Visitor(gallery.Slug);
            var row = host.Context.ClientGalleries.Single();
            var versions = (row.ContentVersion, row.HeadVersion, row.AccessVersion);
            var media = await kit.Media(gallery.Slug, jo);
            var mediaJson = JsonSerializer.Serialize(media.List);
            var headJson = JsonSerializer.Serialize(await kit.Head(gallery.Slug));
            var edge = world.Edge.Values[$"gallery:test:{gallery.Slug}"];
            var queued = world.Queue.Sent.Count;

            var list = (await kit.Favorite(gallery.Slug, jo, add: photos)).List!;
            await kit.Note(gallery.Slug, jo, list.Id, photos[0], "Brighten this one");
            await kit.Comment(gallery.Slug, jo, photos[0], "Can you remove the sign?");
            await kit.Submit(gallery.Slug, jo, list.Id, "These please");

            // GET media and GET head, byte for byte, and the same ETag
            var after = await kit.Media(gallery.Slug, jo);
            Assert.Equal(media.ETag, after.ETag);
            Assert.Equal(mediaJson, JsonSerializer.Serialize(after.List));
            Assert.True((await kit.Media(gallery.Slug, jo, media.ETag)).NotModified);
            Assert.Equal(headJson, JsonSerializer.Serialize(await kit.Head(gallery.Slug)));
            Assert.Equal(edge, world.Edge.Values[$"gallery:test:{gallery.Slug}"]);
            Assert.Equal(versions, (row.ContentVersion, row.HeadVersion, row.AccessVersion));
            Assert.Equal(queued, world.Queue.Sent.Count);
            Assert.Empty(world.Purger.Purged);
            Assert.DoesNotContain("favorite", mediaJson, StringComparison.OrdinalIgnoreCase);
        }

        [Fact]
        public async Task A_change_that_does_not_fit_under_the_maximum_changes_nothing()
        {
            var (gallery, photos) = await Proofed(4, f => f with { MaxPerList = 2 });
            var jo = await Visitor(gallery.Slug);
            Assert.Equal(2, (await kit.Favorites(gallery.Slug, jo)).Favorites!.MaxPerList);

            // Three into a list of two, as its very first photos: no list is left behind either
            var tooMany = await kit.Favorite(gallery.Slug, jo, add: [photos[0], photos[1], photos[2]]);
            Assert.Equal(("full", 2), (tooMany.Reason, tooMany.Max));
            Assert.Null(tooMany.List);
            Assert.Empty(host.Context.ClientGalleryFavoriteLists);
            Assert.Empty(host.Context.ClientGalleryFavorites);
            Assert.Empty(Activity("favorited"));

            var two = await kit.Favorite(gallery.Slug, jo, add: [photos[0], photos[1]]);
            Assert.Equal(2, two.List!.Count);

            // One more: none of the batch is kept, the remove in it included
            var over = await kit.Favorite(gallery.Slug, jo, add: [photos[2], photos[3]], remove: [photos[0]]);
            Assert.Equal(("full", 2), (over.Reason, over.Max));
            Assert.Equal([photos[0], photos[1]], host.Context.ClientGalleryFavorites.OrderBy(f => f.FavoriteId).Select(f => f.MediaId));
            Assert.Equal(1, host.Context.ClientGalleryFavoriteLists.Single().Version);

            // A swap fits: removes are counted first
            var swap = await kit.Favorite(gallery.Slug, jo, add: [photos[2]], remove: [photos[0]]);
            Assert.Null(swap.Reason);
            Assert.Equal((2, 2), (swap.List!.Count, swap.List.Version));

            // What is already there is not counted twice, and a skipped id takes no room
            var same = await kit.Favorite(gallery.Slug, jo, add: [photos[1], photos[2], Guid.NewGuid()]);
            Assert.Null(same.Reason);
            Assert.Equal(2, same.List!.Count);

            // A hidden photo's favorite takes no room while it is hidden
            host.Context.ClientGalleryMedia.Single(m => m.MediaId == photos[1]).IsHidden = true;
            await host.Context.SaveChangesAsync();
            var room = await kit.Favorite(gallery.Slug, jo, add: [photos[3]]);
            Assert.Null(room.Reason);
            Assert.Equal(2, room.List!.Count);
        }

        [Fact]
        public async Task More_ids_than_the_host_takes_at_once_are_refused_before_anything_is_read()
        {
            var (gallery, _) = await Proofed(1);
            var jo = await Visitor(gallery.Slug);
            world.Settings.MaxFavoriteBatch = 3;

            var refused = await Assert.ThrowsAsync<CustomValidationException>(() =>
                kit.Favorite(gallery.Slug, jo, add: [Guid.NewGuid(), Guid.NewGuid()], remove: [Guid.NewGuid(), Guid.NewGuid()]));

            Assert.Equal("That is too many photos at once. Please try again with fewer.", refused.Errors.Single().Value.Single());
            Assert.Null((await kit.Favorite(gallery.Slug, jo, add: [Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid()])).Reason);
        }

        // ---- Who may

        [Fact]
        public async Task Favorites_need_an_email_address_and_never_the_PIN()
        {
            var (gallery, photos) = await Proofed();
            var anonymous = (await kit.Me(gallery.Slug)).Token;

            Assert.Equal("email", (await kit.Favorites(gallery.Slug, anonymous)).Reason);
            Assert.Equal("email", (await kit.Favorites(gallery.Slug)).Reason);
            Assert.Equal("email", (await kit.Favorite(gallery.Slug, anonymous, add: [photos[0]])).Reason);
            Assert.Equal("email", (await kit.Favorite(gallery.Slug, "not-a-token", add: [photos[0]])).Reason);
            Assert.Equal("email", (await kit.NewList(gallery.Slug, anonymous, "Album")).Reason);
            Assert.Equal("email", (await kit.Comments(gallery.Slug, anonymous)).Reason);
            Assert.Equal("email", (await kit.Comment(gallery.Slug, anonymous, photos[0], "Hello")).Reason);
            Assert.Empty(host.Context.ClientGalleryFavoriteLists);

            // The PIN is still to type (downloads), and favorites don't ask for it
            var jo = await Visitor(gallery.Slug);
            Assert.Contains("pin", (await kit.Me(gallery.Slug, jo)).Me!.Downloads.Needs);
            Assert.Null((await kit.Favorite(gallery.Slug, jo, add: [photos[0]])).Reason);

            // A token whose row has gone proves no address any more
            host.Context.ClientGalleryVisitors.RemoveRange(host.Context.ClientGalleryVisitors);
            await host.Context.SaveChangesAsync();
            Assert.Equal("email", (await kit.Favorites(gallery.Slug, jo)).Reason);
            Assert.Equal("email", (await kit.Favorite(gallery.Slug, jo, add: [photos[1]])).Reason);
        }

        [Fact]
        public async Task The_gallerys_own_gates_come_first()
        {
            var (gallery, photos) = await Proofed();
            var jo = await Visitor(gallery.Slug);
            var list = (await kit.Favorite(gallery.Slug, jo, add: [photos[0]])).List!;
            var comment = (await kit.Comment(gallery.Slug, jo, photos[0], "Hello")).Comment!;

            // An access code set afterwards signs everyone out
            await kit.Update(await kit.Current(gallery.Id) with { AccessCode = "ABC234" });

            var answers = new (string? Reason, IReadOnlyList<string>? Requires)[]
            {
                Of(await kit.Favorites(gallery.Slug, jo)),
                Of(await kit.Favorite(gallery.Slug, jo, add: [photos[1]])),
                Of(await kit.Note(gallery.Slug, jo, list.Id, photos[0], "x")),
                Of(await kit.NewList(gallery.Slug, jo, "Album")),
                Of(await kit.RenameList(gallery.Slug, jo, list.Id, "Album")),
                Of(await kit.RemoveList(gallery.Slug, jo, list.Id)),
                Of(await kit.Submit(gallery.Slug, jo, list.Id)),
                Of(await kit.Comments(gallery.Slug, jo)),
                Of(await kit.Comment(gallery.Slug, jo, photos[0], "Again")),
                Of(await kit.EditComment(gallery.Slug, jo, comment.Id, "Changed")),
                Of(await kit.RemoveComment(gallery.Slug, jo, comment.Id)),
            };

            // 401 for the host: the gate to pass, and no reason
            Assert.All(answers, answer =>
            {
                Assert.Null(answer.Reason);
                Assert.Equal(["code"], answer.Requires);
            });
            Assert.Equal(1, host.Context.ClientGalleryFavorites.Count());
            Assert.Equal("Hello", host.Context.ClientGalleryComments.Single().Text);

            static (string?, IReadOnlyList<string>?) Of(object result) => result switch
            {
                ClientGalleryFavoritesResult r => (r.Reason, r.Requires),
                ClientGalleryFavoriteChangeResult r => (r.Reason, r.Requires),
                ClientGalleryFavoriteNoteResult r => (r.Reason, r.Requires),
                ClientGalleryFavoriteListResult r => (r.Reason, r.Requires),
                ClientGalleryProofingDoneResult r => (r.Reason, r.Requires),
                ClientGalleryCommentsResult r => (r.Reason, r.Requires),
                ClientGalleryCommentResult r => (r.Reason, r.Requires),
                _ => throw new InvalidOperationException(),
            };
        }

        [Fact]
        public async Task A_gallery_that_is_not_published_answers_as_it_does_everywhere_and_keeps_its_lists()
        {
            var (gallery, photos) = await Proofed();
            var jo = await Visitor(gallery.Slug);
            var list = (await kit.Favorite(gallery.Slug, jo, add: [photos[0]])).List!;

            await kit.SetStatus(gallery.Id, "archived");

            await Assert.ThrowsAsync<GoneException>(() => kit.Favorites(gallery.Slug, jo));
            await Assert.ThrowsAsync<GoneException>(() => kit.Favorite(gallery.Slug, jo, add: [photos[1]]));
            await Assert.ThrowsAsync<GoneException>(() => kit.Submit(gallery.Slug, jo, list.Id));
            await Assert.ThrowsAsync<GoneException>(() => kit.Comments(gallery.Slug, jo));
            await Assert.ThrowsAsync<GoneException>(() => kit.Comment(gallery.Slug, jo, photos[0], "Hello"));
            await Assert.ThrowsAsync<NotFoundException>(() => kit.Favorites("no-such-gallery", jo));

            // The photographer still reads the lists, and they are there when it is published again
            Assert.Single((await kit.Lists(gallery.Id)).Lists);
            await kit.SetStatus(gallery.Id, "published");
            Assert.Equal(1, Assert.Single((await kit.Favorites(gallery.Slug, jo)).Favorites!.Lists).Count);

            var draft = await kit.Create("Draft");
            await Assert.ThrowsAsync<NotFoundException>(() => kit.Favorites(draft.Slug, jo));
        }

        [Fact]
        public async Task Switched_off_the_requests_say_so_and_what_was_chosen_is_kept()
        {
            var (gallery, photos) = await Proofed();
            var jo = await Visitor(gallery.Slug);
            var list = (await kit.Favorite(gallery.Slug, jo, add: [photos[0]])).List!;
            await kit.Comment(gallery.Slug, jo, photos[0], "Hello");

            await kit.SetFavorites(gallery.Id, f => f with { Enabled = false });
            Assert.Equal("off", (await kit.Favorites(gallery.Slug, jo)).Reason);
            Assert.Equal("off", (await kit.Favorite(gallery.Slug, jo, add: [photos[1]])).Reason);
            Assert.Equal("off", (await kit.Submit(gallery.Slug, jo, list.Id)).Reason);
            Assert.Single((await kit.Comments(gallery.Slug, jo)).Comments!);

            await kit.SetFavorites(gallery.Id, f => f with { Comments = false });
            Assert.Equal("off", (await kit.Comments(gallery.Slug, jo)).Reason);
            Assert.Equal("off", (await kit.Comment(gallery.Slug, jo, photos[0], "Again")).Reason);
            Assert.Equal(1, (await kit.Favorites(gallery.Slug, jo)).Favorites!.Lists.Single().Count);

            // Off answers even someone with no address: nothing to ask them for
            Assert.Equal("off", (await kit.Comments(gallery.Slug)).Reason);
        }

        [Fact]
        public async Task Where_only_contacts_may_a_stranger_is_told_so_and_a_contact_taken_off_the_list_is_too()
        {
            var (gallery, photos) = await Proofed(favorites: f => f with { ContactsOnly = true });
            var contact = await kit.AddContact(gallery.Id, "Jo Smith", "jo@example.com");
            var stranger = await Visitor(gallery.Slug, "sam@example.com", "Sam");

            Assert.Equal("contact", (await kit.Favorite(gallery.Slug, stranger, add: [photos[0]])).Reason);
            Assert.Equal("contact", (await kit.Favorites(gallery.Slug, stranger)).Reason);
            Assert.Equal("contact", (await kit.Comment(gallery.Slug, stranger, photos[0], "Hello")).Reason);

            // Typing a contact's address proves nothing; the emailed code does
            var typed = await Visitor(gallery.Slug, "jo@example.com");
            Assert.Equal("contact", (await kit.Favorite(gallery.Slug, typed, add: [photos[0]])).Reason);
            await kit.ContactCode(gallery.Slug, "jo@example.com", typed);
            var proven = (await kit.ContactVerify(gallery.Slug, "jo@example.com", world.Email.LastCode, typed)).Token;

            Assert.Null((await kit.Favorite(gallery.Slug, proven, add: [photos[0]])).Reason);
            Assert.Empty((await kit.Me(gallery.Slug, proven)).Me!.Proofing.Needs);

            await kit.DeleteContact(gallery.Id, contact.Id);
            Assert.Equal("contact", (await kit.Favorite(gallery.Slug, proven, add: [photos[1]])).Reason);
            Assert.Equal("contact", (await kit.Favorites(gallery.Slug, proven)).Reason);
            Assert.Equal(["contact"], (await kit.Me(gallery.Slug, proven)).Me!.Proofing.Needs);
        }

        // ---- Lists

        [Fact]
        public async Task A_visitor_keeps_several_lists_up_to_the_gallerys_maximum()
        {
            var (gallery, photos) = await Proofed(favorites: f => f with { MaxLists = 3 });
            var jo = await Visitor(gallery.Slug);

            var album = await kit.NewList(gallery.Slug, jo, "  Album ");
            Assert.Equal(("Album", true, 0, 0), (album.List!.Name, album.List.IsDefault, album.List.Version, album.List.Count));
            await Minutes(1);
            var prints = (await kit.NewList(gallery.Slug, jo, "Prints")).List!;
            Assert.False(prints.IsDefault);
            await Minutes(1);
            var third = (await kit.NewList(gallery.Slug, jo, "Album")).List!;
            Assert.NotEqual(album.List.Id, third.Id);

            Assert.Equal("lists", (await kit.NewList(gallery.Slug, jo, "One more")).Reason);
            Assert.Equal(3, host.Context.ClientGalleryFavoriteLists.Count());

            // A heart with no list named goes to the first; with one named, to that one
            await kit.Favorite(gallery.Slug, jo, add: [photos[0]]);
            await kit.Favorite(gallery.Slug, jo, prints.Id, add: [photos[0], photos[1]]);
            var read = (await kit.Favorites(gallery.Slug, jo)).Favorites!;
            Assert.Equal(["Album", "Prints", "Album"], read.Lists.Select(l => l.Name));
            Assert.Equal([1, 2, 0], read.Lists.Select(l => l.Count));
            Assert.Equal(3, read.MaxLists);

            // Making a list is not a first heart
            Assert.Single(Activity("favorited"), a => a.Detail == """{"list":"Album"}""");
            Assert.Single(Activity("favorited"), a => a.Detail == """{"list":"Prints"}""");

            var renamed = await kit.RenameList(gallery.Slug, jo, prints.Id, "Prints for mum");
            Assert.Equal(("Prints for mum", 1, 2), (renamed.List!.Name, renamed.List.Version, renamed.List.Count));

            // Deleting one takes its favorites and makes room for another
            Assert.True((await kit.RemoveList(gallery.Slug, jo, prints.Id)).Success);
            Assert.Equal(photos[0], host.Context.ClientGalleryFavorites.Single().MediaId);
            Assert.Equal(2, (await kit.Favorites(gallery.Slug, jo)).Favorites!.Lists.Count);
            await Assert.ThrowsAsync<NotFoundException>(() => kit.RemoveList(gallery.Slug, jo, prints.Id));
            await Assert.ThrowsAsync<NotFoundException>(() => kit.Favorite(gallery.Slug, jo, prints.Id, add: [photos[0]]));
            Assert.Null((await kit.NewList(gallery.Slug, jo, "One more")).Reason);
        }

        [Fact]
        public async Task The_first_heart_counts_as_a_list_and_the_one_after_a_deleted_first_list_starts_another()
        {
            var (gallery, photos) = await Proofed(favorites: f => f with { MaxLists = 1 });
            var jo = await Visitor(gallery.Slug);
            var first = (await kit.Favorite(gallery.Slug, jo, add: [photos[0]])).List!;
            Assert.Equal("lists", (await kit.NewList(gallery.Slug, jo, "Album")).Reason);

            await kit.RemoveList(gallery.Slug, jo, first.Id);
            var next = (await kit.Favorite(gallery.Slug, jo, add: [photos[1]])).List!;

            Assert.NotEqual(first.Id, next.Id);
            Assert.Equal(("My favorites", true, 1), (next.Name, next.IsDefault, next.Count));
            Assert.Equal(2, Activity("favorited").Count);
        }

        // ---- Notes

        [Fact]
        public async Task A_note_is_kept_as_typed_on_a_favorite_and_goes_with_it()
        {
            var (gallery, photos) = await Proofed();
            var jo = await Visitor(gallery.Slug);
            var list = (await kit.Favorite(gallery.Slug, jo, add: [photos[0], photos[1]])).List!;
            const string typed = "<b>Brighten</b> this one & crop \"tight\"";

            var saved = await kit.Note(gallery.Slug, jo, list.Id, photos[0], $"  {typed} ");

            Assert.Equal((true, typed), (saved.Saved, saved.Note));
            var read = (await kit.Favorites(gallery.Slug, jo)).Favorites!.Lists.Single();
            Assert.Equal(new KeyValuePair<Guid, string>(photos[0], typed), Assert.Single(read.Notes!));
            // The photos are the same: the version has not moved
            Assert.Equal(1, read.Version);

            // Not a favorite of this list, and not a photo at all
            await Assert.ThrowsAsync<NotFoundException>(() => kit.Note(gallery.Slug, jo, list.Id, photos[2], "x"));
            await Assert.ThrowsAsync<NotFoundException>(() => kit.Note(gallery.Slug, jo, list.Id, Guid.NewGuid(), "x"));
            await Assert.ThrowsAsync<NotFoundException>(() => kit.Note(gallery.Slug, jo, Guid.NewGuid(), photos[0], "x"));

            Assert.Equal((true, null), ((await kit.Note(gallery.Slug, jo, list.Id, photos[0], "  ")).Saved, host.Context.ClientGalleryFavorites.First().Note));

            await kit.Note(gallery.Slug, jo, list.Id, photos[1], "Black and white");
            await kit.Favorite(gallery.Slug, jo, remove: [photos[1]]);
            await kit.Favorite(gallery.Slug, jo, add: [photos[1]]);
            Assert.Empty((await kit.Favorites(gallery.Slug, jo)).Favorites!.Lists.Single().Notes!);

            // Nothing typed reaches the feed
            Assert.DoesNotContain(host.Context.ClientGalleryActivities.ToList(), a => a.Detail?.Contains("Brighten") == true || a.Detail?.Contains("Black") == true);

            await kit.SetFavorites(gallery.Id, f => f with { Notes = false });
            Assert.Equal("off", (await kit.Note(gallery.Slug, jo, list.Id, photos[0], "x")).Reason);
            Assert.False((await kit.Favorites(gallery.Slug, jo)).Favorites!.Notes);
        }

        // ---- Sending a list

        [Fact]
        public async Task Sending_a_list_locks_it_tells_the_photographer_once_and_keeps_the_first_message()
        {
            var (gallery, photos) = await Proofed();
            var jo = await Visitor(gallery.Slug);
            var empty = (await kit.NewList(gallery.Slug, jo, "Album")).List!;

            Assert.Equal("empty", (await kit.Submit(gallery.Slug, jo, empty.Id, "Nothing yet")).Reason);
            Assert.Null(host.Context.ClientGalleryFavoriteLists.Single().SubmittedAt);

            await kit.Favorite(gallery.Slug, jo, empty.Id, add: [photos[0], photos[1]]);
            var sentAt = world.Clock.Now;
            var sent = await kit.Submit(gallery.Slug, jo, empty.Id, "  These two, <i>please</i> ");

            Assert.Null(sent.Reason);
            Assert.Equal((sentAt, true, 2, 1), (sent.List!.SubmittedAt, sent.List.Locked, sent.List.Count, sent.List.Version));
            var row = host.Context.ClientGalleryFavoriteLists.Single();
            Assert.Equal("These two, <i>please</i>", row.SubmitMessage);
            var line = Assert.Single(Activity("submitted"));
            Assert.Equal("jo@example.com", line.Email);
            using (var detail = JsonDocument.Parse(line.Detail!))
            {
                Assert.Equal((empty.Id, "Album", 2), (detail.RootElement.GetProperty("listId").GetGuid(), detail.RootElement.GetProperty("list").GetString(),
                    detail.RootElement.GetProperty("photos").GetInt32()));
            }
            Assert.DoesNotContain("please", line.Detail);

            // Sent again, an hour later with other words: the list as it is
            await Minutes(60);
            var again = await kit.Submit(gallery.Slug, jo, empty.Id, "Changed my mind");
            Assert.Null(again.Reason);
            Assert.Equal(sentAt, again.List!.SubmittedAt);
            Assert.Equal("These two, <i>please</i>", row.SubmitMessage);
            Assert.Single(Activity("submitted"));

            // Locked: nothing of it can be changed by its visitor, and it can still be read
            Assert.Equal("locked", (await kit.Favorite(gallery.Slug, jo, empty.Id, add: [photos[2]])).Reason);
            Assert.Equal("locked", (await kit.Favorite(gallery.Slug, jo, remove: [photos[0]])).Reason);
            Assert.Equal("locked", (await kit.Note(gallery.Slug, jo, empty.Id, photos[0], "x")).Reason);
            Assert.Equal("locked", (await kit.RenameList(gallery.Slug, jo, empty.Id, "Other")).Reason);
            Assert.Equal("locked", (await kit.RemoveList(gallery.Slug, jo, empty.Id)).Reason);
            var read = (await kit.Favorites(gallery.Slug, jo)).Favorites!.Lists.Single();
            Assert.Equal((true, 2, "Album"), (read.Locked, read.Count, read.Name));

            // Another list can be started beside it
            Assert.Null((await kit.NewList(gallery.Slug, jo, "Prints")).Reason);

            // The photographer opens it again: the message stays, and it can be sent a second time
            var reopened = await kit.ReopenList(gallery.Id, empty.Id);
            Assert.Equal((null, false, "These two, <i>please</i>"), (reopened.SubmittedAt, reopened.Locked, reopened.Message));
            Assert.Null((await kit.Favorite(gallery.Slug, jo, empty.Id, add: [photos[2]])).Reason);
            var second = await kit.Submit(gallery.Slug, jo, empty.Id);
            Assert.Equal(world.Clock.Now, second.List!.SubmittedAt);
            Assert.Null(row.SubmitMessage);
            Assert.Equal(2, Activity("submitted").Count);
        }

        [Fact]
        public async Task Where_a_sent_list_is_not_locked_it_can_be_changed_and_sent_again()
        {
            var (gallery, photos) = await Proofed(favorites: f => f with { LockOnSubmit = false });
            var jo = await Visitor(gallery.Slug);
            var list = (await kit.Favorite(gallery.Slug, jo, add: [photos[0]])).List!;

            var sent = await kit.Submit(gallery.Slug, jo, list.Id, "First");
            Assert.False(sent.List!.Locked);
            Assert.NotNull(sent.List.SubmittedAt);

            Assert.Null((await kit.Favorite(gallery.Slug, jo, add: [photos[1]])).Reason);
            Assert.Null((await kit.RenameList(gallery.Slug, jo, list.Id, "Finals")).Reason);
            await Minutes(30);
            var again = await kit.Submit(gallery.Slug, jo, list.Id, "Second");

            Assert.Equal(world.Clock.Now, again.List!.SubmittedAt);
            Assert.Equal("Second", host.Context.ClientGalleryFavoriteLists.Single().SubmitMessage);
            Assert.Equal(2, Activity("submitted").Count);

            // Switched to locking later, the list that was sent is locked from then on
            await kit.SetFavorites(gallery.Id);
            Assert.Equal("locked", (await kit.Favorite(gallery.Slug, jo, add: [photos[2]])).Reason);
        }

        [Fact]
        public async Task A_line_for_the_feed_fits_its_column_whatever_alphabet_the_name_is_in()
        {
            var (gallery, photos) = await Proofed();
            var jo = await Visitor(gallery.Slug);
            var name = string.Concat(Enumerable.Repeat("写真", 30));
            var list = (await kit.NewList(gallery.Slug, jo, name)).List!;
            await kit.Favorite(gallery.Slug, jo, list.Id, add: [photos[0]]);

            await kit.Submit(gallery.Slug, jo, list.Id);

            Assert.All(host.Context.ClientGalleryActivities.Where(a => a.Detail != null).ToList(), a => Assert.True(a.Detail!.Length <= 400));
            using var detail = JsonDocument.Parse(Activity("submitted").Single().Detail!);
            Assert.StartsWith("写真写真", detail.RootElement.GetProperty("list").GetString());
            Assert.Equal(list.Id, detail.RootElement.GetProperty("listId").GetGuid());
            Assert.Equal(name, host.Context.ClientGalleryFavoriteLists.Single().Name);
        }

        // ---- Photos that go away

        [Fact]
        public async Task A_photo_that_is_hidden_drops_out_of_lists_and_comments_and_comes_back_with_its_note()
        {
            var (gallery, photos) = await Proofed();
            var jo = await Visitor(gallery.Slug);
            var list = (await kit.Favorite(gallery.Slug, jo, add: [photos[0], photos[1]])).List!;
            await kit.Note(gallery.Slug, jo, list.Id, photos[1], "Crop this");
            await kit.Comment(gallery.Slug, jo, photos[1], "Too dark?");
            var media = host.Context.ClientGalleryMedia.Single(m => m.MediaId == photos[1]);

            media.IsHidden = true;
            await host.Context.SaveChangesAsync();

            var read = (await kit.Favorites(gallery.Slug, jo)).Favorites!.Lists.Single();
            Assert.Equal(([photos[0]], 1), (read.Photos!.ToArray(), read.Count), (a, b) => a.Item1.SequenceEqual(b.Item1) && a.Item2 == b.Item2);
            Assert.Empty(read.Notes!);
            Assert.Empty((await kit.Comments(gallery.Slug, jo)).Comments!);
            await Assert.ThrowsAsync<NotFoundException>(() => kit.Note(gallery.Slug, jo, list.Id, photos[1], "x"));
            await Assert.ThrowsAsync<NotFoundException>(() => kit.Comment(gallery.Slug, jo, photos[1], "Still there?"));
            Assert.Equal(1, (await kit.Submit(gallery.Slug, jo, list.Id)).List!.Count);

            // The photographer still sees it, marked
            var detail = await kit.List(gallery.Id, list.Id);
            Assert.Equal(2, detail.List.Photos);
            Assert.Equal([true, false], detail.Photos.Select(p => p.Listed));
            Assert.Equal(1, (await kit.ProofingCounts(gallery.Id)).OpenComments);

            media.IsHidden = false;
            await host.Context.SaveChangesAsync();
            read = (await kit.Favorites(gallery.Slug, jo)).Favorites!.Lists.Single();
            Assert.Equal(2, read.Count);
            Assert.Equal("Crop this", read.Notes![photos[1]]);
            Assert.Single((await kit.Comments(gallery.Slug, jo)).Comments!);
        }

        [Fact]
        public async Task A_deleted_photo_is_left_out_at_once_and_its_favorites_and_comments_are_removed_by_the_job()
        {
            var (gallery, photos) = await Proofed();
            var jo = await Visitor(gallery.Slug);
            var list = (await kit.Favorite(gallery.Slug, jo, add: [photos[0], photos[1]])).List!;
            var thread = (await kit.Comment(gallery.Slug, jo, photos[1], "Too dark?")).Comment!;
            await kit.Reply(gallery.Id, thread.Id, "I'll lift it.");
            await kit.Comment(gallery.Slug, jo, photos[0], "Lovely");

            await kit.DeleteMedia(gallery.Id, photos[1]);

            // Before the job runs: out of every answer and every count
            Assert.Equal(1, (await kit.Favorites(gallery.Slug, jo)).Favorites!.Lists.Single().Count);
            Assert.Equal(photos[0], Assert.Single((await kit.Comments(gallery.Slug, jo)).Comments!).MediaId);
            var counts = await kit.ProofingCounts(gallery.Id);
            Assert.Equal((1, 1), (counts.OpenComments, counts.Media.Count));
            Assert.Equal(1, (await kit.Lists(gallery.Id)).Lists.Single().Photos);
            Assert.Single((await kit.List(gallery.Id, list.Id)).Photos);
            Assert.Single((await kit.Threads(gallery.Id)).Threads);
            Assert.Equal(2, host.Context.ClientGalleryFavorites.Count());

            await kit.Run(world.Queue.Of("delete-media").Single());

            Assert.Equal(photos[0], host.Context.ClientGalleryFavorites.IgnoreQueryFilters().Single().MediaId);
            Assert.Equal(photos[0], host.Context.ClientGalleryComments.IgnoreQueryFilters().Single().MediaId);
            // The list keeps its other photo, and its version is not what tells a ZIP apart here
            Assert.Equal(1, host.Context.ClientGalleryFavoriteLists.Single().Version);
        }

        [Fact]
        public async Task Deleting_a_gallery_removes_its_lists_favorites_and_comments_for_good_and_no_other_gallerys()
        {
            var (gallery, photos) = await Proofed();
            var (kept, keptPhotos) = await Proofed(1, title: "Jones Wedding");
            var jo = await Visitor(gallery.Slug);
            await kit.Favorite(gallery.Slug, jo, add: photos);
            var thread = (await kit.Comment(gallery.Slug, jo, photos[0], "Hello")).Comment!;
            await kit.RemoveComment(gallery.Slug, jo, thread.Id);
            await kit.Comment(gallery.Slug, jo, photos[0], "Hello again");
            var sam = await Visitor(kept.Slug, "sam@example.com", "Sam");
            await kit.Favorite(kept.Slug, sam, add: keptPhotos);
            await kit.Comment(kept.Slug, sam, keptPhotos[0], "Theirs");

            await kit.Delete(gallery.Id);
            await kit.Run(world.Queue.Of("delete-gallery").Single());

            Assert.Equal(kept.Id, host.Context.ClientGalleryFavoriteLists.IgnoreQueryFilters().Single().GalleryId);
            Assert.Equal(kept.Id, host.Context.ClientGalleryFavorites.IgnoreQueryFilters().Single().GalleryId);
            Assert.Equal(kept.Id, host.Context.ClientGalleryComments.IgnoreQueryFilters().Single().GalleryId);
        }

        // ---- Comments

        [Fact]
        public async Task A_visitor_and_the_photographer_talk_about_a_photo_and_nobody_else_reads_it()
        {
            var (gallery, photos) = await Proofed();
            var jo = await Visitor(gallery.Slug);
            const string typed = "Can you remove the <sign> behind us?";

            var first = await kit.Comment(gallery.Slug, jo, photos[0], $" {typed}  ");

            Assert.Null(first.Reason);
            Assert.Equal((photos[0], null, "you", typed, world.Clock.Now, null, true, false),
                (first.Comment!.MediaId, first.Comment.ParentId, first.Comment.By, first.Comment.Text, first.Comment.At, first.Comment.EditedAt, first.Comment.CanEdit,
                    first.Comment.Resolved));
            var row = host.Context.ClientGalleryComments.Single();
            Assert.Equal(("Jo", "jo@example.com", false, typed), (row.AuthorName, row.Email, row.ByOwner, row.Text));
            var line = Assert.Single(Activity("commented"));
            Assert.Equal(("jo@example.com", $$"""{"mediaId":"{{photos[0]}}","file":"DSC_0042.jpg"}"""), (line.Email, line.Detail));

            // The photographer reads it, answers and marks it as done
            await Minutes(5);
            var thread = Assert.Single((await kit.Threads(gallery.Id)).Threads);
            Assert.Equal((first.Comment.Id, photos[0], "DSC_0042.jpg", false), (thread.Id, thread.MediaId, thread.FileName, thread.Resolved));
            Assert.Equal(new ClientGalleryThreadVisitorModel(world.Tokens.Read("test", jo)!.VisitorId, "jo@example.com", "Jo"), thread.Visitor);
            var answered = await kit.Reply(gallery.Id, thread.Id, "  Yes, done. ");
            Assert.Equal(["visitor", "owner"], answered.Comments.Select(c => c.By));
            Assert.Equal("Yes, done.", answered.Comments[1].Text);
            Assert.False(answered.Resolved);
            var done = await kit.Resolve(gallery.Id, thread.Id);
            Assert.Equal((true, world.Clock.Now), (done.Resolved, done.ResolvedAt));
            Assert.Empty((await kit.Threads(gallery.Id)).Threads);
            Assert.Single((await kit.Threads(gallery.Id, "resolved")).Threads);

            var read = (await kit.Comments(gallery.Slug, jo)).Comments!;
            Assert.Equal(["you", "site"], read.Select(c => c.By));
            Assert.Equal([null, first.Comment.Id], read.Select(c => c.ParentId));
            Assert.All(read, c => Assert.True(c.Resolved));
            Assert.False(read[1].CanEdit);

            // An answer from the visitor opens it again
            await Minutes(5);
            var reply = await kit.Comment(gallery.Slug, jo, photos[0], "Thank you!", first.Comment.Id);
            Assert.Equal((first.Comment.Id, false), (reply.Comment!.ParentId, reply.Comment.Resolved));
            Assert.Null(host.Context.ClientGalleryComments.Single(c => c.ParentId == null).ResolvedAt);
            Assert.Equal(3, Assert.Single((await kit.Threads(gallery.Id)).Threads).Comments.Count);
            Assert.Equal(2, Activity("commented").Count);

            // Another visitor reads none of it, and no sign that it exists
            var sam = await Visitor(gallery.Slug, "sam@example.com", "Sam");
            Assert.Empty((await kit.Comments(gallery.Slug, sam)).Comments!);

            // What was written is in no line of the feed
            Assert.DoesNotContain(host.Context.ClientGalleryActivities.ToList(), a => a.Detail?.Contains("sign") == true || a.Detail?.Contains("Thank") == true);
        }

        [Fact]
        public async Task A_reply_goes_under_the_first_comment_of_the_visitors_own_thread_on_that_photo_and_nowhere_else()
        {
            var (gallery, photos) = await Proofed();
            var jo = await Visitor(gallery.Slug);
            var sam = await Visitor(gallery.Slug, "sam@example.com", "Sam");
            var mine = (await kit.Comment(gallery.Slug, jo, photos[0], "Mine")).Comment!;
            var theirs = (await kit.Comment(gallery.Slug, sam, photos[0], "Theirs")).Comment!;
            var reply = (await kit.Comment(gallery.Slug, jo, photos[0], "More", mine.Id)).Comment!;
            var owners = (await kit.Reply(gallery.Id, mine.Id, "Owner")).Comments[^1];

            // A reply, the photographer's reply, another visitor's thread, another photo, nothing at all
            await Assert.ThrowsAsync<NotFoundException>(() => kit.Comment(gallery.Slug, jo, photos[0], "x", reply.Id));
            await Assert.ThrowsAsync<NotFoundException>(() => kit.Comment(gallery.Slug, jo, photos[0], "x", owners.Id));
            await Assert.ThrowsAsync<NotFoundException>(() => kit.Comment(gallery.Slug, jo, photos[0], "x", theirs.Id));
            await Assert.ThrowsAsync<NotFoundException>(() => kit.Comment(gallery.Slug, jo, photos[1], "x", mine.Id));
            await Assert.ThrowsAsync<NotFoundException>(() => kit.Comment(gallery.Slug, jo, photos[0], "x", Guid.NewGuid()));
            await Assert.ThrowsAsync<NotFoundException>(() => kit.Comment(gallery.Slug, jo, Guid.NewGuid(), "x"));
            Assert.Equal(4, host.Context.ClientGalleryComments.Count());

            // The photographer can only answer a thread, never a reply
            await Assert.ThrowsAsync<NotFoundException>(() => kit.Reply(gallery.Id, reply.Id, "x"));
            await Assert.ThrowsAsync<NotFoundException>(() => kit.Resolve(gallery.Id, reply.Id));

            // A second thread on the same photo is its own conversation
            var another = (await kit.Comment(gallery.Slug, jo, photos[0], "Another thing")).Comment!;
            Assert.Null(another.ParentId);
            Assert.Equal(3, (await kit.Threads(gallery.Id)).Threads.Count);
        }

        [Fact]
        public async Task A_visitor_can_change_or_delete_their_own_comment_for_a_few_minutes_and_not_once_answered()
        {
            var (gallery, photos) = await Proofed();
            var jo = await Visitor(gallery.Slug);
            var comment = (await kit.Comment(gallery.Slug, jo, photos[0], "Frist")).Comment!;

            await Minutes(14);
            var edited = await kit.EditComment(gallery.Slug, jo, comment.Id, " First ");
            Assert.Equal(("First", world.Clock.Now, comment.At, true), (edited.Comment!.Text, edited.Comment.EditedAt, edited.Comment.At, edited.Comment.CanEdit));
            Assert.Equal(world.Clock.Now, (await kit.Threads(gallery.Id)).Threads.Single().Comments[0].EditedAt);

            await Minutes(1);
            Assert.Equal("late", (await kit.EditComment(gallery.Slug, jo, comment.Id, "Too late")).Reason);
            Assert.Equal("late", (await kit.RemoveComment(gallery.Slug, jo, comment.Id)).Reason);
            Assert.False((await kit.Comments(gallery.Slug, jo)).Comments!.Single().CanEdit);
            Assert.Equal("First", host.Context.ClientGalleryComments.Single().Text);

            // Inside the time, but answered
            var second = (await kit.Comment(gallery.Slug, jo, photos[1], "Second")).Comment!;
            await kit.Reply(gallery.Id, second.Id, "Noted");
            Assert.Equal("replied", (await kit.RemoveComment(gallery.Slug, jo, second.Id)).Reason);
            Assert.Null((await kit.EditComment(gallery.Slug, jo, second.Id, "Second, reworded")).Reason);

            // Not answered: gone from both sides
            var third = (await kit.Comment(gallery.Slug, jo, photos[2], "Third")).Comment!;
            Assert.True((await kit.RemoveComment(gallery.Slug, jo, third.Id)).Success);
            Assert.DoesNotContain((await kit.Comments(gallery.Slug, jo)).Comments!, c => c.Id == third.Id);
            Assert.DoesNotContain((await kit.Threads(gallery.Id, "all")).Threads, t => t.Id == third.Id);
            await Assert.ThrowsAsync<NotFoundException>(() => kit.RemoveComment(gallery.Slug, jo, third.Id));

            // The photographer's reply is not the visitor's to change
            var owners = (await kit.Threads(gallery.Id, "all")).Threads.Single(t => t.Id == second.Id).Comments[1];
            await Assert.ThrowsAsync<NotFoundException>(() => kit.EditComment(gallery.Slug, jo, owners.Id, "x"));
            await Assert.ThrowsAsync<NotFoundException>(() => kit.RemoveComment(gallery.Slug, jo, owners.Id));
        }

        [Fact]
        public async Task A_visitor_who_writes_too_much_is_asked_to_wait_and_deleting_makes_no_room()
        {
            var (gallery, photos) = await Proofed();
            world.Settings.CommentsPerVisitorPerHour = 3;
            world.Settings.MaxCommentsPerVisitor = 5;
            var jo = await Visitor(gallery.Slug);
            var started = world.Clock.Now;

            var first = (await kit.Comment(gallery.Slug, jo, photos[0], "One")).Comment!;
            await Minutes(10);
            await kit.Comment(gallery.Slug, jo, photos[0], "Two");
            await kit.Comment(gallery.Slug, jo, photos[0], "Three", first.Id);

            var refused = await kit.Comment(gallery.Slug, jo, photos[0], "Four");
            Assert.Equal(("wait", started.AddHours(1)), (refused.Reason, refused.RetryAt));
            Assert.Null(refused.Comment);

            // Deleted comments still count
            await kit.RemoveComment(gallery.Slug, jo, (await kit.Comments(gallery.Slug, jo)).Comments![1].Id);
            Assert.Equal("wait", (await kit.Comment(gallery.Slug, jo, photos[0], "Four")).Reason);

            // Another visitor is not held up, and the photographer's replies count for nobody
            var sam = await Visitor(gallery.Slug, "sam@example.com", "Sam");
            Assert.Null((await kit.Comment(gallery.Slug, sam, photos[0], "Hello")).Reason);
            await kit.Reply(gallery.Id, first.Id, "A");
            await kit.Reply(gallery.Id, first.Id, "B");

            world.Clock.Now = started.AddHours(1).AddSeconds(1);
            Assert.Null((await kit.Comment(gallery.Slug, jo, photos[0], "Four")).Reason);
            world.Clock.Now = started.AddHours(3);
            Assert.Null((await kit.Comment(gallery.Slug, jo, photos[0], "Five")).Reason);

            // And for good, in one gallery
            var over = await kit.Comment(gallery.Slug, jo, photos[0], "Six");
            Assert.Equal(("wait", world.Clock.Now.AddHours(1)), (over.Reason, over.RetryAt));
            Assert.Equal(4, Activity("commented").Count(a => a.Email == "jo@example.com") - 1);
        }

        // ---- One visitor and another

        [Fact]
        public async Task The_same_address_in_another_browser_has_the_same_lists_and_another_address_has_none()
        {
            var (gallery, photos) = await Proofed();
            var laptop = await Visitor(gallery.Slug);
            var list = (await kit.Favorite(gallery.Slug, laptop, add: [photos[0]])).List!;
            await kit.Comment(gallery.Slug, laptop, photos[0], "Hello");

            var phone = (await kit.Register(gallery.Slug, "JO@example.com", null, address: "198.51.100.9")).Token;

            Assert.Equal(list.Id, (await kit.Favorites(gallery.Slug, phone)).Favorites!.Lists.Single().Id);
            Assert.Equal(2, (await kit.Favorite(gallery.Slug, phone, add: [photos[1]])).List!.Count);
            Assert.Single((await kit.Comments(gallery.Slug, phone)).Comments!);

            // A second address given from the same browser is another visitor: that address's lists, not the first's
            var sam = (await kit.Register(gallery.Slug, "sam@example.com", "Sam", token: laptop)).Token;
            Assert.Empty((await kit.Favorites(gallery.Slug, sam)).Favorites!.Lists);
            var sams = (await kit.Favorite(gallery.Slug, sam, add: [photos[2]])).List!;
            Assert.NotEqual(list.Id, sams.Id);
            Assert.Equal([photos[2]], (await kit.Favorites(gallery.Slug, sam)).Favorites!.Lists.Single().Photos);
            Assert.Equal(2, (await kit.Favorites(gallery.Slug, phone)).Favorites!.Lists.Single().Count);
        }

        [Fact]
        public async Task One_visitor_cannot_read_or_change_anything_of_anothers_whatever_id_they_send()
        {
            var (gallery, photos) = await Proofed();
            var (second, secondPhotos) = await Proofed(2, title: "Jones Wedding");

            // Jo, in this gallery; Sam in the same gallery; Alex in another gallery of the same site
            var jo = await Visitor(gallery.Slug);
            var list = (await kit.Favorite(gallery.Slug, jo, add: [photos[0], photos[1]])).List!;
            await kit.Note(gallery.Slug, jo, list.Id, photos[0], "Jo's note");
            var comment = (await kit.Comment(gallery.Slug, jo, photos[0], "Jo's words")).Comment!;
            var sam = await Visitor(gallery.Slug, "sam@example.com", "Sam");
            var alex = await Visitor(second.Slug, "alex@example.com", "Alex");
            var alexList = (await kit.Favorite(second.Slug, alex, add: [secondPhotos[0]])).List!;
            var alexComment = (await kit.Comment(second.Slug, alex, secondPhotos[0], "Alex's words")).Comment!;
            var before = Snapshot();

            foreach (var (slug, token) in new[] { (gallery.Slug, sam), (second.Slug, alex), (gallery.Slug, alex), (second.Slug, jo) })
            {
                var attempts = new Func<Task>[]
                {
                    () => kit.Favorite(slug, token, list.Id, add: [photos[2]]),
                    () => kit.Favorite(slug, token, list.Id, remove: [photos[0]]),
                    () => kit.Note(slug, token, list.Id, photos[0], "Overwritten"),
                    () => kit.RenameList(slug, token, list.Id, "Taken"),
                    () => kit.RemoveList(slug, token, list.Id),
                    () => kit.Submit(slug, token, list.Id, "Not mine to send"),
                    () => kit.Comment(slug, token, photos[0], "Under Jo's", comment.Id),
                    () => kit.EditComment(slug, token, comment.Id, "Overwritten"),
                    () => kit.RemoveComment(slug, token, comment.Id),
                };
                foreach (var attempt in attempts)
                {
                    // Jo's own token on the other gallery, and Alex's on Jo's, prove no address there:
                    // those are refused before any id is looked at. Either way nothing is read or changed.
                    if (token == sam || (slug == second.Slug && token == alex))
                    {
                        await Assert.ThrowsAsync<NotFoundException>(attempt);
                    }
                    else
                    {
                        await attempt();
                    }
                }
            }
            Assert.Equal(before, Snapshot());

            // A token of one gallery is nobody in another
            Assert.Equal("email", (await kit.Favorites(second.Slug, jo)).Reason);
            Assert.Equal("email", (await kit.Favorite(second.Slug, jo, list.Id, add: [secondPhotos[0]])).Reason);
            Assert.Equal("email", (await kit.Comments(gallery.Slug, alex)).Reason);

            // What each reads is their own and nothing else
            Assert.Empty((await kit.Favorites(gallery.Slug, sam)).Favorites!.Lists);
            Assert.Empty((await kit.Comments(gallery.Slug, sam)).Comments!);
            Assert.Equal(alexList.Id, (await kit.Favorites(second.Slug, alex)).Favorites!.Lists.Single().Id);
            Assert.Equal(alexComment.Id, (await kit.Comments(second.Slug, alex)).Comments!.Single().Id);
            var mine = (await kit.Favorites(gallery.Slug, jo)).Favorites!.Lists.Single();
            Assert.Equal((list.Id, "My favorites", 2, "Jo's note"), (mine.Id, mine.Name, mine.Count, mine.Notes![photos[0]]));
            Assert.Equal("Jo's words", (await kit.Comments(gallery.Slug, jo)).Comments!.Single().Text);

            // Sam's own heart makes Sam's own list, with Sam's own count
            var sams = (await kit.Favorite(gallery.Slug, sam, add: [photos[0]])).List!;
            Assert.NotEqual(list.Id, sams.Id);
            Assert.Equal(1, sams.Count);

            // A photo of another gallery is not one to favorite or write about here
            Assert.Equal([secondPhotos[1]], (await kit.Favorite(gallery.Slug, sam, add: [secondPhotos[1]])).Skipped);
            await Assert.ThrowsAsync<NotFoundException>(() => kit.Comment(gallery.Slug, sam, secondPhotos[0], "Wrong gallery"));
            await Assert.ThrowsAsync<NotFoundException>(() => kit.Note(gallery.Slug, sam, sams.Id, secondPhotos[0], "Wrong gallery"));
        }

        /// <summary>Everything the first site holds of favorites and comments, deleted rows included</summary>
        private string Snapshot() => JsonSerializer.Serialize(new
        {
            Lists = Mine(host.Context.ClientGalleryFavoriteLists).OrderBy(l => l.ListId)
                .Select(l => new { l.ListId, l.Name, l.Version, l.SubmittedAt, l.SubmitMessage, l.IsDeleted }).ToList(),
            Favorites = Mine(host.Context.ClientGalleryFavorites).OrderBy(f => f.FavoriteId).Select(f => new { f.ListId, f.MediaId, f.Note }).ToList(),
            Comments = Mine(host.Context.ClientGalleryComments).OrderBy(c => c.CommentId)
                .Select(c => new { c.CommentId, c.ParentId, c.Text, c.EditedAt, c.ResolvedAt, c.IsDeleted }).ToList(),
            Activity = Mine(host.Context.ClientGalleryActivities).Count(a => a.Kind == "favorited" || a.Kind == "submitted" || a.Kind == "commented"),
        });

        private IQueryable<T> Mine<T>(DbSet<T> set) where T : class
        {
            var tenantId = host.TenantAccessor.MultiTenantContext.TenantInfo!.Id!;
            return set.IgnoreQueryFilters().Where(e => EF.Property<string>(e, "TenantId") == tenantId);
        }

        // ---- One site and another

        [Fact]
        public async Task Another_site_can_reach_nothing_of_a_gallerys_favorites_and_comments_through_any_public_request()
        {
            var (gallery, photos) = await Proofed();
            var jo = await Visitor(gallery.Slug);
            var list = (await kit.Favorite(gallery.Slug, jo, add: [photos[0]])).List!;
            await kit.Note(gallery.Slug, jo, list.Id, photos[0], "Jo's note");
            var comment = (await kit.Comment(gallery.Slug, jo, photos[0], "Jo's words")).Comment!;
            var before = Snapshot();
            var other = GalleryKit.For(host, world, Other);

            Func<GalleryKit, string, string?, Func<Task>[]> requests = (site, slug, token) =>
            [
                () => site.Favorites(slug, token),
                () => site.Favorite(slug, token, list.Id, add: [photos[1]]),
                () => site.Favorite(slug, token, add: [photos[1]]),
                () => site.Note(slug, token, list.Id, photos[0], "Overwritten"),
                () => site.NewList(slug, token, "Theirs"),
                () => site.RenameList(slug, token, list.Id, "Taken"),
                () => site.RemoveList(slug, token, list.Id),
                () => site.Submit(slug, token, list.Id, "Not theirs"),
                () => site.Comments(slug, token),
                () => site.Comment(slug, token, photos[0], "From elsewhere"),
                () => site.Comment(slug, token, photos[0], "From elsewhere", comment.Id),
                () => site.EditComment(slug, token, comment.Id, "Overwritten"),
                () => site.RemoveComment(slug, token, comment.Id),
                () => site.ArchiveList(slug, token, list.Id),
            ];

            // The slug does not exist there
            foreach (var request in requests(other, gallery.Slug, jo))
            {
                await Assert.ThrowsAsync<NotFoundException>(request);
            }

            // The same slug on the other site, with a visitor of its own at the same address
            var (theirs, theirPhotos) = await Proofed(1, on: other);
            await other.Update(await other.Current(theirs.Id) with { Slug = gallery.Slug });
            var there = await Visitor(gallery.Slug, on: other);

            // The first site's token proves nothing there
            Assert.Equal("email", (await other.Favorites(gallery.Slug, jo)).Reason);
            Assert.Equal("email", (await other.Favorite(gallery.Slug, jo, list.Id, add: [photos[0]])).Reason);
            Assert.Equal("email", (await other.Comments(gallery.Slug, jo)).Reason);

            // Its own visitor finds none of the first site's list, favorite, note or comment by id
            Assert.Empty((await other.Favorites(gallery.Slug, there)).Favorites!.Lists);
            Assert.Empty((await other.Comments(gallery.Slug, there)).Comments!);
            foreach (var request in requests(other, gallery.Slug, there).Where((_, i) => i is 1 or 3 or 5 or 6 or 7 or 10 or 11 or 12 or 13))
            {
                await Assert.ThrowsAsync<NotFoundException>(request);
            }
            Assert.Equal([photos[1]], (await other.Favorite(gallery.Slug, there, add: [photos[1]])).Skipped);
            await Assert.ThrowsAsync<NotFoundException>(() => other.Comment(gallery.Slug, there, photos[0], "From elsewhere"));

            // What they make is theirs, and the first site's rows are as they were
            var made = (await other.Favorite(gallery.Slug, there, add: theirPhotos)).List!;
            await other.Comment(gallery.Slug, there, theirPhotos[0], "Their words");
            Assert.Equal(before, Snapshot());
            Assert.Equal(list.Id, host.Context.ClientGalleryFavoriteLists.Single().ListId);
            Assert.Equal(made.Id, other.Context.ClientGalleryFavoriteLists.Single().ListId);
            Assert.Equal("Their words", other.Context.ClientGalleryComments.Single().Text);
            Assert.Equal("Jo's words", host.Context.ClientGalleryComments.Single().Text);

            // And the limit on comments counts a site's own, past the "deleted" mark too
            await Assert.ThrowsAsync<NotFoundException>(() => kit.Note(gallery.Slug, jo, made.Id, theirPhotos[0], "x"));
        }

        [Fact]
        public async Task Another_site_can_reach_nothing_of_a_gallerys_favorites_and_comments_through_any_admin_request()
        {
            var (gallery, photos) = await Proofed();
            var (second, _) = await Proofed(1, title: "Jones Wedding");
            var jo = await Visitor(gallery.Slug);
            var list = (await kit.Favorite(gallery.Slug, jo, add: [photos[0]])).List!;
            await kit.Submit(gallery.Slug, jo, list.Id, "Sent");
            var comment = (await kit.Comment(gallery.Slug, jo, photos[0], "Jo's words")).Comment!;
            var before = Snapshot();
            var other = GalleryKit.For(host, world, Other);
            var (theirs, _) = await Proofed(1, on: other);

            // The first site's gallery id on the other site; then the other site's own gallery with the
            // first site's list and comment ids; then, on the first site, another gallery of its own
            foreach (var (site, id) in new[] { (other, gallery.Id), (other, theirs.Id), (kit, second.Id) })
            {
                var requests = new Func<Task>[]
                {
                    () => site.List(id, list.Id),
                    () => site.ListExport(id, list.Id),
                    () => site.ReopenList(id, list.Id),
                    () => site.DeleteList(id, list.Id),
                    () => site.Reply(id, comment.Id, "From elsewhere"),
                    () => site.Resolve(id, comment.Id),
                    () => site.DeleteComment(id, comment.Id),
                    () => site.ListArchive(id, list.Id),
                    () => site.SetFromList(id, list.Id, "Taken"),
                };
                foreach (var request in requests)
                {
                    await Assert.ThrowsAsync<NotFoundException>(request);
                }
            }

            // The requests that take only a gallery: not found for a gallery of another site, empty for its own
            await Assert.ThrowsAsync<NotFoundException>(() => other.ProofingCounts(gallery.Id));
            await Assert.ThrowsAsync<NotFoundException>(() => other.Lists(gallery.Id));
            await Assert.ThrowsAsync<NotFoundException>(() => other.Threads(gallery.Id));
            await Assert.ThrowsAsync<NotFoundException>(() => other.Threads(gallery.Id, "all", photos[0]));
            await Assert.ThrowsAsync<NotFoundException>(() => other.SetFavorites(gallery.Id));
            await Assert.ThrowsAsync<NotFoundException>(() => other.Get(gallery.Id));
            Assert.Equal(new ClientGalleryProofingCountsModel(0, 0, 0, 0, []), await other.ProofingCounts(theirs.Id), Counts);
            Assert.Empty((await other.Lists(theirs.Id)).Lists);
            Assert.Empty((await other.Threads(theirs.Id, "all", photos[0])).Threads);
            Assert.Equal(new ClientGalleryProofingCountsModel(0, 0, 0, 0, []), await kit.ProofingCounts(second.Id), Counts);
            Assert.Empty((await kit.Lists(second.Id)).Lists);
            Assert.Empty((await kit.Threads(second.Id, "all")).Threads);

            Assert.Equal(before, Snapshot());
            Assert.Single((await kit.Lists(gallery.Id)).Lists);

            // The other site's export holds none of it
            var (theirContext, theirAccessor) = host.AsTenant(Other);
            var export = JsonSerializer.Serialize(await new ExportSiteQueryHandler(theirContext, theirAccessor, world.Clock, null, world.Storage).Handle(new ExportSiteQuery(), default));
            Assert.DoesNotContain("Jo's words", export);
            Assert.DoesNotContain("jo@example.com", export);
        }

        private static bool Counts(ClientGalleryProofingCountsModel a, ClientGalleryProofingCountsModel b) =>
            (a.Lists, a.Submitted, a.People, a.OpenComments) == (b.Lists, b.Submitted, b.People, b.OpenComments) && a.Media.SequenceEqual(b.Media);

        // ---- What the photographer reads

        [Fact]
        public async Task The_photographer_sees_every_list_who_made_it_and_how_much_there_is_to_look_at()
        {
            var (gallery, photos) = await Proofed();
            await kit.AddContact(gallery.Id, "Jo Smith", "jo@example.com");
            var typed = await Visitor(gallery.Slug);
            await kit.ContactCode(gallery.Slug, "jo@example.com", typed);
            var jo = (await kit.ContactVerify(gallery.Slug, "jo@example.com", world.Email.LastCode, typed)).Token;
            var sam = await Visitor(gallery.Slug, "sam@example.com", "Sam");

            var favorites = (await kit.Favorite(gallery.Slug, jo, add: [photos[0], photos[1]])).List!;
            await kit.Note(gallery.Slug, jo, favorites.Id, photos[0], "Brighten");
            await Minutes(1);
            var album = (await kit.NewList(gallery.Slug, jo, "Album")).List!;
            await kit.Favorite(gallery.Slug, jo, album.Id, add: [photos[0]]);
            await Minutes(1);
            var sams = (await kit.Favorite(gallery.Slug, sam, add: [photos[0], photos[2]])).List!;
            await Minutes(1);
            await kit.Submit(gallery.Slug, jo, album.Id, "For the album");
            var open = (await kit.Comment(gallery.Slug, jo, photos[0], "One")).Comment!;
            await kit.Comment(gallery.Slug, sam, photos[0], "Two");
            var done = (await kit.Comment(gallery.Slug, sam, photos[1], "Three")).Comment!;
            await kit.Resolve(gallery.Id, done.Id);

            var counts = await kit.ProofingCounts(gallery.Id);
            Assert.Equal((3, 1, 2, 2), (counts.Lists, counts.Submitted, counts.People, counts.OpenComments));
            Assert.Equal(new[] { (photos[0], 3, 2), (photos[1], 1, 0), (photos[2], 1, 0) }.OrderBy(m => m.Item1),
                counts.Media.Select(m => (m.Id, m.Lists, m.OpenThreads)));

            // Sent first, then by what changed last
            var lists = (await kit.Lists(gallery.Id)).Lists;
            Assert.Equal([album.Id, sams.Id, favorites.Id], lists.Select(l => l.Id));
            Assert.Equal(("Album", 1, 0, "For the album", true), (lists[0].Name, lists[0].Photos, lists[0].Notes, lists[0].Message, lists[0].Locked));
            Assert.Equal(world.Clock.Now, lists[0].SubmittedAt);
            Assert.Equal(new ClientGalleryListVisitorModel(world.Tokens.Read("test", jo)!.VisitorId, "jo@example.com", "Jo", true), lists[0].Visitor);
            Assert.Equal(("sam@example.com", "Sam", false), (lists[1].Visitor.Email, lists[1].Visitor.Name, lists[1].Visitor.Contact));
            Assert.Equal((2, 1, null, false), (lists[2].Photos, lists[2].Notes, lists[2].SubmittedAt, lists[2].Locked));

            var detail = await kit.List(gallery.Id, favorites.Id);
            Assert.Equal(lists[2], detail.List);
            Assert.Equal([photos[0], photos[1]], detail.Photos.Select(p => p.MediaId));
            Assert.Equal(("DSC_0042.jpg", gallery.Sets[0].Id, gallery.Sets[0].Name, "Brighten", true),
                (detail.Photos[0].FileName, detail.Photos[0].SetId, detail.Photos[0].SetName, detail.Photos[0].Note, detail.Photos[0].Listed));
            Assert.Null(detail.Photos[1].Note);

            // The photographer deletes a list, sent or not
            Assert.True(await kit.DeleteList(gallery.Id, album.Id));
            Assert.Equal(2, (await kit.Lists(gallery.Id)).Lists.Count);
            Assert.DoesNotContain(host.Context.ClientGalleryFavorites.ToList(), f => f.ListId == album.Id);
            Assert.DoesNotContain((await kit.Favorites(gallery.Slug, jo)).Favorites!.Lists, l => l.Id == album.Id);
            Assert.Equal(0, (await kit.ProofingCounts(gallery.Id)).Submitted);

            // Reopening a list that was never sent changes nothing
            Assert.Null((await kit.ReopenList(gallery.Id, favorites.Id)).SubmittedAt);
        }

        [Fact]
        public async Task A_list_is_exported_as_a_file_a_spreadsheet_opens_with_nothing_in_it_run_as_a_formula()
        {
            var (gallery, photos) = await Proofed(1);
            var reception = await kit.AddSet(gallery.Id, "Reception, \"late\"");
            var second = await kit.AddReadyPhoto(gallery.Id, reception.Id, "=SUM(A1).jpg");
            var jo = await Visitor(gallery.Slug);
            var list = (await kit.NewList(gallery.Slug, jo, "Album: mum's / \"best\"\r\n")).List!;
            await kit.Favorite(gallery.Slug, jo, list.Id, add: [second.MediaId, photos[0]]);
            await kit.Note(gallery.Slug, jo, list.Id, photos[0], "=cmd|' /C calc'!A0");
            await kit.Note(gallery.Slug, jo, list.Id, second.MediaId, "Crop, \"tight\"\nand brighten");

            var file = await kit.ListExport(gallery.Id, list.Id);

            Assert.Equal("text/csv; charset=utf-8", file.ContentType);
            Assert.Equal($"{gallery.Slug}-Album mums  best.csv", file.FileName);
            Assert.Equal(Encoding.UTF8.GetPreamble(), file.Content.Take(3));
            var text = Encoding.UTF8.GetString(file.Content.Skip(3).ToArray());
            var added = world.Clock.Now.UtcDateTime.ToString("yyyy-MM-dd HH:mm");
            // In the gallery's display order, not the order they were chosen in
            Assert.Equal(
                "File name,Set,Note,Added\r\n" +
                $"DSC_0042.jpg,{gallery.Sets[0].Name},'=cmd|' /C calc'!A0,{added}\r\n" +
                $"'=SUM(A1).jpg,\"Reception, \"\"late\"\"\",\"Crop, \"\"tight\"\"\nand brighten\",{added}\r\n",
                text);

            // A name with nothing usable in it still makes a file name
            await kit.RenameList(gallery.Slug, jo, list.Id, "../..");
            Assert.Equal($"{gallery.Slug}-list.csv", (await kit.ListExport(gallery.Id, list.Id)).FileName);
        }

        [Fact]
        public async Task The_photographer_reads_threads_a_page_at_a_time_by_state_and_by_photo_and_deletes_what_they_choose()
        {
            var (gallery, photos) = await Proofed();
            var jo = await Visitor(gallery.Slug);
            var ids = new List<Guid>();
            for (var i = 0; i < 5; i++)
            {
                await Minutes(1);
                ids.Add((await kit.Comment(gallery.Slug, jo, photos[i % 2], $"Thread {i}")).Comment!.Id);
            }
            await kit.Resolve(gallery.Id, ids[0]);

            // Newest first, two at a time
            var first = await kit.Threads(gallery.Id, take: 2);
            Assert.Equal([ids[4], ids[3]], first.Threads.Select(t => t.Id));
            var second = await kit.Threads(gallery.Id, before: first.Next, take: 2);
            Assert.Equal([ids[2], ids[1]], second.Threads.Select(t => t.Id));
            Assert.Null(second.Next);

            Assert.Equal([ids[0]], (await kit.Threads(gallery.Id, "resolved")).Threads.Select(t => t.Id));
            Assert.Equal(5, (await kit.Threads(gallery.Id, "all")).Threads.Count);
            Assert.Equal([ids[4], ids[2], ids[0]], (await kit.Threads(gallery.Id, "all", photos[0])).Threads.Select(t => t.Id));
            Assert.Equal([ids[3], ids[1]], (await kit.Threads(gallery.Id, mediaId: photos[1])).Threads.Select(t => t.Id));
            Assert.Empty((await kit.Threads(gallery.Id, "all", photos[2])).Threads);

            // Open again
            Assert.False((await kit.Resolve(gallery.Id, ids[0], false)).Resolved);

            // A reply deleted on its own; a first comment takes its thread with it
            var answered = await kit.Reply(gallery.Id, ids[4], "Mine to delete");
            await kit.Comment(gallery.Slug, jo, photos[0], "And another thing", ids[4]);
            Assert.True(await kit.DeleteComment(gallery.Id, answered.Comments[1].Id));
            Assert.Equal(["Thread 4", "And another thing"], (await kit.Threads(gallery.Id, mediaId: photos[0])).Threads[0].Comments.Select(c => c.Text));

            Assert.True(await kit.DeleteComment(gallery.Id, ids[4]));
            Assert.DoesNotContain((await kit.Threads(gallery.Id, "all")).Threads, t => t.Id == ids[4]);
            Assert.DoesNotContain((await kit.Comments(gallery.Slug, jo)).Comments!, c => c.Id == ids[4] || c.ParentId == ids[4]);
            await Assert.ThrowsAsync<NotFoundException>(() => kit.DeleteComment(gallery.Id, ids[4]));
            await Assert.ThrowsAsync<NotFoundException>(() => kit.Reply(gallery.Id, ids[4], "Too late"));
        }

        [Fact]
        public async Task A_sites_export_holds_its_visitors_lists_and_the_comments_on_its_photos()
        {
            var (gallery, photos) = await Proofed();
            var jo = await Visitor(gallery.Slug);
            var list = (await kit.Favorite(gallery.Slug, jo, add: [photos[0], photos[1]])).List!;
            await kit.Note(gallery.Slug, jo, list.Id, photos[1], "Brighten");
            await kit.Submit(gallery.Slug, jo, list.Id, "These please");
            var comment = (await kit.Comment(gallery.Slug, jo, photos[0], "Too dark?")).Comment!;
            await Minutes(1);
            await kit.Reply(gallery.Id, comment.Id, "I'll lift it.");

            var export = await new ExportSiteQueryHandler(host.Context, host.TenantAccessor, world.Clock, null, world.Storage).Handle(new ExportSiteQuery(), default);

            var exported = Assert.Single(export.ClientGalleries!);
            var theirs = Assert.Single(exported.Lists!);
            Assert.Equal(("jo@example.com", "Jo", "My favorites", "These please"), (theirs.Email, theirs.Name, theirs.List, theirs.Message));
            Assert.NotNull(theirs.SentAt);
            Assert.Equal([new SiteExportClientGalleryFavorite("DSC_0042.jpg", null), new SiteExportClientGalleryFavorite("DSC_0001.jpg", "Brighten")], theirs.Photos);
            Assert.Equal([("DSC_0042.jpg", "jo@example.com", "Too dark?"), ("DSC_0042.jpg", "owner", "I'll lift it.")],
                exported.Comments!.Select(c => (c.FileName, c.By, c.Text)));
        }

        [Fact]
        public async Task A_set_with_a_limit_of_its_own_takes_no_more_of_its_photos_in_one_list()
        {
            var (gallery, photos) = await Proofed(4);
            var jo = await Visitor(gallery.Slug);
            var set = gallery.Sets[0];
            var update = new UpdateClientGallerySetCommandHandler(host.Context);

            // A gallery whose sets have no limit says nothing of one
            Assert.DoesNotContain("limit", JsonSerializer.Serialize((await kit.Media(gallery.Slug, jo)).List, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
            Assert.False(new UpdateClientGallerySetCommandValidator().Validate(new UpdateClientGallerySetCommand(gallery.Id, set.Id, set.Name, FavoriteLimit: 2001)).IsValid);

            var limited = await update.Handle(new UpdateClientGallerySetCommand(gallery.Id, set.Id, set.Name, FavoriteLimit: 2), CancellationToken.None);
            Assert.Equal(2, limited.FavoriteLimit);
            // Renaming it, as an older admin app does, leaves the limit alone
            Assert.Equal(2, (await update.Handle(new UpdateClientGallerySetCommand(gallery.Id, set.Id, "Portraits"), CancellationToken.None)).FavoriteLimit);
            Assert.Contains("\"limit\":2", JsonSerializer.Serialize((await kit.Media(gallery.Slug, jo)).List, new JsonSerializerOptions(JsonSerializerDefaults.Web)));

            // Three of a set that takes two, as the list's first photos: nothing is kept
            var tooMany = await kit.Favorite(gallery.Slug, jo, add: [photos[0], photos[1], photos[2]]);
            Assert.Equal(("set", 2, set.Id), (tooMany.Reason, tooMany.Max, tooMany.Set));
            Assert.Empty(host.Context.ClientGalleryFavorites);

            Assert.Equal(2, (await kit.Favorite(gallery.Slug, jo, add: [photos[0], photos[1]])).List!.Count);
            var over = await kit.Favorite(gallery.Slug, jo, add: [photos[2]]);
            Assert.Equal(("set", 2), (over.Reason, over.Max));
            // A swap fits: what is taken out is counted first
            Assert.Null((await kit.Favorite(gallery.Slug, jo, add: [photos[2]], remove: [photos[0]])).Reason);

            // 0 clears it, and the list takes more again
            Assert.Null((await update.Handle(new UpdateClientGallerySetCommand(gallery.Id, set.Id, "Portraits", FavoriteLimit: 0), CancellationToken.None)).FavoriteLimit);
            Assert.Equal(3, (await kit.Favorite(gallery.Slug, jo, add: [photos[3]])).List!.Count);
        }
    }
}
