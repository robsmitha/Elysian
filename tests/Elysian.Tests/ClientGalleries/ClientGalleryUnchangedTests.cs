using System.Text.Json;
using Elysian.Domain.Constants;
using Elysian.Domain.Data;

namespace Elysian.Tests.ClientGalleries
{
    /// <summary>
    /// A gallery that exists today answers exactly as it did at 0.0.113: its head, the copy of it kept at the
    /// edge, and a guest's photo list with its ETag, byte for byte. The strings here were written out by
    /// 0.0.113 itself, before anything of "Design and polish" was built, from rows as that release stored
    /// them. A change that alters one of them alters every gallery that exists.
    /// </summary>
    public sealed class ClientGalleryUnchangedTests : IDisposable
    {
        public static readonly Guid GalleryId = new("11111111-2222-4333-8444-555555555555");
        public static readonly Guid FirstSet = new("aaaaaaaa-0000-4000-8000-000000000001");
        public static readonly Guid SecondSet = new("aaaaaaaa-0000-4000-8000-000000000002");
        public static readonly Guid Photo1 = new("bbbbbbbb-0000-4000-8000-000000000001");
        public static readonly Guid Photo2 = new("bbbbbbbb-0000-4000-8000-000000000002");
        public static readonly Guid Photo3 = new("bbbbbbbb-0000-4000-8000-000000000003");
        public const string Slug = "k3n8vq2m7x";

        /// <summary>As the host writes an answer</summary>
        internal static readonly JsonSerializerOptions HostJson = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

        public const string Head =
            """{"tenant":"test","slug":"k3n8vq2m7x","galleryId":"11111111-2222-4333-8444-555555555555","version":4,"status":"published","title":"Smith Wedding","eventDate":"2026-10-03","expiresAt":"2027-03-04T15:00:00Z","language":"en","requiresCode":true,"cover":{"base":"https://images.example.com/galleries/test/11111111-2222-4333-8444-555555555555/cover-v2","widths":[800,1280,2000],"width":2000,"height":3000,"focusX":0.25,"focusY":0.75,"color":null},"design":{"cover":"center","palette":"light","font":"sans","grid":"masonry"},"requiresEmail":false}""";

        public const string PlainHead =
            """{"tenant":"test","slug":"k3n8vq2m7x","galleryId":"11111111-2222-4333-8444-555555555555","version":4,"status":"published","title":"Smith Wedding","eventDate":null,"expiresAt":null,"language":"en","requiresCode":false,"cover":null,"design":{"cover":"center","palette":"light","font":"sans","grid":"masonry"},"requiresEmail":true}""";

        public const string Media =
            """{"version":7,"base":"https://images.example.com/galleries/test/11111111-2222-4333-8444-555555555555","sign":"e=1796515200\u0026s=oThsHVXbl3TCmrmu_lMS8XBtM1xPzvzo88wRkXnSB2c","widths":[400,800,1280,2048],"sets":[{"id":"aaaaaaaa-0000-4000-8000-000000000001","name":"Highlights","description":null},{"id":"aaaaaaaa-0000-4000-8000-000000000002","name":"Ceremony \u0026 \u0022after\u0022","description":"At the lake"}],"media":[["bbbbbbbb-0000-4000-8000-000000000002",0,2000,3000,null,3,"\u00C9t\u00E9 \u00E0 la plage.jpg"],["bbbbbbbb-0000-4000-8000-000000000001",0,3000,2000,"#8a7f72",1,"DSC_0042.jpg"],["bbbbbbbb-0000-4000-8000-000000000003",1,640,480,"#000000",1,"IMG \u003C1\u003E.png"]]}""";

        public const string ETag = "\"11111111222243338444555555555555-7-1796515200\"";

        private readonly TestHost host = new();
        private readonly GalleryWorld world = new();
        private readonly GalleryKit kit;

        public ClientGalleryUnchangedTests() => kit = GalleryKit.For(host, world);

        public void Dispose() => host.Dispose();

        /// <summary>
        /// A gallery as 0.0.113 left one in the database: the look with its four keys, "{}" for privacy,
        /// every set public, no photo hidden or private
        /// </summary>
        /// <param name="plain">No cover, no access code, no dates; asks for an email address</param>
        internal static async Task SeedAsync(GalleryKit kit, bool plain = false)
        {
            var context = kit.Context;
            context.ClientGalleries.Add(new ClientGallery
            {
                GalleryId = GalleryId,
                Title = "Smith Wedding",
                Slug = Slug,
                EventDate = plain ? null : new DateOnly(2026, 10, 3),
                Status = ClientGalleryStatus.Published,
                AccessCode = plain ? null : "ABC234",
                ExpiresAt = plain ? null : new DateTimeOffset(2027, 3, 4, 15, 0, 0, TimeSpan.Zero),
                CoverMediaId = plain ? null : Photo2,
                CoverFocusX = 0.25,
                CoverFocusY = 0.75,
                CoverVersion = 2,
                HeadVersion = 4,
                AccessVersion = 1,
                ContentVersion = 7,
                Privacy = new ClientGalleryPrivacy(RequireEmail: plain),
            });
            context.ClientGallerySets.AddRange(
                new ClientGallerySet { SetId = FirstSet, GalleryId = GalleryId, Name = "Highlights", SortOrder = 0, Visibility = ClientGallerySetVisibility.Public },
                new ClientGallerySet { SetId = SecondSet, GalleryId = GalleryId, Name = "Ceremony & \"after\"", Description = "At the lake", SortOrder = 1,
                    Visibility = ClientGallerySetVisibility.Public, CanDownload = false });
            context.ClientGalleryMedia.AddRange(
                Photo(Photo1, FirstSet, 1, "DSC_0042.jpg", 3000, 2000, "#8a7f72", 1),
                Photo(Photo2, FirstSet, 0, "Été à la plage.jpg", 2000, 3000, null, 3),
                Photo(Photo3, SecondSet, 0, "IMG <1>.png", 640, 480, "#000000", 1));
            await context.SaveChangesAsync();
        }

        private static ClientGalleryMedia Photo(Guid id, Guid setId, int order, string fileName, int width, int height, string? color, int version) => new()
        {
            MediaId = id,
            GalleryId = GalleryId,
            SetId = setId,
            SortOrder = order,
            OriginalFileName = fileName,
            OriginalBlobName = $"test/{GalleryId:D}/{id:D}/original{Path.GetExtension(fileName)}",
            Status = ClientGalleryMediaStatus.Ready,
            Version = version,
            Width = width,
            Height = height,
            Color = color,
            OriginalSize = 5000,
        };

        [Fact]
        public async Task The_head_of_a_gallery_that_exists_is_what_it_was_byte_for_byte()
        {
            await SeedAsync(kit);

            Assert.Equal(Head, JsonSerializer.Serialize(await kit.Head(Slug), HostJson));

            // And the copy the edge draws the page from
            await kit.Publisher.PublishAsync(GalleryId);
            Assert.Equal(Head, world.Edge.Values[$"gallery:test:{Slug}"]);
        }

        [Fact]
        public async Task The_head_of_a_gallery_with_no_cover_and_no_code_is_what_it_was_byte_for_byte()
        {
            await SeedAsync(kit, plain: true);

            Assert.Equal(PlainHead, JsonSerializer.Serialize(await kit.Head(Slug), HostJson));
        }

        [Fact]
        public async Task A_guests_photo_list_and_its_ETag_are_what_they_were_byte_for_byte()
        {
            await SeedAsync(kit, plain: true);
            kit.Context.ClientGalleries.Single().Privacy = ClientGalleryPrivacy.Default;
            await kit.Context.SaveChangesAsync();

            var result = await kit.Media(Slug);

            Assert.Equal(ETag, result.ETag);
            Assert.Equal(Media, JsonSerializer.Serialize(result.List, HostJson));
        }
    }
}
