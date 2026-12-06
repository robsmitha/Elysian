using Elysian.Application.Exceptions;
using Elysian.Domain.Data;

namespace Elysian.Tests.ClientGalleries
{
    /// <summary>
    /// A gallery's star: the site's own mark, which changes nothing a visitor sees
    /// </summary>
    public sealed class ClientGalleryStarTests : IDisposable
    {
        private static readonly ElysianTenantInfo Other = new() { Id = "tenant-2", Identifier = "other", Name = "Other Site" };

        private readonly TestHost host = new();
        private readonly GalleryWorld world = new();
        private readonly GalleryKit kit;

        public ClientGalleryStarTests()
        {
            kit = GalleryKit.For(host, world);
        }

        public void Dispose() => host.Dispose();

        [Fact]
        public async Task A_gallery_starts_without_a_star_and_every_gallery_that_exists_reads_as_none()
        {
            var gallery = await kit.Create();

            Assert.False(gallery.Starred);
            Assert.False((await kit.List()).Single().Starred);
            Assert.False(new ClientGallery().IsStarred);
        }

        [Fact]
        public async Task A_star_is_put_on_and_taken_off_and_moves_no_version_and_publishes_nothing()
        {
            var (gallery, _) = await kit.Published();
            var row = host.Context.ClientGalleries.Single(g => g.GalleryId == gallery.Id);
            var before = (row.HeadVersion, row.ContentVersion, row.AccessVersion);
            var head = world.Edge.Values.Single();
            world.Queue.Sent.Clear();

            Assert.True((await kit.Star(gallery.Id)).Starred);
            Assert.True((await kit.Get(gallery.Id)).Starred);
            Assert.True((await kit.List()).Single().Starred);
            // Starring what is starred is not an error
            Assert.True((await kit.Star(gallery.Id)).Starred);

            Assert.Equal(before, (row.HeadVersion, row.ContentVersion, row.AccessVersion));
            Assert.Equal(head, world.Edge.Values.Single());
            Assert.Empty(world.Queue.Sent);

            Assert.False((await kit.Star(gallery.Id, false)).Starred);
            Assert.False((await kit.Get(gallery.Id)).Starred);
        }

        [Fact]
        public async Task A_settings_save_never_undoes_a_star()
        {
            var gallery = await kit.Create();
            await kit.Star(gallery.Id);

            var saved = await kit.Update(await kit.Current(gallery.Id) with { Title = "Smith Wedding, the day" });

            Assert.True(saved.Starred);
        }

        [Fact]
        public async Task Another_site_cannot_star_a_gallery_it_does_not_have()
        {
            var gallery = await kit.Create();
            var other = GalleryKit.For(host, world, Other);

            await Assert.ThrowsAsync<NotFoundException>(() => other.Star(gallery.Id));
            await Assert.ThrowsAsync<NotFoundException>(() => other.Star(Guid.NewGuid()));

            Assert.False((await kit.Get(gallery.Id)).Starred);
        }
    }
}
