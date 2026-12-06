using Elysian.Application.Exceptions;
using Elysian.Application.Features.ClientGalleries.Commands;
using Elysian.Application.Features.Photos;
using Elysian.Domain.Constants;
using Elysian.Domain.Data;
using Elysian.Domain.Platforms;
using Elysian.Infrastructure.Settings;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Elysian.Tests.ClientGalleries
{
    /// <summary>
    /// Copying gallery photos to the website's portfolio: a portfolio row saved before its file is copied, the
    /// file copied inside storage, the website's storage checked (not the galleries'), what the portfolio
    /// can't take said and left, a failed copy taking its row away, and nothing of another site reached
    /// </summary>
    public sealed class ClientGalleryPortfolioTests : IDisposable
    {
        private static readonly ElysianTenantInfo Other = new() { Id = "tenant-2", Identifier = "other", Name = "Other Site" };

        private readonly GalleryWorld world = new();
        private readonly TestHost host;
        private readonly GalleryKit kit;

        public ClientGalleryPortfolioTests()
        {
            host = new TestHost(clock: world.Clock);
            kit = GalleryKit.For(host, world);
        }

        public void Dispose() => host.Dispose();

        private List<Photo> Portfolio() => [.. host.Context.Photos.OrderBy(p => p.SortOrder)];

        [Fact]
        public async Task Photos_are_copied_to_the_end_of_a_portfolio_gallery_in_the_order_named_as_uploads_waiting_for_processing()
        {
            // One already there
            host.Context.Photos.Add(new Photo { PhotoId = Guid.NewGuid(), Category = "weddings", SortOrder = 4, OriginalFileName = "old.jpg", OriginalBlobName = "test/x/original.jpg",
                OriginalFileSize = 10, Status = PhotoStatus.Ready });
            await host.Context.SaveChangesAsync();
            var (gallery, a) = await kit.Published(title: "Smith Wedding");
            var b = await kit.AddReadyPhoto(gallery.Id, gallery.Sets[0].Id, "DSC_0043.PNG");
            var before = (Gallery: host.Context.ClientGalleries.AsNoTracking().Single(g => g.GalleryId == gallery.Id).ContentVersion,
                Media: host.Context.ClientGalleryMedia.Count());

            var result = await kit.ToPortfolio(gallery.Id, "weddings", b.MediaId, a.MediaId);

            Assert.Equal([(b.MediaId, ClientGalleryPortfolio.Copied, (string?)null), (a.MediaId, ClientGalleryPortfolio.Copied, null)],
                result.Photos.Select(p => (p.MediaId, p.Status, p.Reason)));
            var made = Portfolio().Where(p => p.SortOrder > 4).ToList();
            Assert.Equal(result.Photos.Select(p => p.PhotoId!.Value), made.Select(p => p.PhotoId));
            Assert.Equal([5, 6], made.Select(p => p.SortOrder));
            Assert.All(made, p => Assert.Equal(("weddings", (Guid?)null, PhotoStatus.Uploaded, 5000L), (p.Category, p.StoryId, p.Status, p.OriginalFileSize)));
            Assert.Equal(["DSC_0043.PNG", "DSC_0042.jpg"], made.Select(p => p.OriginalFileName));
            Assert.Equal(PhotoPaths.Original("test", made[0].PhotoId, "DSC_0043.PNG"), made[0].OriginalBlobName);
            Assert.EndsWith("/original.png", made[0].OriginalBlobName);
            Assert.Equal(made.Select(p => p.OriginalBlobName).Order(), world.Storage.Portfolio.Keys.Order());
            Assert.Same(world.Storage.Originals[b.OriginalBlobName], world.Storage.Portfolio[made[0].OriginalBlobName]);

            // Nothing in the gallery changed
            Assert.Equal(before, (host.Context.ClientGalleries.AsNoTracking().Single(g => g.GalleryId == gallery.Id).ContentVersion, host.Context.ClientGalleryMedia.Count()));
        }

        [Fact]
        public async Task A_gif_and_a_file_too_large_for_the_portfolio_are_skipped_with_why_and_the_rest_are_copied()
        {
            var (gallery, a) = await kit.Published(title: "Smith Wedding");
            var gif = await kit.AddReadyPhoto(gallery.Id, gallery.Sets[0].Id, "spin.gif");
            var large = await kit.AddReadyPhoto(gallery.Id, gallery.Sets[0].Id, "huge.tif");
            kit.PhotoSettings.MaxUploadBytes = 4999;
            host.Context.ClientGalleryMedia.Single(m => m.MediaId == a.MediaId).OriginalSize = 4999;
            await host.Context.SaveChangesAsync();

            var result = await kit.ToPortfolio(gallery.Id, "weddings", gif.MediaId, large.MediaId, a.MediaId);

            Assert.Equal([ClientGalleryPortfolio.Skipped, ClientGalleryPortfolio.Skipped, ClientGalleryPortfolio.Copied], result.Photos.Select(p => p.Status));
            Assert.Equal("GIF files can't go in your portfolio.", result.Photos[0].Reason);
            Assert.Equal(ClientGalleryPortfolio.TooLarge(4999), result.Photos[1].Reason);
            Assert.Equal([null, null], result.Photos.Take(2).Select(p => p.PhotoId));
            Assert.Equal(["DSC_0042.jpg"], Portfolio().Select(p => p.OriginalFileName));
        }

        [Fact]
        public async Task A_copy_that_fails_takes_its_row_away_and_the_others_still_arrive()
        {
            var (gallery, a) = await kit.Published(title: "Smith Wedding");
            var b = await kit.AddReadyPhoto(gallery.Id, gallery.Sets[0].Id, "DSC_0043.jpg");
            world.Storage.PortfolioBrokenFor = a.MediaId.ToString();
            // Each row is saved before its file is copied: the storage event that processes it looks for the row
            var saved = new List<bool>();
            world.Storage.OnPortfolioCopy = blob => saved.Add(host.Context.Photos.AsNoTracking().Any(p => p.OriginalBlobName == blob && p.Status == PhotoStatus.Uploaded));

            var result = await kit.ToPortfolio(gallery.Id, "weddings", a.MediaId, b.MediaId);

            Assert.Equal([true, true], saved);
            Assert.Equal((ClientGalleryPortfolio.Failed, (Guid?)null, ClientGalleryPortfolio.CopyFailed), (result.Photos[0].Status, result.Photos[0].PhotoId, result.Photos[0].Reason));
            Assert.Equal(ClientGalleryPortfolio.Copied, result.Photos[1].Status);
            Assert.Equal([result.Photos[1].PhotoId!.Value], Portfolio().Select(p => p.PhotoId));
            Assert.Single(world.Storage.Portfolio);
        }

        [Fact]
        public async Task The_websites_storage_decides_and_when_they_dont_fit_nothing_is_done()
        {
            var cloud = TestHost.Tenant with { Runtime = RuntimeNames.Cloud, StorageQuotaGb = 1, DeliveryQuotaGb = 1 };
            var limited = kit.With(cloud);
            var (gallery, a) = await kit.Published(title: "Smith Wedding");
            var b = await kit.AddReadyPhoto(gallery.Id, gallery.Sets[0].Id, "DSC_0043.jpg");
            // The galleries are over their own allowance: that is not what counts here
            host.Context.ClientGalleries.Single(g => g.GalleryId == gallery.Id).StoredBytes = 2 * StorageQuota.Gigabyte;
            host.Context.Photos.Add(new Photo { PhotoId = Guid.NewGuid(), Category = "weddings", OriginalFileName = "big.jpg", OriginalBlobName = "test/x/original.jpg",
                OriginalFileSize = StorageQuota.Gigabyte - 9000, Status = PhotoStatus.Ready });
            await host.Context.SaveChangesAsync();

            // One fits; two do not, and neither is made
            var refused = await Assert.ThrowsAsync<ConflictException>(() => limited.ToPortfolio(gallery.Id, "weddings", a.MediaId, b.MediaId));
            Assert.Contains("doesn't fit", refused.Message);
            Assert.Single(Portfolio());
            Assert.Empty(world.Storage.Portfolio);

            Assert.Equal(ClientGalleryPortfolio.Copied, (await limited.ToPortfolio(gallery.Id, "weddings", a.MediaId)).Photos.Single().Status);
        }

        [Fact]
        public async Task A_photo_still_processing_is_refused_and_one_not_of_this_gallery_is_not_found()
        {
            var (gallery, a) = await kit.Published(title: "Smith Wedding");
            var processing = (await kit.Uploads(gallery.Id, gallery.Sets[0].Id, new ClientGalleryUploadFile("new.jpg", 100))).Uploads.Single();
            var (second, elsewhere) = await kit.Published(title: "Jones Album");

            await Assert.ThrowsAsync<ConflictException>(() => kit.ToPortfolio(gallery.Id, "weddings", a.MediaId, processing.MediaId));
            await Assert.ThrowsAsync<NotFoundException>(() => kit.ToPortfolio(gallery.Id, "weddings", a.MediaId, elsewhere.MediaId));
            Assert.Empty(Portfolio());
            Assert.Empty(world.Storage.Portfolio);
        }

        [Fact]
        public void The_request_names_one_to_twenty_photos_and_a_portfolio_gallery()
        {
            var validator = new CopyClientGalleryMediaToPortfolioCommandValidator(Options.Create(new ClientGallerySettings()));
            var gallery = Guid.NewGuid();
            Assert.True(validator.Validate(new CopyClientGalleryMediaToPortfolioCommand(gallery, [Guid.NewGuid()], "weddings")).IsValid);
            Assert.Equal("Choose up to 20 photos at a time.", validator.Validate(new CopyClientGalleryMediaToPortfolioCommand(gallery,
                [.. Enumerable.Range(0, 21).Select(_ => Guid.NewGuid())], "weddings")).Errors.Single().ErrorMessage);
            Assert.False(validator.Validate(new CopyClientGalleryMediaToPortfolioCommand(gallery, [], "weddings")).IsValid);
            Assert.False(validator.Validate(new CopyClientGalleryMediaToPortfolioCommand(gallery, [Guid.NewGuid()], "Weddings 2026")).IsValid);
            Assert.False(validator.Validate(new CopyClientGalleryMediaToPortfolioCommand(gallery, [Guid.NewGuid()], "")).IsValid);
        }

        [Fact]
        public async Task Another_site_can_copy_none_of_a_gallerys_photos_and_its_own_go_to_its_own_portfolio()
        {
            var (gallery, a) = await kit.Published(title: "Smith Wedding");
            var other = GalleryKit.For(host, world, Other);
            var (theirs, theirPhoto) = await other.Published(title: "Their Gallery");

            await Assert.ThrowsAsync<NotFoundException>(() => other.ToPortfolio(gallery.Id, "weddings", a.MediaId));
            await Assert.ThrowsAsync<NotFoundException>(() => other.ToPortfolio(theirs.Id, "weddings", a.MediaId));
            await Assert.ThrowsAsync<NotFoundException>(() => kit.ToPortfolio(gallery.Id, "weddings", theirPhoto.MediaId));
            Assert.Empty(world.Storage.Portfolio);

            var made = (await other.ToPortfolio(theirs.Id, "weddings", theirPhoto.MediaId)).Photos.Single();
            Assert.Equal(ClientGalleryPortfolio.Copied, made.Status);
            Assert.StartsWith("other/", world.Storage.Portfolio.Keys.Single());
            Assert.Empty(Portfolio());
            Assert.Single(other.Context.Photos);
        }
    }
}
