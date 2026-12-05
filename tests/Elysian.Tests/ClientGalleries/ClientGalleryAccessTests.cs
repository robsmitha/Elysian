using System.Text;
using Elysian.Application.Features.ClientGalleries;
using Elysian.Domain.Constants;
using Elysian.Domain.Data;

namespace Elysian.Tests.ClientGalleries
{
    public class ClientGalleryAccessTests
    {
        private const string Tenant = "cloud-site";
        private static readonly DateTimeOffset Now = new(2026, 12, 4, 15, 0, 0, TimeSpan.Zero);

        private static ClientGallery Gallery(string? code = "ABC234", ClientGalleryStatus status = ClientGalleryStatus.Published, DateTimeOffset? expiresAt = null) => new()
        {
            GalleryId = Guid.Parse("11111111-2222-3333-4444-555555555555"),
            Title = "Smith Wedding",
            Slug = "k3n8vq2m7x",
            Status = status,
            AccessCode = code,
            AccessVersion = 3,
            ExpiresAt = expiresAt,
        };

        private static ClientGalleryVisitorClaims Claims(ClientGallery gallery, string tenant = Tenant, Guid? galleryId = null, int? accessVersion = null,
            ClientGalleryGrants grants = ClientGalleryGrants.Code, DateTimeOffset? expiresAt = null) =>
            new(tenant, galleryId ?? gallery.GalleryId, accessVersion ?? gallery.AccessVersion, Guid.NewGuid(), grants, expiresAt ?? Now.AddDays(30));

        [Fact]
        public void A_gallery_with_no_code_is_open_to_anyone_with_the_link()
        {
            var decision = ClientGalleryAccess.Evaluate(Gallery(code: null), Tenant, null, Now);

            Assert.Equal(ClientGalleryAvailability.Open, decision.Availability);
            Assert.Empty(decision.Requires);
            Assert.True(decision.CanView);
        }

        [Fact]
        public void A_gallery_with_a_code_asks_a_visitor_with_no_token_for_it()
        {
            var decision = ClientGalleryAccess.Evaluate(Gallery(), Tenant, null, Now);

            Assert.Equal(ClientGalleryAvailability.Open, decision.Availability);
            Assert.Equal(["code"], decision.Requires);
            Assert.False(decision.CanView);
        }

        [Fact]
        public void A_token_issued_after_the_code_was_entered_lets_the_visitor_in()
        {
            var gallery = Gallery();
            var claims = Claims(gallery);

            var decision = ClientGalleryAccess.Evaluate(gallery, Tenant, claims, Now);

            Assert.True(decision.CanView);
            Assert.Equal(claims.VisitorId, decision.Visitor!.VisitorId);
        }

        [Fact]
        public void A_token_for_another_tenant_counts_for_nothing()
        {
            var gallery = Gallery();
            var decision = ClientGalleryAccess.Evaluate(gallery, Tenant, Claims(gallery, tenant: "another-site"), Now);

            Assert.Equal(["code"], decision.Requires);
            Assert.Null(decision.Visitor);
        }

        [Fact]
        public void A_token_for_another_gallery_counts_for_nothing()
        {
            var gallery = Gallery();
            var decision = ClientGalleryAccess.Evaluate(gallery, Tenant, Claims(gallery, galleryId: Guid.NewGuid()), Now);

            Assert.Equal(["code"], decision.Requires);
            Assert.False(decision.CanView);
        }

        [Fact]
        public void Changing_the_code_signs_out_everyone_who_entered_the_old_one()
        {
            var gallery = Gallery();
            var claims = Claims(gallery);
            gallery.AccessVersion++;

            Assert.Equal(["code"], ClientGalleryAccess.Evaluate(gallery, Tenant, claims, Now).Requires);
        }

        [Fact]
        public void A_token_stops_counting_the_moment_it_expires()
        {
            var gallery = Gallery();
            var claims = Claims(gallery, expiresAt: Now.AddMinutes(1));

            Assert.True(ClientGalleryAccess.Evaluate(gallery, Tenant, claims, Now).CanView);
            Assert.False(ClientGalleryAccess.Evaluate(gallery, Tenant, claims, Now.AddMinutes(1)).CanView);
        }

        [Fact]
        public void A_token_that_proves_something_other_than_the_code_does_not_open_the_code_gate()
        {
            var gallery = Gallery();
            var decision = ClientGalleryAccess.Evaluate(gallery, Tenant, Claims(gallery, grants: ClientGalleryGrants.Email), Now);

            Assert.Equal(["code"], decision.Requires);
            Assert.NotNull(decision.Visitor);
        }

        [Fact]
        public void An_expired_gallery_is_gone_even_for_a_visitor_who_was_let_in()
        {
            var gallery = Gallery(expiresAt: Now);
            var decision = ClientGalleryAccess.Evaluate(gallery, Tenant, Claims(gallery), Now);

            Assert.Equal(ClientGalleryAvailability.Gone, decision.Availability);
            Assert.False(decision.CanView);

            gallery.ExpiresAt = Now.AddSeconds(1);
            Assert.True(ClientGalleryAccess.Evaluate(gallery, Tenant, Claims(gallery), Now).CanView);
        }

        [Fact]
        public void An_archived_gallery_is_gone()
        {
            var gallery = Gallery(code: null, status: ClientGalleryStatus.Archived);

            Assert.Equal(ClientGalleryAvailability.Gone, ClientGalleryAccess.Evaluate(gallery, Tenant, null, Now).Availability);
        }

        [Fact]
        public void A_draft_a_deleted_gallery_and_no_gallery_at_all_look_the_same_to_a_visitor()
        {
            var draft = Gallery(code: null, status: ClientGalleryStatus.Draft);
            var deleted = Gallery(code: null);
            deleted.IsDeleted = true;

            foreach (var gallery in new[] { draft, deleted, null })
            {
                var decision = ClientGalleryAccess.Evaluate(gallery, Tenant, gallery == null ? null : Claims(gallery), Now);
                Assert.Equal(ClientGalleryAvailability.NotFound, decision.Availability);
                Assert.False(decision.CanView);
            }
        }

        // ---- Codes

        [Theory]
        [InlineData("ABC234", true)]
        [InlineData("abc234", true)]
        [InlineData("  aBc234 \t", true)]
        [InlineData("ABC235", false)]
        [InlineData("ABC23", false)]
        [InlineData("ABC2345", false)]
        [InlineData("ABC 234", false)]
        [InlineData("", false)]
        [InlineData(null, false)]
        public void A_code_is_compared_without_regard_to_case_or_the_spaces_around_it(string? typed, bool expected)
        {
            Assert.Equal(expected, ClientGalleryCodes.Matches("ABC234", typed));
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData(" ")]
        public void A_gallery_with_no_code_matches_nothing_not_even_nothing(string? typed)
        {
            Assert.False(ClientGalleryCodes.Matches(null, typed));
            Assert.False(ClientGalleryCodes.Matches("", typed));
        }

        [Fact]
        public void A_generated_code_is_six_characters_that_cant_be_misread()
        {
            for (var i = 0; i < 200; i++)
            {
                var code = ClientGalleryCodes.Generate();
                Assert.Equal(6, code.Length);
                Assert.All(code, c => Assert.Contains(c, "ABCDEFGHJKMNPQRSTUVWXYZ23456789"));
                Assert.True(ClientGalleryCodes.IsValid(code));
            }
            Assert.DoesNotContain(ClientGalleryCodes.Alphabet, c => "0O1IL".Contains(c));
        }

        [Theory]
        [InlineData("SMITH-2026", true)]
        [InlineData("ABCD", true)]
        [InlineData("ABC", false)]
        [InlineData("-ABCD", false)]
        [InlineData("AB CD", false)]
        [InlineData("abcd", false)]
        [InlineData("ABCDEFGHIJKLMNOPQRSTUVWXYZ0123456", false)]
        public void A_code_of_the_photographers_own_is_four_to_32_capitals_digits_and_dashes(string code, bool expected)
        {
            Assert.Equal(expected, ClientGalleryCodes.IsValid(code));
        }

        // ---- Slugs

        [Fact]
        public void A_generated_slug_is_ten_lower_case_characters_that_cant_be_misread()
        {
            var seen = new HashSet<string>();
            for (var i = 0; i < 200; i++)
            {
                var slug = ClientGallerySlugs.Generate();
                Assert.Equal(10, slug.Length);
                Assert.All(slug, c => Assert.Contains(c, "abcdefghjkmnpqrstuvwxyz23456789"));
                Assert.True(ClientGallerySlugs.IsValid(slug));
                Assert.True(seen.Add(slug));
            }
        }

        [Theory]
        [InlineData("smith-wedding", true)]
        [InlineData("abc", true)]
        [InlineData("ab", false)]
        [InlineData("Smith", false)]
        [InlineData("-smith", false)]
        [InlineData("smith-", false)]
        [InlineData("smith wedding", false)]
        [InlineData("smith/wedding", false)]
        [InlineData("smith:wedding", false)]
        [InlineData("", false)]
        [InlineData(null, false)]
        public void A_slug_is_three_to_64_lower_case_letters_digits_and_dashes(string? slug, bool expected)
        {
            Assert.Equal(expected, ClientGallerySlugs.IsValid(slug));
            Assert.False(ClientGallerySlugs.IsValid(new string('a', 65)));
            Assert.True(ClientGallerySlugs.IsValid(new string('a', 64)));
        }

        // ---- Paths and checksums

        [Fact]
        public void Blob_names_start_with_the_tenant_and_the_gallery()
        {
            var gallery = Guid.Parse("11111111-2222-3333-4444-555555555555");
            var media = Guid.Parse("AAAAAAAA-BBBB-CCCC-DDDD-EEEEEEEEEEEE");

            Assert.Equal("cloud-site/11111111-2222-3333-4444-555555555555/aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee/original.jpg",
                ClientGalleryPaths.Original("cloud-site", gallery, media, "DSC_0042.JPG"));
            Assert.Equal("cloud-site/11111111-2222-3333-4444-555555555555/aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee/v3/1280.webp",
                ClientGalleryPaths.Variant("cloud-site", gallery, media, 3, 1280));
            Assert.Equal("cloud-site/11111111-2222-3333-4444-555555555555/aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee/v3/web.jpg",
                ClientGalleryPaths.WebJpeg("cloud-site", gallery, media, 3));
            Assert.Equal("cloud-site/11111111-2222-3333-4444-555555555555/cover-v2-800.webp", ClientGalleryPaths.Cover("cloud-site", gallery, 2, 800));
            Assert.Equal("cloud-site/11111111-2222-3333-4444-555555555555/", ClientGalleryPaths.GalleryFolder("cloud-site", gallery));
        }

        [Fact]
        public void A_photo_narrower_than_a_display_size_gets_its_own_width_instead()
        {
            Assert.Equal([400, 800, 1280, 1500], ClientGalleryPaths.WidthsFor([400, 800, 1280, 2048], 1500));
            Assert.Equal([400, 800, 1280, 2048], ClientGalleryPaths.WidthsFor([400, 800, 1280, 2048], 6000));
            Assert.Equal([300], ClientGalleryPaths.WidthsFor([400, 800, 1280, 2048], 300));
        }

        [Fact]
        public void Gif_can_be_uploaded_beside_what_the_portfolio_takes()
        {
            Assert.Equal([".jpg", ".jpeg", ".png", ".tif", ".tiff", ".webp", ".gif"], ClientGalleryPaths.AllowedExtensions);
        }

        [Fact]
        public void Crc32_is_the_one_zip_files_use()
        {
            Assert.Equal(0xCBF43926u, Crc32.Compute(Encoding.ASCII.GetBytes("123456789")));
            Assert.Equal(0u, Crc32.Compute([]));

            // The same answer when a file is read in pieces
            var first = Crc32.Append(0, Encoding.ASCII.GetBytes("1234"));
            Assert.Equal(0xCBF43926u, Crc32.Append(first, Encoding.ASCII.GetBytes("56789")));
        }
    }
}
