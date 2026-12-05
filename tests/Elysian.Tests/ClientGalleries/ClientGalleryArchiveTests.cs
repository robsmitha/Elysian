using System.IO.Compression;
using System.Text.RegularExpressions;
using Elysian.Application.Exceptions;
using Elysian.Application.Features.ClientGalleries;
using Elysian.Application.Features.ClientGalleries.Commands;
using Elysian.Application.Features.ClientGalleries.Models;
using Elysian.Domain.Constants;
using Elysian.Domain.Data;
using Elysian.Domain.Platforms;
using Elysian.Infrastructure.Context;

namespace Elysian.Tests.ClientGalleries
{
    /// <summary>
    /// The ZIP of a set or a gallery from asking to downloading: when one is made and when the one that is
    /// there is the answer, the parts and what a retry does to them, the email with its link, the links
    /// themselves by both ways in, and the night's tidying. And that no ZIP, link or job reaches across to
    /// another gallery or another site.
    /// </summary>
    public sealed class ClientGalleryArchiveTests : IDisposable
    {
        private static readonly ElysianTenantInfo Other = new() { Id = "tenant-2", Identifier = "other", Name = "Other Site" };
        private const string NothingToSay = "Sent 0, waiting 0, cancelled 0, failed 0, download-ready 0";

        private readonly TestHost host = new();
        private readonly GalleryWorld world = new();
        private readonly GalleryKit kit;

        public ClientGalleryArchiveTests()
        {
            kit = GalleryKit.For(host, world);
            Address(kit, "smith.framenice.com");
        }

        public void Dispose() => host.Dispose();

        private static void Address(GalleryKit of, string hostName)
        {
            of.Context.TenantDomains.Add(new TenantDomain { Host = hostName, Kind = TenantDomainKinds.Subdomain, Status = TenantDomainStatuses.Active, IsPrimary = true });
            of.Context.SaveChanges();
        }

        private static ClientGalleryDownloadsModel NoPin(ClientGalleryDownloadsModel d) => d with { RequirePin = false };

        /// <summary>A published gallery with this many photos in its first set, and a visitor who has given an address</summary>
        private async Task<(ClientGalleryDetailModel Gallery, string Token, List<ClientGalleryMedia> Photos)> Open(int photos = 3, GalleryKit? of = null,
            Func<ClientGalleryDownloadsModel, ClientGalleryDownloadsModel>? downloads = null, string email = "jo@example.com", string title = "Smith Wedding")
        {
            of ??= kit;
            var (gallery, first) = await of.Published(downloads ?? NoPin, title: title);
            var all = new List<ClientGalleryMedia> { first };
            for (var i = 2; i <= photos; i++)
            {
                all.Add(await of.AddReadyPhoto(gallery.Id, gallery.Sets[0].Id, $"DSC_{i:0000}.jpg"));
            }
            for (var i = 0; i < all.Count; i++)
            {
                // Each photo its own bytes, so a ZIP can be checked file by file
                world.Storage.Originals[all[i].OriginalBlobName] = [.. Enumerable.Range(0, 5000).Select(n => (byte)(n + i))];
            }
            gallery = await of.Get(gallery.Id);
            var jo = await of.Register(gallery.Slug, email, "Jo");
            return (gallery, jo.Token!, all);
        }

        private async Task<ClientGalleryArchiveModel> Built(ClientGalleryDetailModel gallery, string token, string scope = "gallery", Guid? setId = null, string size = "original")
        {
            var asked = await kit.Archive(gallery.Slug, scope, setId, size, token);
            await kit.Drain("zip-part");
            await kit.Drain("zip-finish");
            return (await kit.ArchiveStatus(gallery.Slug, asked.Archive!.ArchiveId, token)).Archive!;
        }

        /// <summary>"{archiveId}.{token}" from the newest "download ready" email</summary>
        private (Guid ArchiveId, string LinkToken) Emailed()
        {
            var match = Regex.Match(world.Email.Sent[^1].TextBody, @"#archive=([0-9a-f-]{36})\.([A-Za-z0-9_-]+\.[A-Za-z0-9_-]+)");
            Assert.True(match.Success, "The email holds no download link");
            return (Guid.Parse(match.Groups[1].Value), match.Groups[2].Value);
        }

        private ClientGalleryArchive Row(Guid archiveId) => host.Context.ClientGalleryArchives.Single(a => a.ArchiveId == archiveId);

        private string Folder(Guid galleryId, Guid archiveId, string tenant = "test") => ClientGalleryPaths.ArchiveFolder(tenant, galleryId, archiveId);

        private List<string> PartsInStorage(Guid galleryId, Guid archiveId) =>
            [.. world.Storage.Archives.Keys.Where(k => k.StartsWith(Folder(galleryId, archiveId), StringComparison.Ordinal) && k.EndsWith(".zip")).Order()];

        // ---- Asking

        [Fact]
        public async Task Asking_for_a_ZIP_plans_it_queues_each_part_and_notes_who_is_waiting()
        {
            world.Settings.ArchivePartMaxFiles = 2;
            var (gallery, token, photos) = await Open(5);

            var asked = await kit.Archive(gallery.Slug, token: token);

            var archive = asked.Archive!;
            Assert.Equal((null, null, null), (asked.Reason, asked.Requires, asked.RetryAt));
            Assert.Equal(("building", 3, 0, 5, 0L, "jo@example.com", world.Clock.Now.AddDays(7)),
                (archive.Status, archive.Parts, archive.PartsDone, archive.Photos, archive.Bytes, archive.EmailTo, archive.ExpiresAt));

            var row = Row(archive.ArchiveId);
            Assert.Equal((gallery.Id, "gallery", null, "original", "Smith Wedding", host.Context.ClientGalleries.Single().ContentVersion),
                (row.GalleryId, row.Scope, row.SetId, row.Size, row.FileName, row.ContentVersion));

            // The plan is in storage before anything is queued, and is all that is there
            var manifest = ClientGalleryZipManifest.FromBytes(world.Storage.Archives[ClientGalleryPaths.ArchiveManifest("test", gallery.Id, archive.ArchiveId)].Content);
            Assert.Equal([2, 2, 1], manifest.Parts.Select(p => p.Files.Count));
            Assert.Equal(photos.Select(p => p.OriginalBlobName), manifest.Parts.SelectMany(p => p.Files).Select(f => f.Blob));
            Assert.Equal(["DSC_0042.jpg", "DSC_0002.jpg", "DSC_0003.jpg", "DSC_0004.jpg", "DSC_0005.jpg"], manifest.Parts.SelectMany(p => p.Files).Select(f => f.Name));
            Assert.Single(world.Storage.Archives);

            // One message per part, each naming its tenant, gallery, ZIP and part
            Assert.Equal([1, 2, 3], world.Queue.Of("zip-part").Select(m => m.Part!.Value));
            Assert.All(world.Queue.Of("zip-part"), m => Assert.Equal(("test", gallery.Id, archive.ArchiveId), (m.Tenant, m.GalleryId, m.ArchiveId!.Value)));
            var back = ClientGalleryJobMessage.Deserialize(world.Queue.Of("zip-part")[1].Serialize());
            Assert.Equal((archive.ArchiveId, 2), (back.ArchiveId!.Value, back.Part!.Value));

            var waiting = host.Context.ClientGalleryEmails.Single();
            Assert.Equal(("download-ready", "waiting", "jo@example.com", "Jo", archive.ArchiveId, null),
                (waiting.Kind, waiting.Status, waiting.ToEmail, waiting.ToName, waiting.ArchiveId!.Value, waiting.SentAt));
            var line = host.Context.ClientGalleryActivities.Single(a => a.Kind == ClientGalleryActivityKinds.ZipRequested);
            Assert.Equal(("jo@example.com", """{"kind":"gallery","size":"original","photos":5}"""), (line.Email, line.Detail));

            // Nothing was sent, no link was made, and nothing counts as downloaded yet
            Assert.Empty(world.Email.Sent);
            Assert.Empty(world.Storage.ArchiveLinks);
            Assert.Empty(host.Context.ClientGalleryDownloads);
        }

        [Fact]
        public async Task The_parts_are_written_the_ZIP_becomes_ready_and_the_visitor_is_emailed_a_link()
        {
            world.Settings.ArchivePartMaxFiles = 2;
            var (gallery, token, photos) = await Open(3);
            var asked = (await kit.Archive(gallery.Slug, token: token)).Archive!;

            Assert.Equal("Part 1 of 2 written with 2 photos; 1 done", await kit.Run(world.Queue.Of("zip-part")[0]));
            Assert.Equal(("building", 1), ((await kit.ArchiveStatus(gallery.Slug, asked.ArchiveId, token)).Archive!.Status, Row(asked.ArchiveId).PartsDone));
            Assert.Empty(world.Queue.Of("zip-finish"));

            Assert.Equal("Part 2 of 2 written with 1 photos; 2 done", await kit.Run(world.Queue.Of("zip-part")[1]));

            var status = (await kit.ArchiveStatus(gallery.Slug, asked.ArchiveId, token)).Archive!;
            var files = world.Storage.Archives.Where(a => a.Key.EndsWith(".zip")).ToList();
            Assert.Equal(("ready", 2, 2, files.Sum(f => f.Value.Content.LongLength), null), (status.Status, status.Parts, status.PartsDone, status.Bytes, status.EmailTo));
            Assert.Equal(world.Clock.Now, Row(asked.ArchiveId).ReadyAt);
            Assert.Equal([$"test/{gallery.Id:D}/{asked.ArchiveId:D}/part-1.zip", $"test/{gallery.Id:D}/{asked.ArchiveId:D}/part-2.zip"], PartsInStorage(gallery.Id, asked.ArchiveId));
            Assert.All(files, f => Assert.Equal("application/zip", f.Value.ContentType));

            // Each part opens, and holds the photos of its plan byte for byte
            using (var zip = new ZipArchive(new MemoryStream(files[0].Value.Content), ZipArchiveMode.Read))
            {
                Assert.Equal(["DSC_0042.jpg", "DSC_0002.jpg"], zip.Entries.Select(e => e.FullName));
                using var entry = zip.Entries[1].Open();
                var bytes = new MemoryStream();
                await entry.CopyToAsync(bytes);
                Assert.Equal(world.Storage.Originals[photos[1].OriginalBlobName], bytes.ToArray());
            }

            // Ready is what queues the email; nothing went before
            Assert.Empty(world.Email.Sent);
            var finish = Assert.Single(world.Queue.Of("zip-finish"));
            Assert.Equal((gallery.Id, asked.ArchiveId), (finish.GalleryId, finish.ArchiveId!.Value));

            Assert.Equal("Sent 1 of 1", await kit.Run(finish));

            var email = Assert.Single(world.Email.Sent);
            Assert.Equal(("jo@example.com", "Your download is ready: Smith Wedding"), (email.To, email.Subject));
            Assert.Contains("Hi Jo,", email.TextBody);
            Assert.Contains("The link works until 11 December 2026.", email.TextBody);
            var (archiveId, linkToken) = Emailed();
            Assert.Equal(asked.ArchiveId, archiveId);
            Assert.Contains($"Download photos: https://smith.framenice.com/g/{gallery.Slug}#archive={archiveId:D}.{linkToken}", email.TextBody);
            Assert.Contains($"<a href=\"https://smith.framenice.com/g/{gallery.Slug}#archive={archiveId:D}.{linkToken}\"", email.HtmlBody);
            // The email carries no storage address
            Assert.DoesNotContain("storage.example.com", email.HtmlBody);
            Assert.DoesNotContain("sig=", email.HtmlBody);
            Assert.Empty(world.Storage.ArchiveLinks);

            var sent = host.Context.ClientGalleryEmails.Single();
            Assert.Equal(("sent", world.Clock.Now, "Your download is ready: Smith Wedding", 1), (sent.Status, sent.SentAt, sent.Subject, sent.Attempts));
            // What is kept of the email is its words, never its link
            Assert.DoesNotContain(linkToken, sent.Message);
        }

        [Fact]
        public async Task A_part_that_is_already_there_is_not_written_again_and_the_count_is_what_is_really_in_storage()
        {
            world.Settings.ArchivePartMaxFiles = 1;
            var (gallery, token, _) = await Open(3);
            var asked = (await kit.Archive(gallery.Slug, token: token)).Archive!;
            var parts = world.Queue.Of("zip-part");

            await kit.Run(parts[1]);
            var written = world.Storage.Archives[ClientGalleryPaths.ArchivePart("test", gallery.Id, asked.ArchiveId, 2)].Content;
            Assert.Equal(1, world.Storage.ArchiveUploads);

            // The queue delivers part 2 again, twice
            Assert.Equal("Part 2 of 3 was already there; 1 done", await kit.Run(parts[1]));
            Assert.Equal("Part 2 of 3 was already there; 1 done", await kit.Run(parts[1]));

            Assert.Equal(1, world.Storage.ArchiveUploads);
            Assert.Same(written, world.Storage.Archives[ClientGalleryPaths.ArchivePart("test", gallery.Id, asked.ArchiveId, 2)].Content);
            Assert.Equal(("building", 1), (Row(asked.ArchiveId).Status, Row(asked.ArchiveId).PartsDone));

            await kit.Run(parts[0]);
            await kit.Run(parts[0]);
            Assert.Equal(("building", 2), (Row(asked.ArchiveId).Status, Row(asked.ArchiveId).PartsDone));

            await kit.Run(parts[2]);
            Assert.Equal(("ready", 3), (Row(asked.ArchiveId).Status, Row(asked.ArchiveId).PartsDone));
            Assert.Equal(3, world.Storage.ArchiveUploads);

            // A part delivered once more after the ZIP is ready changes nothing
            await kit.Run(parts[2]);
            Assert.Equal(("ready", 3, 3), (Row(asked.ArchiveId).Status, Row(asked.ArchiveId).PartsDone, world.Storage.ArchiveUploads));
        }

        [Fact]
        public async Task Two_finishes_send_one_email()
        {
            var (gallery, token, _) = await Open(2);
            var asked = (await kit.Archive(gallery.Slug, token: token)).Archive!;
            await kit.Drain("zip-part");
            // The part is delivered again after the ZIP is ready, so sending is asked for twice
            await kit.Run(world.Queue.Of("zip-part")[0]);
            Assert.Equal(2, world.Queue.Of("zip-finish").Count);

            Assert.Equal("Sent 1 of 1", await kit.Run(world.Queue.Of("zip-finish")[0]));
            Assert.Equal("Nobody was waiting", await kit.Run(world.Queue.Of("zip-finish")[1]));
            Assert.Equal("Nobody was waiting", await kit.Run(world.Queue.Of("zip-finish")[0]));

            Assert.Single(world.Email.Sent);
            Assert.Equal(NothingToSay, await kit.MailJob());
            Assert.Single(world.Email.Sent);
        }

        [Fact]
        public async Task A_part_that_fails_leaves_nothing_behind_and_is_written_whole_on_the_next_try()
        {
            var (gallery, token, photos) = await Open(2);
            var first = host.Context.ClientGalleryMedia.Single(m => m.MediaId == photos[0].MediaId);
            first.OriginalCrc32 = Crc32.Compute(world.Storage.Originals[first.OriginalBlobName]);
            await host.Context.SaveChangesAsync();
            var asked = (await kit.Archive(gallery.Slug, token: token)).Archive!;
            var part = world.Queue.Of("zip-part").Single();

            // The file in storage is not the file that was uploaded
            var good = world.Storage.Originals[first.OriginalBlobName];
            world.Storage.Originals[first.OriginalBlobName] = [.. good.Reverse()];
            await Assert.ThrowsAsync<ClientGalleryZipException>(() => kit.Run(part));

            Assert.Empty(PartsInStorage(gallery.Id, asked.ArchiveId));
            Assert.Equal(("building", 0), (Row(asked.ArchiveId).Status, Row(asked.ArchiveId).PartsDone));

            // Storage gives way as the last block goes up
            world.Storage.Originals[first.OriginalBlobName] = good;
            world.Storage.ArchiveCommitBroken = true;
            await Assert.ThrowsAsync<IOException>(() => kit.Run(part, dequeueCount: 2));
            Assert.Empty(PartsInStorage(gallery.Id, asked.ArchiveId));
            Assert.Equal("building", Row(asked.ArchiveId).Status);
            Assert.Empty(world.Email.Sent);

            world.Storage.ArchiveCommitBroken = false;
            Assert.Equal("Part 1 of 1 written with 2 photos; 1 done", await kit.Run(part, dequeueCount: 3));
            Assert.Equal(("ready", 1), (Row(asked.ArchiveId).Status, Row(asked.ArchiveId).PartsDone));
            using var zip = new ZipArchive(new MemoryStream(world.Storage.Archives[PartsInStorage(gallery.Id, asked.ArchiveId).Single()].Content), ZipArchiveMode.Read);
            Assert.Equal(2, zip.Entries.Count);
        }

        [Fact]
        public async Task A_part_that_fails_on_its_last_try_gives_the_ZIP_up_in_plain_words_and_asking_again_starts_afresh()
        {
            world.Settings.ArchivePartMaxFiles = 1;
            var (gallery, token, _) = await Open(2);
            var asked = (await kit.Archive(gallery.Slug, token: token)).Archive!;
            var parts = world.Queue.Of("zip-part");
            await kit.Run(parts[0]);
            world.Storage.Broken = true;

            await Assert.ThrowsAsync<IOException>(() => kit.Run(parts[1], dequeueCount: RunClientGalleryJobCommandHandler.LastTry - 1));
            Assert.Equal("building", Row(asked.ArchiveId).Status);

            // Still thrown, so the message is seen in the poison queue
            await Assert.ThrowsAsync<IOException>(() => kit.Run(parts[1], dequeueCount: RunClientGalleryJobCommandHandler.LastTry));

            var row = Row(asked.ArchiveId);
            Assert.Equal(("failed", ClientGalleryArchiveJobs.CouldNotBeMade, 1, null), (row.Status, row.Error, row.PartsDone, row.ReadyAt));
            Assert.DoesNotContain("Storage", row.Error);
            Assert.Equal("failed", (await kit.ArchiveStatus(gallery.Slug, asked.ArchiveId, token)).Archive!.Status);
            var email = host.Context.ClientGalleryEmails.Single();
            Assert.Equal(("failed", ClientGalleryArchiveJobs.EmailNoDownload, null), (email.Status, email.Error, email.SentAt));
            Assert.Empty(world.Email.Sent);
            Assert.Equal("failed", (await kit.ArchiveLinks(gallery.Slug, asked.ArchiveId, token: token)).Status);

            // The part's message, delivered again by mistake, writes nothing for a ZIP that was given up
            world.Storage.Broken = false;
            Assert.Equal(ClientGalleryArchiveJobs.GivenUp, await kit.Run(parts[1]));
            Assert.Single(PartsInStorage(gallery.Id, asked.ArchiveId));

            var again = (await kit.Archive(gallery.Slug, token: token)).Archive!;
            Assert.NotEqual(asked.ArchiveId, again.ArchiveId);
            Assert.Equal("building", again.Status);
            Assert.Equal(4, world.Queue.Of("zip-part").Count);
        }

        // ---- The one that is there

        [Fact]
        public async Task A_ZIP_of_the_same_photos_that_is_there_is_the_answer_and_anything_else_is_a_new_one()
        {
            var (gallery, token, _) = await Open(2);
            var second = await kit.AddSet(gallery.Id, "Party");
            await kit.AddReadyPhoto(gallery.Id, second.Id, "party.jpg");
            world.Settings.MaxArchivesBuilding = 10;

            var first = (await kit.Archive(gallery.Slug, token: token)).Archive!;

            // Being made: the same visitor asking again gets it, with nothing more queued or noted
            Assert.Equal(first.ArchiveId, (await kit.Archive(gallery.Slug, token: token)).Archive!.ArchiveId);
            Assert.Single(world.Queue.Of("zip-part"));
            Assert.Single(host.Context.ClientGalleryEmails);
            Assert.Single(host.Context.ClientGalleryActivities.Where(a => a.Kind == ClientGalleryActivityKinds.ZipRequested));

            // Someone else asking for the same gets it too, and an email of their own when it is ready
            var sam = (await kit.Register(gallery.Slug, "sam@example.com", "Sam")).Token!;
            var theirs = (await kit.Archive(gallery.Slug, token: sam)).Archive!;
            Assert.Equal((first.ArchiveId, "sam@example.com"), (theirs.ArchiveId, theirs.EmailTo));
            Assert.Single(world.Queue.Of("zip-part"));
            Assert.Equal(2, host.Context.ClientGalleryEmails.Count());

            await kit.Drain("zip-part");
            await kit.Drain("zip-finish");
            Assert.Equal(["jo@example.com", "sam@example.com"], world.Email.Sent.Select(e => e.To));
            Assert.Equal([ClientGalleryMailer.Pace], world.Waits);

            // Ready: it is the answer still, and nobody is emailed again
            var ready = (await kit.Archive(gallery.Slug, token: token)).Archive!;
            Assert.Equal((first.ArchiveId, "ready"), (ready.ArchiveId, ready.Status));
            Assert.Equal(2, host.Context.ClientGalleryEmails.Count());
            Assert.Single(host.Context.ClientGalleryArchives);

            // Another size, a set, another set: each is its own
            var web = (await kit.Archive(gallery.Slug, size: "web", token: token)).Archive!;
            var set = (await kit.Archive(gallery.Slug, "set", gallery.Sets[0].Id, token: token)).Archive!;
            var otherSet = (await kit.Archive(gallery.Slug, "set", second.Id, token: token)).Archive!;
            Assert.Equal(4, new[] { first.ArchiveId, web.ArchiveId, set.ArchiveId, otherSet.ArchiveId }.Distinct().Count());
            Assert.Equal(set.ArchiveId, (await kit.Archive(gallery.Slug, "set", gallery.Sets[0].Id, token: token)).Archive!.ArchiveId);
            Assert.Equal(("Smith Wedding (web size)", "Smith Wedding - Party"), (Row(web.ArchiveId).FileName, Row(otherSet.ArchiveId).FileName));

            // The gallery's photos change: the old ZIP is of other photos now
            await kit.AddReadyPhoto(gallery.Id, second.Id, "late.jpg");
            var after = (await kit.Archive(gallery.Slug, token: token)).Archive!;
            Assert.NotEqual(first.ArchiveId, after.ArchiveId);
            Assert.Equal(("building", 4), (after.Status, after.Photos));
        }

        [Fact]
        public async Task A_ZIP_past_its_time_is_not_handed_out_and_asking_makes_a_new_one()
        {
            var (gallery, token, _) = await Open(1);
            var first = await Built(gallery, token);
            Assert.Equal("ready", first.Status);

            world.Clock.Now = first.ExpiresAt;

            await Assert.ThrowsAsync<NotFoundException>(() => kit.ArchiveStatus(gallery.Slug, first.ArchiveId, token));
            await Assert.ThrowsAsync<GoneException>(() => kit.ArchiveLinks(gallery.Slug, first.ArchiveId, token: token));
            var again = (await kit.Archive(gallery.Slug, token: token)).Archive!;
            Assert.NotEqual(first.ArchiveId, again.ArchiveId);
            Assert.Equal("building", again.Status);
        }

        [Fact]
        public async Task A_gallery_makes_only_so_many_ZIPs_at_once()
        {
            world.Settings.MaxArchivesBuilding = 2;
            var (gallery, token, _) = await Open(1);
            await kit.Archive(gallery.Slug, token: token);
            await kit.Archive(gallery.Slug, size: "web", token: token);

            var busy = await kit.Archive(gallery.Slug, "set", gallery.Sets[0].Id, token: token);

            Assert.Equal((null, "busy", world.Clock.Now.AddMinutes(2)), (busy.Archive, busy.Reason, busy.RetryAt));
            Assert.Equal(2, host.Context.ClientGalleryArchives.Count());
            Assert.Equal(2, world.Queue.Of("zip-part").Count);
            Assert.Equal(2, host.Context.ClientGalleryEmails.Count());

            // One that is being made already is still the answer, however busy
            Assert.Equal("building", (await kit.Archive(gallery.Slug, token: token)).Archive!.Status);

            // One finishes, and there is room again
            await kit.Run(world.Queue.Of("zip-part")[0]);
            Assert.NotNull((await kit.Archive(gallery.Slug, "set", gallery.Sets[0].Id, token: token)).Archive);
            Assert.Equal(2, new Elysian.Infrastructure.Settings.ClientGallerySettings().MaxArchivesBuilding);
        }

        [Fact]
        public async Task A_ZIP_that_can_not_be_queued_is_not_left_looking_as_if_it_were_being_made()
        {
            var (gallery, token, _) = await Open(1);
            world.Queue.Broken = true;

            await Assert.ThrowsAsync<IOException>(() => kit.Archive(gallery.Slug, token: token));

            Assert.Equal(("failed", ClientGalleryArchiveJobs.CouldNotBeMade), (host.Context.ClientGalleryArchives.Single().Status, host.Context.ClientGalleryArchives.Single().Error));
            Assert.Equal("failed", host.Context.ClientGalleryEmails.Single().Status);
            world.Queue.Broken = false;
            Assert.Equal("building", (await kit.Archive(gallery.Slug, token: token)).Archive!.Status);
        }

        // ---- What goes in

        [Fact]
        public async Task A_ZIP_holds_exactly_what_the_visitor_is_shown_in_folders_when_there_is_more_than_one_set()
        {
            var (gallery, token, photos) = await Open(2);
            var party = await kit.AddSet(gallery.Id, "Party / Dancing");
            var partyPhoto = await kit.AddReadyPhoto(gallery.Id, party.Id, "DSC_0042.jpg");
            var hidden = await kit.AddReadyPhoto(gallery.Id, party.Id, "hidden.jpg");
            var mine = await kit.AddReadyPhoto(gallery.Id, party.Id, "private.jpg");
            var off = await kit.AddSet(gallery.Id, "Not for download");
            await kit.AddReadyPhoto(gallery.Id, off.Id, "off.jpg");
            var drafts = await kit.AddSet(gallery.Id, "Drafts");
            await kit.AddReadyPhoto(gallery.Id, drafts.Id, "draft.jpg");
            await kit.UpdateSet(gallery.Id, drafts.Id, "Drafts", visibility: "hidden");
            host.Context.ClientGalleryMedia.Single(m => m.MediaId == hidden.MediaId).IsHidden = true;
            host.Context.ClientGalleryMedia.Single(m => m.MediaId == mine.MediaId).IsClientPrivate = true;
            host.Context.ClientGalleryMedia.Single(m => m.MediaId == partyPhoto.MediaId).CapturedAt = new DateTimeOffset(2026, 6, 14, 16, 30, 0, TimeSpan.Zero);
            await host.Context.SaveChangesAsync();
            var command = await kit.Current(gallery.Id);
            await kit.Update(command with { Downloads = command.Downloads! with { SetsOff = [off.Id] } });

            var whole = await Built(gallery, token);

            Assert.Equal(("ready", 3), (whole.Status, whole.Photos));
            using (var zip = new ZipArchive(new MemoryStream(world.Storage.Archives[PartsInStorage(gallery.Id, whole.ArchiveId).Single()].Content), ZipArchiveMode.Read))
            {
                var first = gallery.Sets[0].Name;
                Assert.Equal([$"{first}/DSC_0042.jpg", $"{first}/DSC_0002.jpg", "Party  Dancing/DSC_0042.jpg"], zip.Entries.Select(e => e.FullName));
                Assert.Equal(new DateTime(2026, 6, 14, 16, 30, 0), zip.Entries[2].LastWriteTime.DateTime);
            }

            // One set: no folder, and at the web size every file is the JPEG made for it
            var web = await Built(gallery, token, "set", party.Id, "web");
            Assert.Equal(("ready", 1), (web.Status, web.Photos));
            using (var zip = new ZipArchive(new MemoryStream(world.Storage.Archives[PartsInStorage(gallery.Id, web.ArchiveId).Single()].Content), ZipArchiveMode.Read))
            {
                var entry = Assert.Single(zip.Entries);
                Assert.Equal(("DSC_0042.jpg", 700L), (entry.FullName, entry.Length));
            }
            var manifest = ClientGalleryZipManifest.FromBytes(world.Storage.Archives[ClientGalleryPaths.ArchiveManifest("test", gallery.Id, web.ArchiveId)].Content);
            Assert.Equal((ClientGalleryZip.Media, ClientGalleryPaths.WebJpeg("test", gallery.Id, partyPhoto.MediaId, 1), null),
                (manifest.Parts[0].Files[0].Container, manifest.Parts[0].Files[0].Blob, manifest.Parts[0].Files[0].Crc));

            // A set that can't be downloaded, a hidden one, one of another gallery, one that isn't
            Assert.Equal("set-off", (await kit.Archive(gallery.Slug, "set", off.Id, token: token)).Reason);
            await Assert.ThrowsAsync<NotFoundException>(() => kit.Archive(gallery.Slug, "set", drafts.Id, token: token));
            await Assert.ThrowsAsync<NotFoundException>(() => kit.Archive(gallery.Slug, "set", Guid.NewGuid(), token: token));
            var (elsewhere, _, _) = await Open(1, email: "jo@example.com", title: "Jones Wedding");
            await Assert.ThrowsAsync<NotFoundException>(() => kit.Archive(gallery.Slug, "set", elsewhere.Sets[0].Id, token: token));
        }

        [Fact]
        public async Task A_plan_that_names_a_file_outside_its_gallery_is_refused_whole()
        {
            var (gallery, token, _) = await Open(1);
            var (elsewhere, _, theirs) = await Open(1, title: "Jones Wedding");
            var asked = (await kit.Archive(gallery.Slug, token: token)).Archive!;
            var name = ClientGalleryPaths.ArchiveManifest("test", gallery.Id, asked.ArchiveId);
            var plan = ClientGalleryZipManifest.FromBytes(world.Storage.Archives[name].Content);

            foreach (var blob in new[] { theirs[0].OriginalBlobName, $"other/{gallery.Id:D}/x/original", $"test/{gallery.Id:D}/../{elsewhere.Id:D}/x/original" })
            {
                var forged = plan with { Parts = [plan.Parts[0] with { Files = [plan.Parts[0].Files[0] with { Blob = blob }] }] };
                world.Storage.Archives[name] = (forged.ToBytes(), "application/json");

                await Assert.ThrowsAsync<InvalidOperationException>(() => kit.Run(world.Queue.Of("zip-part").Single()));
            }
            Assert.Empty(PartsInStorage(gallery.Id, asked.ArchiveId));
        }

        // ---- Who may

        [Fact]
        public async Task A_ZIP_is_refused_for_the_same_reasons_as_a_photo_and_needs_an_address_to_send_to()
        {
            async Task<(string Slug, string? Anonymous, string? Known, string Pin, Guid Id)> Gallery(Func<ClientGalleryDownloadsModel, ClientGalleryDownloadsModel> downloads, string title, string? code = null)
            {
                var (gallery, _) = await kit.Published(downloads, accessCode: code, title: title);
                var anonymous = code == null ? (await kit.Me(gallery.Slug)).Token : null;
                var known = code == null ? (await kit.Register(gallery.Slug, "jo@example.com")).Token : null;
                return (gallery.Slug, anonymous, known, gallery.Downloads.Pin!, gallery.Id);
            }

            var open = await Gallery(NoPin, "Open");
            Assert.Equal("email", (await kit.Archive(open.Slug, token: open.Anonymous)).Reason);
            Assert.Equal("email", (await kit.Archive(open.Slug)).Reason);
            Assert.NotNull((await kit.Archive(open.Slug, token: open.Known)).Archive);

            var off = await Gallery(d => d with { Enabled = false }, "Off");
            Assert.Equal("off", (await kit.Archive(off.Slug, token: off.Known)).Reason);

            var noZips = await Gallery(d => d with { RequirePin = false, Gallery = new ClientGalleryDownloadKind { Enabled = false, Sizes = [] } }, "No ZIPs");
            Assert.Equal("off", (await kit.Archive(noZips.Slug, token: noZips.Known)).Reason);

            var webOnly = await Gallery(d => d with { RequirePin = false, Gallery = new ClientGalleryDownloadKind { Sizes = ["web"] } }, "Web only");
            Assert.Equal("off", (await kit.Archive(webOnly.Slug, size: "original", token: webOnly.Known)).Reason);
            Assert.NotNull((await kit.Archive(webOnly.Slug, size: "web", token: webOnly.Known)).Archive);

            var limited = await Gallery(d => d with { RequirePin = false, Limit = 5 }, "Limited");
            Assert.Equal("off", (await kit.Archive(limited.Slug, token: limited.Known)).Reason);

            var contacts = await Gallery(d => d with { RequirePin = false, ContactsOnly = true }, "Contacts");
            Assert.Equal("contact", (await kit.Archive(contacts.Slug, token: contacts.Known)).Reason);

            var pin = await Gallery(d => d, "PIN");
            Assert.Equal("pin", (await kit.Archive(pin.Slug, token: pin.Known)).Reason);
            var proven = (await kit.Pin(pin.Slug, pin.Pin, pin.Known)).Token;
            var built = (await kit.Archive(pin.Slug, token: proven)).Archive!;
            // The PIN is asked again for the links, of a token that has not proven it
            await kit.Drain("zip-part");
            Assert.Equal("pin", (await kit.ArchiveLinks(pin.Slug, built.ArchiveId, token: pin.Known)).Reason);
            Assert.NotNull((await kit.ArchiveLinks(pin.Slug, built.ArchiveId, token: proven)).Links);

            var coded = await Gallery(NoPin, "Coded", "XY12AB");
            var gated = await kit.Archive(coded.Slug);
            Assert.Equal((null, null, "code"), (gated.Archive, gated.Reason, gated.Requires!.Single()));
            Assert.Equal(["code"], (await kit.ArchiveStatus(coded.Slug, Guid.NewGuid())).Requires!);
            Assert.Equal(["code"], (await kit.ArchiveLinks(coded.Slug, Guid.NewGuid())).Requires!);

            // A gallery that is not open is not there at all
            await kit.SetStatus(open.Id, "draft");
            await Assert.ThrowsAsync<NotFoundException>(() => kit.Archive(open.Slug, token: open.Known));

            // Only the two that were allowed were ever made or queued
            Assert.Equal(3, host.Context.ClientGalleryArchives.Count());
        }

        [Fact]
        public void The_public_requests_take_only_what_is_the_right_shape_and_print_nothing_that_was_typed()
        {
            var id = Guid.NewGuid();
            var ask = new RequestClientGalleryArchiveCommandValidator();
            Assert.True(ask.Validate(new RequestClientGalleryArchiveCommand("smith", "gallery", null, "original")).IsValid);
            Assert.True(ask.Validate(new RequestClientGalleryArchiveCommand("smith", "set", id, "web", new string('a', 512))).IsValid);
            Assert.False(ask.Validate(new RequestClientGalleryArchiveCommand("smith", "set", null, "web")).IsValid);
            Assert.False(ask.Validate(new RequestClientGalleryArchiveCommand("smith", "set", Guid.Empty, "web")).IsValid);
            Assert.False(ask.Validate(new RequestClientGalleryArchiveCommand("smith", "photo", id, "web")).IsValid);
            Assert.False(ask.Validate(new RequestClientGalleryArchiveCommand("smith", null, null, "web")).IsValid);
            Assert.False(ask.Validate(new RequestClientGalleryArchiveCommand("smith", "gallery", null, "huge")).IsValid);
            Assert.False(ask.Validate(new RequestClientGalleryArchiveCommand("smith", "gallery", null, null)).IsValid);
            Assert.False(ask.Validate(new RequestClientGalleryArchiveCommand("../etc", "gallery", null, "web")).IsValid);
            Assert.False(ask.Validate(new RequestClientGalleryArchiveCommand("smith", "gallery", null, "web", new string('a', 513))).IsValid);

            var status = new GetClientGalleryArchiveQueryValidator();
            Assert.True(status.Validate(new GetClientGalleryArchiveQuery("smith", id)).IsValid);
            Assert.False(status.Validate(new GetClientGalleryArchiveQuery("smith", Guid.Empty)).IsValid);
            Assert.False(status.Validate(new GetClientGalleryArchiveQuery("../etc", id)).IsValid);

            var links = new RequestClientGalleryArchiveLinksCommandValidator();
            Assert.True(links.Validate(new RequestClientGalleryArchiveLinksCommand("smith", id, new string('a', 512), null)).IsValid);
            Assert.False(links.Validate(new RequestClientGalleryArchiveLinksCommand("smith", id, new string('a', 513))).IsValid);
            Assert.False(links.Validate(new RequestClientGalleryArchiveLinksCommand("smith", Guid.Empty)).IsValid);
            Assert.False(links.Validate(new RequestClientGalleryArchiveLinksCommand("smith", id, null, new string('a', 513))).IsValid);

            const string secret = "s3cr3t-typed";
            object[] requests =
            [
                new RequestClientGalleryArchiveCommand("smith", secret, id, secret, secret),
                new GetClientGalleryArchiveQuery("smith", id, secret),
                new RequestClientGalleryArchiveLinksCommand("smith", id, secret, secret),
            ];
            Assert.All(requests, request => Assert.DoesNotContain(secret, request.ToString()));
        }

        // ---- The links

        [Fact]
        public async Task The_links_are_made_when_they_are_asked_for_one_for_each_part_and_the_download_is_written_down_once()
        {
            world.Settings.ArchivePartMaxFiles = 2;
            var (gallery, token, _) = await Open(3);
            var asked = (await kit.Archive(gallery.Slug, token: token)).Archive!;

            // Not ready: the answer says so, and no link is made
            var early = await kit.ArchiveLinks(gallery.Slug, asked.ArchiveId, token: token);
            Assert.Equal((null, "building", null, null), (early.Links, early.Status, early.Reason, early.Requires));
            Assert.Empty(world.Storage.ArchiveLinks);

            await kit.Drain("zip-part");
            Assert.Empty(world.Storage.ArchiveLinks);

            var links = (await kit.ArchiveLinks(gallery.Slug, asked.ArchiveId, token: token)).Links!;

            Assert.Equal(world.Clock.Now.AddHours(24), links.ExpiresAt);
            Assert.Equal([(1, "Smith Wedding (1 of 2).zip"), (2, "Smith Wedding (2 of 2).zip")], links.Parts.Select(p => (p.N, p.FileName)));
            Assert.Equal($"https://storage.example.com/gallery-archives/test/{gallery.Id:D}/{asked.ArchiveId:D}/part-1.zip?sig=read", links.Parts[0].Url);
            Assert.All(links.Parts, p => Assert.Equal(world.Storage.Archives[$"test/{gallery.Id:D}/{asked.ArchiveId:D}/part-{p.N}.zip"].Content.LongLength, p.Bytes));
            Assert.Equal([($"test/{gallery.Id:D}/{asked.ArchiveId:D}/part-1.zip", TimeSpan.FromHours(24), "Smith Wedding (1 of 2).zip"),
                ($"test/{gallery.Id:D}/{asked.ArchiveId:D}/part-2.zip", TimeSpan.FromHours(24), "Smith Wedding (2 of 2).zip")], world.Storage.ArchiveLinks);

            var download = host.Context.ClientGalleryDownloads.Single();
            Assert.Equal((gallery.Id, "gallery", "original", asked.ArchiveId, null, null, "jo@example.com", "Smith Wedding.zip", 3, Row(asked.ArchiveId).Bytes, world.Clock.Now),
                (download.GalleryId, download.Kind, download.Size, download.ArchiveId!.Value, download.SetId, download.MediaId, download.Email, download.FileName, download.Photos, download.Bytes, download.At));
            var line = host.Context.ClientGalleryActivities.Single(a => a.Kind == ClientGalleryActivityKinds.Downloaded);
            Assert.Equal(("jo@example.com", """{"kind":"gallery","size":"original","photos":3}"""), (line.Email, line.Detail));

            // Asked again (a link ran out, a part is fetched later): new links, the same one line
            await kit.ArchiveLinks(gallery.Slug, asked.ArchiveId, token: token);
            Assert.Equal(4, world.Storage.ArchiveLinks.Count);
            Assert.Single(host.Context.ClientGalleryDownloads);
            Assert.Single(host.Context.ClientGalleryActivities.Where(a => a.Kind == ClientGalleryActivityKinds.Downloaded));

            // Someone else who may download it has a line of their own
            var sam = (await kit.Register(gallery.Slug, "sam@example.com")).Token!;
            Assert.NotNull((await kit.ArchiveLinks(gallery.Slug, asked.ArchiveId, token: sam)).Links);
            Assert.Equal(["jo@example.com", "sam@example.com"], host.Context.ClientGalleryDownloads.Select(d => d.Email).ToList().Order());

            // And it is on the photographer's download log
            Assert.Equal(2, (await kit.DownloadLog(gallery.Id)).Downloads.Count);
        }

        [Fact]
        public async Task The_emailed_link_opens_the_download_with_no_cookie_code_or_PIN()
        {
            var (gallery, token, _) = await Open(2, downloads: d => d);
            var proven = (await kit.Pin(gallery.Slug, gallery.Downloads.Pin, token)).Token!;
            await kit.Update(await kit.Current(gallery.Id) with { AccessCode = "XY12AB" });
            // Changing the code signed everyone out: they come in again, and ask
            var entered = (await kit.Enter(gallery.Slug, "XY12AB")).Token;
            var jo = (await kit.Register(gallery.Slug, "jo@example.com", "Jo", entered)).Token;
            var again = (await kit.Pin(gallery.Slug, gallery.Downloads.Pin, jo)).Token!;
            var built = await Built(gallery, again);
            var (archiveId, linkToken) = Emailed();

            // On another device: no token at all
            var result = await kit.ArchiveLinks(gallery.Slug, archiveId, linkToken);

            Assert.Equal((null, null, null), (result.Reason, result.Status, result.Requires));
            Assert.Equal("Smith Wedding.zip", result.Links!.Parts.Single().FileName);
            var download = host.Context.ClientGalleryDownloads.Single();
            Assert.Equal(("jo@example.com", built.ArchiveId), (download.Email, download.ArchiveId!.Value));

            // The link is for that one ZIP and nothing else: without it the gallery still asks for its code
            Assert.Equal(["code"], (await kit.ArchiveLinks(gallery.Slug, archiveId)).Requires!);
            Assert.Equal(["code"], (await kit.ArchiveStatus(gallery.Slug, archiveId)).Requires!);
            Assert.Null((await kit.Media(gallery.Slug, linkToken)).List);
            Assert.Null(world.Tokens.Read("test", linkToken));
            _ = proven;
        }

        [Fact]
        public async Task An_emailed_link_opens_only_its_own_ZIP_of_its_own_gallery()
        {
            var (gallery, token, _) = await Open(1);
            var (second, secondToken, _) = await Open(1, title: "Jones Wedding");
            var first = await Built(gallery, token);
            var (archiveId, linkToken) = Emailed();
            var other = await Built(second, secondToken);
            var (otherId, otherLink) = Emailed();
            var web = await Built(gallery, token, size: "web");
            var claims = world.Hashes.ReadArchiveLink("test", gallery.Id, linkToken)!;
            Assert.Equal((first.ArchiveId, first.ExpiresAt), (claims.ArchiveId, claims.ExpiresAt));

            var refused = new Func<Task>[]
            {
                // Another gallery of the same site, by its own slug or with its own ZIP
                () => kit.ArchiveLinks(second.Slug, archiveId, linkToken),
                () => kit.ArchiveLinks(second.Slug, otherId, linkToken),
                () => kit.ArchiveLinks(gallery.Slug, otherId, otherLink),
                () => kit.ArchiveLinks(gallery.Slug, otherId, linkToken),
                // Another ZIP of the same gallery
                () => kit.ArchiveLinks(gallery.Slug, web.ArchiveId, linkToken),
                // Altered, cut short, or not a link at all
                () => kit.ArchiveLinks(gallery.Slug, archiveId, linkToken[..^2] + (linkToken[^2] == 'A' ? "B" : "A") + linkToken[^1]),
                () => kit.ArchiveLinks(gallery.Slug, archiveId, (linkToken[0] == 'A' ? "B" : "A") + linkToken[1..]),
                () => kit.ArchiveLinks(gallery.Slug, archiveId, linkToken[..20]),
                () => kit.ArchiveLinks(gallery.Slug, archiveId, "not-a-link"),
                () => kit.ArchiveLinks(gallery.Slug, archiveId, token),
                // A visitor's own token of another gallery is nobody here
                () => kit.ArchiveStatus(gallery.Slug, otherId, token),
                () => kit.ArchiveStatus(second.Slug, archiveId, secondToken),
                () => kit.ArchiveLinks(second.Slug, archiveId, token: secondToken),
                () => kit.ArchiveLinks(gallery.Slug, Guid.NewGuid(), token: token),
            };
            foreach (var request in refused)
            {
                await Assert.ThrowsAsync<NotFoundException>(request);
            }
            Assert.Empty(world.Storage.ArchiveLinks);
            Assert.Empty(host.Context.ClientGalleryDownloads);

            // Each still opens its own
            Assert.NotNull((await kit.ArchiveLinks(gallery.Slug, archiveId, linkToken)).Links);
            Assert.NotNull((await kit.ArchiveLinks(second.Slug, other.ArchiveId, otherLink)).Links);
        }

        [Fact]
        public async Task An_emailed_link_stops_working_at_its_time_when_the_code_or_PIN_changes_and_when_the_photos_do()
        {
            var (gallery, token, _) = await Open(1);
            var built = await Built(gallery, token);
            var (archiveId, linkToken) = Emailed();
            Assert.NotNull((await kit.ArchiveLinks(gallery.Slug, archiveId, linkToken)).Links);

            // Downloads switched off since: the link proves who, not that downloading is still offered
            var command = await kit.Current(gallery.Id);
            await kit.Update(command with { Downloads = command.Downloads! with { Enabled = false } });
            Assert.Equal("off", (await kit.ArchiveLinks(gallery.Slug, archiveId, linkToken)).Reason);
            await kit.Update(command);
            // Switched on again, nothing else changed: the same ZIP is good again
            Assert.NotNull((await kit.ArchiveLinks(gallery.Slug, archiveId, linkToken)).Links);

            // A set switched off for downloads and on again: a ZIP made before must not be handed out
            var extra = await kit.AddSet(gallery.Id, "Party");
            var (stale, staleToken, _) = await Open(1, title: "White Wedding");
            var spare = await kit.AddSet(stale.Id, "Party");
            await kit.AddReadyPhoto(stale.Id, spare.Id, "party.jpg");
            await Built(stale, staleToken);
            var (staleId, staleLink) = Emailed();
            Assert.NotNull((await kit.ArchiveLinks(stale.Slug, staleId, staleLink)).Links);
            var settings = await kit.Current(stale.Id);
            await kit.Update(settings with { Downloads = settings.Downloads! with { SetsOff = [spare.Id] } });
            await Assert.ThrowsAsync<GoneException>(() => kit.ArchiveLinks(stale.Slug, staleId, staleLink));
            await kit.Update(settings with { Downloads = settings.Downloads! with { SetsOff = [] } });
            await Assert.ThrowsAsync<GoneException>(() => kit.ArchiveLinks(stale.Slug, staleId, staleLink));
            await Assert.ThrowsAsync<GoneException>(() => kit.ArchiveLinks(stale.Slug, staleId, token: staleToken));
            _ = extra;

            // The photos change: gone, in plain words
            var (fresh, freshToken, _) = await Open(1, title: "Jones Wedding");
            var second = await Built(fresh, freshToken);
            var (secondId, secondLink) = Emailed();
            await kit.AddReadyPhoto(fresh.Id, fresh.Sets[0].Id, "late.jpg");
            Assert.Equal(ClientGalleryArchiveRules.Expired, (await Assert.ThrowsAsync<GoneException>(() => kit.ArchiveLinks(fresh.Slug, secondId, secondLink))).Message);
            await Assert.ThrowsAsync<GoneException>(() => kit.ArchiveLinks(fresh.Slug, secondId, token: freshToken));

            // The code changes: every link made before stops, like every cookie
            var (coded, codedToken, _) = await Open(1, title: "Brown Wedding");
            await Built(coded, codedToken);
            var (codedId, codedLink) = Emailed();
            Assert.NotNull((await kit.ArchiveLinks(coded.Slug, codedId, codedLink)).Links);
            await kit.Update(await kit.Current(coded.Id) with { AccessCode = "NEW999" });
            await Assert.ThrowsAsync<GoneException>(() => kit.ArchiveLinks(coded.Slug, codedId, codedLink));

            // Its time comes: gone, however good its signature
            var (timed, timedToken, _) = await Open(1, title: "Green Wedding");
            var last = await Built(timed, timedToken);
            var (timedId, timedLink) = Emailed();
            world.Clock.Now = last.ExpiresAt.AddSeconds(-1);
            Assert.NotNull((await kit.ArchiveLinks(timed.Slug, timedId, timedLink)).Links);
            world.Clock.Now = last.ExpiresAt;
            await Assert.ThrowsAsync<GoneException>(() => kit.ArchiveLinks(timed.Slug, timedId, timedLink));
            _ = (built, second);
        }

        [Fact]
        public async Task The_link_in_an_email_is_signed_for_one_ZIP_of_one_gallery_of_one_tenant()
        {
            var hashes = world.Hashes;
            var (gallery, archive, visitor) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
            var expires = new DateTimeOffset(2026, 12, 11, 15, 0, 0, TimeSpan.Zero);

            var token = hashes.ArchiveLink("test", gallery, archive, 4, visitor, expires);

            // As the gallery page expects it: payload and signature, both safe in an address
            Assert.Matches(@"^[A-Za-z0-9_-]{59}\.[A-Za-z0-9_-]{43}$", token);
            Assert.Equal(new Elysian.Application.Interfaces.ClientGalleryArchiveLinkClaims(archive, 4, visitor, expires), hashes.ReadArchiveLink("test", gallery, token));
            Assert.Null(hashes.ReadArchiveLink("other", gallery, token));
            Assert.Null(hashes.ReadArchiveLink("test", Guid.NewGuid(), token));
            Assert.Null(hashes.ReadArchiveLink("test", gallery, null));
            Assert.Null(hashes.ReadArchiveLink("test", gallery, ""));
            Assert.Null(hashes.ReadArchiveLink("test", gallery, token + "A"));
            Assert.Null(hashes.ReadArchiveLink("test", gallery, new string('A', token.Length)));
            Assert.NotEqual(token, hashes.ArchiveLink("test", gallery, archive, 5, visitor, expires));

            // It is no visitor's token, and a visitor's token is no link
            Assert.Null(world.Tokens.Read("test", token));
            var cookie = world.Tokens.Issue("test", gallery, 4, visitor, ClientGalleryGrants.Code | ClientGalleryGrants.Email).Token;
            Assert.Null(hashes.ReadArchiveLink("test", gallery, cookie));

            // Signed with the site's key: another key reads nothing
            var elsewhere = new GalleryWorld();
            elsewhere.Settings.VisitorTokenKey = Convert.ToBase64String(Enumerable.Range(7, 32).Select(i => (byte)i).ToArray());
            Assert.Null(elsewhere.Hashes.ReadArchiveLink("test", gallery, token));
            await Task.CompletedTask;
        }

        // ---- The email

        [Fact]
        public async Task The_download_email_is_in_the_sites_wording_as_it_was_when_asked_and_takes_no_markup_from_anyone()
        {
            const string hostile = "<img src=x onerror=alert(1)>";
            await kit.SaveTemplate("download-ready", "Ready for {{client_name}}", $"Hi {{{{client_name}}}}, {hostile}\nUntil {{{{download_expiry}}}}.");
            var (gallery, _) = await kit.Published(NoPin, title: $"Smith {hostile}");
            var token = (await kit.Register(gallery.Slug, "jo@example.com", $"Jo {hostile}\r\nBcc: all@example.com")).Token!;
            await kit.Archive(gallery.Slug, token: token);
            await kit.SaveTemplate("download-ready", "Changed since", "Changed since");

            await kit.Drain("zip-part");
            await kit.Drain("zip-finish");

            var email = Assert.Single(world.Email.Sent);
            Assert.StartsWith("Ready for Jo ", email.Subject);
            Assert.DoesNotContain(email.Subject, c => c is '\r' or '\n');
            Assert.DoesNotContain("<img", email.HtmlBody);
            Assert.Contains("&lt;img src=x onerror=alert(1)&gt;", email.HtmlBody);
            Assert.Contains("Until 11 December 2026.", email.TextBody);
            Assert.Single(Regex.Matches(email.HtmlBody, "<a "));
        }

        [Fact]
        public async Task A_download_email_the_day_has_no_room_for_is_refused_and_one_whose_gallery_closed_is_not_sent()
        {
            world.Settings.DailyEmailShare = 1;
            var (gallery, token, _) = await Open(1);
            var (closing, closingToken, _) = await Open(1, title: "Jones Wedding");
            await kit.Archive(gallery.Slug, token: token);
            await kit.Archive(closing.Slug, token: closingToken);
            host.Context.ClientGalleryEmails.Add(new ClientGalleryEmail { EmailId = Guid.NewGuid(), Kind = "verification", ToEmail = "x@example.com", Subject = "x", Status = "sent", SentAt = world.Clock.Now });
            await host.Context.SaveChangesAsync();
            await kit.Drain("zip-part");
            await kit.SetStatus(closing.Id, "draft");

            await kit.Drain("zip-finish");

            Assert.Empty(world.Email.Sent);
            var rows = host.Context.ClientGalleryEmails.Where(e => e.Kind == "download-ready").ToList();
            Assert.Equal(("refused", ClientGalleryMailer.ShareUsedUp), (rows.Single(r => r.GalleryId == gallery.Id).Status, rows.Single(r => r.GalleryId == gallery.Id).Error));
            Assert.Equal(("cancelled", ClientGalleryArchiveJobs.EmailClosed), (rows.Single(r => r.GalleryId == closing.Id).Status, rows.Single(r => r.GalleryId == closing.Id).Error));

            // The page still has the download: the ZIP is ready whether or not the email went
            Assert.NotNull((await kit.ArchiveLinks(gallery.Slug, rows.Single(r => r.GalleryId == gallery.Id).ArchiveId!.Value, token: token)).Links);
        }

        [Fact]
        public async Task A_ready_ZIP_whose_email_was_never_asked_for_is_caught_by_the_mail_job()
        {
            var (gallery, token, _) = await Open(1);
            await kit.Archive(gallery.Slug, token: token);
            await kit.Drain("zip-part");
            // The message that should have sent the email never arrives
            Assert.Single(world.Queue.Of("zip-finish"));

            Assert.Equal("Sent 0, waiting 0, cancelled 0, failed 0, download-ready 1", await kit.MailJob());

            Assert.Equal("jo@example.com", Assert.Single(world.Email.Sent).To);
            Assert.Equal(NothingToSay, await kit.MailJob());
            Assert.Equal("Nobody was waiting", await kit.Run(world.Queue.Of("zip-finish").Single()));
            Assert.Single(world.Email.Sent);
        }

        // ---- The night's tidying

        [Fact]
        public async Task The_night_deletes_ZIPs_past_their_time_gives_up_ones_that_never_finished_and_forgets_strangers()
        {
            world.Settings.MaxArchivesBuilding = 10;
            var (gallery, token, _) = await Open(1);
            var old = await Built(gallery, token);
            var kept = await Built(gallery, token, size: "web");
            var stuck = (await kit.Archive(gallery.Slug, "set", gallery.Sets[0].Id, token: token)).Archive!;
            var young = (await kit.Archive(gallery.Slug, "set", gallery.Sets[0].Id, "web", token)).Archive!;
            Row(old.ArchiveId).ExpiresAt = world.Clock.Now.AddMinutes(-1);
            Row(stuck.ArchiveId).CreatedAt = world.Clock.Now - ClientGalleryArchiveJobs.StuckAfter;
            Row(young.ArchiveId).CreatedAt = world.Clock.Now - ClientGalleryArchiveJobs.StuckAfter + TimeSpan.FromMinutes(1);

            // Visitors: one who gave an address long ago, a stranger long gone, a stranger from last month
            var known = host.Context.ClientGalleryVisitors.Single();
            known.LastSeenAt = world.Clock.Now.AddDays(-400);
            Guid Stranger(int daysAgo)
            {
                var visitor = new ClientGalleryVisitor { VisitorId = Guid.NewGuid(), GalleryId = gallery.Id, FirstSeenAt = world.Clock.Now.AddDays(-daysAgo), LastSeenAt = world.Clock.Now.AddDays(-daysAgo) };
                host.Context.ClientGalleryVisitors.Add(visitor);
                return visitor.VisitorId;
            }
            var (gone, recent) = (Stranger(61), Stranger(59));
            await host.Context.SaveChangesAsync();
            world.Email.Sent.Clear();

            Assert.Equal("Deleted 1 ZIPs, gave up 1, forgot 1 visitors", await kit.Nightly());

            Assert.Empty(world.Storage.Archives.Keys.Where(k => k.StartsWith(Folder(gallery.Id, old.ArchiveId), StringComparison.Ordinal)));
            Assert.DoesNotContain(host.Context.ClientGalleryArchives, a => a.ArchiveId == old.ArchiveId);
            Assert.Equal(2, world.Storage.Archives.Keys.Count(k => k.StartsWith(Folder(gallery.Id, kept.ArchiveId), StringComparison.Ordinal)));
            Assert.Equal("ready", Row(kept.ArchiveId).Status);
            Assert.Equal(("failed", ClientGalleryArchiveJobs.CouldNotBeMade), (Row(stuck.ArchiveId).Status, Row(stuck.ArchiveId).Error));
            Assert.Equal("building", Row(young.ArchiveId).Status);

            var emails = host.Context.ClientGalleryEmails.ToList();
            Assert.Equal(("failed", ClientGalleryArchiveJobs.EmailNoDownload), (emails.Single(e => e.ArchiveId == stuck.ArchiveId).Status, emails.Single(e => e.ArchiveId == stuck.ArchiveId).Error));
            Assert.Equal("waiting", emails.Single(e => e.ArchiveId == young.ArchiveId).Status);
            Assert.Equal("sent", emails.Single(e => e.ArchiveId == old.ArchiveId).Status);
            Assert.Empty(world.Email.Sent);

            Assert.Equal(new[] { known.VisitorId, recent }.Order(), host.Context.ClientGalleryVisitors.Select(v => v.VisitorId).ToList().Order());
            Assert.DoesNotContain(host.Context.ClientGalleryVisitors, v => v.VisitorId == gone);

            // Again the same night: there is nothing left to do
            Assert.Equal("Deleted 0 ZIPs, gave up 0, forgot 0 visitors", await kit.Nightly());

            // The ZIP that was given up is passed over: asking for it again starts a new one
            Assert.NotEqual(stuck.ArchiveId, (await kit.Archive(gallery.Slug, "set", gallery.Sets[0].Id, token: token)).Archive!.ArchiveId);
        }

        [Fact]
        public async Task A_ZIP_deleted_while_someone_was_still_waiting_on_it_closes_their_email_without_sending()
        {
            var (gallery, token, _) = await Open(1);
            var asked = (await kit.Archive(gallery.Slug, token: token)).Archive!;
            Row(asked.ArchiveId).ExpiresAt = world.Clock.Now.AddMinutes(-1);
            await host.Context.SaveChangesAsync();

            Assert.Equal("Deleted 1 ZIPs, gave up 0, forgot 0 visitors", await kit.Nightly());

            Assert.Equal(("failed", ClientGalleryArchiveJobs.EmailExpired), (host.Context.ClientGalleryEmails.Single().Status, host.Context.ClientGalleryEmails.Single().Error));
            Assert.Empty(world.Storage.Archives);
            // Its parts, still in the queue, find it gone and write nothing
            Assert.Equal(ClientGalleryArchiveJobs.Gone, await kit.Run(world.Queue.Of("zip-part").Single()));
            Assert.Empty(world.Storage.Archives);
            Assert.Empty(world.Email.Sent);
        }

        [Fact]
        public async Task Deleting_a_gallery_takes_its_ZIPs_with_it_and_leaves_every_other_gallerys()
        {
            var (gallery, token, _) = await Open(1);
            var (kept, keptToken, _) = await Open(1, title: "Jones Wedding");
            var mine = await Built(gallery, token);
            var theirs = await Built(kept, keptToken);

            await kit.Delete(gallery.Id);
            Assert.StartsWith("Removed ", await kit.Run(world.Queue.Of("delete-gallery").Single()));

            Assert.Empty(world.Storage.Archives.Keys.Where(k => k.StartsWith($"test/{gallery.Id:D}/", StringComparison.Ordinal)));
            Assert.Equal(2, world.Storage.Archives.Keys.Count(k => k.StartsWith(Folder(kept.Id, theirs.ArchiveId), StringComparison.Ordinal)));
            Assert.Equal(theirs.ArchiveId, host.Context.ClientGalleryArchives.Single().ArchiveId);
            Assert.NotNull((await kit.ArchiveLinks(kept.Slug, theirs.ArchiveId, token: keptToken)).Links);
            _ = mine;
        }

        // ---- One site

        [Fact]
        public async Task Another_tenant_can_ask_for_read_or_download_no_ZIP_of_a_site_and_its_jobs_touch_none()
        {
            var (gallery, token, _) = await Open(2);
            var built = await Built(gallery, token);
            var (archiveId, linkToken) = Emailed();
            var building = (await kit.Archive(gallery.Slug, size: "web", token: token)).Archive!;
            var before = (world.Storage.Archives.Count, world.Storage.ArchiveUploads, world.Email.Sent.Count, world.Queue.Sent.Count);

            var other = GalleryKit.For(host, world, Other);
            Address(other, "other.framenice.com");

            var refused = new Func<Task>[]
            {
                () => other.Archive(gallery.Slug, token: token),
                () => other.Archive(gallery.Slug, "set", gallery.Sets[0].Id, token: token),
                () => other.ArchiveStatus(gallery.Slug, archiveId, token),
                () => other.ArchiveLinks(gallery.Slug, archiveId, token: token),
                () => other.ArchiveLinks(gallery.Slug, archiveId, linkToken),
            };
            foreach (var request in refused)
            {
                await Assert.ThrowsAsync<NotFoundException>(request);
            }

            // The same slug on the other site, with a ZIP of its own: the first site's ids, cookie and link open nothing there
            var (theirs, theirToken, _) = await Open(1, of: other, title: "Theirs");
            await other.Update(await other.Current(theirs.Id) with { Slug = gallery.Slug });
            theirToken = (await other.Register(gallery.Slug, "jo@example.com")).Token!;
            var theirAsked = (await other.Archive(gallery.Slug, token: theirToken)).Archive!;
            await other.Drain("zip-part");
            await other.Drain("zip-finish");
            var theirLink = Emailed();
            Assert.Contains("https://other.framenice.com/g/", world.Email.Sent[^1].TextBody);

            var crossed = new Func<Task>[]
            {
                () => other.ArchiveStatus(gallery.Slug, archiveId, theirToken),
                () => other.ArchiveLinks(gallery.Slug, archiveId, token: theirToken),
                () => other.ArchiveLinks(gallery.Slug, archiveId, linkToken),
                () => other.ArchiveLinks(gallery.Slug, theirAsked.ArchiveId, linkToken),
                () => kit.ArchiveStatus(gallery.Slug, theirAsked.ArchiveId, token),
                () => kit.ArchiveLinks(gallery.Slug, theirAsked.ArchiveId, token: token),
                () => kit.ArchiveLinks(gallery.Slug, theirAsked.ArchiveId, theirLink.LinkToken),
                () => kit.ArchiveLinks(gallery.Slug, archiveId, theirLink.LinkToken),
            };
            foreach (var request in crossed)
            {
                await Assert.ThrowsAsync<NotFoundException>(request);
            }
            // The first site's cookie is no cookie on the other: it asks as a stranger, and a ZIP needs an address
            Assert.Equal("email", (await other.Archive(gallery.Slug, token: token)).Reason);
            Assert.Null((await other.ArchiveLinks(gallery.Slug, theirAsked.ArchiveId, token: token)).Links);

            // Jobs named for the other tenant find nothing of the first site's by its ids
            var uploads = world.Storage.ArchiveUploads;
            Assert.Equal(ClientGalleryArchiveJobs.Gone, await other.Run(new ClientGalleryJobMessage("other", "zip-part", gallery.Id, ArchiveId: building.ArchiveId, Part: 1)));
            Assert.Equal(ClientGalleryArchiveJobs.Gone, await other.Run(new ClientGalleryJobMessage("other", "zip-part", theirs.Id, ArchiveId: building.ArchiveId, Part: 1)));
            Assert.Equal("Nobody was waiting", await other.Run(new ClientGalleryJobMessage("other", "zip-finish", gallery.Id, ArchiveId: building.ArchiveId)));
            // Named for the first tenant, they are refused outright
            await Assert.ThrowsAsync<InvalidOperationException>(() => other.Run(new ClientGalleryJobMessage("test", "zip-part", gallery.Id, ArchiveId: building.ArchiveId, Part: 1)));
            await Assert.ThrowsAsync<InvalidOperationException>(() => other.Run(new ClientGalleryJobMessage("test", "zip-finish", gallery.Id, ArchiveId: building.ArchiveId)));
            Assert.Equal(uploads, world.Storage.ArchiveUploads);
            Assert.Equal("building", Row(building.ArchiveId).Status);

            // Their night and their mail job leave the first site's rows and files alone
            Row(built.ArchiveId).ExpiresAt = world.Clock.Now.AddMinutes(-1);
            await host.Context.SaveChangesAsync();
            Assert.Equal("Deleted 0 ZIPs, gave up 0, forgot 0 visitors", await other.Nightly());
            Assert.Equal(NothingToSay, await other.MailJob());
            Assert.Equal(2, world.Storage.Archives.Keys.Count(k => k.StartsWith(Folder(gallery.Id, built.ArchiveId), StringComparison.Ordinal)));
            Assert.Equal("waiting", host.Context.ClientGalleryEmails.Single(e => e.ArchiveId == building.ArchiveId).Status);

            // Every file is under its own tenant, and every row with its own site
            Assert.All(world.Storage.Archives.Keys, k => Assert.True(k.StartsWith($"test/{gallery.Id:D}/") || k.StartsWith($"other/{theirs.Id:D}/"), k));
            Assert.All(host.Context.ClientGalleryArchives.ToList(), a => Assert.Equal(gallery.Id, a.GalleryId));
            Assert.All(other.Context.ClientGalleryArchives.ToList(), a => Assert.Equal(theirs.Id, a.GalleryId));
            Assert.All(other.Context.ClientGalleryDownloads.ToList(), d => Assert.Equal(theirs.Id, d.GalleryId));
            Assert.Equal(theirAsked.ArchiveId, other.Context.ClientGalleryArchives.Single().ArchiveId);
            _ = before;
        }
    }
}
