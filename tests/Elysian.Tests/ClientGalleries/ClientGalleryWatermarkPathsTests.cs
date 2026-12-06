using Elysian.Application.Features.ClientGalleries;
using Elysian.Domain.Data;

namespace Elysian.Tests.ClientGalleries
{
    /// <summary>The watermark's storage names and the two switches' JSON (Phase 6 contract, "Paths" and "The gallery's switches")</summary>
    public class ClientGalleryWatermarkPathsTests
    {
        private static readonly Guid Gallery = Guid.Parse("11111111-2222-3333-4444-555555555555");
        private static readonly Guid Media = Guid.Parse("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee");

        [Fact]
        public void Marked_files_live_under_the_gallery_by_watermark_version()
        {
            Assert.Equal("acme/11111111-2222-3333-4444-555555555555/m3/", ClientGalleryPaths.MarkFolder("acme", Gallery, 3));
            Assert.Equal("acme/11111111-2222-3333-4444-555555555555/m3/aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee/v2/800.webp",
                ClientGalleryPaths.MarkedVariant("acme", Gallery, 3, Media, 2, 800));
            Assert.Equal("acme/11111111-2222-3333-4444-555555555555/m3/aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee/v2/web.jpg",
                ClientGalleryPaths.MarkedWebJpeg("acme", Gallery, 3, Media, 2));
            Assert.Equal("acme/watermarks/aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee.png", ClientGalleryPaths.WatermarkImage("acme", Media));

            // A marked set is the clean one's address with "/m{k}" after the gallery, so the page reaches it by its base alone
            var clean = ClientGalleryPaths.Variant("acme", Gallery, Media, 2, 800);
            Assert.Equal(clean.Replace($"{Gallery:D}/", $"{Gallery:D}/m3/"), ClientGalleryPaths.MarkedVariant("acme", Gallery, 3, Media, 2, 800));
        }

        [Theory]
        [InlineData("acme/11111111-2222-3333-4444-555555555555/m3/aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee/v2/800.webp", 3)]
        [InlineData("acme/11111111-2222-3333-4444-555555555555/m120/x", 120)]
        [InlineData("acme/11111111-2222-3333-4444-555555555555/m0/x", null)]
        [InlineData("acme/11111111-2222-3333-4444-555555555555/m/x", null)]
        [InlineData("acme/11111111-2222-3333-4444-555555555555/mx/x", null)]
        [InlineData("acme/11111111-2222-3333-4444-555555555555/aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee/v2/800.webp", null)]
        [InlineData("other/11111111-2222-3333-4444-555555555555/m3/x", null)]
        public void The_version_a_marked_file_is_under(string blobName, int? version)
        {
            Assert.Equal(version, ClientGalleryPaths.MarkVersionOf("acme", Gallery, blobName));
        }

        [Fact]
        public void Todays_json_reads_both_switches_off_and_is_written_back_unchanged()
        {
            const string privacy = "{\"requireEmail\":false,\"sharing\":true}";
            Assert.False(ClientGalleryPrivacy.FromJson(privacy).Marks);
            Assert.Equal(privacy, ClientGalleryPrivacy.FromJson(privacy).ToJson());
            Assert.Equal("{\"requireEmail\":false}", ClientGalleryPrivacy.Default.ToJson());

            var downloads = ClientGalleryDownloads.ForNewGallery.ToJson();
            Assert.DoesNotContain("watermark", downloads);
            Assert.False(ClientGalleryDownloads.FromJson(downloads).Marks);
            Assert.False(ClientGalleryDownloads.FromJson("{}").Marks);

            var on = ClientGalleryPrivacy.FromJson("{\"watermark\":true}");
            Assert.True(on.Marks);
            Assert.Contains("\"watermark\":true", on.ToJson());
            Assert.True(ClientGalleryDownloads.FromJson("{\"watermark\":true}").Marks);
            Assert.Contains("\"watermark\":false", (ClientGalleryDownloads.Off with { Watermark = false }).ToJson());
        }

        [Fact]
        public void Positions_are_the_six_the_admin_app_offers()
        {
            Assert.Equal(["bottom-right", "bottom-left", "top-right", "top-left", "center", "tiled"], ClientGalleryWatermarkPositions.All);
        }
    }
}
