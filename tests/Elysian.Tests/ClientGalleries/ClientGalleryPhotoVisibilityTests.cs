using System.Text.Json;
using Elysian.Application.Exceptions;
using Elysian.Application.Features.ClientGalleries.Commands;
using Elysian.Application.Features.ClientGalleries.Models;
using Elysian.Application.Features.Sites;
using Elysian.Domain.Constants;
using Elysian.Domain.Data;
using Elysian.Domain.Platforms;
using Elysian.Domain.Security;

namespace Elysian.Tests.ClientGalleries
{
    /// <summary>
    /// What the photographer chooses in the admin app: who a photo is shown to, a few at a time, and the
    /// link that previews the gallery's page. Each is for this site's own galleries alone.
    /// </summary>
    public sealed class ClientGalleryPhotoVisibilityTests : IDisposable
    {
        private static readonly ElysianTenantInfo Other = new() { Id = "tenant-2", Identifier = "other", Name = "Other" };

        private readonly GalleryWorld world = new();
        private readonly TestHost host;
        private readonly GalleryKit kit;

        public ClientGalleryPhotoVisibilityTests()
        {
            host = new TestHost(clock: world.Clock);
            kit = GalleryKit.For(host, world);
        }

        public void Dispose() => host.Dispose();

        private async Task<(ClientGalleryDetailModel Gallery, Guid[] Photos)> Gallery(GalleryKit? on = null)
        {
            on ??= kit;
            var (gallery, first) = await on.Published();
            var second = await on.AddReadyPhoto(gallery.Id, gallery.Sets[0].Id, "second.jpg");
            var third = await on.AddReadyPhoto(gallery.Id, gallery.Sets[0].Id, "third.jpg");
            return (gallery, [first.MediaId, second.MediaId, third.MediaId]);
        }

        private ClientGallery Row => kit.Context.ClientGalleries.Single();

        // ---- Who a photo is shown to

        [Fact]
        public async Task Photos_are_made_for_contacts_or_hidden_together_and_the_content_moves_once_and_the_head_not_at_all()
        {
            var (gallery, photos) = await Gallery();
            var (content, head) = (Row.ContentVersion, Row.HeadVersion);

            var result = await kit.MediaVisibility(gallery.Id, "contacts", photos[0], photos[1]);

            Assert.Equal((2, false), (result.Changed, result.CoverAffected));
            Assert.Equal((content + 1, head), (Row.ContentVersion, Row.HeadVersion));
            Assert.Equal([photos[2]], (await kit.Media(gallery.Slug)).List!.Media.Select(m => m.Id));
            Assert.Equal(["contacts", "contacts", "everyone"], photos.Select(id => kit.Context.ClientGalleryMedia.Single(m => m.MediaId == id).Visibility()));

            // The same again changes nothing, and moves nothing
            Assert.Equal(0, (await kit.MediaVisibility(gallery.Id, "contacts", photos[0], photos[1])).Changed);
            Assert.Equal(content + 1, Row.ContentVersion);

            // Hidden is one flag, never both
            Assert.Equal(2, (await kit.MediaVisibility(gallery.Id, "hidden", photos[0], photos[2])).Changed);
            var hidden = kit.Context.ClientGalleryMedia.Single(m => m.MediaId == photos[0]);
            Assert.Equal((true, false), (hidden.IsHidden, hidden.IsClientPrivate));
            Assert.Equal(content + 2, Row.ContentVersion);
            Assert.Empty((await kit.Media(gallery.Slug)).List!.Media);

            Assert.Equal(3, (await kit.MediaVisibility(gallery.Id, "everyone", photos)).Changed);
            Assert.Equal(photos.Order(), (await kit.Media(gallery.Slug)).List!.Media.Select(m => m.Id).Order());
            Assert.All(kit.Context.ClientGalleryMedia, m => Assert.False(m.IsHidden || m.IsClientPrivate));
        }

        [Fact]
        public async Task The_answer_says_when_the_cover_is_among_them_and_the_cover_itself_stays()
        {
            var (gallery, photos) = await Gallery();
            await kit.Update(await kit.Current(gallery.Id) with { CoverMediaId = photos[1] });
            var head = Row.HeadVersion;

            Assert.True((await kit.MediaVisibility(gallery.Id, "contacts", photos[1], photos[2])).CoverAffected);
            Assert.True((await kit.MediaVisibility(gallery.Id, "hidden", photos[1])).CoverAffected);
            Assert.False((await kit.MediaVisibility(gallery.Id, "hidden", photos[0])).CoverAffected);
            Assert.False((await kit.MediaVisibility(gallery.Id, "everyone", photos[1])).CoverAffected);

            Assert.Equal(photos[1], Row.CoverMediaId);
            Assert.Equal(head, Row.HeadVersion);
        }

        [Fact]
        public async Task An_id_that_is_not_a_photo_of_this_gallery_changes_nothing_at_all()
        {
            var (gallery, photos) = await Gallery();
            var (_, theirs) = await kit.Published(title: "Another");
            var content = kit.Context.ClientGalleries.Single(g => g.GalleryId == gallery.Id).ContentVersion;
            kit.Context.ChangeTracker.Clear();

            await Assert.ThrowsAsync<NotFoundException>(() => kit.MediaVisibility(gallery.Id, "hidden", photos[0], theirs.MediaId));
            await Assert.ThrowsAsync<NotFoundException>(() => kit.MediaVisibility(gallery.Id, "hidden", photos[0], Guid.NewGuid()));
            await Assert.ThrowsAsync<NotFoundException>(() => kit.MediaVisibility(Guid.NewGuid(), "hidden", photos[0]));

            Assert.All(kit.Context.ClientGalleryMedia, m => Assert.False(m.IsHidden));
            Assert.Equal(content, kit.Context.ClientGalleries.Single(g => g.GalleryId == gallery.Id).ContentVersion);
        }

        [Fact]
        public async Task Another_site_cannot_change_who_sees_this_sites_photos()
        {
            var (gallery, photos) = await Gallery();
            var other = GalleryKit.For(host, world, Other);
            await Gallery(other);
            var content = Row.ContentVersion;

            await Assert.ThrowsAsync<NotFoundException>(() => other.MediaVisibility(gallery.Id, "hidden", photos));

            Assert.All(kit.Context.ClientGalleryMedia, m => Assert.False(m.IsHidden));
            Assert.Equal(content, Row.ContentVersion);
        }

        [Fact]
        public void What_may_be_sent_is_checked_without_the_database()
        {
            var validator = new SetClientGalleryMediaVisibilityCommandValidator();
            Assert.Empty(typeof(SetClientGalleryMediaVisibilityCommandValidator).GetConstructors().Single().GetParameters());
            string[] Errors(List<Guid> ids, string visibility) => [.. validator.Validate(new SetClientGalleryMediaVisibilityCommand(Guid.NewGuid(), ids, visibility)).Errors.Select(e => e.ErrorMessage)];

            Assert.All(ClientGalleryMediaVisibilities.All, v => Assert.Empty(Errors([Guid.NewGuid()], v)));
            Assert.Empty(Errors([.. Enumerable.Range(0, 500).Select(_ => Guid.NewGuid())], "hidden"));

            Assert.Equal(["Choose the photos to change."], Errors([], "hidden"));
            Assert.Equal(["Up to 500 photos can be changed at a time."], Errors([.. Enumerable.Range(0, 501).Select(_ => Guid.NewGuid())], "hidden"));
            var twice = Guid.NewGuid();
            Assert.Equal(["Each photo can only appear once."], Errors([twice, twice], "hidden"));
            foreach (var wrong in new[] { "Hidden", "private", "clientonly", "", " everyone" })
            {
                Assert.Equal(["Choose everyone, contacts or hidden."], Errors([Guid.NewGuid()], wrong));
            }
        }

        [Fact]
        public async Task The_export_says_who_each_photo_is_for()
        {
            var (gallery, photos) = await Gallery();
            await kit.MediaVisibility(gallery.Id, "contacts", photos[1]);
            await kit.MediaVisibility(gallery.Id, "hidden", photos[2]);

            var export = await new ExportSiteQueryHandler(host.Context, host.TenantAccessor, world.Clock).Handle(new ExportSiteQuery(), default);

            var files = export.ClientGalleries!.Single().Sets.Single().Photos;
            Assert.Equal(["everyone", "contacts", "hidden"], photos.Select(id => files.Single(f => f.Id == id).Visibility));
            Assert.Contains("\"Visibility\":\"contacts\"", JsonSerializer.Serialize(files));
        }

        // ---- The preview link

        [Fact]
        public async Task A_preview_link_names_this_gallery_of_this_site_as_a_guest_unless_a_contact_is_asked_for()
        {
            var gallery = await kit.Create();

            var link = await kit.PreviewLink(gallery.Id);
            Assert.Equal(world.Clock.Now.AddMinutes(30), link.ExpiresAt);
            var claims = world.Previews.Read("test", link.Token)!;
            Assert.Equal((gallery.Id, ClientGalleryAudience.Guest), (claims.GalleryId, claims.Audience));
            Assert.Equal(ClientGalleryAudience.Contact, world.Previews.Read("test", (await kit.PreviewLink(gallery.Id, "contact")).Token)!.Audience);
            Assert.Equal(ClientGalleryAudience.Guest, world.Previews.Read("test", (await kit.PreviewLink(gallery.Id, "guest")).Token)!.Audience);

            // A draft has no head anywhere else; the preview's is the gallery as it would be published
            var head = (await kit.PreviewHead(link.Token)).Head;
            Assert.Equal((gallery.Id, "draft"), (head.GalleryId, head.Status));

            // The token never prints
            Assert.DoesNotContain(link.Token, link.ToString());
        }

        [Fact]
        public async Task Another_site_gets_no_preview_link_for_this_sites_gallery_and_this_sites_link_is_nothing_there()
        {
            var gallery = await kit.Create();
            var other = GalleryKit.For(host, world, Other);

            await Assert.ThrowsAsync<NotFoundException>(() => other.PreviewLink(gallery.Id));

            var link = await kit.PreviewLink(gallery.Id, "contact");
            await Assert.ThrowsAsync<NotFoundException>(() => other.PreviewHead(link.Token));
            Assert.Null(world.Previews.Read("other", link.Token));
        }

        [Fact]
        public void Only_a_guest_or_a_contact_can_be_asked_for()
        {
            var validator = new GetClientGalleryPreviewLinkQueryValidator();

            Assert.True(validator.Validate(new GetClientGalleryPreviewLinkQuery(Guid.NewGuid())).IsValid);
            Assert.True(validator.Validate(new GetClientGalleryPreviewLinkQuery(Guid.NewGuid(), "contact")).IsValid);
            foreach (var wrong in new[] { "owner", "Contact", "", "photographer" })
            {
                Assert.Equal("Choose to see the gallery as a guest or as a contact.",
                    Assert.Single(validator.Validate(new GetClientGalleryPreviewLinkQuery(Guid.NewGuid(), wrong)).Errors).ErrorMessage);
            }
        }

        [Fact]
        public void Both_requests_need_the_delivery_module_and_their_policies()
        {
            Assert.Equal(PolicyNames.DeliveryWrite, Policy(typeof(SetClientGalleryMediaVisibilityCommand)));
            Assert.Equal(PolicyNames.DeliveryRead, Policy(typeof(GetClientGalleryPreviewLinkQuery)));
            Assert.Equal(ModuleNames.Delivery, Application.Behaviors.RequestModules.For(typeof(SetClientGalleryMediaVisibilityCommand)));
            Assert.Equal(ModuleNames.Delivery, Application.Behaviors.RequestModules.For(typeof(GetClientGalleryPreviewLinkQuery)));
            Assert.Equal(ModuleNames.Delivery, Application.Behaviors.RequestModules.For(typeof(Application.Features.ClientGalleries.Queries.GetClientGalleryPreviewQuery)));

            static string? Policy(Type type) => ((AuthorizeAttribute?)type.GetCustomAttributes(typeof(AuthorizeAttribute), false).SingleOrDefault())?.Policy;
        }
    }

    internal static class PhotoVisibility
    {
        public static string Visibility(this ClientGalleryMedia media) => Application.Features.ClientGalleries.ClientGalleryLookups.VisibilityName(media);
    }
}
