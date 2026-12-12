using System.Text.Json;
using Elysian.Application.Features.ClientGalleries;
using Elysian.Application.Features.ClientGalleries.Commands;
using Elysian.Application.Features.ClientGalleries.Models;
using Elysian.Application.Features.ClientGalleries.Queries;
using Elysian.Domain.Constants;
using Elysian.Domain.Data;
using Elysian.Infrastructure.Settings;

namespace Elysian.Tests.ClientGalleries
{
    /// <summary>
    /// The rules of favorites and comments that need no database: who may do what and why not, in a fixed
    /// order; the settings a gallery keeps; what may be typed; and that nothing typed reaches the log
    /// </summary>
    public sealed class ClientGalleryProofingAccessTests
    {
        private static readonly DateTimeOffset Now = new(2026, 12, 4, 15, 0, 0, TimeSpan.Zero);
        private static readonly Guid GalleryId = Guid.Parse("11111111-2222-3333-4444-555555555555");

        private const ClientGalleryGrants None = ClientGalleryGrants.None;
        private const ClientGalleryGrants Email = ClientGalleryGrants.Email;
        private const ClientGalleryGrants Proven = ClientGalleryGrants.Email | ClientGalleryGrants.Contact;

        /// <summary>The host's ceilings, small enough to reach: 10 photos a list, 3 lists, 2 comments an hour, 5 ever</summary>
        private static readonly ClientGalleryProofingLimits Limits = new(MaxFavoritesPerList: 10, MaxListsPerVisitor: 3, CommentsPerVisitorPerHour: 2, MaxCommentsPerVisitor: 5);

        private static readonly ClientGalleryFavorites On = new() { Enabled = true, Comments = true };

        private static ClientGallery Gallery(ClientGalleryFavorites? favorites = null, string? code = null) => new()
        {
            GalleryId = GalleryId,
            Title = "Smith Wedding",
            Slug = "smith",
            Status = ClientGalleryStatus.Published,
            AccessCode = code,
            AccessVersion = 3,
            Favorites = favorites ?? On,
        };

        private static ClientGalleryDecision Visitor(ClientGallery gallery, ClientGalleryGrants grants) =>
            ClientGalleryAccess.Evaluate(gallery, "test", new ClientGalleryVisitorClaims("test", gallery.GalleryId, gallery.AccessVersion, Guid.NewGuid(), grants, Now.AddDays(1)), Now);

        private static ClientGalleryFavoriteList? List(string state) => state switch
        {
            "none" => null,
            "open" => new ClientGalleryFavoriteList { ListId = Guid.NewGuid(), Name = "Album" },
            "sent" => new ClientGalleryFavoriteList { ListId = Guid.NewGuid(), Name = "Album", SubmittedAt = Now.AddHours(-1) },
            _ => throw new ArgumentOutOfRangeException(nameof(state)),
        };

        // ---- The matrix

        /// <summary>
        /// what, settings, grants, on the contact list now, action, the list (none, open, sent), photos
        /// afterwards, lists the visitor has, comments this hour, comments ever, the answer
        /// </summary>
        public static MatrixRows Matrix()
        {
            var off = new ClientGalleryFavorites();
            var favoritesOnly = new ClientGalleryFavorites { Enabled = true };
            var commentsOnly = new ClientGalleryFavorites { Comments = true };
            var noNotes = On with { Notes = false };
            var contacts = On with { ContactsOnly = true };
            var unlocked = On with { LockOnSubmit = false };
            var album = On with { MaxPerList = 3 };
            var huge = On with { MaxPerList = 2000 };
            var twoLists = On with { MaxLists = 2 };
            var tenLists = On with { MaxLists = 10 };

            var rows = new MatrixRows
            {
                // 2. Off: each switch on its own, and notes
                { "everything off: read", off, Proven, true, "read", "none", 0, 0, 0, 0, "off" },
                { "everything off: comments", off, Proven, true, "comments-read", "none", 0, 0, 0, 0, "off" },
                { "a gallery from before: '{}'", ClientGalleryFavorites.FromJson("{}"), Proven, true, "add", "open", 1, 1, 0, 0, "off" },
                { "favorites on, comments off: add", favoritesOnly, Email, false, "add", "open", 1, 1, 0, 0, null },
                { "favorites on, comments off: comment", favoritesOnly, Email, false, "comment", "none", 0, 0, 0, 0, "off" },
                { "favorites on, comments off: read comments", favoritesOnly, Email, false, "comments-read", "none", 0, 0, 0, 0, "off" },
                { "favorites on, comments off: change a comment", favoritesOnly, Email, false, "comment-change", "none", 0, 0, 0, 0, "off" },
                { "comments on, favorites off: comment", commentsOnly, Email, false, "comment", "none", 0, 0, 0, 0, null },
                { "comments on, favorites off: read comments", commentsOnly, Email, false, "comments-read", "none", 0, 0, 0, 0, null },
                { "comments on, favorites off: read lists", commentsOnly, Email, false, "read", "none", 0, 0, 0, 0, "off" },
                { "comments on, favorites off: add", commentsOnly, Email, false, "add", "open", 1, 1, 0, 0, "off" },
                { "comments on, favorites off: remove", commentsOnly, Email, false, "remove", "open", 0, 1, 0, 0, "off" },
                { "comments on, favorites off: note", commentsOnly, Email, false, "note", "open", 0, 1, 0, 0, "off" },
                { "comments on, favorites off: new list", commentsOnly, Email, false, "list-create", "none", 0, 0, 0, 0, "off" },
                { "comments on, favorites off: rename", commentsOnly, Email, false, "list-change", "open", 0, 1, 0, 0, "off" },
                { "comments on, favorites off: send", commentsOnly, Email, false, "submit", "open", 3, 1, 0, 0, "off" },
                { "notes off: a note", noNotes, Email, false, "note", "open", 0, 1, 0, 0, "off" },
                { "notes off: adding is still allowed", noNotes, Email, false, "add", "open", 1, 1, 0, 0, null },
                { "notes on: a note", On, Email, false, "note", "open", 0, 1, 0, 0, null },
                { "not an action at all", On, Proven, true, "everything", "open", 0, 0, 0, 0, "off" },
                { "off wins over contact and email", off with { ContactsOnly = true }, None, false, "add", "sent", 99, 99, 99, 99, "off" },

                // 3. Contacts only: no grant, the grant, the grant but taken off the list
                { "contacts only, a stranger with an address", contacts, Email, false, "add", "open", 1, 1, 0, 0, "contact" },
                { "contacts only, on the list but never proved it", contacts, Email, true, "add", "open", 1, 1, 0, 0, "contact" },
                { "contacts only, proved it and still on the list", contacts, Proven, true, "add", "open", 1, 1, 0, 0, null },
                { "contacts only, proved it but taken off the list", contacts, Proven, false, "add", "open", 1, 1, 0, 0, "contact" },
                { "contacts only applies to reading", contacts, Email, false, "read", "none", 0, 0, 0, 0, "contact" },
                { "contacts only applies to comments", contacts, Email, false, "comment", "none", 0, 0, 0, 0, "contact" },
                { "contacts only applies to reading comments", contacts, Proven, false, "comments-read", "none", 0, 0, 0, 0, "contact" },
                { "contact before email", contacts, None, false, "add", "open", 1, 1, 0, 0, "contact" },
                { "contact before locked, full and wait", contacts, Email, false, "add", "sent", 99, 99, 99, 99, "contact" },

                // 4. An email address: known or not. A token whose row has gone has lost the grant (Backed).
                { "no address: read", On, None, false, "read", "none", 0, 0, 0, 0, "email" },
                { "no address: add", On, None, false, "add", "none", 1, 0, 0, 0, "email" },
                { "no address: comment", On, None, false, "comment", "none", 0, 0, 0, 0, "email" },
                { "no address: read comments", On, None, false, "comments-read", "none", 0, 0, 0, 0, "email" },
                { "the code and the PIN are not an address", On, ClientGalleryGrants.Code | ClientGalleryGrants.Pin, false, "add", "none", 1, 0, 0, 0, "email" },
                { "an address: read", On, Email, false, "read", "none", 0, 0, 0, 0, null },
                { "an address and no PIN: the PIN is never asked for", On, Email, false, "submit", "open", 3, 1, 0, 0, null },
                { "email before locked", On, None, false, "remove", "sent", 0, 1, 0, 0, "email" },
                { "email before empty", On, None, false, "submit", "open", 0, 1, 0, 0, "email" },

                // 5. A sent list, locked and not
                { "sent and locked: add", On, Email, false, "add", "sent", 1, 1, 0, 0, "locked" },
                { "sent and locked: remove", On, Email, false, "remove", "sent", 0, 1, 0, 0, "locked" },
                { "sent and locked: note", On, Email, false, "note", "sent", 0, 1, 0, 0, "locked" },
                { "sent and locked: rename or delete", On, Email, false, "list-change", "sent", 0, 1, 0, 0, "locked" },
                { "sent and locked: it can still be read", On, Email, false, "read", "sent", 0, 1, 0, 0, null },
                { "sent and locked: another list can be made", On, Email, false, "list-create", "sent", 0, 1, 0, 0, null },
                { "sent and locked: sending again is allowed and changes nothing", On, Email, false, "submit", "sent", 3, 1, 0, 0, null },
                { "sent and locked: sending again, even emptied since", On, Email, false, "submit", "sent", 0, 1, 0, 0, null },
                { "sent and locked: comments are another matter", On, Email, false, "comment", "sent", 0, 1, 0, 0, null },
                { "locked before full", album, Email, false, "add", "sent", 99, 1, 0, 0, "locked" },
                { "sent, not locked: add", unlocked, Email, false, "add", "sent", 1, 1, 0, 0, null },
                { "sent, not locked: remove", unlocked, Email, false, "remove", "sent", 0, 1, 0, 0, null },
                { "sent, not locked: note", unlocked, Email, false, "note", "sent", 0, 1, 0, 0, null },
                { "sent, not locked: rename", unlocked, Email, false, "list-change", "sent", 0, 1, 0, 0, null },
                { "sent, not locked: send again", unlocked, Email, false, "submit", "sent", 3, 1, 0, 0, null },
                { "sent, not locked: send again, emptied since", unlocked, Email, false, "submit", "sent", 0, 1, 0, 0, "empty" },
                { "not sent: rename", On, Email, false, "list-change", "open", 0, 1, 0, 0, null },

                // 6. Room: under, at and over the maximum; removes that make room are already counted
                { "the gallery's maximum: under", album, Email, false, "add", "open", 2, 1, 0, 0, null },
                { "the gallery's maximum: at", album, Email, false, "add", "open", 3, 1, 0, 0, null },
                { "the gallery's maximum: over", album, Email, false, "add", "open", 4, 1, 0, 0, "full" },
                { "the gallery's maximum: a batch whose removes make room", album, Email, false, "add", "open", 3, 1, 0, 0, null },
                { "no maximum of the gallery's own: the host's, at", On, Email, false, "add", "open", 10, 1, 0, 0, null },
                { "no maximum of the gallery's own: the host's, over", On, Email, false, "add", "open", 11, 1, 0, 0, "full" },
                { "a gallery's maximum above the host's: the host's", huge, Email, false, "add", "open", 11, 1, 0, 0, "full" },
                { "the first list, made by the first photo", On, Email, false, "add", "none", 1, 0, 0, 0, null },
                { "removing is never 'full'", album, Email, false, "remove", "open", 99, 1, 0, 0, null },
                { "a note is never 'full'", album, Email, false, "note", "open", 99, 1, 0, 0, null },

                // 7. Lists: under and at the maximum
                { "lists: under the gallery's maximum", twoLists, Email, false, "list-create", "none", 0, 1, 0, 0, null },
                { "lists: at the gallery's maximum", twoLists, Email, false, "list-create", "none", 0, 2, 0, 0, "lists" },
                { "lists: the default of five is above the host's three", On, Email, false, "list-create", "none", 0, 2, 0, 0, null },
                { "lists: at the host's maximum", tenLists, Email, false, "list-create", "none", 0, 3, 0, 0, "lists" },
                { "adding to a list is not making one", twoLists, Email, false, "add", "open", 1, 2, 0, 0, null },

                // 8. Empty
                { "sending a list with photos", On, Email, false, "submit", "open", 1, 1, 0, 0, null },
                { "sending a list with none", On, Email, false, "submit", "open", 0, 1, 0, 0, "empty" },

                // 9. Comments this hour, and ever
                { "comments: under the hour's limit", On, Email, false, "comment", "none", 0, 0, 1, 1, null },
                { "comments: at the hour's limit", On, Email, false, "comment", "none", 0, 0, 2, 2, "wait" },
                { "comments: at the limit for good", On, Email, false, "comment", "none", 0, 0, 0, 5, "wait" },
                { "comments: reading is never 'wait'", On, Email, false, "comments-read", "none", 0, 0, 99, 99, null },
                { "comments: changing one's own is never 'wait'", On, Email, false, "comment-change", "none", 0, 0, 99, 99, null },
                { "favorites are never 'wait'", On, Email, false, "add", "open", 1, 1, 99, 99, null },
            };
            return rows;
        }

        /// <summary>The rows of the matrix: more columns than the test framework's own typed rows hold</summary>
        public sealed class MatrixRows : System.Collections.Generic.IEnumerable<object?[]>
        {
            private readonly List<object?[]> rows = [];

            public void Add(string what, ClientGalleryFavorites favorites, ClientGalleryGrants grants, bool isContactNow, string action, string list, int photosAfter,
                int lists, int commentsThisHour, int commentsEver, string? reason) =>
                rows.Add([what, favorites, grants, isContactNow, action, list, photosAfter, lists, commentsThisHour, commentsEver, reason]);

            public IEnumerator<object?[]> GetEnumerator() => rows.GetEnumerator();

            System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
        }

        [Theory]
        [MemberData(nameof(Matrix))]
        public void Favoriting_and_commenting_are_allowed_or_refused_for_the_first_reason_in_the_agreed_order(string what, ClientGalleryFavorites favorites,
            ClientGalleryGrants grants, bool isContactNow, string action, string list, int photosAfter, int lists, int commentsThisHour, int commentsEver, string? reason)
        {
            var gallery = Gallery(favorites);

            var decision = ClientGalleryAccess.Proofing(gallery, Visitor(gallery, grants), isContactNow, action, Limits, List(list), photosAfter, lists,
                commentsThisHour, commentsEver);

            Assert.True(decision.Reason == reason, $"{what}: expected {reason ?? "allowed"}, was {decision.Reason ?? "allowed"}");
            Assert.Equal(reason == null, decision.Allowed);
        }

        [Fact]
        public void Every_action_is_in_the_matrix_and_every_reason_is_reached()
        {
            var rows = Matrix().Select(row => (Action: (string)row[4]!, Reason: (string?)row[10])).ToList();

            Assert.Empty(ClientGalleryProofingActions.All.Except(rows.Select(r => r.Action)));
            Assert.Equal(["contact", "email", "empty", "full", "lists", "locked", "off", "wait"], rows.Where(r => r.Reason != null).Select(r => r.Reason!).Distinct().Order());
            Assert.Equal(["read", "add", "remove", "note", "list-create", "list-change", "submit", "comments-read", "comment", "comment-change"],
                ClientGalleryProofingActions.All);
        }

        [Theory]
        [InlineData("read")]
        [InlineData("comments-read")]
        public void Reading_can_only_be_refused_for_the_first_four_reasons(string action)
        {
            // Everything that could refuse a change, at once
            var gallery = Gallery(On with { MaxPerList = 1, MaxLists = 1 });

            var decision = ClientGalleryAccess.Proofing(gallery, Visitor(gallery, Email), false, action, Limits, List("sent"), photosAfter: 99, lists: 99,
                commentsThisHour: 99, commentsEver: 99);

            Assert.True(decision.Allowed);
        }

        [Fact]
        public void A_visitor_who_may_not_view_the_gallery_is_refused_before_favorites_are_looked_at()
        {
            var gallery = Gallery(code: "ABC234");
            var noCode = ClientGalleryAccess.Evaluate(gallery, "test", null, Now);

            foreach (var action in ClientGalleryProofingActions.All)
            {
                var decision = ClientGalleryAccess.Proofing(gallery, noCode, true, action, Limits, List("open"), 1, 1);
                Assert.Equal(ClientGalleryProofingDecision.MayNotView, decision);
                Assert.False(decision.Allowed);
                Assert.Null(decision.Reason);
            }
            Assert.Empty(ClientGalleryAccess.ProofingNeeds(gallery, noCode, false));

            // A gallery with favorites off says nothing else to someone who has not typed the code either
            var off = Gallery(new ClientGalleryFavorites(), code: "ABC234");
            Assert.Equal(ClientGalleryProofingDecision.MayNotView, ClientGalleryAccess.ProofingGate(off, ClientGalleryAccess.Evaluate(off, "test", null, Now), false, "read"));
        }

        [Fact]
        public void A_token_whose_row_has_gone_no_longer_counts_as_an_email_address()
        {
            var gallery = Gallery(On with { ContactsOnly = true });
            var token = Visitor(gallery, Proven);

            // The row was removed: what was proven of an address goes with it
            var backed = ClientGalleryVisitors.Backed(token, null);
            Assert.Equal("contact", ClientGalleryAccess.Proofing(gallery, backed, true, "add", Limits, null, 1).Reason);

            var open = Gallery();
            Assert.Equal("email", ClientGalleryAccess.Proofing(open, ClientGalleryVisitors.Backed(Visitor(open, Proven), null), true, "add", Limits, null, 1).Reason);
            Assert.Equal("email", ClientGalleryAccess.Proofing(open, ClientGalleryVisitors.Backed(Visitor(open, Proven), new ClientGalleryVisitor()), true, "read", Limits).Reason);
            Assert.True(ClientGalleryAccess.Proofing(open, ClientGalleryVisitors.Backed(Visitor(open, Proven), new ClientGalleryVisitor { Email = "jo@example.com" }), true, "read", Limits).Allowed);
        }

        [Fact]
        public void What_a_visitor_still_has_to_do_is_named_in_the_order_the_page_asks()
        {
            var contacts = Gallery(On with { ContactsOnly = true });
            Assert.Equal(["contact", "email"], ClientGalleryAccess.ProofingNeeds(contacts, Visitor(contacts, None), false));
            Assert.Equal(["contact"], ClientGalleryAccess.ProofingNeeds(contacts, Visitor(contacts, Email), true));
            Assert.Equal(["contact"], ClientGalleryAccess.ProofingNeeds(contacts, Visitor(contacts, Proven), false));
            Assert.Empty(ClientGalleryAccess.ProofingNeeds(contacts, Visitor(contacts, Proven), true));

            var open = Gallery();
            Assert.Equal(["email"], ClientGalleryAccess.ProofingNeeds(open, Visitor(open, ClientGalleryGrants.Pin), false));
            Assert.Empty(ClientGalleryAccess.ProofingNeeds(open, Visitor(open, Email), false));

            // Either switch alone is enough to ask; neither is nothing to do
            var commentsOnly = Gallery(new ClientGalleryFavorites { Comments = true });
            Assert.Equal(["email"], ClientGalleryAccess.ProofingNeeds(commentsOnly, Visitor(commentsOnly, None), false));
            var off = Gallery(new ClientGalleryFavorites { ContactsOnly = true });
            Assert.Empty(ClientGalleryAccess.ProofingNeeds(off, Visitor(off, None), false));
        }

        [Fact]
        public void The_maximum_that_applies_is_the_gallerys_own_and_never_more_than_the_hosts()
        {
            Assert.Equal(10, ClientGalleryAccess.MaxPerList(On, Limits));
            Assert.Equal(3, ClientGalleryAccess.MaxPerList(On with { MaxPerList = 3 }, Limits));
            Assert.Equal(10, ClientGalleryAccess.MaxPerList(On with { MaxPerList = 2000 }, Limits));

            // The number a session includes is the most a list holds, unless clients may choose more
            Assert.Equal(4, ClientGalleryAccess.MaxPerList(On with { Included = 4 }, Limits));
            Assert.Equal(3, ClientGalleryAccess.MaxPerList(On with { Included = 4, MaxPerList = 3 }, Limits));
            Assert.Equal(10, ClientGalleryAccess.MaxPerList(On with { Included = 4, ExtrasAllowed = true }, Limits));
            Assert.Equal(6, ClientGalleryAccess.MaxPerList(On with { Included = 4, ExtrasAllowed = true, MaxPerList = 6 }, Limits));
            Assert.Equal(10, ClientGalleryAccess.MaxPerList(On with { ExtrasAllowed = false }, Limits));

            // What was stored before these existed reads as no count and no date
            var old = ClientGalleryFavorites.FromJson("{\"enabled\":true,\"maxPerList\":5}");
            Assert.Null(old.Included);
            Assert.False(old.ExtrasAllowed);
            Assert.Null(old.ChooseBy);
            var kept = ClientGalleryFavorites.FromJson((On with { Included = 25, ExtrasAllowed = true, ChooseBy = new DateOnly(2027, 1, 15) }).ToJson());
            Assert.Equal((25, true, new DateOnly(2027, 1, 15)), (kept.Included, kept.ExtrasAllowed, kept.ChooseBy));
            Assert.Equal(ClientGalleryFavoriteRules.Included, ClientGalleryFavoriteRules.Check(On with { Included = 0 }));
            Assert.Equal(ClientGalleryFavoriteRules.Included, ClientGalleryFavoriteRules.Check(On with { Included = 2001 }));
            Assert.Null(ClientGalleryFavoriteRules.Check(On with { Included = 25 }));
            Assert.Equal(3, ClientGalleryAccess.MaxLists(On, Limits));
            Assert.Equal(2, ClientGalleryAccess.MaxLists(On with { MaxLists = 2 }, Limits));

            var real = ClientGalleryProofing.LimitsFrom(new ClientGallerySettings());
            Assert.Equal(new ClientGalleryProofingLimits(2000, 10, 20, 500), real);
            Assert.Equal(2000, ClientGalleryAccess.MaxPerList(On, real));
            Assert.Equal(5, ClientGalleryAccess.MaxLists(On, real));
        }

        // ---- What a gallery keeps

        [Fact]
        public void A_gallery_from_before_favorites_has_them_off_and_a_new_one_has_favorites_on_and_comments_off()
        {
            // The column's default for rows that were there before the migration
            var before = ClientGalleryFavorites.FromJson("{}");
            Assert.False(before.Enabled);
            Assert.False(before.Comments);
            Assert.False(before.ContactsOnly);
            Assert.Null(before.MaxPerList);
            Assert.Equal(5, before.MaxLists);
            Assert.True(before.Notes);
            Assert.True(before.LockOnSubmit);
            Assert.Equal(before, ClientGalleryFavorites.Off);
            Assert.Equal(before, ClientGalleryFavorites.FromJson(null));
            Assert.Equal(before, new ClientGallery().Favorites);

            var made = ClientGalleryFavorites.ForNewGallery;
            Assert.Equal(new ClientGalleryFavorites { Enabled = true, Comments = false, ContactsOnly = false, MaxPerList = null, MaxLists = 5, Notes = true, LockOnSubmit = true }, made);

            // What the contract says a new gallery holds reads as the same thing
            Assert.Equal(made, ClientGalleryFavorites.FromJson("""{ "enabled": true }"""));
        }

        [Fact]
        public void The_favorites_settings_are_kept_in_the_agreed_shape()
        {
            var json = new ClientGalleryFavorites { Enabled = true, Comments = true, ContactsOnly = true, MaxPerList = 30, MaxLists = 2, Notes = false, LockOnSubmit = false }.ToJson();

            using var document = JsonDocument.Parse(json);
            Assert.Equal(["enabled", "comments", "contactsOnly", "maxPerList", "maxLists", "notes", "lockOnSubmit"], document.RootElement.EnumerateObject().Select(p => p.Name));
            Assert.Equal(json, ClientGalleryFavorites.FromJson(json).ToJson());
            Assert.Equal("""{"enabled":false,"comments":false,"contactsOnly":false,"maxPerList":null,"maxLists":5,"notes":true,"lockOnSubmit":true}""",
                ClientGalleryFavorites.Off.ToJson());
        }

        [Fact]
        public void The_settings_and_the_lengths_have_the_agreed_values()
        {
            var settings = new ClientGallerySettings();
            Assert.Equal(10, settings.MaxListsPerVisitor);
            Assert.Equal(2000, settings.MaxFavoritesPerList);
            Assert.Equal(100, settings.MaxFavoriteBatch);
            Assert.Equal(20, settings.CommentsPerVisitorPerHour);
            Assert.Equal(500, settings.MaxCommentsPerVisitor);
            Assert.Equal(15, settings.CommentEditMinutes);
            Assert.Equal(7, settings.DigestMaxDays);
            Assert.Equal(40, settings.DigestMaxLines);

            Assert.Equal("ClientGalleryNotices", ClientGalleryNoticeSettings.SectionName);
            Assert.True(new ClientGalleryNoticeSettings().DailyDigest);

            Assert.Equal((60, 1000, 500, 1000), (ClientGalleryFavoriteList.MaxNameLength, ClientGalleryFavoriteList.MaxMessageLength, ClientGalleryFavorite.MaxNoteLength,
                ClientGalleryComment.MaxTextLength));
            Assert.Equal("My favorites", ClientGalleryFavoriteList.DefaultName);
            Assert.Equal((2000, 10), (ClientGalleryFavorites.MaxPerListCeiling, ClientGalleryFavorites.MaxListsCeiling));
        }

        [Fact]
        public void The_names_the_page_and_the_admin_app_read_are_the_agreed_ones()
        {
            Assert.Equal(["photo", "set", "gallery", "list"], ClientGalleryDownloadKinds.All);
            Assert.True(ClientGalleryDownloadKinds.IsZip("list"));
            Assert.False(ClientGalleryDownloadKinds.IsZip("photo"));
            Assert.Equal("list", ClientGalleryArchiveScopes.List);
            Assert.Equal(("favorited", "submitted", "commented"),
                (ClientGalleryActivityKinds.Favorited, ClientGalleryActivityKinds.Submitted, ClientGalleryActivityKinds.Commented));
            Assert.Equal("digest", ClientGalleryEmailKinds.Digest);
            Assert.Equal(("off", "contact", "email", "locked", "full", "lists", "empty", "wait", "late", "replied"),
                (ClientGalleryProofingReasons.Off, ClientGalleryProofingReasons.Contact, ClientGalleryProofingReasons.Email, ClientGalleryProofingReasons.Locked,
                    ClientGalleryProofingReasons.Full, ClientGalleryProofingReasons.Lists, ClientGalleryProofingReasons.Empty, ClientGalleryProofingReasons.Wait,
                    ClientGalleryProofingReasons.Late, ClientGalleryProofingReasons.Replied));
            Assert.Equal("set", ClientGalleryProofingReasons.SetFull);
        }

        // ---- What may be typed

        [Fact]
        public void Favorites_requests_refuse_what_is_the_wrong_shape_or_too_long()
        {
            var id = Guid.NewGuid();
            var change = new ChangeClientGalleryFavoritesCommandValidator();
            Assert.True(change.Validate(new ChangeClientGalleryFavoritesCommand("smith", null, [id])).IsValid);
            Assert.True(change.Validate(new ChangeClientGalleryFavoritesCommand("smith", Guid.NewGuid(), null, [id])).IsValid);
            Assert.True(change.Validate(new ChangeClientGalleryFavoritesCommand("smith", null, [id], [Guid.NewGuid()])).IsValid);
            Assert.Equal("Choose at least one photo.", Assert.Single(change.Validate(new ChangeClientGalleryFavoritesCommand("smith")).Errors).ErrorMessage);
            Assert.Equal("Choose at least one photo.", Assert.Single(change.Validate(new ChangeClientGalleryFavoritesCommand("smith", null, [], [])).Errors).ErrorMessage);
            Assert.Equal("A photo can't be added and removed at the same time.",
                Assert.Single(change.Validate(new ChangeClientGalleryFavoritesCommand("smith", null, [id], [id])).Errors).ErrorMessage);
            Assert.False(change.Validate(new ChangeClientGalleryFavoritesCommand("smith", null, [Guid.Empty])).IsValid);
            Assert.False(change.Validate(new ChangeClientGalleryFavoritesCommand("smith", Guid.Empty, [id])).IsValid);
            Assert.False(change.Validate(new ChangeClientGalleryFavoritesCommand("../etc", null, [id])).IsValid);
            Assert.False(change.Validate(new ChangeClientGalleryFavoritesCommand("smith", null, [id], Token: new string('a', 513))).IsValid);
            Assert.False(change.Validate(new ChangeClientGalleryFavoritesCommand("smith", null, [.. Enumerable.Range(0, 1001).Select(_ => Guid.NewGuid())])).IsValid);

            var note = new SetClientGalleryFavoriteNoteCommandValidator();
            Assert.True(note.Validate(new SetClientGalleryFavoriteNoteCommand("smith", id, id, new string('n', 500))).IsValid);
            Assert.True(note.Validate(new SetClientGalleryFavoriteNoteCommand("smith", id, id, "  " + new string('n', 500) + "  ")).IsValid);
            Assert.True(note.Validate(new SetClientGalleryFavoriteNoteCommand("smith", id, id, null)).IsValid);
            Assert.True(note.Validate(new SetClientGalleryFavoriteNoteCommand("smith", id, id, "")).IsValid);
            Assert.Equal("A note can be up to 500 characters.",
                Assert.Single(note.Validate(new SetClientGalleryFavoriteNoteCommand("smith", id, id, new string('n', 501))).Errors).ErrorMessage);
            Assert.False(note.Validate(new SetClientGalleryFavoriteNoteCommand("smith", Guid.Empty, id, "x")).IsValid);
            Assert.False(note.Validate(new SetClientGalleryFavoriteNoteCommand("smith", id, Guid.Empty, "x")).IsValid);

            var create = new CreateClientGalleryFavoriteListCommandValidator();
            Assert.True(create.Validate(new CreateClientGalleryFavoriteListCommand("smith", new string('a', 60))).IsValid);
            Assert.True(create.Validate(new CreateClientGalleryFavoriteListCommand("smith", "  " + new string('a', 60) + " ")).IsValid);
            foreach (var name in new[] { null, "", "   ", new string('a', 61) })
            {
                Assert.Equal("Give the list a name of up to 60 characters.",
                    Assert.Single(create.Validate(new CreateClientGalleryFavoriteListCommand("smith", name)).Errors).ErrorMessage);
                Assert.False(new RenameClientGalleryFavoriteListCommandValidator().Validate(new RenameClientGalleryFavoriteListCommand("smith", id, name)).IsValid);
            }
            Assert.True(new RenameClientGalleryFavoriteListCommandValidator().Validate(new RenameClientGalleryFavoriteListCommand("smith", id, "Album")).IsValid);
            Assert.False(new RenameClientGalleryFavoriteListCommandValidator().Validate(new RenameClientGalleryFavoriteListCommand("smith", Guid.Empty, "Album")).IsValid);
            Assert.False(new RemoveClientGalleryFavoriteListCommandValidator().Validate(new RemoveClientGalleryFavoriteListCommand("smith", Guid.Empty)).IsValid);
            Assert.True(new RemoveClientGalleryFavoriteListCommandValidator().Validate(new RemoveClientGalleryFavoriteListCommand("smith", id)).IsValid);

            var submit = new SubmitClientGalleryFavoriteListCommandValidator();
            Assert.True(submit.Validate(new SubmitClientGalleryFavoriteListCommand("smith", id)).IsValid);
            Assert.True(submit.Validate(new SubmitClientGalleryFavoriteListCommand("smith", id, new string('m', 1000))).IsValid);
            Assert.Equal("Your message can be up to 1,000 characters.",
                Assert.Single(submit.Validate(new SubmitClientGalleryFavoriteListCommand("smith", id, new string('m', 1001))).Errors).ErrorMessage);
            Assert.False(submit.Validate(new SubmitClientGalleryFavoriteListCommand("smith", Guid.Empty)).IsValid);

            Assert.True(new GetClientGalleryFavoritesQueryValidator().Validate(new GetClientGalleryFavoritesQuery("smith")).IsValid);
            Assert.False(new GetClientGalleryFavoritesQueryValidator().Validate(new GetClientGalleryFavoritesQuery("../etc")).IsValid);
        }

        [Fact]
        public void Comment_requests_refuse_what_is_the_wrong_shape_or_too_long()
        {
            var id = Guid.NewGuid();
            var add = new AddClientGalleryCommentCommandValidator();
            Assert.True(add.Validate(new AddClientGalleryCommentCommand("smith", id, new string('c', 1000))).IsValid);
            Assert.True(add.Validate(new AddClientGalleryCommentCommand("smith", id, "<b>Hello</b>", id)).IsValid);
            foreach (var text in new[] { null, "", "  \r\n ", new string('c', 1001) })
            {
                Assert.Equal("Write a comment of up to 1,000 characters.", Assert.Single(add.Validate(new AddClientGalleryCommentCommand("smith", id, text)).Errors).ErrorMessage);
                Assert.False(new EditClientGalleryCommentCommandValidator().Validate(new EditClientGalleryCommentCommand("smith", id, text)).IsValid);
                Assert.False(new ReplyToClientGalleryCommentCommandValidator().Validate(new ReplyToClientGalleryCommentCommand(id, id, text!)).IsValid);
            }
            Assert.False(add.Validate(new AddClientGalleryCommentCommand("smith", Guid.Empty, "Hello")).IsValid);
            Assert.False(add.Validate(new AddClientGalleryCommentCommand("smith", id, "Hello", Guid.Empty)).IsValid);
            Assert.True(new EditClientGalleryCommentCommandValidator().Validate(new EditClientGalleryCommentCommand("smith", id, "Hello")).IsValid);
            Assert.False(new EditClientGalleryCommentCommandValidator().Validate(new EditClientGalleryCommentCommand("smith", Guid.Empty, "Hello")).IsValid);
            Assert.False(new RemoveClientGalleryCommentCommandValidator().Validate(new RemoveClientGalleryCommentCommand("smith", Guid.Empty)).IsValid);
            Assert.True(new RemoveClientGalleryCommentCommandValidator().Validate(new RemoveClientGalleryCommentCommand("smith", id)).IsValid);
            Assert.True(new GetClientGalleryCommentsQueryValidator().Validate(new GetClientGalleryCommentsQuery("smith")).IsValid);
            Assert.True(new ReplyToClientGalleryCommentCommandValidator().Validate(new ReplyToClientGalleryCommentCommand(id, id, "Yes, done.")).IsValid);

            var threads = new GetClientGalleryCommentThreadsQueryValidator();
            Assert.True(threads.Validate(new GetClientGalleryCommentThreadsQuery(id)).IsValid);
            Assert.True(threads.Validate(new GetClientGalleryCommentThreadsQuery(id, "resolved", id, "50", 200)).IsValid);
            Assert.False(threads.Validate(new GetClientGalleryCommentThreadsQuery(id, "closed")).IsValid);
            Assert.False(threads.Validate(new GetClientGalleryCommentThreadsQuery(id, Take: 201)).IsValid);
            Assert.False(threads.Validate(new GetClientGalleryCommentThreadsQuery(id, Before: "abc")).IsValid);
        }

        [Fact]
        public void A_request_written_to_the_log_shows_nothing_a_visitor_typed_and_no_token()
        {
            const string secret = "s3cr3t-typed";
            var id = Guid.NewGuid();
            object[] requests =
            [
                new GetClientGalleryFavoritesQuery("smith", secret),
                new ChangeClientGalleryFavoritesCommand("smith", id, [id], [Guid.NewGuid()], secret),
                new SetClientGalleryFavoriteNoteCommand("smith", id, id, secret, secret),
                new CreateClientGalleryFavoriteListCommand("smith", secret, secret),
                new RenameClientGalleryFavoriteListCommand("smith", id, secret, secret),
                new RemoveClientGalleryFavoriteListCommand("smith", id, secret),
                new SubmitClientGalleryFavoriteListCommand("smith", id, secret, secret),
                new GetClientGalleryCommentsQuery("smith", secret),
                new AddClientGalleryCommentCommand("smith", id, secret, id, secret),
                new EditClientGalleryCommentCommand("smith", id, secret, secret),
                new RemoveClientGalleryCommentCommand("smith", id, secret),
                new RequestClientGalleryArchiveCommand("smith", "list", null, "original", secret, id),
                new ReplyToClientGalleryCommentCommand(id, id, secret),
            ];

            // LoggingBehavior writes the request with its ToString
            Assert.All(requests, request => Assert.DoesNotContain(secret, request.ToString()));

            // Each public one prints as its own name and nothing else: no slug, no id
            Assert.All(requests.Take(12), request => Assert.Equal(request.GetType().Name, request.ToString()));
        }

        // ---- What the photographer may save

        public static TheoryData<ClientGalleryFavorites, string?> Saves() => new()
        {
            { On, null },
            { new ClientGalleryFavorites(), null },
            { On with { MaxPerList = 1 }, null },
            { On with { MaxPerList = 30, MaxLists = 1 }, null },
            { On with { MaxPerList = 2000, MaxLists = 10 }, null },
            { On with { MaxPerList = 0 }, ClientGalleryFavoriteRules.MaxPerList },
            { On with { MaxPerList = -5 }, ClientGalleryFavoriteRules.MaxPerList },
            { On with { MaxPerList = 2001 }, ClientGalleryFavoriteRules.MaxPerList },
            { On with { MaxLists = 0 }, ClientGalleryFavoriteRules.MaxLists },
            { On with { MaxLists = 11 }, ClientGalleryFavoriteRules.MaxLists },
            // The first thing wrong is the one that is said
            { On with { MaxPerList = 0, MaxLists = 0 }, ClientGalleryFavoriteRules.MaxPerList },
            // Checked even while favorites are off: the numbers are kept for when they are switched on
            { new ClientGalleryFavorites { MaxLists = 11 }, ClientGalleryFavoriteRules.MaxLists },
        };

        [Theory]
        [MemberData(nameof(Saves))]
        public void Favorites_settings_are_checked_with_a_plain_message_before_they_are_saved(ClientGalleryFavorites favorites, string? message)
        {
            var result = new UpdateClientGalleryCommandValidator().Validate(new UpdateClientGalleryCommand(Guid.NewGuid(), "Smith Wedding", "smith", null, null, null,
                Favorites: favorites));

            Assert.Equal(message == null, result.IsValid);
            if (message != null)
            {
                Assert.Equal(message, Assert.Single(result.Errors).ErrorMessage);
            }
        }

        [Fact]
        public void The_messages_about_favorites_settings_are_the_agreed_words()
        {
            Assert.Equal("The most photos in a list must be between 1 and 2,000, or no maximum.", ClientGalleryFavoriteRules.MaxPerList);
            Assert.Equal("Lists for each person must be between 1 and 10.", ClientGalleryFavoriteRules.MaxLists);
        }

        [Fact]
        public void Settings_sent_by_an_admin_app_take_the_defaults_for_what_they_leave_out()
        {
            // As the host reads a request body
            var read = JsonSerializer.Deserialize<ClientGalleryFavorites>("""{ "enabled": true, "comments": true }""", new JsonSerializerOptions(JsonSerializerDefaults.Web))!;

            Assert.Equal(new ClientGalleryFavorites { Enabled = true, Comments = true }, read);
            Assert.Equal((5, true, true), (read.MaxLists, read.Notes, read.LockOnSubmit));
        }

        // ---- The answers, as the host writes them

        [Fact]
        public void A_list_is_written_without_photos_and_notes_except_when_reading_the_lists()
        {
            var host = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
            var id = Guid.Parse("aaaaaaaa-0000-0000-0000-000000000001");
            var photo = Guid.Parse("bbbbbbbb-0000-0000-0000-000000000002");

            var bare = JsonSerializer.Serialize(new ClientGalleryFavoriteListModel(id, "My favorites", true, 14, null, false, 2), host);
            Assert.Equal("""{"id":"aaaaaaaa-0000-0000-0000-000000000001","name":"My favorites","isDefault":true,"version":14,"submittedAt":null,"locked":false,"count":2}""", bare);

            var whole = JsonSerializer.Serialize(new ClientGalleryFavoriteListModel(id, "My favorites", true, 14, null, false, 1, [photo],
                new Dictionary<Guid, string> { [photo] = "Please brighten this one" }), host);
            Assert.EndsWith(""","count":1,"photos":["bbbbbbbb-0000-0000-0000-000000000002"],"notes":{"bbbbbbbb-0000-0000-0000-000000000002":"Please brighten this one"}}""", whole);

            Assert.Equal("""{"favorites":true,"comments":false,"needs":["email"]}""", JsonSerializer.Serialize(new ClientGalleryMyProofingModel(true, false, ["email"]), host));

            // A photo's marks are an array of three
            var counts = new ClientGalleryProofingCountsModel(4, 2, 3, 3, [new ClientGalleryProofingMediaEntry(photo, 3, 1)]);
            var json = JsonSerializer.Serialize(counts, host);
            Assert.Equal("""{"lists":4,"submitted":2,"people":3,"openComments":3,"media":[["bbbbbbbb-0000-0000-0000-000000000002",3,1]]}""", json);
            Assert.Equal(counts.Media[0], JsonSerializer.Deserialize<ClientGalleryProofingCountsModel>(json, host)!.Media[0]);
        }
    }
}
