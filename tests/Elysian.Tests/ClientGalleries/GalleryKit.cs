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
        public FakeEmail Email { get; } = new();

        /// <summary>The host's settings the photographer's address is read from; a site's confirmed address is a row</summary>
        public BookingSettings Booking { get; } = new();
        public ResendSettings Resend { get; } = new();

        /// <summary>Where the admin app is, for the button of the day's summary</summary>
        public StripeSettings Stripe { get; } = new() { AdminAppUrl = "https://manage.example.com" };

        /// <summary>One for the whole host, as the real one is: a site's own settings are kept by site</summary>
        public Microsoft.Extensions.Caching.Memory.MemoryCache Cache { get; } = new(new Microsoft.Extensions.Caching.Memory.MemoryCacheOptions());

        /// <summary>Every pause the mailer took between sends; nothing really waits</summary>
        public List<TimeSpan> Waits { get; } = [];
        public Task Wait(TimeSpan time, CancellationToken cancellationToken)
        {
            lock (Waits)
            {
                Waits.Add(time);
            }
            return Task.CompletedTask;
        }

        public IOptions<ClientGallerySettings> Options => Microsoft.Extensions.Options.Options.Create(Settings);
        public HmacClientGalleryMediaUrls Urls => new(Options);
        public HmacClientGalleryVisitorTokens Tokens => new(Options, Clock);
        public HmacClientGalleryHashes Hashes => new(Options);
        public HmacClientGalleryPreviewTokens Previews => new(Options, Clock);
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

        public List<(string Container, string BlobName, TimeSpan Lifetime, string FileName, string ContentType)> DownloadLinks { get; } = [];

        public Task<Uri> CreateOriginalDownloadUriAsync(string blobName, TimeSpan lifetime, string fileName, string contentType, CancellationToken cancellationToken = default)
        {
            DownloadLinks.Add(("gallery-originals", blobName, lifetime, fileName, contentType));
            return Task.FromResult(new Uri($"https://storage.example.com/gallery-originals/{blobName}?sig=read"));
        }

        public Task<Uri> CreateMediaDownloadUriAsync(string blobName, TimeSpan lifetime, string fileName, string contentType, CancellationToken cancellationToken = default)
        {
            DownloadLinks.Add(("gallery-media", blobName, lifetime, fileName, contentType));
            return Task.FromResult(new Uri($"https://storage.example.com/gallery-media/{blobName}?sig=read"));
        }

        public Task DeleteOriginalAsync(string blobName, CancellationToken cancellationToken = default)
        {
            lock (Originals) { Originals.Remove(blobName); }
            return Task.CompletedTask;
        }

        public Task UploadMediaAsync(string blobName, byte[] content, string contentType, CancellationToken cancellationToken = default)
        {
            lock (Media) { Media[blobName] = (content, contentType); }
            return Task.CompletedTask;
        }

        public Task CopyMediaAsync(string sourceBlobName, string destinationBlobName, CancellationToken cancellationToken = default)
        {
            lock (Media) { Media[destinationBlobName] = Media[sourceBlobName]; }
            return Task.CompletedTask;
        }

        /// <summary>Server-side copies made, as (container, from, to)</summary>
        public List<(string Container, string From, string To)> ServerCopies { get; } = [];

        /// <summary>Copies into the website's originals, by photo blob name</summary>
        public Dictionary<string, byte[]> Portfolio { get; } = [];

        /// <summary>Makes a copy into the portfolio fail when its source's name contains this</summary>
        public string? PortfolioBrokenFor { get; set; }

        /// <summary>Called with the portfolio file's name as each copy into the portfolio starts</summary>
        public Action<string>? OnPortfolioCopy { get; set; }

        public Task CopyOnServerAsync(string container, string sourceBlobName, string destinationBlobName, CancellationToken cancellationToken = default)
        {
            AzureClientGalleryStorage.RequireInsideGallery(sourceBlobName);
            AzureClientGalleryStorage.RequireInsideGallery(destinationBlobName);
            if (Broken)
            {
                throw new IOException("Storage is unreachable.");
            }
            lock (ServerCopies)
            {
                ServerCopies.Add((container, sourceBlobName, destinationBlobName));
            }
            switch (container)
            {
                case ClientGalleryZip.Originals:
                    lock (Originals) { Originals[destinationBlobName] = Originals[sourceBlobName]; }
                    break;
                case ClientGalleryZip.Media:
                    lock (Media) { Media[destinationBlobName] = Media[sourceBlobName]; }
                    break;
                default:
                    throw new ArgumentException("Not a container a photo is copied in.", nameof(container));
            }
            return Task.CompletedTask;
        }

        public Task CopyOriginalToPortfolioAsync(string sourceBlobName, string photoBlobName, CancellationToken cancellationToken = default)
        {
            AzureClientGalleryStorage.RequireInsideGallery(sourceBlobName);
            OnPortfolioCopy?.Invoke(photoBlobName);
            if (Broken || (PortfolioBrokenFor != null && sourceBlobName.Contains(PortfolioBrokenFor)))
            {
                throw new IOException("Storage is unreachable.");
            }
            lock (Portfolio) { Portfolio[photoBlobName] = Originals[sourceBlobName]; }
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<string>> ListMediaAsync(string prefix, CancellationToken cancellationToken = default)
        {
            AzureClientGalleryStorage.RequireInsideGallery(prefix);
            lock (Media) { return Task.FromResult<IReadOnlyList<string>>([.. Media.Keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal)).Order()]); }
        }

        public Task DeleteMediaAsync(IReadOnlyCollection<string> blobNames, CancellationToken cancellationToken = default)
        {
            foreach (var name in blobNames)
            {
                lock (Media) { Media.Remove(name); }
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
            var archives = Archives.Keys.Where(k => k.StartsWith(folder, StringComparison.Ordinal)).ToList();
            archives.ForEach(k => Archives.Remove(k));
            return Task.FromResult(new ClientGalleryDeletedFiles(originals.Count, media, archives.Count));
        }

        // ---- Watermark images, in the originals container as the real ones are

        public Task WriteWatermarkImageAsync(string blobName, byte[] content, CancellationToken cancellationToken = default)
        {
            AzureClientGalleryStorage.RequireWatermarkImage(blobName);
            lock (Originals)
            {
                if (!Originals.TryAdd(blobName, content))
                {
                    throw new InvalidOperationException("A watermark image is never written over.");
                }
            }
            return Task.CompletedTask;
        }

        public Task<byte[]?> ReadWatermarkImageAsync(string blobName, CancellationToken cancellationToken = default)
        {
            AzureClientGalleryStorage.RequireWatermarkImage(blobName);
            if (Broken)
            {
                throw new IOException("Storage is unreachable.");
            }
            lock (Originals) { return Task.FromResult(Originals.TryGetValue(blobName, out var bytes) ? bytes : null); }
        }

        public Task<IReadOnlyList<string>> ListWatermarkImagesAsync(string tenantIdentifier, CancellationToken cancellationToken = default)
        {
            var folder = ClientGalleryPaths.WatermarkFolder(tenantIdentifier);
            lock (Originals) { return Task.FromResult<IReadOnlyList<string>>([.. Originals.Keys.Where(k => k.StartsWith(folder, StringComparison.Ordinal)).Order()]); }
        }

        public Task DeleteWatermarkImageAsync(string blobName, CancellationToken cancellationToken = default)
        {
            AzureClientGalleryStorage.RequireWatermarkImage(blobName);
            lock (Originals) { Originals.Remove(blobName); }
            return Task.CompletedTask;
        }

        // ---- ZIPs

        public Dictionary<string, (byte[] Content, string ContentType)> Archives { get; } = [];
        public List<(string BlobName, TimeSpan Lifetime, string FileName)> ArchiveLinks { get; } = [];

        /// <summary>Uploads begun, whether or not they were committed</summary>
        public int ArchiveUploads { get; set; }

        /// <summary>Makes the next uploads fail as they are committed, as a host that stops would</summary>
        public bool ArchiveCommitBroken { get; set; }

        public Task<Stream?> OpenForArchiveAsync(string container, string blobName, CancellationToken cancellationToken = default)
        {
            if (Broken)
            {
                throw new IOException("Storage is unreachable.");
            }
            return Task.FromResult<Stream?>(container switch
            {
                ClientGalleryZip.Originals => Originals.TryGetValue(blobName, out var original) ? new MemoryStream(original) : null,
                ClientGalleryZip.Media => Media.TryGetValue(blobName, out var media) ? new MemoryStream(media.Content) : null,
                _ => throw new ArgumentException("Not a container a ZIP is made from.", nameof(container)),
            });
        }

        public Task WriteArchiveFileAsync(string blobName, byte[] content, string contentType, CancellationToken cancellationToken = default)
        {
            Archives[blobName] = (content, contentType);
            return Task.CompletedTask;
        }

        public Task<byte[]?> ReadArchiveFileAsync(string blobName, CancellationToken cancellationToken = default) =>
            Task.FromResult(Archives.TryGetValue(blobName, out var file) ? file.Content : null);

        public Task<ClientGalleryArchiveUpload> BeginArchiveUploadAsync(string blobName, CancellationToken cancellationToken = default)
        {
            ArchiveUploads++;
            return Task.FromResult<ClientGalleryArchiveUpload>(new FakeArchiveUpload(this, blobName));
        }

        public Task<IReadOnlyList<ClientGalleryArchiveBlob>> ListArchiveAsync(string folder, CancellationToken cancellationToken = default)
        {
            AzureClientGalleryStorage.RequireInsideGallery(folder);
            return Task.FromResult<IReadOnlyList<ClientGalleryArchiveBlob>>([.. Archives.Where(a => a.Key.StartsWith(folder, StringComparison.Ordinal))
                .OrderBy(a => a.Key, StringComparer.Ordinal).Select(a => new ClientGalleryArchiveBlob(a.Key, a.Value.Content.LongLength))]);
        }

        public Task<Uri> CreateArchiveDownloadUriAsync(string blobName, TimeSpan lifetime, string fileName, CancellationToken cancellationToken = default)
        {
            ArchiveLinks.Add((blobName, lifetime, fileName));
            return Task.FromResult(new Uri($"https://storage.example.com/gallery-archives/{blobName}?sig=read"));
        }

        public Task<int> DeleteArchiveFolderAsync(string folder, CancellationToken cancellationToken = default)
        {
            AzureClientGalleryStorage.RequireInsideGallery(folder);
            var names = Archives.Keys.Where(k => k.StartsWith(folder, StringComparison.Ordinal)).ToList();
            names.ForEach(k => Archives.Remove(k));
            return Task.FromResult(names.Count);
        }

        /// <summary>Not seekable, and nothing is in storage until it is committed: as the real one</summary>
        private sealed class FakeArchiveUpload(FakeStorage storage, string blobName) : ClientGalleryArchiveUpload
        {
            private readonly MemoryStream _written = new();

            public override bool CanRead => false;
            public override bool CanSeek => false;
            public override bool CanWrite => true;
            public override long Length => throw new NotSupportedException();
            public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
            public override void Flush() { }
            public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => _written.Write(buffer, offset, count);

            public override Task CommitAsync(CancellationToken cancellationToken = default)
            {
                if (storage.ArchiveCommitBroken)
                {
                    throw new IOException("Storage is unreachable.");
                }
                storage.Archives[blobName] = (_written.ToArray(), "application/zip");
                return Task.CompletedTask;
            }
        }
    }

    /// <summary>The site's email service: keeps what was sent, and can be made to refuse or to break</summary>
    internal sealed class FakeEmail : IEmailService
    {
        public List<OutgoingEmail> Sent { get; } = [];
        public Exception? Fails { get; set; }

        public Task<string?> SendAsync(OutgoingEmail email, CancellationToken cancellationToken = default)
        {
            if (Fails != null)
            {
                throw Fails;
            }
            lock (Sent)
            {
                Sent.Add(email);
                return Task.FromResult<string?>($"provider-{Sent.Count}");
            }
        }

        /// <summary>The six digits of the newest code email</summary>
        public string LastCode => System.Text.RegularExpressions.Regex.Match(Sent[^1].Subject, "^[0-9]{6}").Value;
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

        /// <summary>Which of <see cref="Sent"/> a test has already run</summary>
        public HashSet<int> Ran { get; } = [];

        public List<ClientGalleryJobMessage> Of(string job) => [.. Sent.Where(s => s.Message.Job == job).Select(s => s.Message)];
    }

    internal sealed class FakeEdge : IEdgeConfigStore
    {
        public Dictionary<string, string> Values { get; } = [];
        public bool IsConfigured { get; set; } = true;
        public bool Broken { get; set; }

        /// <summary>Keys the store can't be reached for, while others still work</summary>
        public HashSet<string> BrokenKeys { get; } = [];

        public Task PutAsync(string key, string json, CancellationToken cancellationToken)
        {
            if (Broken || BrokenKeys.Contains(key))
            {
                throw new InvalidOperationException("The edge store could not be reached.");
            }
            lock (Values) { Values[key] = json; }
            return Task.CompletedTask;
        }

        public Task DeleteAsync(string key, CancellationToken cancellationToken)
        {
            if (Broken || BrokenKeys.Contains(key))
            {
                throw new InvalidOperationException("The edge store could not be reached.");
            }
            lock (Values) { Values.Remove(key); }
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
            other.Setup(a => a.MultiTenantContext).Returns(new MultiTenantContext<ElysianTenantInfo>(tenant));
            return new GalleryKit(context, other.Object, world, processor);
        }

        public StorageQuota Quota => new(context, accessor);
        public ClientGalleryHeadBuilder HeadBuilder => new(context, world.Urls, world.Options, accessor);
        public EdgeClientGalleryHeads Publisher => new(context, HeadBuilder, accessor, world.Edge);
        public ClientGalleryHeads Heads => new(HeadBuilder, accessor, NullLogger<ClientGalleryHeads>.Instance, world.Queue, Publisher);
        public ClientGalleryCdn Cdn => new(world.Urls, NullLogger<ClientGalleryCdn>.Instance, world.Purger);
        public ClientGalleryMarks Marks => new(context, world.Storage, world.Options, accessor, world.Clock, NullLogger<ClientGalleryMarks>.Instance, world.Queue,
            processor ?? RealProcessor, Cdn);
        public ClientGalleryVisitors Visitors => new(context, world.Tokens, world.Hashes, world.Options, accessor, world.Clock);
        public ClientGalleryMailer Mailer => new(context, world.Options, accessor, world.Clock, NullLogger<ClientGalleryMailer>.Instance, world.Email,
            HeadBuilder, world.Hashes) { Wait = world.Wait };
        public ClientGalleryArchiveJobs ArchiveJobs => new(context, world.Storage, Mailer, accessor, world.Clock, NullLogger<ClientGalleryArchiveJobs>.Instance, world.Queue);

        // ---- Admin

        public Task<IReadOnlyList<ClientGalleryListItemModel>> List() =>
            new GetClientGalleriesQueryHandler(context, Heads).Handle(new GetClientGalleriesQuery(), default);

        public Task<ClientGalleryDetailModel> Get(Guid id) =>
            new GetClientGalleryQueryHandler(context, Heads, Quota, Marks).Handle(new GetClientGalleryQuery(id), default);

        public Task<ClientGalleryStorageModel> Storage() =>
            new GetClientGalleryStorageQueryHandler(Quota).Handle(new GetClientGalleryStorageQuery(), default);

        public Task<ClientGalleryAdminMediaModel> AdminMedia(Guid id) =>
            new GetClientGalleryAdminMediaQueryHandler(context, world.Urls, world.Options, accessor, world.Clock).Handle(new GetClientGalleryAdminMediaQuery(id), default);

        public Task<ClientGalleryDetailModel> Create(string title = "Smith Wedding", DateOnly? eventDate = null, string? preset = null, Guid? copyFrom = null) =>
            new CreateClientGalleryCommandHandler(context, world.Options, world.Clock, Heads, Quota, Marks).Handle(new CreateClientGalleryCommand(title, eventDate, preset, copyFrom), default);

        public Task<ClientGalleryDetailModel> Update(UpdateClientGalleryCommand command) =>
            new UpdateClientGalleryCommandHandler(context, world.Storage, world.Options, accessor, Heads, Quota, Marks).Handle(command, default);

        /// <summary>The gallery as it is, for changing one thing with a <c>with</c></summary>
        public async Task<UpdateClientGalleryCommand> Current(Guid id)
        {
            var g = await Get(id);
            return new UpdateClientGalleryCommand(id, g.Title, g.Slug, g.EventDate, g.ExpiresAt, g.AccessCode, g.Language, g.CoverMediaId, g.CoverFocusX, g.CoverFocusY, g.Design, g.Downloads, g.Privacy, g.Favorites, g.Reminder);
        }

        public Task<ClientGalleryDetailModel> SetStatus(Guid id, string status) =>
            new SetClientGalleryStatusCommandHandler(context, world.Clock, Heads, Quota, Marks).Handle(new SetClientGalleryStatusCommand(id, status), default);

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

        public Task<ClientGalleryReplaceUploadsModel> Replace(Guid id, params ClientGalleryReplaceFile[] files) =>
            new ReplaceClientGalleryMediaCommandHandler(context, world.Storage, world.Queue, accessor, Quota)
                .Handle(new ReplaceClientGalleryMediaCommand(id, [.. files]), default);

        public Task<ClientGalleryReplaceCancelModel> CancelReplace(Guid id, params Guid[] mediaIds) =>
            new CancelClientGalleryMediaReplaceCommandHandler(context, world.Queue, accessor)
                .Handle(new CancelClientGalleryMediaReplaceCommand(id, [.. mediaIds]), default);

        // ---- Background

        public Task<string> Process(Guid id, Guid mediaId) =>
            new ProcessClientGalleryMediaCommandHandler(context, world.Storage, processor ?? RealProcessor, world.Options, accessor,
                NullLogger<ProcessClientGalleryMediaCommandHandler>.Instance, Quota, world.Queue, Heads, marks: Marks).Handle(new ProcessClientGalleryMediaCommand(id, mediaId), default);

        public Task<string> Run(ClientGalleryJobMessage message, int? dequeueCount = null)
        {
            var sender = new Mock<MediatR.ISender>();
            sender.Setup(s => s.Send(It.IsAny<MediatR.IRequest<string>>(), It.IsAny<CancellationToken>()))
                .Returns((MediatR.IRequest<string> request, CancellationToken _) => request switch
                {
                    ProcessClientGalleryCopyCommand copy => CopyJob(copy.GalleryId, copy.MediaId),
                    ProcessClientGalleryMediaCommand process => Process(process.GalleryId, process.MediaId),
                    _ => throw new InvalidOperationException($"No handler for {request}"),
                });
            return new RunClientGalleryJobCommandHandler(context, sender.Object, world.Storage, accessor, NullLogger<RunClientGalleryJobCommandHandler>.Instance,
                Cdn, Publisher, ArchiveJobs, FolderPublisher, marks: Marks).Handle(new RunClientGalleryJobCommand(message, dequeueCount), default);
        }

        public Task<string> Sweep() =>
            new SweepClientGalleryUploadsCommandHandler(context, world.Storage, world.Queue, accessor, world.Clock, marks: Marks).Handle(new SweepClientGalleryUploadsCommand(), default);

        public static readonly ImageSharpPhotoProcessor RealProcessor = new(Microsoft.Extensions.Options.Options.Create(new PhotoStorageSettings()));

        // ---- Public

        public Task<ClientGalleryHeadModel> Head(string slug) =>
            new GetClientGalleryHeadQueryHandler(context, Heads).Handle(new GetClientGalleryHeadQuery(slug), default);

        public const string Address = "203.0.113.7";
        public const string Browser = "Mozilla/5.0 (test)";

        public Task<ClientGalleryEntryResult> Enter(string slug, string? code, string? token = null, string? address = null, string? userAgent = null) =>
            new EnterClientGalleryCommandHandler(context, Visitors, world.Options, NullLogger<EnterClientGalleryCommandHandler>.Instance)
                .Handle(new EnterClientGalleryCommand(slug, code, token, address, userAgent), default);

        public Task<ClientGalleryMeResult> Me(string slug, string? token = null, string? address = Address, string? userAgent = Browser, string? preview = null) =>
            new VisitClientGalleryCommandHandler(context, Visitors, world.Previews, accessor)
                .Handle(new VisitClientGalleryCommand(slug, token, address, userAgent, preview), default);

        public Task<ClientGalleryRegisterResult> Register(string slug, string? email, string? name = null, string? token = null, string? address = Address) =>
            new RegisterClientGalleryVisitorCommandHandler(context, Visitors)
                .Handle(new RegisterClientGalleryVisitorCommand(slug, email, name, token, address, Browser), default);

        public Task<ClientGalleryContactCodeResult> ContactCode(string slug, string? email, string? token = null, string? address = Address) =>
            new RequestClientGalleryContactCodeCommandHandler(context, Visitors, Mailer, world.Hashes, world.Options)
                .Handle(new RequestClientGalleryContactCodeCommand(slug, email, token, address, Browser), default);

        public Task<ClientGalleryContactVerifyResult> ContactVerify(string slug, string? email, string? code, string? token = null, string? address = Address) =>
            new VerifyClientGalleryContactCommandHandler(context, Visitors, world.Hashes)
                .Handle(new VerifyClientGalleryContactCommand(slug, email, code, token, address, Browser), default);

        public Task<ClientGalleryPinResult> Pin(string slug, string? pin, string? token = null, string? address = Address) =>
            new EnterClientGalleryPinCommandHandler(context, Visitors, world.Options, NullLogger<EnterClientGalleryPinCommandHandler>.Instance)
                .Handle(new EnterClientGalleryPinCommand(slug, pin, token, address, Browser), default);

        public Task<ClientGalleryDownloadResult> Download(string slug, Guid mediaId, string size = "original", string? token = null) =>
            new RequestClientGalleryDownloadCommandHandler(context, Visitors, world.Storage, world.Options)
                .Handle(new RequestClientGalleryDownloadCommand(slug, mediaId, size, token), default);

        // ---- Admin: people and records

        public Task<ClientGalleryContactsModel> Contacts(Guid id) =>
            new GetClientGalleryContactsQueryHandler(context).Handle(new GetClientGalleryContactsQuery(id), default);

        public Task<ClientGalleryContactModel> AddContact(Guid id, string name, string email, string? phone = null, string? role = null) =>
            new CreateClientGalleryContactCommandHandler(context).Handle(new CreateClientGalleryContactCommand(id, name, email, phone, role), default);

        public Task<ClientGalleryContactModel> UpdateContact(Guid id, Guid contactId, string name, string email, string? phone = null, string? role = null) =>
            new UpdateClientGalleryContactCommandHandler(context).Handle(new UpdateClientGalleryContactCommand(id, contactId, name, email, phone, role), default);

        public Task<bool> DeleteContact(Guid id, Guid contactId) =>
            new DeleteClientGalleryContactCommandHandler(context).Handle(new DeleteClientGalleryContactCommand(id, contactId), default);

        public Task<ClientGalleryVisitorsModel> VisitorList(Guid id) =>
            new GetClientGalleryVisitorsQueryHandler(context).Handle(new GetClientGalleryVisitorsQuery(id), default);

        public Task<ClientGalleryFileModel> VisitorExport(Guid id) =>
            new GetClientGalleryVisitorsExportQueryHandler(context).Handle(new GetClientGalleryVisitorsExportQuery(id), default);

        public Task<ClientGalleryGrantsModel> Grants(Guid id) =>
            new GetClientGalleryGrantsQueryHandler(context).Handle(new GetClientGalleryGrantsQuery(id), default);

        public Task<ClientGalleryGrantModel> Gift(Guid id, string email, int count, string? note = null) =>
            new CreateClientGalleryGrantCommandHandler(context, Visitors, world.Clock).Handle(new CreateClientGalleryGrantCommand(id, email, count, note), default);

        public Task<bool> DeleteGrant(Guid id, Guid grantId) =>
            new DeleteClientGalleryGrantCommandHandler(context).Handle(new DeleteClientGalleryGrantCommand(id, grantId), default);

        public Task<ClientGalleryDownloadsPageModel> DownloadLog(Guid id, string? before = null, int? take = null) =>
            new GetClientGalleryDownloadsQueryHandler(context).Handle(new GetClientGalleryDownloadsQuery(id, before, take), default);

        public Task<ClientGalleryActivityPageModel> Activity(Guid id, string? before = null, int? take = null) =>
            new GetClientGalleryActivityQueryHandler(context).Handle(new GetClientGalleryActivityQuery(id, before, take), default);

        public Task<ClientGalleryStatsModel> Stats(Guid id, int? days = null) =>
            new GetClientGalleryStatsQueryHandler(context, world.Clock).Handle(new GetClientGalleryStatsQuery(id, days), default);


        // ---- Admin: email

        public Task<ClientGalleryMailQuota> MailQuota() => new GetClientGalleryMailQuotaQueryHandler(Mailer).Handle(new GetClientGalleryMailQuotaQuery(), default);

        public Task<ClientGalleryMailTemplatesModel> Templates() =>
            new GetClientGalleryMailTemplatesQueryHandler(context).Handle(new GetClientGalleryMailTemplatesQuery(), default);

        public Task<ClientGalleryMailTemplateModel> SaveTemplate(string kind, string subject, string message, System.Text.Json.JsonElement? doc = null) =>
            new SaveClientGalleryMailTemplateCommandHandler(context).Handle(new SaveClientGalleryMailTemplateCommand(kind, subject, doc ?? Elysian.Tests.RichText.Docs.Str(message)), default);

        /// <summary>Words as a request from before there was an editor sends them: a string, or nothing at all</summary>
        private static System.Text.Json.JsonElement? Words(string? message) => message == null ? null : Elysian.Tests.RichText.Docs.Str(message);

        public Task<ClientGalleryMailTemplateModel> ResetTemplate(string kind) =>
            new ResetClientGalleryMailTemplateCommandHandler(context).Handle(new ResetClientGalleryMailTemplateCommand(kind), default);

        public Task<ClientGalleryMailPreviewModel> Preview(string kind, string? subject = null, string? message = null, Guid? galleryId = null, Guid? contactId = null, System.Text.Json.JsonElement? doc = null) =>
            new GetClientGalleryMailPreviewQueryHandler(context, Mailer, world.Options, world.Clock)
                .Handle(new GetClientGalleryMailPreviewQuery(kind, subject, doc ?? Words(message), galleryId, contactId), default);

        public Task<ClientGalleryInvitationsResult> Invite(Guid id, IReadOnlyList<Guid> contactIds, string? subject = null, string? message = null, DateTimeOffset? sendAt = null, System.Text.Json.JsonElement? doc = null) =>
            new SendClientGalleryInvitationsCommandHandler(context, Mailer, Visitors, world.Options, world.Clock)
                .Handle(new SendClientGalleryInvitationsCommand(id, contactIds, subject, doc ?? Words(message), sendAt), default);

        public Task<ClientGalleryEmailItemModel> CancelEmail(Guid id, Guid emailId) =>
            new CancelClientGalleryEmailCommandHandler(context).Handle(new CancelClientGalleryEmailCommand(id, emailId), default);

        public Task<ClientGalleryEmailsPageModel> EmailLog(Guid id, string? before = null, int? take = null) =>
            new GetClientGalleryEmailsQueryHandler(context).Handle(new GetClientGalleryEmailsQuery(id, before, take), default);

        public Task<string> MailJob() =>
            new SendDueClientGalleryEmailsCommandHandler(context, Mailer, Visitors, world.Clock, NullLogger<SendDueClientGalleryEmailsCommandHandler>.Instance, ArchiveJobs)
                .Handle(new SendDueClientGalleryEmailsCommand(), default);

        public Task<string> Nightly() => new RunClientGalleryNightlyCommandHandler(ArchiveJobs, Marks).Handle(new RunClientGalleryNightlyCommand(), default);

        // ---- Watermark

        public ClientGalleryWatermarkPage WatermarkPage => new(context, Marks);

        public Task<ClientGalleryWatermarkPageModel> Watermark() =>
            new GetClientGalleryWatermarkQueryHandler(WatermarkPage).Handle(new GetClientGalleryWatermarkQuery(), default);

        public Task<byte[]> WatermarkImage(int version) =>
            new GetClientGalleryWatermarkImageQueryHandler(context, world.Storage).Handle(new GetClientGalleryWatermarkImageQuery(version), default);

        /// <summary>A save as the host makes it: the validator first, then the handler</summary>
        public async Task<ClientGalleryWatermarkPageModel> SaveWatermark(SaveClientGalleryWatermarkCommand command)
        {
            var result = new SaveClientGalleryWatermarkCommandValidator().Validate(command);
            if (!result.IsValid)
            {
                throw new Elysian.Application.Exceptions.CustomValidationException(result.Errors);
            }
            return await new SaveClientGalleryWatermarkCommandHandler(context, world.Storage, RealProcessor, Marks, WatermarkPage, accessor,
                NullLogger<SaveClientGalleryWatermarkCommandHandler>.Instance).Handle(command, default);
        }

        public Task<ClientGalleryWatermarkPageModel> RemoveWatermark(int? baseVersion) =>
            new RemoveClientGalleryWatermarkCommandHandler(context, Marks, WatermarkPage).Handle(new RemoveClientGalleryWatermarkCommand(baseVersion), default);

        // ---- Public: ZIPs

        public Task<ClientGalleryArchiveResult> Archive(string slug, string scope = "gallery", Guid? setId = null, string size = "original", string? token = null,
            Guid? listId = null) =>
            new RequestClientGalleryArchiveCommandHandler(context, Visitors, Mailer, world.Storage, world.Queue, world.Options,
                NullLogger<RequestClientGalleryArchiveCommandHandler>.Instance).Handle(new RequestClientGalleryArchiveCommand(slug, scope, setId, size, token, listId), default);

        /// <summary>A visitor's ZIP of one of their own lists</summary>
        public Task<ClientGalleryArchiveResult> ArchiveList(string slug, string? token, Guid listId, string size = "original") =>
            Archive(slug, "list", size: size, token: token, listId: listId);

        public Task<ClientGalleryArchiveResult> ArchiveStatus(string slug, Guid archiveId, string? token = null) =>
            new GetClientGalleryArchiveQueryHandler(context, Visitors).Handle(new GetClientGalleryArchiveQuery(slug, archiveId, token), default);

        public Task<ClientGalleryArchiveLinksResult> ArchiveLinks(string slug, Guid archiveId, string? linkToken = null, string? token = null) =>
            new RequestClientGalleryArchiveLinksCommandHandler(context, Visitors, world.Storage, world.Hashes, world.Options)
                .Handle(new RequestClientGalleryArchiveLinksCommand(slug, archiveId, linkToken, token), default);

        /// <summary>Runs every queued job of this tenant that has not been run yet, in order, until none is left</summary>
        public async Task<int> Drain(params string[] jobs)
        {
            var ran = 0;
            for (var i = 0; i < world.Queue.Sent.Count; i++)
            {
                var message = world.Queue.Sent[i].Message;
                if (message.Tenant != Tenant || !jobs.Contains(message.Job) || !world.Queue.Ran.Add(i))
                {
                    continue;
                }
                await Run(message);
                ran++;
            }
            return ran;
        }

        /// <summary>A published gallery with one ready photo, downloads as the test wants them</summary>
        public async Task<(ClientGalleryDetailModel Gallery, ClientGalleryMedia Photo)> Published(Func<ClientGalleryDownloadsModel, ClientGalleryDownloadsModel>? downloads = null,
            string? accessCode = null, bool requireEmail = false, string title = "Smith Wedding")
        {
            var gallery = await Create(title);
            var photo = await AddReadyPhoto(gallery.Id, gallery.Sets[0].Id);
            var current = await Current(gallery.Id);
            gallery = await Update(current with
            {
                AccessCode = accessCode,
                Downloads = downloads == null ? current.Downloads : downloads(current.Downloads!),
                Privacy = new ClientGalleryPrivacy(requireEmail),
            });
            gallery = await SetStatus(gallery.Id, "published");
            return (gallery, photo);
        }

        // ---- Public: favorites and comments

        public ClientGalleryProofing Proofing => new(context, Visitors, world.Options, accessor);

        public Task<ClientGalleryFavoritesResult> Favorites(string slug, string? token = null) =>
            new GetClientGalleryFavoritesQueryHandler(Proofing).Handle(new GetClientGalleryFavoritesQuery(slug, token), default);

        public Task<ClientGalleryFavoriteChangeResult> Favorite(string slug, string? token, Guid? listId = null, IReadOnlyList<Guid>? add = null, IReadOnlyList<Guid>? remove = null) =>
            new ChangeClientGalleryFavoritesCommandHandler(context, Proofing).Handle(new ChangeClientGalleryFavoritesCommand(slug, listId, add, remove, token), default);

        public Task<ClientGalleryFavoriteNoteResult> Note(string slug, string? token, Guid listId, Guid mediaId, string? note) =>
            new SetClientGalleryFavoriteNoteCommandHandler(context, Proofing).Handle(new SetClientGalleryFavoriteNoteCommand(slug, listId, mediaId, note, token), default);

        public Task<ClientGalleryFavoriteListResult> NewList(string slug, string? token, string? name) =>
            new CreateClientGalleryFavoriteListCommandHandler(context, Proofing).Handle(new CreateClientGalleryFavoriteListCommand(slug, name, token), default);

        public Task<ClientGalleryFavoriteListResult> RenameList(string slug, string? token, Guid listId, string? name) =>
            new RenameClientGalleryFavoriteListCommandHandler(context, Proofing).Handle(new RenameClientGalleryFavoriteListCommand(slug, listId, name, token), default);

        public Task<ClientGalleryProofingDoneResult> RemoveList(string slug, string? token, Guid listId) =>
            new RemoveClientGalleryFavoriteListCommandHandler(context, Proofing).Handle(new RemoveClientGalleryFavoriteListCommand(slug, listId, token), default);

        public Task<ClientGalleryFavoriteListResult> Submit(string slug, string? token, Guid listId, string? message = null) =>
            new SubmitClientGalleryFavoriteListCommandHandler(context, Proofing).Handle(new SubmitClientGalleryFavoriteListCommand(slug, listId, message, token), default);

        public Task<ClientGalleryCommentsResult> Comments(string slug, string? token = null) =>
            new GetClientGalleryCommentsQueryHandler(context, Proofing).Handle(new GetClientGalleryCommentsQuery(slug, token), default);

        public Task<ClientGalleryCommentResult> Comment(string slug, string? token, Guid mediaId, string? text, Guid? parentId = null) =>
            new AddClientGalleryCommentCommandHandler(context, Proofing).Handle(new AddClientGalleryCommentCommand(slug, mediaId, text, parentId, token), default);

        public Task<ClientGalleryCommentResult> EditComment(string slug, string? token, Guid commentId, string? text) =>
            new EditClientGalleryCommentCommandHandler(context, Proofing).Handle(new EditClientGalleryCommentCommand(slug, commentId, text, token), default);

        public Task<ClientGalleryProofingDoneResult> RemoveComment(string slug, string? token, Guid commentId) =>
            new RemoveClientGalleryCommentCommandHandler(context, Proofing).Handle(new RemoveClientGalleryCommentCommand(slug, commentId, token), default);

        // ---- Admin: favorites and comments

        public Task<ClientGalleryProofingCountsModel> ProofingCounts(Guid id) =>
            new GetClientGalleryProofingQueryHandler(context).Handle(new GetClientGalleryProofingQuery(id), default);

        public Task<ClientGalleryAdminListsModel> Lists(Guid id) =>
            new GetClientGalleryFavoriteListsQueryHandler(context).Handle(new GetClientGalleryFavoriteListsQuery(id), default);

        public Task<ClientGalleryAdminListDetailModel> List(Guid id, Guid listId) =>
            new GetClientGalleryFavoriteListQueryHandler(context).Handle(new GetClientGalleryFavoriteListQuery(id, listId), default);

        public Task<ClientGalleryFileModel> ListExport(Guid id, Guid listId) =>
            new GetClientGalleryFavoriteListExportQueryHandler(context).Handle(new GetClientGalleryFavoriteListExportQuery(id, listId), default);

        public Task<ClientGalleryAdminListModel> ReopenList(Guid id, Guid listId) =>
            new ReopenClientGalleryFavoriteListCommandHandler(context, Proofing).Handle(new ReopenClientGalleryFavoriteListCommand(id, listId), default);

        public Task<bool> DeleteList(Guid id, Guid listId) =>
            new DeleteClientGalleryFavoriteListCommandHandler(context, Proofing).Handle(new DeleteClientGalleryFavoriteListCommand(id, listId), default);

        public Task<ClientGalleryCommentThreadsModel> Threads(Guid id, string? state = null, Guid? mediaId = null, string? before = null, int? take = null) =>
            new GetClientGalleryCommentThreadsQueryHandler(context).Handle(new GetClientGalleryCommentThreadsQuery(id, state, mediaId, before, take), default);

        public Task<ClientGalleryCommentThreadModel> Reply(Guid id, Guid commentId, string text) =>
            new ReplyToClientGalleryCommentCommandHandler(context).Handle(new ReplyToClientGalleryCommentCommand(id, commentId, text), default);

        public Task<ClientGalleryCommentThreadModel> Resolve(Guid id, Guid commentId, bool resolved = true) =>
            new ResolveClientGalleryCommentCommandHandler(context, world.Clock).Handle(new ResolveClientGalleryCommentCommand(id, commentId, resolved), default);

        public Task<bool> DeleteComment(Guid id, Guid commentId) =>
            new DeleteClientGalleryCommentCommandHandler(context).Handle(new DeleteClientGalleryCommentCommand(id, commentId), default);

        // ---- Admin: the ZIP of a list, a set from a list, the day's summary

        public Task<ClientGalleryArchiveResult> ListArchive(Guid id, Guid listId, string? size = "original") =>
            new RequestClientGalleryListArchiveCommandHandler(context, world.Storage, world.Queue, world.Options, accessor, world.Clock,
                NullLogger<RequestClientGalleryListArchiveCommandHandler>.Instance).Handle(new RequestClientGalleryListArchiveCommand(id, listId, size), default);

        public Task<ClientGalleryArchiveModel> OwnerArchive(Guid id, Guid archiveId) =>
            new GetClientGalleryListArchiveQueryHandler(context, world.Clock).Handle(new GetClientGalleryListArchiveQuery(id, archiveId), default);

        public Task<ClientGalleryArchiveLinksResult> OwnerArchiveLinks(Guid id, Guid archiveId) =>
            new GetClientGalleryListArchiveLinksQueryHandler(context, world.Storage, world.Options, accessor, world.Clock)
                .Handle(new GetClientGalleryListArchiveLinksQuery(id, archiveId), default);

        public Task<ClientGallerySetFromListModel> SetFromList(Guid id, Guid listId, string name) =>
            new CreateClientGallerySetFromListCommandHandler(context).Handle(new CreateClientGallerySetFromListCommand(id, listId, name), default);

        /// <summary>A site's own choice, read as the host reads it: the host's default with the site's row over it</summary>
        public ITenantSettings<ClientGalleryNoticeSettings> Notices => new TenantSettingsReader<ClientGalleryNoticeSettings>(
            Microsoft.Extensions.Options.Options.Create(new ClientGalleryNoticeSettings()), context, accessor, world.Cache,
            Microsoft.Extensions.Options.Options.Create(new TenantSettingsOptions()));

        private ITenantSettings<BookingSettings> Booking => new FixedTenantSettings<BookingSettings>(world.Booking);
        private ITenantSettings<ResendSettings> Resend => new FixedTenantSettings<ResendSettings>(world.Resend);

        public Task<string> Digest() =>
            new SendClientGalleryDigestCommandHandler(context, Mailer, Notices, Booking, Resend, world.Options, accessor, world.Clock,
                NullLogger<SendClientGalleryDigestCommandHandler>.Instance, Microsoft.Extensions.Options.Options.Create(world.Stripe))
                .Handle(new SendClientGalleryDigestCommand(), default);

        public Task<ClientGalleryDigestSettingsModel> DigestSettings() =>
            new GetClientGalleryDigestSettingsQueryHandler(context, Notices, Booking, Resend, NullLogger<GetClientGalleryDigestSettingsQueryHandler>.Instance)
                .Handle(new GetClientGalleryDigestSettingsQuery(), default);

        public Task<ClientGalleryDigestSettingsModel> SaveDigestSettings(bool enabled) =>
            new SaveClientGalleryDigestSettingsCommandHandler(context, world.Cache, accessor, Booking, Resend,
                NullLogger<SaveClientGalleryDigestSettingsCommandHandler>.Instance).Handle(new SaveClientGalleryDigestSettingsCommand(enabled), default);

        /// <summary>Switches a gallery's favorites and comments as the test wants them, from everything on</summary>
        public async Task<ClientGalleryDetailModel> SetFavorites(Guid id, Func<ClientGalleryFavorites, ClientGalleryFavorites>? change = null)
        {
            var on = new ClientGalleryFavorites { Enabled = true, Comments = true };
            return await Update(await Current(id) with { Favorites = change == null ? on : change(on) });
        }

        public Task<ClientGalleryMediaResult> Media(string slug, string? token = null, string? ifNoneMatch = null, string? preview = null) =>
            new GetClientGalleryMediaQueryHandler(context, Visitors, world.Previews, world.Urls, world.Options, accessor, world.Clock)
                .Handle(new GetClientGalleryMediaQuery(slug, token, ifNoneMatch, preview), default);

        // ---- Design: who sees what, and the preview

        public Task<ClientGalleryMediaVisibilityResult> MediaVisibility(Guid id, string visibility, params Guid[] mediaIds) =>
            new SetClientGalleryMediaVisibilityCommandHandler(context).Handle(new SetClientGalleryMediaVisibilityCommand(id, [.. mediaIds], visibility), default);

        public Task<ClientGalleryPreviewLinkModel> PreviewLink(Guid id, string? @as = null) =>
            new GetClientGalleryPreviewLinkQueryHandler(context, world.Previews, accessor).Handle(new GetClientGalleryPreviewLinkQuery(id, @as), default);

        public Task<ClientGalleryPreviewModel> PreviewHead(string? token) =>
            new GetClientGalleryPreviewQueryHandler(context, world.Previews, Heads, accessor).Handle(new GetClientGalleryPreviewQuery(token), default);

        // ---- Operations: stars

        public Task<ClientGalleryStarModel> Star(Guid id, bool starred = true) =>
            new StarClientGalleryCommandHandler(context).Handle(new StarClientGalleryCommand(id, starred), default);

        // ---- Operations: reminders

        public Task<string> Reminders() =>
            new QueueClientGalleryRemindersCommandHandler(context, Mailer, world.Options, world.Clock, NullLogger<QueueClientGalleryRemindersCommandHandler>.Instance)
                .Handle(new QueueClientGalleryRemindersCommand(), default);

        public async Task<ClientGalleryDetailModel> SetReminder(Guid id, bool enabled, int daysBefore = 7) =>
            await Update(await Current(id) with { Reminder = new ClientGalleryReminder { Enabled = enabled, DaysBefore = daysBefore } });

        // ---- Operations: presets

        public Task<ClientGalleryPresetsModel> Presets() =>
            new GetClientGalleryPresetsQueryHandler(context, world.Options).Handle(new GetClientGalleryPresetsQuery(), default);

        public Task<ClientGalleryPresetModel> CreatePreset(string name, Guid? fromGalleryId = null, int? expiryDays = 90, bool accessCode = true,
            List<string>? setNames = null, bool isDefault = false) =>
            new CreateClientGalleryPresetCommandHandler(context, world.Options)
                .Handle(new CreateClientGalleryPresetCommand(name, fromGalleryId, expiryDays, accessCode, setNames ?? ["Highlights"], isDefault), default);

        public Task<ClientGalleryPresetModel> UpdatePreset(Guid presetId, string name, int? expiryDays = 90, bool accessCode = true, List<string>? setNames = null) =>
            new UpdateClientGalleryPresetCommandHandler(context, world.Options)
                .Handle(new UpdateClientGalleryPresetCommand(presetId, name, expiryDays, accessCode, setNames ?? ["Highlights"]), default);

        public Task<ClientGalleryPresetModel> PresetFromGallery(Guid presetId, Guid galleryId) =>
            new UpdateClientGalleryPresetFromGalleryCommandHandler(context, world.Options)
                .Handle(new UpdateClientGalleryPresetFromGalleryCommand(presetId, galleryId), default);

        public Task<ClientGalleryPresetModel> PresetDefault(Guid presetId, bool isDefault = true) =>
            new SetClientGalleryPresetDefaultCommandHandler(context, world.Options).Handle(new SetClientGalleryPresetDefaultCommand(presetId, isDefault), default);

        public Task<bool> DeletePreset(Guid presetId) =>
            new DeleteClientGalleryPresetCommandHandler(context).Handle(new DeleteClientGalleryPresetCommand(presetId), default);

        /// <summary>
        /// Copies settings onto a gallery. The save it builds goes through the update's validator and handler,
        /// as the pipeline sends it, and is kept in <see cref="Applied"/>.
        /// </summary>
        public Task<ClientGalleryDetailModel> Apply(Guid id, Guid? presetId = null, Guid? fromGalleryId = null, params string[] parts)
        {
            var sender = new Mock<MediatR.ISender>();
            sender.Setup(s => s.Send(It.IsAny<MediatR.IRequest<ClientGalleryDetailModel>>(), It.IsAny<CancellationToken>()))
                .Returns(async (MediatR.IRequest<ClientGalleryDetailModel> request, CancellationToken _) =>
                {
                    var update = (UpdateClientGalleryCommand)request;
                    Applied.Add(update);
                    var result = new UpdateClientGalleryCommandValidator().Validate(update);
                    if (!result.IsValid)
                    {
                        throw new Elysian.Application.Exceptions.CustomValidationException(result.Errors);
                    }
                    return await Update(update);
                });
            return new ApplyClientGallerySettingsCommandHandler(context, sender.Object, world.Options)
                .Handle(new ApplyClientGallerySettingsCommand(id, presetId, fromGalleryId, parts.Length == 0 ? null : parts), default);
        }

        public List<UpdateClientGalleryCommand> Applied { get; } = [];

        // ---- Operations: move and copy

        public Task<ClientGalleryMovedModel> Move(Guid id, Guid setId, params Guid[] mediaIds) =>
            new MoveClientGalleryMediaCommandHandler(context).Handle(new MoveClientGalleryMediaCommand(id, [.. mediaIds], setId), default);

        public Task<ClientGalleryCopyQueuedModel> Copy(Guid id, Guid toGalleryId, Guid toSetId, bool move, params Guid[] mediaIds) =>
            new CopyClientGalleryMediaCommandHandler(context, world.Queue, accessor, Quota)
                .Handle(new CopyClientGalleryMediaCommand(id, [.. mediaIds], toGalleryId, toSetId, move), default);

        /// <summary>The copy-media job for one copy</summary>
        public Task<string> CopyJob(Guid galleryId, Guid mediaId) =>
            new ProcessClientGalleryCopyCommandHandler(context, world.Storage, world.Options, accessor,
                NullLogger<ProcessClientGalleryCopyCommandHandler>.Instance, world.Queue, Heads, Marks).Handle(new ProcessClientGalleryCopyCommand(galleryId, mediaId), default);

        // ---- Operations: bulk

        public Task<ClientGalleryBulkResultModel> Bulk(IEnumerable<Guid> ids, string action, bool? starred = null, Guid? folderId = null, DateTimeOffset? expiresAt = null) =>
            new BulkClientGalleriesCommandHandler(context, world.Options, world.Clock, Heads, NullLogger<BulkClientGalleriesCommandHandler>.Instance, Quota, Marks)
                .Handle(new BulkClientGalleriesCommand([.. ids], action, starred, folderId, expiresAt), default);

        public Task<ClientGalleryBulkResultModel> BulkDelete(IEnumerable<Guid> ids) =>
            new DeleteClientGalleriesCommandHandler(context, world.Options, world.Queue, accessor, Heads, NullLogger<DeleteClientGalleriesCommandHandler>.Instance)
                .Handle(new DeleteClientGalleriesCommand([.. ids]), default);

        public Task<ClientGalleryBulkCreatedModel> BulkCreate(IEnumerable<ClientGalleryBulkLine> lines, string? preset = null, Guid? folderId = null) =>
            new BulkCreateClientGalleriesCommandHandler(context, world.Options, world.Clock, Heads, Quota, Marks)
                .Handle(new BulkCreateClientGalleriesCommand([.. lines], preset, folderId), default);

        // ---- Operations: folders

        public ClientGalleryFolderDocuments FolderDocuments => new(context, HeadBuilder, world.Options, accessor, world.Clock);
        public EdgeClientGalleryFolders FolderPublisher => new(context, FolderDocuments, accessor, world.Edge);

        public Task<ClientGalleryFoldersModel> Folders() =>
            new GetClientGalleryFoldersQueryHandler(context).Handle(new GetClientGalleryFoldersQuery(), default);

        public Task<ClientGalleryFolderModel> CreateFolder(string name = "Weddings 2026") =>
            new CreateClientGalleryFolderCommandHandler(context, world.Options).Handle(new CreateClientGalleryFolderCommand(name), default);

        public Task<ClientGalleryFolderModel> UpdateFolder(Guid folderId, string name, bool shared) =>
            new UpdateClientGalleryFolderCommandHandler(context, Heads, accessor, FolderPublisher).Handle(new UpdateClientGalleryFolderCommand(folderId, name, shared), default);

        public Task<ClientGalleryFolderModel> NewFolderLink(Guid folderId) =>
            new NewClientGalleryFolderLinkCommandHandler(context, Heads, accessor, FolderPublisher).Handle(new NewClientGalleryFolderLinkCommand(folderId), default);

        public Task<bool> DeleteFolder(Guid folderId) =>
            new DeleteClientGalleryFolderCommandHandler(context, accessor, FolderPublisher).Handle(new DeleteClientGalleryFolderCommand(folderId), default);

        /// <summary>The Worker's read of a folder's page when the edge has no copy</summary>
        public Task<ClientGalleryFolderDocumentModel> FolderPage(string slug) =>
            new GetClientGalleryFolderQueryHandler(context, FolderDocuments).Handle(new GetClientGalleryFolderQuery(slug), default);

        // ---- Operations: copy to portfolio

        public PhotoStorageSettings PhotoSettings { get; } = new();

        public Task<ClientGalleryPortfolioCopyModel> ToPortfolio(Guid id, string category, params Guid[] mediaIds) =>
            new CopyClientGalleryMediaToPortfolioCommandHandler(context, world.Storage, world.Options, Microsoft.Extensions.Options.Options.Create(PhotoSettings), accessor,
                NullLogger<CopyClientGalleryMediaToPortfolioCommandHandler>.Instance, Quota)
                .Handle(new CopyClientGalleryMediaToPortfolioCommand(id, [.. mediaIds], category), default);

        // ---- Operations: activity, figures and CSV files

        public Task<ClientGallerySiteActivityPageModel> SiteActivity(string? kinds = null, string? before = null, int? take = null) =>
            new GetClientGalleriesActivityQueryHandler(context).Handle(new GetClientGalleriesActivityQuery(kinds, before, take), default);

        public Task<ClientGalleryStatsModel> SiteStats(int? days = null) =>
            new GetClientGalleriesStatsQueryHandler(context, world.Clock).Handle(new GetClientGalleriesStatsQuery(days), default);

        public Task<ClientGalleryFileModel> ActivityExport(Guid id) =>
            new GetClientGalleryActivityExportQueryHandler(context, world.Options).Handle(new GetClientGalleryActivityExportQuery(id), default);

        public Task<ClientGalleryFileModel> DownloadsExport(Guid id) =>
            new GetClientGalleryDownloadsExportQueryHandler(context, world.Options).Handle(new GetClientGalleryDownloadsExportQuery(id), default);

        public Task<ClientGalleryFileModel> ListsExport(Guid id) =>
            new GetClientGalleryListsExportQueryHandler(context, world.Options).Handle(new GetClientGalleryListsExportQuery(id), default);

        public Task<ClientGalleryFileModel> StatsExport(Guid id, int? days = null) =>
            new GetClientGalleryStatsExportQueryHandler(context, world.Clock).Handle(new GetClientGalleryStatsExportQuery(id, days), default);

        public Task<ClientGalleryFileModel> SiteActivityExport() =>
            new GetClientGalleriesActivityExportQueryHandler(context, world.Options).Handle(new GetClientGalleriesActivityExportQuery(), default);

        public Task<ClientGalleryFileModel> GalleriesExport() =>
            new GetClientGalleriesExportQueryHandler(context, world.Options).Handle(new GetClientGalleriesExportQuery(), default);

        /// <summary>An event in a gallery's feed, as the visitor requests write one</summary>
        public async Task AddActivity(Guid galleryId, string kind, string? email = null, object? detail = null, DateTimeOffset? at = null)
        {
            Visitors.AddActivity(galleryId, kind, null, email, detail, at ?? world.Clock.GetUtcNow());
            await context.SaveChangesAsync();
        }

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
