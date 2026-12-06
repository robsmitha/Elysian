using System.Text;
using Elysian.Application.Exceptions;
using Elysian.Application.Features.ClientGalleries.Commands;
using Elysian.Application.Features.ClientGalleries.Models;
using Elysian.Application.Features.ClientGalleries.Queries;
using Elysian.Domain.Constants;
using Elysian.Domain.Data;
using Elysian.Domain.Platforms;

namespace Elysian.Tests.ClientGalleries
{
    /// <summary>
    /// What happened across a site's galleries, their figures summed, and the six CSV files: each with a
    /// byte-order mark, its fixed columns, every cell guarded, newest first and cut at CsvMaxRows, and none
    /// with a row of another site
    /// </summary>
    public sealed class ClientGalleryReportTests : IDisposable
    {
        private static readonly ElysianTenantInfo Other = new() { Id = "tenant-2", Identifier = "other", Name = "Other Site" };

        private readonly GalleryWorld world = new();
        private readonly TestHost host;
        private readonly GalleryKit kit;

        public ClientGalleryReportTests()
        {
            host = new TestHost(clock: world.Clock);
            kit = GalleryKit.For(host, world);
        }

        public void Dispose() => host.Dispose();

        private static string[] Lines(ClientGalleryFileModel file)
        {
            Assert.Equal(Encoding.UTF8.GetPreamble(), file.Content.Take(3).ToArray());
            Assert.Equal("text/csv; charset=utf-8", file.ContentType);
            return Encoding.UTF8.GetString(file.Content, 3, file.Content.Length - 3).Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        }

        private void Minutes(int minutes) => world.Clock.Now = world.Clock.Now.AddMinutes(minutes);

        private async Task Download(Guid galleryId, string? email, string fileName, int photos = 1, long bytes = 1000)
        {
            host.Context.ClientGalleryDownloads.Add(new ClientGalleryDownload
            {
                GalleryId = galleryId, Email = email, Kind = "photo", Size = "original", FileName = fileName, Photos = photos, Bytes = bytes, At = world.Clock.GetUtcNow(),
            });
            await host.Context.SaveChangesAsync();
        }

        private async Task Day(Guid galleryId, int daysAgo, int views, int visitors, GalleryKit? on = null)
        {
            var context = (on ?? kit).Context;
            context.ClientGalleryDailyStats.Add(new ClientGalleryDailyStat
            {
                GalleryId = galleryId, Day = DateOnly.FromDateTime(world.Clock.Now.UtcDateTime).AddDays(-daysAgo), Views = views, Visitors = visitors,
            });
            await context.SaveChangesAsync();
        }

        // ---- Across the site

        [Fact]
        public async Task The_feed_across_galleries_names_each_gallery_newest_first_a_page_at_a_time_and_by_kind()
        {
            var smith = await kit.Create("Smith Wedding");
            var jones = await kit.Create("Jones Album");
            await kit.AddActivity(smith.Id, ClientGalleryActivityKinds.Registered, "ann@example.com");
            Minutes(1);
            await kit.AddActivity(jones.Id, ClientGalleryActivityKinds.Submitted, "bo@example.com", new { list = "Album", photos = 32 });
            Minutes(1);
            await kit.AddActivity(smith.Id, ClientGalleryActivityKinds.Downloaded, "ann@example.com");

            var first = await kit.SiteActivity(take: 2);
            Assert.Equal([(ClientGalleryActivityKinds.Downloaded, smith.Id, "Smith Wedding"), (ClientGalleryActivityKinds.Submitted, jones.Id, "Jones Album")],
                first.Items.Select(i => (i.Kind, i.GalleryId, i.GalleryTitle)));
            Assert.Equal(32, first.Items[1].Detail!.Value.GetProperty("photos").GetInt32());
            var second = await kit.SiteActivity(before: first.Next, take: 2);
            Assert.Equal([ClientGalleryActivityKinds.Registered], second.Items.Select(i => i.Kind));
            Assert.Null(second.Next);

            var some = await kit.SiteActivity(kinds: $"{ClientGalleryActivityKinds.Registered}, {ClientGalleryActivityKinds.Submitted}");
            Assert.Equal([ClientGalleryActivityKinds.Submitted, ClientGalleryActivityKinds.Registered], some.Items.Select(i => i.Kind));

            // A deleted gallery's events go with it
            await kit.Delete(jones.Id);
            Assert.Equal([smith.Id, smith.Id], (await kit.SiteActivity()).Items.Select(i => i.GalleryId));
        }

        [Fact]
        public void A_kind_that_is_not_one_is_refused_and_an_empty_one_means_all()
        {
            var validator = new GetClientGalleriesActivityQueryValidator();
            Assert.False(validator.Validate(new GetClientGalleriesActivityQuery("registered,bogus")).IsValid);
            Assert.Equal(GetClientGalleriesActivityQueryValidator.UnknownKind,
                validator.Validate(new GetClientGalleriesActivityQuery("bogus")).Errors.Single().ErrorMessage);
            Assert.True(validator.Validate(new GetClientGalleriesActivityQuery(null)).IsValid);
            Assert.True(validator.Validate(new GetClientGalleriesActivityQuery(" , ")).IsValid);
            Assert.False(validator.Validate(new GetClientGalleriesActivityQuery(null, "x")).IsValid);
            Assert.False(validator.Validate(new GetClientGalleriesActivityQuery(null, null, 201)).IsValid);
            Assert.False(new GetClientGalleriesStatsQueryValidator().Validate(new GetClientGalleriesStatsQuery(366)).IsValid);
        }

        [Fact]
        public async Task The_sites_figures_are_each_galleries_figures_summed()
        {
            var smith = await kit.Create("Smith Wedding");
            var jones = await kit.Create("Jones Album");
            await Day(smith.Id, 0, 10, 4);
            await Day(jones.Id, 0, 5, 2);
            await Day(jones.Id, 3, 7, 1);
            await Day(jones.Id, 40, 99, 99);
            await Download(smith.Id, "ann@example.com", "a.jpg", photos: 3);
            await Download(jones.Id, null, "b.zip", photos: 20);

            var site = await kit.SiteStats(days: 7);
            Assert.Equal(7, site.Days.Count);
            Assert.Equal((15, 6, 23), (site.Days[^1].Views, site.Days[^1].Visitors, site.Days[^1].Downloads));
            Assert.Equal((7, 1), (site.Days[^4].Views, site.Days[^4].Visitors));
            Assert.Equal((22, 7, 23), (site.Totals.Views, site.Totals.Visitors, site.Totals.Downloads));

            // The gallery's own figures are unchanged by the sharing
            var own = await kit.Stats(smith.Id, 7);
            Assert.Equal((10, 4, 3), (own.Totals.Views, own.Totals.Visitors, own.Totals.Downloads));
        }

        // ---- The CSV files

        [Fact]
        public async Task A_gallerys_activity_file_has_fixed_labels_details_as_pairs_guarded_cells_and_the_newest_first()
        {
            var gallery = await kit.Create("Smith Wedding");
            await kit.AddActivity(gallery.Id, ClientGalleryActivityKinds.Verified, "ann@example.com");
            Minutes(1);
            await kit.AddActivity(gallery.Id, ClientGalleryActivityKinds.Submitted, "=HYPERLINK(\"x\")@example.com", new { list = "=1+1", photos = 32 });
            Minutes(1);
            await kit.AddActivity(gallery.Id, "something-new");

            var file = await kit.ActivityExport(gallery.Id);
            Assert.Equal($"{gallery.Slug}-activity.csv", file.FileName);
            var lines = Lines(file);
            Assert.Equal("When (UTC),What,Email,Details", lines[0]);
            Assert.Equal("2026-12-04 15:02,something-new,,", lines[1]);
            Assert.Equal("2026-12-04 15:01,Sent a list,\"'=HYPERLINK(\"\"x\"\")@example.com\",list: =1+1; photos: 32", lines[2]);
            Assert.Equal("2026-12-04 15:00,Confirmed their email,ann@example.com,", lines[3]);
        }

        [Fact]
        public void Every_kind_of_activity_has_its_label()
        {
            var kinds = typeof(ClientGalleryActivityKinds).GetFields().Select(f => (string)f.GetValue(null)!).Order().ToArray();
            Assert.Equal(kinds, ClientGalleryActivityLabels.All.Keys.Order().ToArray());
            Assert.Equal(["Registered", "Confirmed their email", "Downloaded", "Asked for a ZIP", "Wrong access code", "Wrong PIN", "Invitation sent",
                "Reminder sent", "Downloads given", "Started a list", "Sent a list", "Commented"], ClientGalleryActivityLabels.All.Values);
            Assert.Equal(string.Empty, ClientGalleryActivityLabels.Details("[1]"));
            Assert.Equal("a: ; b: true", ClientGalleryActivityLabels.Details("{\"a\":null,\"b\":true}"));
        }

        [Fact]
        public async Task A_file_holds_the_newest_rows_up_to_the_limit()
        {
            world.Settings.CsvMaxRows = 2;
            var gallery = await kit.Create("Smith Wedding");
            for (var i = 0; i < 4; i++)
            {
                await kit.AddActivity(gallery.Id, ClientGalleryActivityKinds.Downloaded, $"v{i}@example.com");
                await Download(gallery.Id, $"v{i}@example.com", $"DSC_{i}.jpg");
                Minutes(1);
            }

            Assert.Equal(["v3@example.com", "v2@example.com"], Lines(await kit.ActivityExport(gallery.Id)).Skip(1).Select(l => l.Split(',')[2]));
            Assert.Equal(["v3@example.com", "v2@example.com"], Lines(await kit.SiteActivityExport()).Skip(1).Select(l => l.Split(',')[3]));
            Assert.Equal(["DSC_3.jpg", "DSC_2.jpg"], Lines(await kit.DownloadsExport(gallery.Id)).Skip(1).Select(l => l.Split(',')[4]));
            await kit.Create("Jones Album");
            await kit.Create("Brown Party");
            Assert.Equal(3, Lines(await kit.GalleriesExport()).Length);
        }

        [Fact]
        public async Task A_gallerys_downloads_file_has_its_columns()
        {
            var gallery = await kit.Create("Smith Wedding");
            await Download(gallery.Id, "ann@example.com", "DSC_0042.jpg", photos: 1, bytes: 123456);

            var file = await kit.DownloadsExport(gallery.Id);
            Assert.Equal($"{gallery.Slug}-downloads.csv", file.FileName);
            Assert.Equal(["When (UTC),Email,What,Size,File,Photos,Bytes", "2026-12-04 15:00,ann@example.com,photo,original,DSC_0042.jpg,1,123456"], Lines(file));
        }

        [Fact]
        public async Task Every_list_of_a_gallery_is_in_one_file_a_row_a_photo_the_newest_list_first()
        {
            var (gallery, photo) = await kit.Published(title: "Smith Wedding");
            var second = await kit.AddReadyPhoto(gallery.Id, gallery.Sets[0].Id, "DSC_0043.jpg");
            await kit.SetFavorites(gallery.Id);
            var jo = (await kit.Register(gallery.Slug, "jo@example.com", "Jo")).Token!;
            var list = (await kit.Favorite(gallery.Slug, jo, add: [photo.MediaId, second.MediaId])).List!;
            await kit.Submit(gallery.Slug, jo, list.Id, "Thanks");
            Minutes(5);
            var bo = (await kit.Register(gallery.Slug, "bo@example.com", "@Bo")).Token!;
            await kit.Favorite(gallery.Slug, bo, add: [second.MediaId]);

            var file = await kit.ListsExport(gallery.Id);
            Assert.Equal($"{gallery.Slug}-favorites.csv", file.FileName);
            var lines = Lines(file);
            Assert.Equal("Email,Name,List,Sent,File name,Set,Note,Added", lines[0]);
            Assert.Equal(3, lines.Length - 1);
            Assert.StartsWith("bo@example.com,'@Bo,My favorites,,DSC_0043.jpg,", lines[1]);
            Assert.StartsWith("jo@example.com,Jo,My favorites,2026-12-04 15:00,DSC_0042.jpg,", lines[2]);
            Assert.StartsWith("jo@example.com,Jo,My favorites,2026-12-04 15:00,DSC_0043.jpg,", lines[3]);
        }

        [Fact]
        public async Task A_gallerys_figures_file_has_a_row_a_day_the_newest_first()
        {
            var gallery = await kit.Create("Smith Wedding");
            await Day(gallery.Id, 0, 10, 4);
            await Day(gallery.Id, 2, 3, 1);
            await Download(gallery.Id, "ann@example.com", "a.jpg", photos: 2);

            var file = await kit.StatsExport(gallery.Id, 3);
            Assert.Equal($"{gallery.Slug}-figures.csv", file.FileName);
            Assert.Equal(["Day,Views,Visitors,Photos downloaded", "2026-12-04,10,4,2", "2026-12-03,0,0,0", "2026-12-02,3,1,0"], Lines(file));
            Assert.Equal(31, Lines(await kit.StatsExport(gallery.Id)).Length);
        }

        [Fact]
        public async Task The_sites_files_name_each_gallery_and_its_folder_and_leave_deleted_ones_out()
        {
            host.Context.TenantDomains.Add(new TenantDomain { Host = "smith.framenice.com", Kind = TenantDomainKinds.Subdomain, Status = TenantDomainStatuses.Active, IsPrimary = true });
            await host.Context.SaveChangesAsync();
            var folder = await kit.CreateFolder("Weddings 2026");
            var (smith, _) = await kit.Published(title: "Smith Wedding");
            Minutes(1);
            var jones = await kit.Create("=Jones Album");
            await kit.Bulk([smith.Id], ClientGalleryBulkActions.Folder, folderId: folder.Id);
            await kit.Bulk([smith.Id], ClientGalleryBulkActions.Star, starred: true);
            await kit.AddActivity(jones.Id, ClientGalleryActivityKinds.Invited, "ann@example.com");
            Minutes(1);
            var gone = await kit.Create("Gone");
            await kit.AddActivity(gone.Id, ClientGalleryActivityKinds.Invited, "bo@example.com");
            await kit.Delete(gone.Id);

            var activity = await kit.SiteActivityExport();
            Assert.Equal("client-galleries-activity.csv", activity.FileName);
            Assert.Equal(["Gallery,When (UTC),What,Email,Details", "'=Jones Album,2026-12-04 15:01,Invitation sent,ann@example.com,"], Lines(activity));

            var galleries = await kit.GalleriesExport();
            Assert.Equal("client-galleries.csv", galleries.FileName);
            var lines = Lines(galleries);
            Assert.Equal("Title,Link,Status,Event date,Expires,Folder,Starred,Photos,Size (MB),Made", lines[0]);
            Assert.Equal(3, lines.Length);
            Assert.StartsWith($"'=Jones Album,https://smith.framenice.com/g/{jones.Slug},draft,", lines[1]);
            Assert.Matches($"^Smith Wedding,https://smith.framenice.com/g/{smith.Slug},published,[^,]*,[^,]*,Weddings 2026,Yes,1,[0-9.]+,2026-12-04 15:00$", lines[2]);
        }

        // ---- Another site

        [Fact]
        public async Task Another_site_gets_none_of_a_gallerys_files_and_none_of_its_rows_in_its_own()
        {
            var gallery = await kit.Create("Smith Wedding");
            await kit.AddActivity(gallery.Id, ClientGalleryActivityKinds.Registered, "ann@example.com");
            await Download(gallery.Id, "ann@example.com", "a.jpg");
            await Day(gallery.Id, 0, 10, 4);
            var other = GalleryKit.For(host, world, Other);
            var theirs = await other.Create("Their Gallery");
            await other.AddActivity(theirs.Id, ClientGalleryActivityKinds.Invited, "them@example.com");

            foreach (var request in new Func<Task>[]
            {
                () => other.ActivityExport(gallery.Id), () => other.DownloadsExport(gallery.Id), () => other.ListsExport(gallery.Id),
                () => other.StatsExport(gallery.Id),
            })
            {
                await Assert.ThrowsAsync<NotFoundException>(request);
            }

            Assert.Equal([theirs.Id], (await other.SiteActivity()).Items.Select(i => i.GalleryId));
            Assert.Equal(2, Lines(await other.SiteActivityExport()).Length);
            Assert.DoesNotContain("Smith", Encoding.UTF8.GetString((await other.GalleriesExport()).Content));
            Assert.Equal((0, 0, 0), ((await other.SiteStats()).Totals.Views, (await other.SiteStats()).Totals.Downloads, (await other.SiteStats()).Totals.Visitors));
            Assert.Equal([gallery.Id], (await kit.SiteActivity()).Items.Select(i => i.GalleryId));
        }
    }
}
