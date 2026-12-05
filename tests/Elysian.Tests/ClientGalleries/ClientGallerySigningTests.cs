using Elysian.Application.Features.ClientGalleries;
using Elysian.Infrastructure.Services;
using Elysian.Infrastructure.Settings;
using Microsoft.Extensions.Options;

namespace Elysian.Tests.ClientGalleries
{
    public class ClientGallerySigningTests
    {
        private static readonly Guid GalleryId = Guid.Parse("11111111-2222-3333-4444-555555555555");
        private readonly GalleryWorld world = new();

        /// <summary>
        /// The images Worker asserts this same vector in its own tests. If this changes, that must.
        /// </summary>
        [Fact]
        public void An_image_signature_is_the_one_the_images_worker_checks()
        {
            // Any moment of 2026-12-03 UTC signs until the end of 2026-12-04: e = 1796342400
            var now = DateTimeOffset.FromUnixTimeSeconds(1796342400 - 172800 + 12 * 3600);

            var sign = world.Urls.Sign("cloud-site", GalleryId, now);

            Assert.Equal("e=1796342400&s=WdRwybsDDX4oLK88Qy5sDz2AcFR_k0aUnl1rdLeq_q8", sign);
        }

        [Fact]
        public void A_signature_is_plain_digits_and_43_url_safe_characters_with_no_padding()
        {
            for (var day = 0; day < 40; day++)
            {
                var sign = world.Urls.Sign("cloud-site", Guid.NewGuid(), world.Clock.Now.AddDays(day));
                Assert.Matches("^e=[0-9]+&s=[A-Za-z0-9_-]{43}$", sign);
            }
        }

        [Fact]
        public void A_signature_is_the_same_all_day_and_lasts_to_the_end_of_the_next()
        {
            var midnight = new DateTimeOffset(2026, 12, 4, 0, 0, 0, TimeSpan.Zero);

            var first = world.Urls.Sign("cloud-site", GalleryId, midnight);
            Assert.Equal(first, world.Urls.Sign("cloud-site", GalleryId, midnight.AddHours(23).AddMinutes(59).AddSeconds(59)));
            Assert.NotEqual(first, world.Urls.Sign("cloud-site", GalleryId, midnight.AddDays(1)));

            Assert.Equal(midnight.AddDays(2).ToUnixTimeSeconds(), ClientGalleryPaths.SignatureExpiry(midnight));
            Assert.Equal(midnight.AddDays(2).ToUnixTimeSeconds(), ClientGalleryPaths.SignatureExpiry(midnight.AddHours(23)));
        }

        [Fact]
        public void A_signature_is_good_for_one_gallery_of_one_tenant_under_one_key()
        {
            var now = world.Clock.Now;
            var sign = world.Urls.Sign("cloud-site", GalleryId, now);

            Assert.NotEqual(sign, world.Urls.Sign("another-site", GalleryId, now));
            Assert.NotEqual(sign, world.Urls.Sign("cloud-site", Guid.NewGuid(), now));

            world.Settings.MediaUrlSigningKey = GalleryWorld.TokenKey;
            Assert.NotEqual(sign, world.Urls.Sign("cloud-site", GalleryId, now));
        }

        [Fact]
        public void Image_addresses_are_built_from_the_one_configured_base()
        {
            world.Settings.MediaBaseUrl = "https://images.example.com/galleries/";

            Assert.Equal("https://images.example.com/galleries/cloud-site/11111111-2222-3333-4444-555555555555", world.Urls.Base("cloud-site", GalleryId));
            Assert.Equal("https://images.example.com/galleries/cloud-site/11111111-2222-3333-4444-555555555555/cover-v3", world.Urls.CoverBase("cloud-site", GalleryId, 3));
            Assert.Equal("https://images.example.com/galleries/cloud-site/g/m/v1/400.webp", world.Urls.Address("cloud-site/g/m/v1/400.webp"));
        }

        [Theory]
        [InlineData(null, "is not configured")]
        [InlineData("not base64!", "must be base64")]
        [InlineData("c2hvcnQ=", "at least 32 bytes")]
        public void A_missing_or_weak_key_fails_with_the_setting_named_and_never_its_value(string? key, string expected)
        {
            world.Settings.MediaUrlSigningKey = key;
            world.Settings.VisitorTokenKey = key;

            var sign = Assert.Throws<InvalidOperationException>(() => world.Urls.Sign("cloud-site", GalleryId, world.Clock.Now));
            var issue = Assert.Throws<InvalidOperationException>(() => world.Tokens.Issue("cloud-site", GalleryId, 1, Guid.NewGuid(), ClientGalleryGrants.Code));
            var read = Assert.Throws<InvalidOperationException>(() => world.Tokens.Read("cloud-site", "a.b"));

            Assert.Contains("ClientGalleries:MediaUrlSigningKey", sign.Message);
            Assert.Contains("ClientGalleries:VisitorTokenKey", issue.Message);
            Assert.All(new[] { sign, issue, read }, ex => Assert.Contains(expected, ex.Message));
            if (key != null)
            {
                Assert.All(new[] { sign, issue, read }, ex => Assert.DoesNotContain(key, ex.Message));
            }
        }

        [Fact]
        public void A_missing_image_address_fails_with_the_setting_named()
        {
            world.Settings.MediaBaseUrl = " ";

            Assert.False(world.Urls.HasBaseUrl);
            Assert.Contains("ClientGalleries:MediaBaseUrl", Assert.Throws<InvalidOperationException>(() => world.Urls.Base("cloud-site", GalleryId)).Message);
        }

        // ---- Visitor tokens

        [Fact]
        public void A_token_carries_what_it_was_issued_with_for_thirty_days()
        {
            var visitor = Guid.NewGuid();
            var (token, expiresAt) = world.Tokens.Issue("cloud-site", GalleryId, 7, visitor, ClientGalleryGrants.Code | ClientGalleryGrants.Email);

            Assert.Equal(world.Clock.Now.AddDays(30), expiresAt);

            var claims = world.Tokens.Read("cloud-site", token)!;
            Assert.Equal(("cloud-site", GalleryId, 7, visitor), (claims.Tenant, claims.GalleryId, claims.AccessVersion, claims.VisitorId));
            Assert.Equal(ClientGalleryGrants.Code | ClientGalleryGrants.Email, claims.Grants);
            Assert.Equal(expiresAt, claims.ExpiresAt);

            world.Clock.Now = expiresAt.AddSeconds(-1);
            Assert.NotNull(world.Tokens.Read("cloud-site", token));
            world.Clock.Now = expiresAt;
            Assert.Null(world.Tokens.Read("cloud-site", token));
        }

        [Fact]
        public void A_token_is_good_only_for_its_own_tenant_gallery_version_and_key()
        {
            var tokens = world.Tokens;
            var (token, _) = tokens.Issue("cloud-site", GalleryId, 7, Guid.NewGuid(), ClientGalleryGrants.Code);

            Assert.NotNull(tokens.Read("cloud-site", token));
            Assert.Null(tokens.Read("another-site", token));

            // The gallery and version are in the token: they can't be swapped for another's without the signature breaking
            var (other, _) = tokens.Issue("cloud-site", Guid.NewGuid(), 8, Guid.NewGuid(), ClientGalleryGrants.Code);
            Assert.Null(tokens.Read("cloud-site", $"{other.Split('.')[0]}.{token.Split('.')[1]}"));
            var claims = tokens.Read("cloud-site", token)!;
            Assert.Equal((GalleryId, 7), (claims.GalleryId, claims.AccessVersion));

            world.Settings.VisitorTokenKey = GalleryWorld.UrlKey;
            Assert.Null(world.Tokens.Read("cloud-site", token));
        }

        [Fact]
        public void A_story_preview_token_is_not_a_visitor_token()
        {
            // Same key, same tenant, another purpose
            var preview = new HmacStoryPreviewTokens(Options.Create(new StoryPreviewSettings { SigningKey = GalleryWorld.TokenKey }), world.Clock);
            var (token, _) = preview.Issue("cloud-site", GalleryId);

            Assert.Null(world.Tokens.Read("cloud-site", token));
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("not-a-token")]
        [InlineData("a.b")]
        [InlineData("a.b.c")]
        [InlineData("!!!.???")]
        public void Anything_that_is_not_a_token_is_refused(string? token)
        {
            Assert.Null(world.Tokens.Read("cloud-site", token));
        }
    }
}
