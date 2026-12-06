using System.Text.Json;
using Azure.Storage;
using Azure.Storage.Blobs;
using Elysian.Application.Exceptions;
using Elysian.Application.Features.ClientGalleries;
using Elysian.Application.Features.ClientGalleries.Commands;
using Elysian.Application.Features.ClientGalleries.Models;
using Elysian.Application.Features.ClientGalleries.Queries;
using Elysian.Domain.Constants;
using Elysian.Domain.Data;
using Elysian.Infrastructure.Context;
using Elysian.Infrastructure.Services;
using Elysian.Infrastructure.Settings;
using Microsoft.Extensions.Options;

namespace Elysian.Tests.ClientGalleries
{
    /// <summary>
    /// The rules of delivery that need no database: who may download what and why not, the settings a gallery
    /// keeps, the names files are saved under, and the links that hand a file over
    /// </summary>
    public sealed class ClientGalleryDeliveryAccessTests
    {
        private static readonly DateTimeOffset Now = new(2026, 12, 4, 15, 0, 0, TimeSpan.Zero);
        private static readonly Guid GalleryId = Guid.Parse("11111111-2222-3333-4444-555555555555");

        private static ClientGallery Gallery(ClientGalleryDownloads? downloads = null, string? code = null, bool requireEmail = false) => new()
        {
            GalleryId = GalleryId,
            Title = "Smith Wedding",
            Slug = "smith",
            Status = ClientGalleryStatus.Published,
            AccessCode = code,
            AccessVersion = 3,
            Downloads = downloads ?? new ClientGalleryDownloads { Enabled = true },
            Privacy = new ClientGalleryPrivacy(requireEmail),
        };

        private static ClientGalleryDecision Visitor(ClientGallery gallery, ClientGalleryGrants grants) =>
            ClientGalleryAccess.Evaluate(gallery, "test", new ClientGalleryVisitorClaims("test", gallery.GalleryId, gallery.AccessVersion, Guid.NewGuid(), grants, Now.AddDays(1)), Now);

        private static readonly ClientGallerySet[] Open = [new ClientGallerySet { CanDownload = true }];
        private static readonly ClientGallerySet[] Closed = [new ClientGallerySet { CanDownload = false }];

        // ---- The gates

        [Fact]
        public void A_gallery_that_asks_for_an_address_asks_after_the_code_and_lets_in_whoever_gave_one()
        {
            var gallery = Gallery(code: "ABC234", requireEmail: true);

            Assert.Equal(["code", "email"], ClientGalleryAccess.Evaluate(gallery, "test", null, Now).Requires);
            Assert.Equal(["email"], Visitor(gallery, ClientGalleryGrants.Code).Requires);
            Assert.Equal(["code"], Visitor(gallery, ClientGalleryGrants.Email).Requires);
            Assert.True(Visitor(gallery, ClientGalleryGrants.Code | ClientGalleryGrants.Email).CanView);

            // With no code, the address is the only gate; a PIN or a contact's proof is not an address
            Assert.Equal(["email"], Visitor(Gallery(requireEmail: true), ClientGalleryGrants.Pin).Requires);
            Assert.True(Visitor(Gallery(requireEmail: true), ClientGalleryGrants.Email).CanView);
            Assert.True(ClientGalleryAccess.Evaluate(Gallery(), "test", null, Now).CanView);
        }

        // ---- May this visitor download this

        public static TheoryData<string, ClientGalleryDownloads, ClientGalleryGrants, bool, string, string, bool, string?> Matrix()
        {
            var on = new ClientGalleryDownloads { Enabled = true };
            var all = ClientGalleryGrants.Code | ClientGalleryGrants.Email | ClientGalleryGrants.Contact | ClientGalleryGrants.Pin;
            var everything = new ClientGalleryDownloads { Enabled = true, RequirePin = true, ContactsOnly = true, Limit = 5 };
            return new()
            {
                { "nothing asked", on, ClientGalleryGrants.None, false, "photo", "original", true, null },
                { "nothing asked, web", on, ClientGalleryGrants.None, false, "photo", "web", true, null },
                { "switched off", on with { Enabled = false }, all, true, "photo", "original", true, "off" },
                { "single photos off", on with { Photo = new ClientGalleryDownloadKind { Enabled = false } }, all, true, "photo", "original", true, "off" },
                { "size not offered", on with { Photo = new ClientGalleryDownloadKind { Sizes = ["web"] } }, all, true, "photo", "original", true, "off" },
                { "no such kind", on, all, true, "everything", "original", true, "off" },
                { "no such size", on, all, true, "photo", "huge", true, "off" },
                { "a ZIP while a limit is set", on with { Limit = 5 }, all, true, "gallery", "original", true, "off" },
                { "a set ZIP while a limit is set", on with { Limit = 5 }, all, true, "set", "web", true, "off" },
                { "ZIPs off", on with { Gallery = new ClientGalleryDownloadKind { Enabled = false } }, all, true, "set", "original", true, "off" },
                { "off wins over everything else", everything with { Enabled = false }, ClientGalleryGrants.None, false, "photo", "original", false, "off" },
                { "the photo's set is off", on, all, true, "photo", "original", false, "set-off" },
                { "the set asked for is off", on, all, true, "set", "original", false, "set-off" },
                { "set-off before contact", everything, ClientGalleryGrants.None, false, "photo", "original", false, "set-off" },
                { "contacts only, a stranger", everything, ClientGalleryGrants.Email | ClientGalleryGrants.Pin, false, "photo", "original", true, "contact" },
                { "contacts only, proof but off the list now", everything, all, false, "photo", "original", true, "contact" },
                { "contacts only, on the list but never proved it", everything, ClientGalleryGrants.Email | ClientGalleryGrants.Pin, true, "photo", "original", true, "contact" },
                { "a limit needs an address", on with { Limit = 5, RequirePin = true }, ClientGalleryGrants.Pin, false, "photo", "original", true, "email" },
                { "a ZIP needs an address", on with { RequirePin = true }, ClientGalleryGrants.Pin, false, "gallery", "original", true, "email" },
                { "a single photo with no limit needs none", on, ClientGalleryGrants.None, false, "photo", "original", true, null },
                { "email before pin", on with { Limit = 5, RequirePin = true }, ClientGalleryGrants.None, false, "photo", "original", true, "email" },
                { "the PIN", on with { RequirePin = true }, ClientGalleryGrants.Email, false, "photo", "original", true, "pin" },
                { "the PIN, for a contact too", everything, ClientGalleryGrants.Email | ClientGalleryGrants.Contact, true, "photo", "original", true, "pin" },
                { "everything passed", everything, all, true, "photo", "original", true, null },
                { "a ZIP with everything passed", everything with { Limit = null }, all, true, "gallery", "web", true, null },
            };
        }

        [Theory]
        [MemberData(nameof(Matrix))]
        public void A_download_is_allowed_or_refused_for_the_first_reason_in_the_agreed_order(string what, ClientGalleryDownloads downloads,
            ClientGalleryGrants grants, bool isContactNow, string kind, string size, bool setOpen, string? reason)
        {
            var gallery = Gallery(downloads);

            var decision = ClientGalleryAccess.Download(gallery, setOpen ? Open : Closed, Visitor(gallery, grants), isContactNow, kind, size, used: 0, granted: 0);

            Assert.True(decision.Reason == reason, $"{what}: expected {reason ?? "allowed"}, was {decision.Reason ?? "allowed"}");
            Assert.Equal(reason == null, decision.Allowed);
        }

        [Fact]
        public void A_visitor_who_may_not_view_the_gallery_is_refused_before_downloads_are_looked_at()
        {
            var gallery = Gallery(code: "ABC234");
            var decision = ClientGalleryAccess.Download(gallery, Open, ClientGalleryAccess.Evaluate(gallery, "test", null, Now), false, "photo", "original", 0, 0);

            Assert.Same(ClientGalleryDownloadDecision.MayNotView, decision);
            Assert.False(decision.Allowed);
            Assert.Null(decision.Reason);
        }

        [Fact]
        public void A_gallery_ZIP_leaves_out_the_sets_that_are_off_and_is_refused_only_when_none_is_left()
        {
            var gallery = Gallery();
            var visitor = Visitor(gallery, ClientGalleryGrants.Email);

            Assert.True(ClientGalleryAccess.Download(gallery, [.. Open, .. Closed], visitor, false, "gallery", "original", 0, 0, photos: 3).Allowed);
            Assert.Equal("off", ClientGalleryAccess.Download(gallery, Closed, visitor, false, "gallery", "original", 0, 0, photos: 3).Reason);
            Assert.Equal("off", ClientGalleryAccess.Download(gallery, Open, visitor, false, "gallery", "original", 0, 0, photos: 0).Reason);
        }

        public static TheoryData<string, ClientGalleryDownloads, ClientGalleryGrants, bool, string, ClientGallerySet[], int, string?> Lists()
        {
            var on = new ClientGalleryDownloads { Enabled = true };
            var all = ClientGalleryGrants.Code | ClientGalleryGrants.Email | ClientGalleryGrants.Contact | ClientGalleryGrants.Pin;
            var everything = new ClientGalleryDownloads { Enabled = true, RequirePin = true, ContactsOnly = true };
            ClientGallerySet[] mixed = [.. Open, .. Closed];
            return new()
            {
                { "nothing asked but an address", on, ClientGalleryGrants.Email, false, "original", Open, 3, null },
                { "web size", on, ClientGalleryGrants.Email, false, "web", Open, 3, null },
                { "downloads off", on with { Enabled = false }, all, true, "original", Open, 3, "off" },
                // It follows the gallery kind's switch and sizes, not the single photo's
                { "ZIPs off", on with { Gallery = new ClientGalleryDownloadKind { Enabled = false } }, all, true, "original", Open, 3, "off" },
                { "single photos off changes nothing", on with { Photo = new ClientGalleryDownloadKind { Enabled = false } }, all, true, "original", Open, 3, null },
                { "size not offered for ZIPs", on with { Gallery = new ClientGalleryDownloadKind { Sizes = ["web"] } }, all, true, "original", Open, 3, "off" },
                { "the size ZIPs do offer", on with { Gallery = new ClientGalleryDownloadKind { Sizes = ["web"] } }, all, true, "web", Open, 3, null },
                { "off while a limit is set", on with { Limit = 5 }, all, true, "original", Open, 3, "off" },
                // Sets that can't be downloaded are left out; it is refused only when none is left
                { "some sets off", on, ClientGalleryGrants.Email, false, "original", mixed, 2, null },
                { "every set off", on, ClientGalleryGrants.Email, false, "original", Closed, 2, "off" },
                { "no photo that can be downloaded", on, ClientGalleryGrants.Email, false, "original", mixed, 0, "off" },
                { "never set-off", everything, ClientGalleryGrants.None, false, "original", mixed, 2, "contact" },
                { "contacts only, off the list now", everything, all, false, "original", Open, 3, "contact" },
                { "a ZIP needs an address", on with { RequirePin = true }, ClientGalleryGrants.Pin, false, "original", Open, 3, "email" },
                { "the PIN", on with { RequirePin = true }, ClientGalleryGrants.Email, false, "original", Open, 3, "pin" },
                { "everything passed", everything, all, true, "original", mixed, 1, null },
            };
        }

        [Theory]
        [MemberData(nameof(Lists))]
        public void The_ZIP_of_a_list_follows_the_gallery_ZIPs_settings_and_leaves_out_the_sets_that_are_off(string what, ClientGalleryDownloads downloads,
            ClientGalleryGrants grants, bool isContactNow, string size, ClientGallerySet[] sets, int photos, string? reason)
        {
            var gallery = Gallery(downloads);

            var decision = ClientGalleryAccess.Download(gallery, sets, Visitor(gallery, grants), isContactNow, "list", size, used: 0, granted: 0, photos: photos);

            Assert.True(decision.Reason == reason, $"{what}: expected {reason ?? "allowed"}, was {decision.Reason ?? "allowed"}");
            Assert.Equal(reason == null, decision.Allowed);
        }

        [Theory]
        [InlineData(5, 0, 0, false, true, 5)]
        [InlineData(5, 4, 0, false, true, 1)]
        [InlineData(5, 5, 0, false, false, 0)]
        [InlineData(5, 5, 2, false, true, 2)]
        [InlineData(5, 7, 2, false, false, 0)]
        [InlineData(5, 9, 2, false, false, 0)]
        [InlineData(5, 5, 0, true, true, 0)]
        [InlineData(1, 0, 10000, false, true, 10001)]
        public void A_limit_counts_what_was_used_against_the_limit_and_what_was_given(int limit, int used, int gifted, bool again, bool allowed, int left)
        {
            var gallery = Gallery(new ClientGalleryDownloads { Enabled = true, Limit = limit });

            var decision = ClientGalleryAccess.Download(gallery, Open, Visitor(gallery, ClientGalleryGrants.Email), false, "photo", "original", used, gifted, alreadyDownloaded: again);

            Assert.Equal(allowed, decision.Allowed);
            Assert.Equal(allowed ? null : "limit", decision.Reason);
            Assert.Equal(left, decision.Left);
        }

        [Fact]
        public void What_a_visitor_still_has_to_do_is_named_in_the_order_the_page_asks()
        {
            var everything = Gallery(new ClientGalleryDownloads { Enabled = true, RequirePin = true, ContactsOnly = true, Limit = 5 });

            Assert.Equal(["contact", "email", "pin"], ClientGalleryAccess.Needs(everything, Visitor(everything, ClientGalleryGrants.None), false));
            Assert.Equal(["contact"], ClientGalleryAccess.Needs(everything, Visitor(everything, ClientGalleryGrants.Email | ClientGalleryGrants.Contact | ClientGalleryGrants.Pin), false));
            Assert.Empty(ClientGalleryAccess.Needs(everything, Visitor(everything, ClientGalleryGrants.Email | ClientGalleryGrants.Contact | ClientGalleryGrants.Pin), true));

            // No limit: an address is asked for only when a ZIP is requested
            var pin = Gallery(new ClientGalleryDownloads { Enabled = true, RequirePin = true });
            Assert.Equal(["pin"], ClientGalleryAccess.Needs(pin, Visitor(pin, ClientGalleryGrants.None), false));

            var off = Gallery(new ClientGalleryDownloads { Enabled = false, RequirePin = true });
            Assert.Empty(ClientGalleryAccess.Needs(off, Visitor(off, ClientGalleryGrants.None), false));
        }

        // ---- What a gallery keeps

        [Fact]
        public void A_gallery_from_before_delivery_has_downloads_off_and_a_new_one_has_them_on_behind_a_PIN()
        {
            // The column's default for rows that were there before the migration
            var before = ClientGalleryDownloads.FromJson("{}");
            Assert.False(before.Enabled);
            Assert.False(before.RequirePin);
            Assert.False(before.ContactsOnly);
            Assert.Null(before.Limit);
            Assert.Equal(["original", "web"], before.Photo.Sizes);
            Assert.False(ClientGalleryPrivacy.FromJson("{}").RequireEmail);
            Assert.False(ClientGalleryDownloads.Off.Enabled);

            var made = ClientGalleryDownloads.ForNewGallery;
            Assert.True(made.Enabled && made.RequirePin && made.Photo.Enabled && made.Gallery.Enabled);
            Assert.False(made.ContactsOnly);
            Assert.Null(made.Limit);

            Assert.Matches("^[0-9]{4}$", ClientGalleryPins.Generate());
        }

        [Fact]
        public void The_download_settings_are_kept_in_the_agreed_shape()
        {
            var json = new ClientGalleryDownloads
            {
                Enabled = true,
                Photo = new ClientGalleryDownloadKind { Sizes = ["web"] },
                Gallery = new ClientGalleryDownloadKind { Enabled = false },
                RequirePin = true,
                ContactsOnly = true,
                Limit = 20,
            }.ToJson();

            using var document = JsonDocument.Parse(json);
            Assert.Equal(["enabled", "photo", "gallery", "requirePin", "contactsOnly", "limit"], document.RootElement.EnumerateObject().Select(p => p.Name));
            Assert.Equal(["enabled", "sizes"], document.RootElement.GetProperty("photo").EnumerateObject().Select(p => p.Name));
            Assert.Equal("""{"requireEmail":true}""", new ClientGalleryPrivacy(true).ToJson());

            var read = ClientGalleryDownloads.FromJson(json);
            Assert.Equal(json, read.ToJson());
            Assert.Equal(20, read.Limit);
            Assert.False(read.Gallery.Enabled);

            // A column with nothing in it is "off"
            Assert.False(ClientGalleryDownloads.FromJson(null).Enabled);
        }

        [Theory]
        [InlineData("1234", true)]
        [InlineData("12345678", true)]
        [InlineData(" 1234 ", true)]
        [InlineData("123", false)]
        [InlineData("123456789", false)]
        [InlineData("12a4", false)]
        [InlineData("", false)]
        public void A_PIN_is_four_to_eight_digits(string typed, bool valid)
        {
            Assert.Equal(valid, ClientGalleryPins.IsValid(ClientGalleryPins.Normalize(typed)));
        }

        [Fact]
        public void A_PIN_is_matched_whole_and_nothing_matches_a_gallery_with_none()
        {
            Assert.True(ClientGalleryPins.Matches("4821", " 4821 "));
            Assert.False(ClientGalleryPins.Matches("4821", "4822"));
            Assert.False(ClientGalleryPins.Matches("4821", "482"));
            Assert.False(ClientGalleryPins.Matches("4821", null));
            Assert.False(ClientGalleryPins.Matches(null, ""));
            Assert.False(ClientGalleryPins.Matches(null, null));
        }

        [Theory]
        [InlineData("  Jo@Example.COM ", "jo@example.com", true)]
        [InlineData("jo@example.com", "jo@example.com", true)]
        [InlineData("jo", "jo", false)]
        [InlineData("jo@", "jo@", false)]
        [InlineData("jo smith@example.com", "jo smith@example.com", false)]
        [InlineData("Jo <jo@example.com>", "jo <jo@example.com>", false)]
        [InlineData("a@example.com,b@example.com", "a@example.com,b@example.com", false)]
        [InlineData("jo@example.com\r\nBcc: x@example.com", "jo@example.com\r\nbcc: x@example.com", false)]
        [InlineData("", "", false)]
        public void An_email_address_is_trimmed_and_lower_cased_and_must_be_one_plain_address(string typed, string kept, bool valid)
        {
            Assert.Equal(kept, ClientGalleryEmailAddresses.Normalize(typed));
            Assert.Equal(valid, ClientGalleryEmailAddresses.IsValid(ClientGalleryEmailAddresses.Normalize(typed)));
        }

        [Fact]
        public void The_settings_have_the_agreed_defaults()
        {
            var settings = new ClientGallerySettings();

            Assert.Equal(30, settings.WrongPinsPerHour);
            Assert.Equal(5, settings.WrongTriesPerVisitor);
            Assert.Equal(15, settings.VisitorLockMinutes);
            Assert.Equal(5000, settings.MaxVisitorsPerGallery);
            Assert.Equal(5, settings.DownloadUrlLifetimeMinutes);
            Assert.Equal(15, settings.ContactCodeMinutes);
            Assert.Equal(5, settings.ContactCodesPerEmailPerDay);
            Assert.Equal(30, settings.DailyEmailShare);
            Assert.Equal(5, settings.DailyEmailReserve);
            Assert.Equal(25, settings.MaxInvitationRecipients);
            Assert.Equal("gallery-archives", settings.ArchivesContainer);
            Assert.Equal(24, settings.ArchiveLinkLifetimeHours);
            Assert.Equal(7, settings.ArchiveDays);
            Assert.Equal(3L * 1024 * 1024 * 1024, settings.ArchivePartMaxBytes);
            Assert.Equal(900, settings.ArchivePartMaxFiles);
            Assert.Equal(2, settings.MaxArchivesBuilding);
        }

        // ---- File names and links

        [Theory]
        [InlineData("DSC_0042.jpg", null, "DSC_0042.jpg")]
        [InlineData("DSC_0042.NEF", ".jpg", "DSC_0042.jpg")]
        [InlineData("..\\..\\windows\\system32\\evil.jpg", null, "windowssystem32evil.jpg")]
        [InlineData("a/b:c*d?e\"f<g>h|i.jpg", null, "abcdefghi.jpg")]
        [InlineData("first\r\nSet-Cookie: x=1.jpg", null, "firstSet-Cookie x=1.jpg")]
        [InlineData("  .hidden.  ", null, "hidden")]
        [InlineData("", null, "photo-1")]
        [InlineData("...", null, "photo-1")]
        [InlineData("Свадьба 婚礼.jpg", null, "Свадьба 婚礼.jpg")]
        public void A_download_is_saved_under_the_photos_own_name_made_safe(string? fileName, string? extension, string expected)
        {
            Assert.Equal(expected, ClientGalleryFileNames.Safe(fileName, extension: extension));
        }

        [Fact]
        public void A_long_name_is_cut_before_its_extension_and_a_nameless_photo_is_numbered()
        {
            var name = ClientGalleryFileNames.Safe(new string('a', 300) + ".jpeg");
            Assert.Equal(ClientGalleryFileNames.MaxStem + 5, name.Length);
            Assert.EndsWith(".jpeg", name);
            Assert.Equal("photo-7.jpg", ClientGalleryFileNames.Safe(null, 7, ".jpg"));
        }

        [Theory]
        [InlineData("DSC_0042.jpg", "attachment; filename=\"DSC_0042.jpg\"; filename*=UTF-8''DSC_0042.jpg")]
        [InlineData("Jo's \"best\"; shot 100%.jpg", "attachment; filename=\"Jo's best_ shot 100_.jpg\"; filename*=UTF-8''Jo%27s%20best%3B%20shot%20100%25.jpg")]
        [InlineData("婚礼.jpg", "attachment; filename=\"__.jpg\"; filename*=UTF-8''%E5%A9%9A%E7%A4%BC.jpg")]
        public void The_header_that_names_a_download_cant_be_ended_early_by_the_name(string fileName, string header)
        {
            Assert.Equal(header, ClientGalleryFileNames.ContentDisposition(fileName));
            Assert.DoesNotContain('\n', ClientGalleryFileNames.ContentDisposition("a\r\nb.jpg"));
        }

        [Theory]
        [InlineData("image/jpeg", "image/jpeg")]
        [InlineData("image/x-nikon-nef", "image/x-nikon-nef")]
        [InlineData("image/svg+xml", "image/svg+xml")]
        [InlineData("text/html; charset=utf-8", "application/octet-stream")]
        [InlineData("image/jpeg\r\nX: y", "application/octet-stream")]
        [InlineData("jpeg", "application/octet-stream")]
        [InlineData("", "application/octet-stream")]
        [InlineData(null, "application/octet-stream")]
        public void A_download_says_what_kind_of_file_it_is_only_in_plain_characters(string? contentType, string expected)
        {
            Assert.Equal(expected, AzureClientGalleryStorage.SafeContentType(contentType));
        }

        private static AzureClientGalleryStorage RealStorage()
        {
            // A made-up account and key: a link is signed here, and nothing is ever sent anywhere
            var key = Convert.ToBase64String(Enumerable.Range(0, 64).Select(i => (byte)i).ToArray());
            var client = new BlobServiceClient(new Uri("https://elysiantest.blob.core.windows.net"), new StorageSharedKeyCredential("elysiantest", key));
            return new AzureClientGalleryStorage(client, Options.Create(new AzureStorageSettings { AccountKey = key }), Options.Create(new ClientGallerySettings()));
        }

        private static Dictionary<string, string> Query(Uri uri) => uri.Query.TrimStart('?').Split('&')
            .Select(p => p.Split('=', 2)).ToDictionary(p => p[0], p => Uri.UnescapeDataString(p[1].Replace('+', ' ')));

        [Fact]
        public async Task A_download_link_reads_one_file_for_a_few_minutes_over_https_and_answers_as_an_attachment()
        {
            var storage = RealStorage();
            var before = DateTimeOffset.UtcNow;

            var original = await storage.CreateOriginalDownloadUriAsync("test/galleries/g/originals/m/DSC_0042.NEF", TimeSpan.FromMinutes(5), "DSC_0042.NEF", "image/x-nikon-nef");
            var web = await storage.CreateMediaDownloadUriAsync("test/galleries/g/media/m/v1/web.jpg", TimeSpan.FromMinutes(5), "DSC \"0042\".jpg", "image/jpeg");

            Assert.Equal("https://elysiantest.blob.core.windows.net/gallery-originals/test/galleries/g/originals/m/DSC_0042.NEF", original.GetLeftPart(UriPartial.Path));
            Assert.Equal("https://elysiantest.blob.core.windows.net/gallery-media/test/galleries/g/media/m/v1/web.jpg", web.GetLeftPart(UriPartial.Path));

            foreach (var (link, disposition, type) in new[]
            {
                (original, "attachment; filename=\"DSC_0042.NEF\"; filename*=UTF-8''DSC_0042.NEF", "image/x-nikon-nef"),
                (web, "attachment; filename=\"DSC 0042.jpg\"; filename*=UTF-8''DSC%200042.jpg", "image/jpeg"),
            })
            {
                var query = Query(link);
                Assert.Equal("r", query["sp"]);
                Assert.Equal("b", query["sr"]);
                Assert.Equal("https", query["spr"]);
                Assert.Equal(disposition, query["rscd"]);
                Assert.Equal(type, query["rsct"]);
                Assert.NotEmpty(query["sig"]);

                var expires = DateTimeOffset.Parse(query["se"], null, System.Globalization.DateTimeStyles.AssumeUniversal);
                Assert.InRange(expires, before.AddMinutes(4.9), DateTimeOffset.UtcNow.AddMinutes(5.1));
            }
        }

        // ---- Hashes

        [Fact]
        public void A_visitor_is_found_again_by_a_keyed_hash_that_is_different_for_every_site_and_gallery()
        {
            var world = new GalleryWorld();
            var hashes = world.Hashes;

            var key = hashes.VisitorKey("test", GalleryId, "203.0.113.7", "Mozilla/5.0");
            Assert.Matches("^[0-9a-f]{64}$", key);
            Assert.Equal(key, hashes.VisitorKey("test", GalleryId, "203.0.113.7", "Mozilla/5.0"));
            Assert.NotEqual(key, hashes.VisitorKey("other", GalleryId, "203.0.113.7", "Mozilla/5.0"));
            Assert.NotEqual(key, hashes.VisitorKey("test", Guid.NewGuid(), "203.0.113.7", "Mozilla/5.0"));
            Assert.NotEqual(key, hashes.VisitorKey("test", GalleryId, "203.0.113.8", "Mozilla/5.0"));
            Assert.NotEqual(key, hashes.VisitorKey("test", GalleryId, "203.0.113.7", "Safari"));
            Assert.DoesNotContain("203.0.113.7", key);

            // Nothing to find anyone by without an address
            Assert.Null(hashes.VisitorKey("test", GalleryId, null, "Mozilla/5.0"));
            Assert.Null(hashes.VisitorKey("test", GalleryId, " ", "Mozilla/5.0"));

            // A browser name of any length is cut before it is hashed
            Assert.Equal(hashes.VisitorKey("test", GalleryId, "203.0.113.7", new string('a', 256)), hashes.VisitorKey("test", GalleryId, "203.0.113.7", new string('a', 5000)));

            var code = hashes.ContactCode("test", GalleryId, "jo@example.com", "123456");
            Assert.Matches("^[0-9a-f]{64}$", code);
            Assert.NotEqual(code, hashes.ContactCode("test", GalleryId, "sam@example.com", "123456"));
            Assert.NotEqual(code, hashes.ContactCode("test", GalleryId, "jo@example.com", "123457"));
            Assert.NotEqual(code, hashes.ContactCode("other", GalleryId, "jo@example.com", "123456"));
            Assert.NotEqual(code, key);
        }

        // ---- What may be typed

        public static readonly Type[] PublicRequests =
        [
            typeof(GetClientGalleryHeadQuery), typeof(EnterClientGalleryCommand), typeof(GetClientGalleryMediaQuery),
            typeof(VisitClientGalleryCommand), typeof(RegisterClientGalleryVisitorCommand), typeof(RequestClientGalleryContactCodeCommand),
            typeof(VerifyClientGalleryContactCommand), typeof(EnterClientGalleryPinCommand), typeof(RequestClientGalleryDownloadCommand),
            typeof(RequestClientGalleryArchiveCommand), typeof(GetClientGalleryArchiveQuery), typeof(RequestClientGalleryArchiveLinksCommand),
            // Favorites and comments
            typeof(GetClientGalleryFavoritesQuery), typeof(ChangeClientGalleryFavoritesCommand), typeof(SetClientGalleryFavoriteNoteCommand),
            typeof(CreateClientGalleryFavoriteListCommand), typeof(RenameClientGalleryFavoriteListCommand), typeof(RemoveClientGalleryFavoriteListCommand),
            typeof(SubmitClientGalleryFavoriteListCommand), typeof(GetClientGalleryCommentsQuery), typeof(AddClientGalleryCommentCommand),
            typeof(EditClientGalleryCommentCommand), typeof(RemoveClientGalleryCommentCommand),
            // The Worker's preview of a gallery's page
            typeof(GetClientGalleryPreviewQuery),
            // The Worker's read of a shared folder's page
            typeof(GetClientGalleryFolderQuery),
        ];

        [Fact]
        public void Every_public_request_has_a_validator_that_is_given_nothing_to_ask_the_database_with()
        {
            var validators = typeof(ElysianContext).Assembly.GetTypes()
                .Where(t => !t.IsAbstract && t.BaseType is { IsGenericType: true } && t.BaseType.GetGenericTypeDefinition() == typeof(FluentValidation.AbstractValidator<>))
                .ToDictionary(t => t.BaseType!.GetGenericArguments()[0]);

            Assert.All(PublicRequests, request =>
            {
                Assert.True(validators.TryGetValue(request, out var validator), $"{request.Name} has no validator");
                Assert.Empty(validator!.GetConstructors().Single().GetParameters());
                Assert.Empty(validator.GetFields(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public)
                    .Where(f => typeof(Microsoft.EntityFrameworkCore.DbContext).IsAssignableFrom(f.FieldType)));
            });
        }

        [Fact]
        public void Public_requests_refuse_what_is_the_wrong_shape_or_too_long()
        {
            var long300 = new string('a', 300) + "@example.com";

            Assert.False(new VisitClientGalleryCommandValidator().Validate(new VisitClientGalleryCommand("../etc")).IsValid);
            Assert.False(new VisitClientGalleryCommandValidator().Validate(new VisitClientGalleryCommand("smith", new string('a', 513))).IsValid);
            Assert.True(new VisitClientGalleryCommandValidator().Validate(new VisitClientGalleryCommand("smith", null, "2001:db8::1", new string('a', 5000))).IsValid);

            var register = new RegisterClientGalleryVisitorCommandValidator();
            Assert.True(register.Validate(new RegisterClientGalleryVisitorCommand("smith", " Jo@Example.com ", "Jo")).IsValid);
            Assert.Equal(ClientGalleryEmailAddresses.Invalid, Assert.Single(register.Validate(new RegisterClientGalleryVisitorCommand("smith", "jo")).Errors).ErrorMessage);
            Assert.False(register.Validate(new RegisterClientGalleryVisitorCommand("smith", null)).IsValid);
            Assert.False(register.Validate(new RegisterClientGalleryVisitorCommand("smith", long300 + long300)).IsValid);
            Assert.False(register.Validate(new RegisterClientGalleryVisitorCommand("smith", "jo@example.com", new string('n', 161))).IsValid);

            Assert.False(new RequestClientGalleryContactCodeCommandValidator().Validate(new RequestClientGalleryContactCodeCommand("smith", "not an address")).IsValid);
            Assert.False(new VerifyClientGalleryContactCommandValidator().Validate(new VerifyClientGalleryContactCommand("smith", "jo@example.com", new string('1', 17))).IsValid);
            Assert.True(new VerifyClientGalleryContactCommandValidator().Validate(new VerifyClientGalleryContactCommand("smith", "jo@example.com", "123 456")).IsValid);
            Assert.False(new EnterClientGalleryPinCommandValidator().Validate(new EnterClientGalleryPinCommand("smith", new string('1', 17))).IsValid);
            Assert.True(new EnterClientGalleryPinCommandValidator().Validate(new EnterClientGalleryPinCommand("smith", null)).IsValid);

            var download = new RequestClientGalleryDownloadCommandValidator();
            Assert.True(download.Validate(new RequestClientGalleryDownloadCommand("smith", Guid.NewGuid(), "web")).IsValid);
            Assert.False(download.Validate(new RequestClientGalleryDownloadCommand("smith", Guid.Empty, "web")).IsValid);
            Assert.False(download.Validate(new RequestClientGalleryDownloadCommand("smith", Guid.NewGuid(), "huge")).IsValid);
            Assert.False(download.Validate(new RequestClientGalleryDownloadCommand("smith", Guid.NewGuid(), null)).IsValid);
        }

        [Fact]
        public void A_request_written_to_the_log_shows_nothing_a_visitor_typed_and_no_code_or_PIN()
        {
            const string secret = "s3cr3t-typed";
            object[] requests =
            [
                new EnterClientGalleryCommand("smith", secret, secret, secret, secret),
                new GetClientGalleryMediaQuery("smith", secret),
                new GetClientGalleryMediaQuery("smith", secret, secret, secret),
                new VisitClientGalleryCommand("smith", secret, secret, secret),
                new VisitClientGalleryCommand("smith", secret, secret, secret, secret),
                new GetClientGalleryPreviewQuery(secret),
                new GetClientGalleryFolderQuery(secret),
                new ClientGalleryPreviewLinkModel(secret, DateTimeOffset.UnixEpoch),
                new RegisterClientGalleryVisitorCommand("smith", secret, secret, secret, secret, secret),
                new RequestClientGalleryContactCodeCommand("smith", secret, secret, secret, secret),
                new VerifyClientGalleryContactCommand("smith", secret, secret, secret, secret, secret),
                new EnterClientGalleryPinCommand("smith", secret, secret, secret, secret),
                new RequestClientGalleryDownloadCommand("smith", Guid.NewGuid(), "web", secret),
                new UpdateClientGalleryCommand(Guid.NewGuid(), "Title", "smith", null, null, secret,
                    Downloads: new ClientGalleryDownloadsModel(true, new ClientGalleryDownloadKind(), new ClientGalleryDownloadKind(), true, secret, false, null, null)),
            ];

            // LoggingBehavior writes the request with its ToString
            Assert.All(requests, request => Assert.DoesNotContain(secret, request.ToString()));
        }

        // ---- What the photographer may save

        private static UpdateClientGalleryCommand Save(ClientGalleryDownloadsModel downloads) =>
            new(Guid.NewGuid(), "Smith Wedding", "smith", null, null, null, Downloads: downloads);

        private static readonly ClientGalleryDownloadsModel Sound = new(true, new ClientGalleryDownloadKind(), new ClientGalleryDownloadKind(), true, "4821", false, null, null);

        public static TheoryData<ClientGalleryDownloadsModel, string?> Saves() => new()
        {
            { Sound, null },
            { Sound with { Pin = "12345678", Limit = 10000, ContactsOnly = true }, null },
            { Sound with { RequirePin = false, Pin = null }, null },
            { Sound with { Photo = new ClientGalleryDownloadKind { Enabled = false, Sizes = [] } }, null },
            { Sound with { Pin = "123" }, ClientGalleryDownloadRules.PinFormat },
            { Sound with { Pin = "12ab" }, ClientGalleryDownloadRules.PinFormat },
            { Sound with { Pin = "123456789" }, ClientGalleryDownloadRules.PinFormat },
            { Sound with { Pin = null }, ClientGalleryDownloadRules.PinRequired },
            { Sound with { Pin = " " }, ClientGalleryDownloadRules.PinRequired },
            { Sound with { Photo = new ClientGalleryDownloadKind { Sizes = [] } }, ClientGalleryDownloadRules.PhotoSizes },
            { Sound with { Gallery = new ClientGalleryDownloadKind { Sizes = [] } }, ClientGalleryDownloadRules.GallerySizes },
            { Sound with { Photo = new ClientGalleryDownloadKind { Sizes = ["raw"] } }, ClientGalleryDownloadRules.UnknownSize },
            { Sound with { Limit = 0 }, ClientGalleryDownloadRules.Limit },
            { Sound with { Limit = -1 }, ClientGalleryDownloadRules.Limit },
            { Sound with { Limit = 10001 }, ClientGalleryDownloadRules.Limit },
            { Sound with { Photo = null! }, ClientGalleryDownloadRules.Whole },
        };

        [Theory]
        [MemberData(nameof(Saves))]
        public void Download_settings_are_checked_with_a_plain_message_before_they_are_saved(ClientGalleryDownloadsModel downloads, string? message)
        {
            var result = new UpdateClientGalleryCommandValidator().Validate(Save(downloads));

            Assert.Equal(message == null, result.IsValid);
            if (message != null)
            {
                Assert.Equal(message, Assert.Single(result.Errors).ErrorMessage);
            }
        }

        [Fact]
        public void A_save_that_sends_no_download_settings_is_not_checked_for_them()
        {
            Assert.True(new UpdateClientGalleryCommandValidator().Validate(new UpdateClientGalleryCommand(Guid.NewGuid(), "Smith Wedding", "smith", null, null, null)).IsValid);
        }
    }
}
