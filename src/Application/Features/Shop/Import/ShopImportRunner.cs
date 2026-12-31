using System.Text.Json;
using System.Text.Json.Serialization;
using Elysian.Application.Exceptions;
using Elysian.Application.Features.Photos;
using Elysian.Application.Features.Photos.Commands;
using Elysian.Application.Interfaces;
using Elysian.Domain.Constants;
using Elysian.Domain.Data;
using Elysian.Domain.Security;
using Elysian.Infrastructure.Context;
using Finbuckle.MultiTenant.Abstractions;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Elysian.Application.Features.Shop
{
    /// <summary>
    /// The queue message: an import to do the next piece of. What that is, is in the database: the same message
    /// delivered twice does the work once. "tenant" is lowercase on the wire because hosts resolve the tenant from it.
    /// </summary>
    public record ShopImportMessage([property: JsonPropertyName("tenant")] string Tenant, [property: JsonPropertyName("importId")] Guid ImportId)
    {
        public const string QueueName = "shop-import";

        public string Serialize() => JsonSerializer.Serialize(this);

        public static ShopImportMessage Deserialize(string body) =>
            JsonSerializer.Deserialize<ShopImportMessage>(body) is { Tenant.Length: > 0 } message && message.ImportId != Guid.Empty
                ? message : throw new InvalidOperationException("The shop import message has no tenant or import.");
    }

    /// <summary>
    /// Does the next piece of an import and queues the one after. Sent by the host's queue trigger, which has set
    /// the tenant from the message, so it carries no [Authorize] and must never be reachable from a route.
    /// </summary>
    public record RunShopImportCommand(ShopImportMessage Message) : IRequest<string>;

    public class RunShopImportCommandHandler(ShopImportRunner runner, IMultiTenantContextAccessor<ElysianTenantInfo> tenant) : IRequestHandler<RunShopImportCommand, string>
    {
        public Task<string> Handle(RunShopImportCommand request, CancellationToken cancellationToken) =>
            string.Equals(request.Message.Tenant, tenant.MultiTenantContext.TenantInfo!.Identifier, StringComparison.Ordinal)
                ? runner.StepAsync(request.Message.ImportId, cancellationToken)
                : throw new InvalidOperationException("A shop import was run outside the tenant it was queued for.");
    }

    /// <summary>Forgets what was in old files, leaves imports nobody started, and sets one that stopped going again. Once a day.</summary>
    public record TidyShopImportsCommand : IRequest<bool>;

    public class TidyShopImportsCommandHandler(ShopImportRunner runner) : IRequestHandler<TidyShopImportsCommand, bool>
    {
        public async Task<bool> Handle(TidyShopImportsCommand request, CancellationToken cancellationToken)
        {
            await runner.TidyAsync(cancellationToken);
            return true;
        }
    }

    public class ShopImportRunner(ElysianContext context, ShopImportReader reader, ShopCatalogReader catalog, IShopImportQueue queue, IMultiTenantContextAccessor<ElysianTenantInfo> tenant,
        IPhotoStorage storage, ILogger<ShopImportRunner> logger, IShopPhotoFetcher? fetcher = null, StorageQuota? quota = null)
    {
        /// <summary>How many items a message adds: few enough that a restart loses little, and other shops' imports get their turn</summary>
        public const int ItemsAtOnce = 25;

        /// <summary>How many photos a message fetches, and how long is left before the next: other owners' uploads are made ready in between</summary>
        public const int PhotosAtOnce = 4;
        public static readonly TimeSpan PhotoGap = TimeSpan.FromSeconds(5);
        public const int PhotoTries = 3;

        public const string NotSaved = "It couldn't be saved. Try importing it again.";

        private string Tenant => tenant.MultiTenantContext.TenantInfo!.Identifier!;

        /// <summary>Why a row didn't come in, for the row it is about; null for the others of its item</summary>
        public static string? Reason(int row, ShopImportDraft draft)
        {
            var mine = draft.Problems.Where(p => p.Stops && p.Row == row).Select(p => p.Found == null ? p.Message : $"{p.Message} ({(p.Found.Length > 60 ? p.Found[..60] + "…" : p.Found)})").Distinct().ToList();
            var said = string.Join(" ", mine);
            return said.Length == 0 ? null : said.Length > ShopImportRow.MaxReasonLength ? said[..(ShopImportRow.MaxReasonLength - 1)] + "…" : said;
        }

        public async Task<string> StepAsync(Guid id, CancellationToken cancellationToken)
        {
            var import = await context.ShopImports.AsNoTracking().FirstOrDefaultAsync(i => i.ShopImportId == id, cancellationToken);
            return import?.Status switch
            {
                ShopImportStatuses.Running => await ItemsAsync(import, cancellationToken),
                ShopImportStatuses.Photos => await PhotosAsync(import, cancellationToken),
                ShopImportStatuses.Undone => await RemoveFilesAsync(import, cancellationToken),
                _ => "Nothing to do",
            };
        }

        // ---- Items

        private async Task<string> ItemsAsync(ShopImport import, CancellationToken cancellationToken)
        {
            var id = import.ShopImportId;
            var next = await context.ShopImportRows.AsNoTracking().Where(r => r.ShopImportId == id && r.State == ShopImportRowStates.Waiting).Select(r => r.Item).Distinct().OrderBy(i => i)
                .Take(ItemsAtOnce).ToListAsync(cancellationToken);
            var options = ShopImportOptions.Read(import.OptionsJson);
            // Compared with the shop as it is now: something may have been added or deleted since it was looked over
            var shop = await reader.ShopAsync(import, cancellationToken);
            foreach (var index in next)
            {
                // Each begins with nothing left over from the one before, so one that can't be saved takes no other with it
                context.ChangeTracker.Clear();
                try
                {
                    await ItemAsync(id, index, options, shop, cancellationToken);
                }
                catch (DbUpdateConcurrencyException)
                {
                    context.ChangeTracker.Clear();
                    return "Left to another worker, which has the same piece";
                }
                catch (Exception ex) when (ex is DbUpdateException or CustomValidationException or InvalidOperationException or ConflictException)
                {
                    logger.LogWarning(ex, "Item {Item} of import {ImportId} of {Tenant} could not be saved", index, id, Tenant);
                    context.ChangeTracker.Clear();
                    await FailAsync(id, index, NotSaved, cancellationToken);
                }
            }
            context.ChangeTracker.Clear();
            if (await context.ShopImportRows.AnyAsync(r => r.ShopImportId == id && r.State == ShopImportRowStates.Waiting, cancellationToken))
            {
                await queue.EnqueueAsync(new(Tenant, id), cancellationToken: cancellationToken);
                return $"{next.Count} items";
            }

            // All in: on the site once, whatever became of each. A failure leaves them saved, and the page says they aren't there yet.
            await PublishAsync(id, cancellationToken);
            var tracked = await context.ShopImports.FirstAsync(i => i.ShopImportId == id, cancellationToken);
            var photos = fetcher != null && await context.ShopImportPhotos.AnyAsync(p => p.ShopImportId == id && p.State == ShopImportPhotoStates.Waiting, cancellationToken);
            (tracked.Status, tracked.StepAt, tracked.FinishedAt) = (photos ? ShopImportStatuses.Photos : ShopImportStatuses.Done, reader.Now, photos ? null : reader.Now);
            await context.SaveChangesAsync(cancellationToken);
            if (photos)
            {
                await queue.EnqueueAsync(new(Tenant, id), cancellationToken: cancellationToken);
            }
            return "Every item is in";
        }

        private async Task PublishAsync(Guid id, CancellationToken cancellationToken)
        {
            var shown = await context.ShopImportRows.Where(r => r.ShopImportId == id && r.ShopItemId != null)
                .AnyAsync(r => context.ShopItems.Any(i => i.ShopItemId == r.ShopItemId && i.Status == ShopItemStatuses.Active), cancellationToken);
            try
            {
                await catalog.PublishAsync(shown, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Import {ImportId} of {Tenant} is in, and the site could not be published with it", id, Tenant);
            }
            context.ChangeTracker.Clear();
        }

        private async Task<(ShopImport Import, List<ShopImportRow> Rows)> TrackedAsync(Guid id, int index, CancellationToken cancellationToken) =>
            (await context.ShopImports.FirstAsync(i => i.ShopImportId == id, cancellationToken),
                await context.ShopImportRows.Where(r => r.ShopImportId == id && r.Item == index && r.State == ShopImportRowStates.Waiting).OrderBy(r => r.Number).ToListAsync(cancellationToken));

        private async Task FailAsync(Guid id, int index, string reason, CancellationToken cancellationToken)
        {
            var (import, rows) = await TrackedAsync(id, index, cancellationToken);
            rows.ForEach(r => r.State = ShopImportRowStates.Failed);
            if (rows.Count > 0)
            {
                rows[0].Reason = reason;
                import.Failed++;
                import.StepAt = reader.Now;
                await context.SaveChangesAsync(cancellationToken);
            }
        }

        /// <summary>One item, saved with its rows' own state: all of it or none, and never twice</summary>
        private async Task ItemAsync(Guid id, int index, ShopImportOptions options, ShopImportShop shop, CancellationToken cancellationToken)
        {
            var (import, rows) = await TrackedAsync(id, index, cancellationToken);
            if (rows.Count == 0 || import.Status != ShopImportStatuses.Running)
            {
                return;
            }
            var draft = reader.Drafts(import, rows, shop.Locations)[0];
            shop.Compare([draft], options, (_, _, _) => null);
            if (draft.Fate == ShopImportFates.Fail)
            {
                foreach (var row in rows)
                {
                    (row.State, row.Reason) = (ShopImportRowStates.Failed, Reason(row.Number, draft));
                }
                import.Failed++;
            }
            else if (draft.Fate == ShopImportFates.Skip)
            {
                rows.ForEach(r => r.State = ShopImportRowStates.Skipped);
                import.Skipped++;
            }
            else
            {
                await SaveItemAsync(import, rows, draft, options, cancellationToken);
                if (draft.Fate == ShopImportFates.Add)
                {
                    shop.Room--;
                }
                return;
            }
            import.StepAt = reader.Now;
            await context.SaveChangesAsync(cancellationToken);
        }

        private async Task SaveItemAsync(ShopImport import, List<ShopImportRow> rows, ShopImportDraft draft, ShopImportOptions options, CancellationToken cancellationToken)
        {
            var adding = draft.Fate == ShopImportFates.Add;
            ShopItem item;
            if (adding)
            {
                var slug = draft.Slug ?? ShopCatalogs.SlugFrom(draft.Name, "item");
                item = new ShopItem
                {
                    ShopItemId = Guid.NewGuid(), Name = draft.Name, Slug = await context.UniqueItemSlugAsync(slug, cancellationToken), Status = ShopItemStatuses.Hidden,
                    SortOrder = (await context.ShopItems.AsNoTracking().Select(i => (int?)i.SortOrder).MaxAsync(cancellationToken) ?? -1) + 1,
                };
                context.ShopItems.Add(item);
            }
            else
            {
                item = await context.ShopItemAsync(draft.Same!.Value, cancellationToken);
            }
            var made = ShopImportWriter.Fill(item, draft, adding, reader.Today);
            if (draft.Supplier is { } supplier)
            {
                item.ShopSupplierId = await SupplierAsync(supplier, cancellationToken) ?? item.ShopSupplierId;
            }
            if (draft.Category is { } category)
            {
                item.ShopCategoryId = await CategoryAsync(category, cancellationToken) ?? item.ShopCategoryId;
            }
            if (adding && options.OnSite && draft.OnSite != false && ShopBulk.Blocker(item) == null)
            {
                item.Status = ShopItemStatuses.Active;
            }
            if (draft.Photos.Count > 0 && (adding || !await context.ShopItemPhotos.AnyAsync(l => l.ShopItemId == item.ShopItemId, cancellationToken)))
            {
                context.ShopImportPhotos.AddRange(draft.Photos.Select((p, i) => new ShopImportPhoto
                {
                    ShopImportPhotoId = Guid.NewGuid(), ShopImportId = import.ShopImportId, ShopItemId = item.ShopItemId, Url = p.Url, Alt = p.Alt, SortOrder = i,
                }));
            }
            var mark = ShopImportWriter.Fingerprint(item);
            foreach (var row in rows)
            {
                (row.State, row.ShopItemId, row.Fingerprint) = (adding ? ShopImportRowStates.Added : ShopImportRowStates.Updated, item.ShopItemId, mark);
            }
            (import.Added, import.Updated, import.StepAt) = (import.Added + (adding ? 1 : 0), import.Updated + (adding ? 0 : 1), reader.Now);

            var counts = adding || options.Stock ? made.SelectMany(m => m.From.Counts.Select(c => (m.Variant.ShopVariantId, c.LocationId, c.Quantity))).ToList() : [];
            if (counts.Count == 0)
            {
                await context.SaveChangesAsync(cancellationToken);
                return;
            }
            item.TracksStock = true;
            if (adding)
            {
                foreach (var (variant, place, quantity) in counts)
                {
                    context.CountNew(variant, place, quantity, ShopStockReasons.Imported, import.By, reader.Now);
                }
                await context.SaveChangesAsync(cancellationToken);
                return;
            }
            if (!context.Database.IsRelational())
            {
                await RecountAsync(counts, import.By, cancellationToken);
                await context.SaveChangesAsync(cancellationToken);
                return;
            }
            // An order taking one of these waits until this is over, so neither change is lost
            var ids = counts.Select(c => c.ShopVariantId).Distinct().ToList();
            await context.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
            {
                await using var transaction = await context.Database.BeginTransactionAsync(cancellationToken);
                await context.ShopStock.Where(s => ids.Contains(s.ShopVariantId)).ExecuteUpdateAsync(set => set.SetProperty(s => s.SetAside, s => s.SetAside), cancellationToken);
                await RecountAsync(counts, import.By, cancellationToken);
                await context.SaveChangesAsync(cancellationToken);
                await transaction.CommitAsync(cancellationToken);
            });
        }

        private async Task RecountAsync(IReadOnlyList<(Guid Variant, Guid Place, int Quantity)> counts, string? by, CancellationToken cancellationToken)
        {
            var ids = counts.Select(c => c.Variant).Distinct().ToList();
            var stock = await context.ShopStock.Where(s => ids.Contains(s.ShopVariantId)).ToListAsync(cancellationToken);
            foreach (var (variant, place, quantity) in counts)
            {
                if (stock.FirstOrDefault(s => s.ShopVariantId == variant && s.BusinessLocationId == place) is not { } row)
                {
                    context.CountNew(variant, place, quantity, ShopStockReasons.Imported, by, reader.Now);
                }
                else if (row.Available != quantity)
                {
                    context.ShopStockMoves.Add(new ShopStockMove
                    {
                        ShopStockMoveId = Guid.NewGuid(), ShopVariantId = variant, BusinessLocationId = place, Quantity = quantity - (row.Available ?? 0), After = quantity,
                        Reason = ShopStockReasons.Imported, By = by, At = reader.Now,
                    });
                    row.Available = quantity;
                }
            }
        }

        /// <summary>A supplier by name, made when there is none and there is room for one</summary>
        private async Task<Guid?> SupplierAsync(string name, CancellationToken cancellationToken)
        {
            var all = await context.ShopSuppliers.Select(s => new { s.ShopSupplierId, s.Name }).ToListAsync(cancellationToken);
            if (all.FirstOrDefault(s => string.Equals(s.Name, name, StringComparison.OrdinalIgnoreCase)) is { } found)
            {
                return found.ShopSupplierId;
            }
            if (all.Count >= ShopSupplier.MaxPerSite)
            {
                return null;
            }
            var made = new ShopSupplier { ShopSupplierId = Guid.NewGuid(), Name = name };
            context.ShopSuppliers.Add(made);
            return made.ShopSupplierId;
        }

        /// <summary>A category by its name, made when there is none and there is room for one</summary>
        private async Task<Guid?> CategoryAsync(string name, CancellationToken cancellationToken)
        {
            var all = await context.ShopCategories.AsNoTracking().Select(c => new { c.ShopCategoryId, c.Name, c.SortOrder }).ToListAsync(cancellationToken);
            if (all.FirstOrDefault(c => string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase)) is { } found)
            {
                return found.ShopCategoryId;
            }
            if (all.Count >= ShopCategory.MaxPerSite)
            {
                return null;
            }
            var made = new ShopCategory
            {
                ShopCategoryId = Guid.NewGuid(), Name = name, SortOrder = all.Select(c => c.SortOrder).DefaultIfEmpty(-1).Max() + 1,
                Slug = await context.UniqueCategorySlugAsync(ShopCatalogs.SlugFrom(name, "category"), cancellationToken),
            };
            context.ShopCategories.Add(made);
            return made.ShopCategoryId;
        }

        // ---- Photos

        private async Task<string> PhotosAsync(ShopImport import, CancellationToken cancellationToken)
        {
            var id = import.ShopImportId;
            var next = await context.ShopImportPhotos.AsNoTracking().Where(p => p.ShopImportId == id && p.State == ShopImportPhotoStates.Waiting)
                .OrderBy(p => p.Tries).ThenBy(p => p.ShopItemId).ThenBy(p => p.SortOrder).Select(p => p.ShopImportPhotoId).Take(PhotosAtOnce).ToListAsync(cancellationToken);
            foreach (var photo in next)
            {
                context.ChangeTracker.Clear();
                await PhotoAsync(photo, cancellationToken);
            }
            context.ChangeTracker.Clear();
            var more = await context.ShopImportPhotos.AnyAsync(p => p.ShopImportId == id && p.State == ShopImportPhotoStates.Waiting, cancellationToken);
            var tracked = await context.ShopImports.FirstAsync(i => i.ShopImportId == id, cancellationToken);
            tracked.StepAt = reader.Now;
            if (!more && tracked.Status == ShopImportStatuses.Photos)
            {
                (tracked.Status, tracked.FinishedAt) = (ShopImportStatuses.Done, reader.Now);
            }
            await context.SaveChangesAsync(cancellationToken);
            if (more)
            {
                await queue.EnqueueAsync(new(Tenant, id), PhotoGap, cancellationToken);
                return $"{next.Count} photos";
            }
            return "Every photo is in";
        }

        private async Task PhotoAsync(Guid id, CancellationToken cancellationToken)
        {
            var wanted = await context.ShopImportPhotos.FirstAsync(p => p.ShopImportPhotoId == id, cancellationToken);
            async Task GiveUpAsync(string reason, bool again = false)
            {
                wanted.Tries++;
                if (!again || wanted.Tries >= PhotoTries)
                {
                    (wanted.State, wanted.Reason) = (ShopImportPhotoStates.Failed, reason);
                }
                await context.SaveChangesAsync(cancellationToken);
            }

            var shown = await context.ShopItemPhotos.Where(l => l.ShopItemId == wanted.ShopItemId).ToListAsync(cancellationToken);
            if (!await context.ShopItems.AnyAsync(i => i.ShopItemId == wanted.ShopItemId, cancellationToken))
            {
                await GiveUpAsync("Its item was deleted.");
                return;
            }
            if (shown.Count >= ShopItem.MaxPhotos)
            {
                await GiveUpAsync($"The item has {ShopItem.MaxPhotos} photos already.");
                return;
            }
            void Link(Guid photo)
            {
                (wanted.State, wanted.PhotoId) = (ShopImportPhotoStates.Added, photo);
                if (shown.All(l => l.PhotoId != photo))
                {
                    context.ShopItemPhotos.Add(new ShopItemPhoto { ShopItemPhotoId = Guid.NewGuid(), ShopItemId = wanted.ShopItemId, PhotoId = photo, SortOrder = shown.Select(l => l.SortOrder).DefaultIfEmpty(-1).Max() + 1 });
                }
            }

            // The same picture for another item of the same file is fetched once
            var have = await context.ShopImportPhotos.AsNoTracking().Where(p => p.ShopImportId == wanted.ShopImportId && p.Url == wanted.Url && p.PhotoId != null).Select(p => p.PhotoId).FirstOrDefaultAsync(cancellationToken);
            if (have is { } same && await context.Photos.AnyAsync(p => p.PhotoId == same, cancellationToken))
            {
                Link(same);
                await context.SaveChangesAsync(cancellationToken);
                return;
            }

            var fetched = await fetcher!.FetchAsync(wanted.Url, cancellationToken);
            if (fetched.Content == null)
            {
                await GiveUpAsync(fetched.Problem ?? "It couldn't be fetched.", fetched.Again);
                return;
            }
            // By what is in the file, whatever its name or the other site says it is
            if (ShopImportPhotos.ExtensionOf(fetched.Content) is not { } extension)
            {
                await GiveUpAsync("What is at that address isn't a photo we can use: JPG, PNG or WebP.");
                return;
            }
            try
            {
                if (quota != null)
                {
                    await quota.EnsureRoomAsync(fetched.Content.Length, cancellationToken);
                }
            }
            catch (ConflictException)
            {
                await GiveUpAsync("Your photo storage is full.");
                return;
            }

            var photo = new Photo
            {
                PhotoId = Guid.NewGuid(), Category = ShopCatalogs.PhotoCategory, Status = PhotoStatus.Uploaded, AltText = wanted.Alt, OriginalFileSize = fetched.Content.Length,
                OriginalFileName = ShopImportPhotos.NameOf(wanted.Url, extension),
                SortOrder = (await context.Photos.Where(p => p.StoryId == null && p.Category == ShopCatalogs.PhotoCategory).MaxAsync(p => (int?)p.SortOrder, cancellationToken) ?? -1) + 1,
            };
            photo.OriginalBlobName = PhotoPaths.Original(Tenant, photo.PhotoId, photo.OriginalFileName);
            context.Photos.Add(photo);
            Link(photo.PhotoId);
            // The record first: the file landing is what starts it being made ready, and that looks for the record
            await context.SaveChangesAsync(cancellationToken);
            try
            {
                await storage.UploadOriginalAsync(photo.OriginalBlobName, fetched.Content, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "A photo of import {ImportId} of {Tenant} could not be stored", wanted.ShopImportId, Tenant);
                photo.IsDeleted = true;
                context.ShopItemPhotos.RemoveRange(await context.ShopItemPhotos.Where(l => l.PhotoId == photo.PhotoId).ToListAsync(cancellationToken));
                (wanted.State, wanted.PhotoId) = (ShopImportPhotoStates.Waiting, null);
                await GiveUpAsync("It couldn't be stored.", again: true);
            }
        }

        /// <summary>After an undo: the files of the photos it fetched, which nothing shows any more</summary>
        private async Task<string> RemoveFilesAsync(ShopImport import, CancellationToken cancellationToken)
        {
            var some = await context.ShopImportPhotos.Where(p => p.ShopImportId == import.ShopImportId && p.PhotoId != null).Take(ItemsAtOnce).ToListAsync(cancellationToken);
            var ids = some.Select(p => p.PhotoId!.Value).Distinct().ToList();
            var kept = (await context.Photos.Where(p => ids.Contains(p.PhotoId)).Select(p => p.PhotoId).ToListAsync(cancellationToken)).ToHashSet();
            var gone = await context.Photos.IgnoreQueryFilters([Extensions.SoftDeleteFilter]).AsNoTracking().Where(p => p.IsDeleted && ids.Contains(p.PhotoId)).ToListAsync(cancellationToken);
            await storage.DeletePhotoFilesAsync(gone.Where(p => !kept.Contains(p.PhotoId)), Tenant, cancellationToken);
            some.ForEach(p => p.PhotoId = null);
            await context.SaveChangesAsync(cancellationToken);
            if (some.Count == ItemsAtOnce)
            {
                await queue.EnqueueAsync(new(Tenant, import.ShopImportId), cancellationToken: cancellationToken);
            }
            return $"Removed the files of {gone.Count} photos";
        }

        // ---- Tidying

        public async Task TidyAsync(CancellationToken cancellationToken)
        {
            var now = reader.Now;
            var (old, left) = (now.AddDays(-ShopImport.KeepRowsDays), now.AddDays(-2));
            foreach (var import in await context.ShopImports.Where(i => i.Status == ShopImportStatuses.Checking && i.CreatedAt < left).ToListAsync(cancellationToken))
            {
                import.Status = ShopImportStatuses.Dropped;
                await context.RemoveImportRowsAsync(import.ShopImportId, cancellationToken);
            }
            var done = await context.ShopImports.AsNoTracking().Where(i => i.CreatedAt < old && !ShopImportStatuses.Busy.Contains(i.Status)
                && context.ShopImportRows.Any(r => r.ShopImportId == i.ShopImportId)).Select(i => i.ShopImportId).ToListAsync(cancellationToken);
            foreach (var id in done)
            {
                await context.RemoveImportRowsAsync(id, cancellationToken);
            }
            await context.SaveChangesAsync(cancellationToken);
            await context.CloseOldCountsAsync(now, cancellationToken);

            var stopped = now - GetShopImportQueryHandler.Stopped;
            foreach (var id in await context.ShopImports.AsNoTracking().Where(i => ShopImportStatuses.Busy.Contains(i.Status) && i.StepAt < stopped).Select(i => i.ShopImportId).ToListAsync(cancellationToken))
            {
                await queue.EnqueueAsync(new(Tenant, id), cancellationToken: cancellationToken);
            }
        }
    }

    public static class ShopImportPhotos
    {
        /// <summary>What kind of picture a file is, by how it begins; null for one that isn't</summary>
        public static string? ExtensionOf(byte[] file) =>
            file.AsSpan().StartsWith((ReadOnlySpan<byte>)[0xFF, 0xD8, 0xFF]) ? ".jpg"
            : file.AsSpan().StartsWith((ReadOnlySpan<byte>)[0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]) ? ".png"
            : file.Length > 12 && file.AsSpan().StartsWith("RIFF"u8) && file.AsSpan(8).StartsWith("WEBP"u8) ? ".webp"
            : null;

        /// <summary>A name for it in the library: the last part of its address, with the ending it should have</summary>
        public static string NameOf(string url, string extension)
        {
            var last = Uri.TryCreate(url, UriKind.Absolute, out var uri) ? Path.GetFileNameWithoutExtension(Uri.UnescapeDataString(uri.AbsolutePath)) : string.Empty;
            var name = new string([.. last.Where(c => char.IsLetterOrDigit(c) || c is '-' or '_' or ' ')]).Trim();
            return $"{(name.Length == 0 ? "photo" : name.Length > 100 ? name[..100] : name)}{extension}";
        }
    }
}
