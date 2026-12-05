using Elysian.Application.Features.ClientGalleries;
using Elysian.Application.Features.ClientGalleries.Commands;
using Elysian.Application.Features.ClientGalleries.Models;
using Elysian.Application.Features.ClientGalleries.Queries;
using Elysian.Application.Features.Photos;
using Elysian.Application.Features.Placements.Models;
using Elysian.Application.Interfaces;
using Elysian.Domain.Constants;
using Elysian.Domain.Data;
using Elysian.Infrastructure.Context;
using Elysian.Infrastructure.Services;
using Elysian.Infrastructure.Settings;
using Finbuckle.MultiTenant;
using Finbuckle.MultiTenant.Abstractions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;

namespace Elysian.Tests.ClientGalleries
{
    /// <summary>
    /// Everything outside the database that client galleries touch, faked in memory and shared by every
    /// tenant in a test, as the real storage account, queue and edge store are
    /// </summary>
    internal sealed class GalleryWorld
    {
        public static readonly string UrlKey = "AAECAwQFBgcICQoLDA0ODxAREhMUFRYXGBkaGxwdHh8=";
        public static readonly string TokenKey = Convert.ToBase64String(Enumerable.Range(1, 32).Select(i => (byte)i).ToArray());
        public const string MediaBaseUrl = "https://images.example.com/galleries";

        public ClientGallerySettings Settings { get; } = new()
        {
            MediaBaseUrl = MediaBaseUrl,
            MediaUrlSigningKey = UrlKey,
            VisitorTokenKey = TokenKey,
        };

        public Clock Clock { get; } = new() { Now = new DateTimeOffset(2026, 12, 4, 15, 0, 0, TimeSpan.Zero) };
        public FakeStorage Storage { get; } = new();
        public FakeQueue Queue { get; } = new();
        public FakeEdge Edge { get; } = new();
        public FakePurger Purger { get; } = new();

        public IOptions<ClientGallerySettings> Options => Microsoft.Extensions.Options.Options.Create(Settings);
        public HmacClientGalleryMediaUrls Urls => new(Options);
        public HmacClientGalleryVisitorTokens Tokens => new(Options, Clock);
    }

    internal sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; }
        public override DateTimeOffset GetUtcNow() => Now;
    }

    internal sealed class FakeStorage : IClientGalleryStorage
    {
        public Dictionary<string, byte[]> Originals { get; } = [];
        public Dictionary<string, (byte[] Content, string ContentType)> Media { get; } = [];
        public List<string> UploadLinks { get; } = [];
        public bool Broken { get; set; }

        public Task<Uri> CreateUploadUriAsync(string blobName, CancellationToken cancellationToken = default)
        {
            UploadLinks.Add(blobName);
            return Task.FromResult(new Uri($"https://storage.example.com/gallery-originals/{blobName}?sig=write-only"));
        }

        public Task<ClientGalleryOriginal?> GetOriginalPropertiesAsync(string blobName, CancellationToken cancellationToken = default) =>
            Task.FromResult(Originals.TryGetValue(blobName, out var bytes) ? new ClientGalleryOriginal(bytes.LongLength) : null);

        public Task<Stream> OpenOriginalAsync(string blobName, CancellationToken cancellationToken = default) =>
            Broken ? throw new IOException("Storage is unreachable.") : Task.FromResult<Stream>(new MemoryStream(Originals[blobName]));

        public Task<Uri> CreateOriginalDownloadUriAsync(string blobName, TimeSpan lifetime, CancellationToken cancellationToken = default) =>
            Task.FromResult(new Uri($"https://storage.example.com/gallery-originals/{blobName}?sig=read"));

        public Task DeleteOriginalAsync(string blobName, CancellationToken cancellationToken = default)
        {
            Originals.Remove(blobName);
            return Task.CompletedTask;
        }

        public Task UploadMediaAsync(string blobName, byte[] content, string contentType, CancellationToken cancellationToken = default)
        {
            Media[blobName] = (content, contentType);
            return Task.CompletedTask;
        }

        public Task CopyMediaAsync(string sourceBlobName, string destinationBlobName, CancellationToken cancellationToken = default)
        {
            Media[destinationBlobName] = Media[sourceBlobName];
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<string>> ListMediaAsync(string prefix, CancellationToken cancellationToken = default)
        {
            AzureClientGalleryStorage.RequireInsideGallery(prefix);
            return Task.FromResult<IReadOnlyList<string>>([.. Media.Keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal)).Order()]);
        }

        public Task DeleteMediaAsync(IReadOnlyCollection<string> blobNames, CancellationToken cancellationToken = default)
        {
            foreach (var name in blobNames)
            {
                Media.Remove(name);
            }
            return Task.CompletedTask;
        }

        public Task<ClientGalleryDeletedFiles> DeleteFolderAsync(string folder, CancellationToken cancellationToken = default)
        {
            AzureClientGalleryStorage.RequireFolder(folder);
            var media = Media.Keys.Where(k => k.StartsWith(folder, StringComparison.Ordinal)).Order().ToList();
            var originals = Originals.Keys.Where(k => k.StartsWith(folder, StringComparison.Ordinal)).ToList();
            media.ForEach(k => Media.Remove(k));
            originals.ForEach(k => Originals.Remove(k));
            return Task.FromResult(new ClientGalleryDeletedFiles(originals.Count, media));
        }
    }

    internal sealed class FakeQueue : IClientGalleryQueue
    {
        public List<(ClientGalleryJobMessage Message, TimeSpan? Delay)> Sent { get; } = [];
        public bool Broken { get; set; }

        public Task EnqueueAsync(ClientGalleryJobMessage message, TimeSpan? delay = null, CancellationToken cancellationToken = default)
        {
            if (Broken)
            {
                throw new IOException("The queue is unreachable.");
            }
            lock (Sent)
            {
                Sent.Add((message, delay));
            }
            return Task.CompletedTask;
        }

        public List<ClientGalleryJobMessage> Of(string job) => [.. Sent.Where(s => s.Message.Job == job).Select(s => s.Message)];
    }

    internal sealed class FakeEdge : IEdgeConfigStore
    {
        public Dictionary<string, string> Values { get; } = [];
        public bool IsConfigured { get; set; } = true;
        public bool Broken { get; set; }

        public Task PutAsync(string key, string json, CancellationToken cancellationToken)
        {
            if (Broken)
            {
                throw new InvalidOperationException("The edge store could not be reached.");
            }
            Values[key] = json;
            return Task.CompletedTask;
        }

        public Task DeleteAsync(string key, CancellationToken cancellationToken)
        {
            if (Broken)
            {
                throw new InvalidOperationException("The edge store could not be reached.");
            }
            Values.Remove(key);
            return Task.CompletedTask;
        }
    }

    internal sealed class FakePurger : ICdnPurger
    {
        public List<string> Purged { get; } = [];
        public bool IsConfigured { get; set; } = true;
        public bool Broken { get; set; }

        public Task PurgeAsync(IReadOnlyCollection<string> urls, CancellationToken cancellationToken = default)
        {
            if (Broken)
            {
                throw new InvalidOperationException("Cloudflare refused the purge.");
            }
            Purged.AddRange(urls);
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<PublishedFile>> FindStaleAsync(IReadOnlyList<PublishedFile> files, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<PublishedFile>>([]);
    }

    /// <summary>
    /// The client gallery handlers as one tenant has them: its own context and tenant, the shared world
    /// </summary>
    internal sealed class GalleryKit(ElysianContext context, IMultiTenantContextAccessor<ElysianTenantInfo> accessor, GalleryWorld world,
        IPhotoRenditionProcessor? processor = null)
    {
        public ElysianContext Context => context;
        public GalleryWorld World => world;
        public string Tenant => accessor.MultiTenantContext.TenantInfo!.Identifier!;

        public static GalleryKit For(TestHost host, GalleryWorld world, ElysianTenantInfo? tenant = null)
        {
            if (tenant == null)
            {
                return new GalleryKit(host.Context, host.TenantAccessor, world);
            }
            var (context, accessor) = host.AsTenant(tenant);
            return new GalleryKit(context, accessor, world);
        }

        /// <summary>The same rows, seen through a tenant record with other settings (a limit, a runtime)</summary>
        public GalleryKit With(ElysianTenantInfo tenant)
        {
            var other = new Mock<IMultiTenantContextAccessor<ElysianTenantInfo>>();
            other.Setup(a => a.MultiTenantContext).Returns(new MultiTenantContext<ElysianTenantInfo> { TenantInfo = tenant });
            return new GalleryKit(context, other.Object, world, processor);
        }

        public StorageQuota Quota => new(context, accessor);
        public ClientGalleryHeadBuilder HeadBuilder => new(context, world.Urls, world.Options, accessor);
        public EdgeClientGalleryHeads Publisher => new(context, HeadBuilder, accessor, world.Edge);
        public ClientGalleryHeads Heads => new(HeadBuilder, accessor, NullLogger<ClientGalleryHeads>.Instance, world.Queue, Publisher);
        public ClientGalleryCdn Cdn => new(world.Urls, NullLogger<ClientGalleryCdn>.Instance, world.Purger);

        // ---- Admin

        public Task<IReadOnlyList<ClientGalleryListItemModel>> List() =>
            new GetClientGalleriesQueryHandler(context, Heads).Handle(new GetClientGalleriesQuery(), default);

        public Task<ClientGalleryDetailModel> Get(Guid id) =>
            new GetClientGalleryQueryHandler(context, Heads, Quota).Handle(new GetClientGalleryQuery(id), default);

        public Task<ClientGalleryStorageModel> Storage() =>
            new GetClientGalleryStorageQueryHandler(Quota).Handle(new GetClientGalleryStorageQuery(), default);

        public Task<ClientGalleryAdminMediaModel> AdminMedia(Guid id) =>
            new GetClientGalleryAdminMediaQueryHandler(context, world.Urls, world.Options, accessor, world.Clock).Handle(new GetClientGalleryAdminMediaQuery(id), default);

        public Task<ClientGalleryDetailModel> Create(string title = "Smith Wedding", DateOnly? eventDate = null) =>
            new CreateClientGalleryCommandHandler(context, world.Options, world.Clock, Heads, Quota).Handle(new CreateClientGalleryCommand(title, eventDate), default);

        public Task<ClientGalleryDetailModel> Update(UpdateClientGalleryCommand command) =>
            new UpdateClientGalleryCommandHandler(context, world.Storage, world.Options, accessor, Heads, Quota).Handle(command, default);

        /// <summary>The gallery as it is, for changing one thing with a <c>with</c></summary>
        public async Task<UpdateClientGalleryCommand> Current(Guid id)
        {
            var g = await Get(id);
            return new UpdateClientGalleryCommand(id, g.Title, g.Slug, g.EventDate, g.ExpiresAt, g.AccessCode, g.Language, g.CoverMediaId, g.CoverFocusX, g.CoverFocusY, g.Design);
        }

        public Task<ClientGalleryDetailModel> SetStatus(Guid id, string status) =>
            new SetClientGalleryStatusCommandHandler(context, world.Clock, Heads, Quota).Handle(new SetClientGalleryStatusCommand(id, status), default);

        public Task<bool> Delete(Guid id) =>
            new DeleteClientGalleryCommandHandler(context, world.Queue, accessor, Heads).Handle(new DeleteClientGalleryCommand(id), default);

        public Task<ClientGallerySetModel> AddSet(Guid id, string name) =>
            new CreateClientGallerySetCommandHandler(context).Handle(new CreateClientGallerySetCommand(id, name), default);

        public Task<ClientGallerySetModel> UpdateSet(Guid id, Guid setId, string name, string? description = null, string? visibility = null) =>
            new UpdateClientGallerySetCommandHandler(context).Handle(new UpdateClientGallerySetCommand(id, setId, name, description, visibility), default);

        public Task<bool> DeleteSet(Guid id, Guid setId) =>
            new DeleteClientGallerySetCommandHandler(context, world.Queue, accessor, Heads).Handle(new DeleteClientGallerySetCommand(id, setId), default);

        public Task<bool> ReorderSets(Guid id, params Guid[] setIds) =>
            new ReorderClientGallerySetsCommandHandler(context).Handle(new ReorderClientGallerySetsCommand(id, [.. setIds]), default);

        public Task<ClientGalleryUploadsModel> Uploads(Guid id, Guid setId, params ClientGalleryUploadFile[] files) =>
            new CreateClientGalleryUploadsCommandHandler(context, world.Storage, accessor, Quota).Handle(new CreateClientGalleryUploadsCommand(id, setId, [.. files]), default);

        public Task<int> Finished(Guid id, params Guid[] mediaIds) =>
            new FinishClientGalleryUploadsCommandHandler(context, world.Queue, accessor).Handle(new FinishClientGalleryUploadsCommand(id, [.. mediaIds]), default);

        public Task<bool> ReorderMedia(Guid id, Guid setId, params Guid[] mediaIds) =>
            new ReorderClientGalleryMediaCommandHandler(context).Handle(new ReorderClientGalleryMediaCommand(id, setId, [.. mediaIds]), default);

        public Task<int> DeleteMedia(Guid id, params Guid[] mediaIds) =>
            new DeleteClientGalleryMediaCommandHandler(context, world.Queue, accessor, Heads).Handle(new DeleteClientGalleryMediaCommand(id, [.. mediaIds]), default);

        public Task<int> Reprocess(Guid id, params Guid[] mediaIds) =>
            new ReprocessClientGalleryMediaCommandHandler(context, world.Queue, accessor).Handle(new ReprocessClientGalleryMediaCommand(id, [.. mediaIds]), default);

        // ---- Background

        public Task<string> Process(Guid id, Guid mediaId) =>
            new ProcessClientGalleryMediaCommandHandler(context, world.Storage, processor ?? RealProcessor, world.Options, accessor,
                NullLogger<ProcessClientGalleryMediaCommandHandler>.Instance, Quota).Handle(new ProcessClientGalleryMediaCommand(id, mediaId), default);

        public Task<string> Run(ClientGalleryJobMessage message)
        {
            var sender = new Mock<MediatR.ISender>();
            sender.Setup(s => s.Send(It.IsAny<MediatR.IRequest<string>>(), It.IsAny<CancellationToken>()))
                .Returns((MediatR.IRequest<string> request, CancellationToken _) =>
                {
                    var process = (ProcessClientGalleryMediaCommand)request;
                    return Process(process.GalleryId, process.MediaId);
                });
            return new RunClientGalleryJobCommandHandler(context, sender.Object, world.Storage, accessor, NullLogger<RunClientGalleryJobCommandHandler>.Instance,
                Cdn, Publisher).Handle(new RunClientGalleryJobCommand(message), default);
        }

        public Task<string> Sweep() =>
            new SweepClientGalleryUploadsCommandHandler(context, world.Storage, world.Queue, accessor, world.Clock).Handle(new SweepClientGalleryUploadsCommand(), default);

        public static readonly ImageSharpPhotoProcessor RealProcessor = new(Microsoft.Extensions.Options.Options.Create(new PhotoStorageSettings()));

        // ---- Public

        public Task<ClientGalleryHeadModel> Head(string slug) =>
            new GetClientGalleryHeadQueryHandler(context, Heads).Handle(new GetClientGalleryHeadQuery(slug), default);

        public Task<ClientGalleryEntryResult> Enter(string slug, string? code, string? token = null) =>
            new EnterClientGalleryCommandHandler(context, world.Tokens, world.Options, accessor, world.Clock, NullLogger<EnterClientGalleryCommandHandler>.Instance)
                .Handle(new EnterClientGalleryCommand(slug, code, token), default);

        public Task<ClientGalleryMediaResult> Media(string slug, string? token = null, string? ifNoneMatch = null) =>
            new GetClientGalleryMediaQueryHandler(context, world.Tokens, world.Urls, world.Options, accessor, world.Clock)
                .Handle(new GetClientGalleryMediaQuery(slug, token, ifNoneMatch), default);

        // ---- Shortcuts

        /// <summary>
        /// A photo that has been uploaded and processed, without running the image pipeline: the row as
        /// processing leaves it, and its files in storage
        /// </summary>
        public async Task<ClientGalleryMedia> AddReadyPhoto(Guid galleryId, Guid setId, string fileName = "DSC_0042.jpg", int width = 3000, int height = 2000)
        {
            var upload = (await Uploads(galleryId, setId, new ClientGalleryUploadFile(fileName, 5000))).Uploads.Single();
            var media = context.ClientGalleryMedia.Single(m => m.MediaId == upload.MediaId);
            var gallery = context.ClientGalleries.Single(g => g.GalleryId == galleryId);

            world.Storage.Originals[media.OriginalBlobName] = new byte[5000];
            long derived = 0;
            foreach (var w in ClientGalleryPaths.WidthsFor(world.Settings.VariantWidths, width))
            {
                world.Storage.Media[ClientGalleryPaths.Variant(Tenant, galleryId, media.MediaId, 1, w)] = (new byte[w], "image/webp");
                derived += w;
            }
            world.Storage.Media[ClientGalleryPaths.WebJpeg(Tenant, galleryId, media.MediaId, 1)] = (new byte[700], "image/jpeg");
            derived += 700;

            media.Status = ClientGalleryMediaStatus.Ready;
            media.Version = 1;
            media.Width = width;
            media.Height = height;
            media.Color = "#8a7f72";
            media.OriginalSize = 5000;
            media.DerivedSize = derived;
            gallery.StoredBytes += 5000 + derived;
            gallery.ContentVersion++;
            await context.SaveChangesAsync();
            return media;
        }
    }
}
