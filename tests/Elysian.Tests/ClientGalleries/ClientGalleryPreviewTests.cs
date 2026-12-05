using Elysian.Application.Features.ClientGalleries;
using Elysian.Domain.Constants;
using Elysian.Infrastructure.Services;
using Elysian.Infrastructure.Settings;
using Microsoft.Extensions.Options;

namespace Elysian.Tests.ClientGalleries
{
    /// <summary>
    /// The token that lets the admin app show a gallery's real page in a frame: what it carries, how long it
    /// lives, and that it is good for one gallery of one site under its own first line and nothing else.
    /// </summary>
    public sealed class ClientGalleryPreviewTokenTests
    {
        private static readonly Guid GalleryId = Guid.Parse("11111111-2222-3333-4444-555555555555");
        private readonly GalleryWorld world = new();

        [Fact]
        public void A_preview_token_carries_its_gallery_and_audience_for_thirty_minutes()
        {
            var (token, expiresAt) = world.Previews.Issue("cloud-site", GalleryId, ClientGalleryAudience.Contact);

            Assert.Equal(world.Clock.Now.AddMinutes(30), expiresAt);
            Assert.Matches("^[A-Za-z0-9_-]+\\.[A-Za-z0-9_-]{43}$", token);
            Assert.True(token.Length <= 512);

            var claims = world.Previews.Read("cloud-site", token)!;
            Assert.Equal((GalleryId, ClientGalleryAudience.Contact, expiresAt), (claims.GalleryId, claims.Audience, claims.ExpiresAt));
            Assert.Equal(ClientGalleryAudience.Guest, world.Previews.Read("cloud-site", world.Previews.Issue("cloud-site", GalleryId, ClientGalleryAudience.Guest).Token)!.Audience);

            world.Clock.Now = expiresAt.AddSeconds(-1);
            Assert.NotNull(world.Previews.Read("cloud-site", token));
            world.Clock.Now = expiresAt;
            Assert.Null(world.Previews.Read("cloud-site", token));
        }

        [Fact]
        public void Its_life_is_a_setting_that_can_never_make_a_lasting_key()
        {
            world.Settings.PreviewMinutes = 5;
            Assert.Equal(world.Clock.Now.AddMinutes(5), world.Previews.Issue("cloud-site", GalleryId, ClientGalleryAudience.Guest).ExpiresAt);

            world.Settings.PreviewMinutes = 60 * 24 * 365;
            Assert.Equal(world.Clock.Now.AddMinutes(HmacClientGalleryPreviewTokens.MaxMinutes),
                world.Previews.Issue("cloud-site", GalleryId, ClientGalleryAudience.Guest).ExpiresAt);

            world.Settings.PreviewMinutes = 0;
            Assert.Equal(world.Clock.Now.AddMinutes(1), world.Previews.Issue("cloud-site", GalleryId, ClientGalleryAudience.Guest).ExpiresAt);
            Assert.Equal(30, new ClientGallerySettings().PreviewMinutes);
        }

        [Fact]
        public void A_preview_token_is_good_only_for_its_own_tenant_and_key_and_cant_be_altered()
        {
            var (token, _) = world.Previews.Issue("cloud-site", GalleryId, ClientGalleryAudience.Guest);

            Assert.Null(world.Previews.Read("another-site", token));

            // Another gallery's payload, or a guest's turned into a contact's, under this signature
            var (other, _) = world.Previews.Issue("cloud-site", Guid.NewGuid(), ClientGalleryAudience.Guest);
            Assert.Null(world.Previews.Read("cloud-site", $"{other.Split('.')[0]}.{token.Split('.')[1]}"));
            var payload = Microsoft.IdentityModel.Tokens.Base64UrlEncoder.DecodeBytes(token.Split('.')[0]);
            payload[16] = 1;
            Assert.Null(world.Previews.Read("cloud-site", $"{Microsoft.IdentityModel.Tokens.Base64UrlEncoder.Encode(payload)}.{token.Split('.')[1]}"));

            world.Settings.VisitorTokenKey = GalleryWorld.UrlKey;
            Assert.Null(world.Previews.Read("cloud-site", token));
        }

        [Fact]
        public void A_preview_token_and_a_visitors_token_are_never_each_other_under_the_same_key()
        {
            var (preview, _) = world.Previews.Issue("cloud-site", GalleryId, ClientGalleryAudience.Contact);
            var (visitor, _) = world.Tokens.Issue("cloud-site", GalleryId, 1, Guid.NewGuid(), ClientGalleryGrants.Code | ClientGalleryGrants.Contact);

            Assert.Null(world.Tokens.Read("cloud-site", preview));
            Assert.Null(world.Previews.Read("cloud-site", visitor));

            // Nor a story's preview, signed with the same key for the same site
            var story = new HmacStoryPreviewTokens(Options.Create(new StoryPreviewSettings { SigningKey = GalleryWorld.TokenKey }), world.Clock);
            Assert.Null(world.Previews.Read("cloud-site", story.Issue("cloud-site", GalleryId).Token));
            Assert.Equal("elysian.gallery-preview.v1", HmacClientGalleryPreviewTokens.PurposeLine);
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("not-a-token")]
        [InlineData("a.b")]
        [InlineData("a.b.c")]
        [InlineData("!!!.???")]
        public void Anything_that_is_not_a_preview_token_is_refused(string? token)
        {
            Assert.Null(world.Previews.Read("cloud-site", token));
        }

        [Fact]
        public void Without_the_key_a_preview_fails_with_the_setting_named_and_never_its_value()
        {
            world.Settings.VisitorTokenKey = null;

            var thrown = Assert.Throws<InvalidOperationException>(() => world.Previews.Issue("cloud-site", GalleryId, ClientGalleryAudience.Guest));
            Assert.Contains("VisitorTokenKey", thrown.Message);
        }
    }
}
