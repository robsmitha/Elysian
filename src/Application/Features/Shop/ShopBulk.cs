using Elysian.Application.Exceptions;
using Elysian.Domain.Data;
using Elysian.Domain.Security;
using Elysian.Infrastructure.Context;
using FluentValidation;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace Elysian.Application.Features.Shop
{
    /// <summary>What can be done to many items at once</summary>
    public static class ShopBulkActions
    {
        public const string Show = "show";
        public const string Hide = "hide";
        public const string SoldOut = "sold-out";
        public const string OnSale = "back-on-sale";
        public const string Price = "price";
        public const string Category = "category";
        public const string Pickup = "pickup";
        public const string Delivery = "delivery";
        public const string Shipping = "shipping";
        public const string Tax = "tax";
        public const string Supplier = "supplier";
        public const string Delete = "delete";

        public static readonly IReadOnlyList<string> All = [Show, Hide, SoldOut, OnSale, Price, Category, Pickup, Delivery, Shipping, Tax, Supplier, Delete];
    }

    /// <summary>How many prices change at once</summary>
    public static class ShopPriceChanges
    {
        /// <summary>By a share of each price, in hundredths of a percent: -1000 is ten percent less</summary>
        public const string Percent = "percent";

        /// <summary>By the same amount each, in cents: 50 is fifty cents more</summary>
        public const string Amount = "amount";

        /// <summary>To one price, in cents</summary>
        public const string Set = "set";

        public static readonly IReadOnlyList<string> All = [Percent, Amount, Set];
    }

    /// <summary>An item an action left alone, and why, in words for the owner</summary>
    public sealed record ShopBulkSkipped(Guid Id, string Name, string Reason);

    /// <param name="Label">Which combination, for one with a price of its own; empty for the item's price</param>
    public sealed record ShopBulkPrice(Guid Id, string Name, string Label, long FromCents, long ToCents);

    /// <summary>What a combination was before an action</summary>
    public sealed record ShopVariantWas(Guid Id, long? PriceCents, bool SoldOut);

    /// <summary>
    /// What an item was before an action, for putting it back. The page keeps these and sends them back; they
    /// are checked like anything else that is typed.
    /// </summary>
    /// <param name="ChangedAt">When the action changed it: an item changed again since is left alone</param>
    /// <param name="PhotoIds">For one that was deleted: the photos it showed, in order</param>
    public sealed record ShopItemWas(Guid Id, DateTimeOffset ChangedAt, string Status, Guid? CategoryId, long PriceCents, bool Taxable, bool Pickup, bool Delivery,
        bool Shipping, IReadOnlyList<ShopVariantWas> Variants, bool Deleted = false, IReadOnlyList<Guid>? PhotoIds = null, Guid? SupplierId = null);

    /// <param name="Changed">How many items changed, or would</param>
    /// <param name="Prices">For a change of price: the first of them, old and new</param>
    /// <param name="PricesTotal">How many prices change in all</param>
    /// <param name="Undo">What each changed item was; empty for a look ahead</param>
    /// <param name="Catalog">The catalogue as it now stands; null for a look ahead</param>
    public sealed record ShopBulkResult(int Changed, IReadOnlyList<ShopBulkSkipped> Skipped, IReadOnlyList<ShopBulkPrice> Prices, int PricesTotal,
        IReadOnlyList<ShopItemWas> Undo, ShopCatalogModel? Catalog);

    public static class ShopBulk
    {
        /// <summary>The most prices a look ahead lists: enough to see it is right, and a small answer</summary>
        public const int MaxPricesShown = 100;

        public const string NoPriceYet = "It has no price yet, so there is nothing to change.";
        public const string BelowNothing = "That would take its price below nothing.";
        public const string TooMuch = "That would take its price over $100,000.";
        public const string ServiceHasNoWay = "It is a service, so it isn't handed over.";
        public const string ChangedSince = "It has been changed since.";
        public const string Gone = "It isn't here any more.";

        /// <summary>Why an item can't be on the site as it is; null when it can</summary>
        public static string? Blocker(ShopItem item)
        {
            var offered = item.Offered();
            return offered.Count == 0 ? ShopCatalogs.AllHidden : offered.All(v => v.Price(item) == 0) ? ShopCatalogs.NeedsPrice : null;
        }

        public static ShopItemWas Was(ShopItem item, bool deleting, IReadOnlyList<Guid>? photoIds) =>
            new(item.ShopItemId, default, item.Status, item.ShopCategoryId, item.PriceCents, item.Taxable, item.Pickup, item.Delivery, item.Shipping,
                [.. item.Variants.Where(v => !v.IsDeleted).Select(v => new ShopVariantWas(v.ShopVariantId, v.PriceCents, v.IsSoldOut))], deleting, deleting ? photoIds ?? [] : null, item.ShopSupplierId);

        /// <summary>What a price becomes. One that is nothing stays nothing, unless every price is being set.</summary>
        public static long Changed(long cents, string how, long by) => how switch
        {
            ShopPriceChanges.Set => by,
            _ when cents == 0 => 0,
            ShopPriceChanges.Amount => cents + by,
            _ => (long)Math.Round(cents * (10_000m + by) / 10_000m, MidpointRounding.AwayFromZero),
        };

        /// <summary>
        /// Changes an item's prices, its combinations' own with it. Answers with why not, having changed
        /// nothing, or with each price that changed.
        /// </summary>
        public static (string? Problem, IReadOnlyList<ShopBulkPrice> Prices) Reprice(ShopItem item, string how, long by)
        {
            var groups = ShopOptions.Read(item.OptionsJson);
            var variants = item.Variants.Where(v => !v.IsDeleted).OrderBy(v => v.SortOrder).ToList();
            if (how != ShopPriceChanges.Set && item.PriceCents == 0 && variants.All(v => (v.PriceCents ?? 0) == 0))
            {
                return (NoPriceYet, []);
            }
            var price = Changed(item.PriceCents, how, by);
            // Set to one price, every combination costs that: none has a price of its own any more
            var own = variants.ToDictionary(v => v.ShopVariantId, v => how == ShopPriceChanges.Set || v.PriceCents == null ? (long?)null : Changed(v.PriceCents.Value, how, by));
            var all = own.Values.OfType<long>().Append(price).ToList();
            if (all.Any(p => p < 0))
            {
                return (BelowNothing, []);
            }
            if (all.Any(p => p > ShopItem.MaxPriceCents))
            {
                return (TooMuch, []);
            }
            if (item.Status == ShopItemStatuses.Active && item.Offered().All(v => (own[v.ShopVariantId] ?? price) == 0))
            {
                return (ShopCatalogs.NeedsPrice, []);
            }
            var least = item.Offered().Select(v => own[v.ShopVariantId] ?? price).DefaultIfEmpty(price).Min();
            if (item.Kind == ShopItemKinds.Service && item.DepositCents is { } deposit && least > 0 && deposit >= least)
            {
                return ("Its deposit would be as much as it costs.", []);
            }

            var changed = new List<ShopBulkPrice>();
            if (price != item.PriceCents)
            {
                changed.Add(new(item.ShopItemId, item.Name, string.Empty, item.PriceCents, price));
                item.PriceCents = price;
            }
            foreach (var variant in variants.Where(v => v.PriceCents != null))
            {
                var to = own[variant.ShopVariantId];
                if ((to ?? price) != variant.PriceCents)
                {
                    changed.Add(new(item.ShopItemId, item.Name, ShopOptions.Label(groups, variant.Key), variant.PriceCents!.Value, to ?? price));
                }
                variant.PriceCents = to;
            }
            return (null, changed);
        }
    }

    /// <summary>
    /// Does one thing to many items, together: each is changed or left alone with a reason, all in one save
    /// and one publish. The answer carries what each was, for <see cref="UndoShopItemsCommand"/>.
    /// </summary>
    /// <param name="Action">One of <see cref="ShopBulkActions"/></param>
    /// <param name="On">For pickup, delivery, shipping and tax: on or off</param>
    /// <param name="CategoryId">For moving to a category; left out, they are put under none</param>
    /// <param name="PriceHow">For a change of price: one of <see cref="ShopPriceChanges"/></param>
    /// <param name="SupplierId">For who they are bought from; left out, nobody in particular</param>
    /// <param name="Preview">Say what would happen and change nothing</param>
    [Authorize(Policy = PolicyNames.ProductWrite)]
    public record BulkShopItemsCommand(IReadOnlyList<Guid>? Ids, string? Action, bool On = false, Guid? CategoryId = null, string? PriceHow = null, long PriceBy = 0,
        bool Preview = false, Guid? SupplierId = null) : IRequest<ShopBulkResult>;

    public class BulkShopItemsCommandValidator : AbstractValidator<BulkShopItemsCommand>
    {
        public BulkShopItemsCommandValidator()
        {
            RuleFor(v => v.Ids).Must(ids => ids is { Count: > 0 and <= ShopItem.MaxPerSite }).WithMessage($"Choose between 1 and {ShopItem.MaxPerSite} items.");
            RuleFor(v => v.Action).Must(a => ShopBulkActions.All.Contains(a)).WithMessage("Choose what to do.");
            When(v => v.Action == ShopBulkActions.Price, () =>
            {
                RuleFor(v => v.PriceHow).Must(h => ShopPriceChanges.All.Contains(h)).WithMessage("Choose how the price changes.");
                RuleFor(v => v.PriceBy)
                    .Must((v, by) => v.PriceHow != ShopPriceChanges.Percent || by is >= -10_000 and <= 100_000).WithMessage("A percent is from 100 less to 1,000 more.")
                    .Must((v, by) => v.PriceHow != ShopPriceChanges.Amount || Math.Abs(by) <= ShopItem.MaxPriceCents)
                    .WithMessage($"An amount is {ShopMoney.Format(ShopItem.MaxPriceCents)} or less.")
                    .Must((v, by) => v.PriceHow != ShopPriceChanges.Set || by is >= 0 and <= ShopItem.MaxPriceCents)
                    .WithMessage($"A price is between nothing and {ShopMoney.Format(ShopItem.MaxPriceCents)}.");
            });
        }
    }

    public class BulkShopItemsCommandHandler(ElysianContext context, ShopCatalogReader reader) : IRequestHandler<BulkShopItemsCommand, ShopBulkResult>
    {
        public async Task<ShopBulkResult> Handle(BulkShopItemsCommand request, CancellationToken cancellationToken)
        {
            if (request.Action == ShopBulkActions.Category && request.CategoryId is { } categoryId
                && !await context.ShopCategories.AnyAsync(c => c.ShopCategoryId == categoryId, cancellationToken))
            {
                throw new ConflictException(ShopCatalogs.NoSuchCategory);
            }
            if (request.Action == ShopBulkActions.Supplier && request.SupplierId is { } supplierId
                && !await context.ShopSuppliers.AnyAsync(s => s.ShopSupplierId == supplierId, cancellationToken))
            {
                throw new ConflictException(ShopSuppliers.NotFound);
            }
            var ids = request.Ids!.Distinct().ToList();
            // Only this site's: another's are simply not found, and one deleted meanwhile is not worth a word
            var items = await context.ShopItems.Include(i => i.Variants).Where(i => ids.Contains(i.ShopItemId))
                .OrderBy(i => i.SortOrder).ThenBy(i => i.Name).ThenBy(i => i.ShopItemId).ToListAsync(cancellationToken);
            var deleting = request.Action == ShopBulkActions.Delete;
            var photos = deleting ? await context.ShopItemPhotos.Where(l => ids.Contains(l.ShopItemId)).OrderBy(l => l.SortOrder).ToListAsync(cancellationToken) : [];
            var photosOf = photos.ToLookup(l => l.ShopItemId, l => l.PhotoId);

            var skipped = new List<ShopBulkSkipped>();
            var prices = new List<ShopBulkPrice>();
            var changed = new List<(ShopItem Item, ShopItemWas Was)>();
            foreach (var item in items)
            {
                var was = ShopBulk.Was(item, deleting, [.. photosOf[item.ShopItemId]]);
                var (did, problem) = Apply(item, request, prices);
                if (problem != null)
                {
                    skipped.Add(new(item.ShopItemId, item.Name, problem));
                }
                else if (did)
                {
                    changed.Add((item, was));
                }
            }

            var shownPrices = prices.Take(ShopBulk.MaxPricesShown).ToList();
            if (request.Preview)
            {
                // Nothing worked out here is ever saved, whatever this context is used for next
                context.ChangeTracker.Clear();
                return new(changed.Count, skipped, shownPrices, prices.Count, [], null);
            }
            if (changed.Count == 0)
            {
                return new(0, skipped, shownPrices, prices.Count, [], await reader.CatalogAsync(null, cancellationToken));
            }

            var now = DateTimeOffset.UtcNow;
            foreach (var (item, _) in changed)
            {
                // So the list shows it as changed even when only a combination was, and an undo knows it is as it was left
                item.ModifiedAt = now;
            }
            context.ShopItemPhotos.RemoveRange(photos.Where(l => changed.Any(c => c.Item.ShopItemId == l.ShopItemId)));
            await context.SaveChangesAsync(cancellationToken);

            // Who a thing is bought from is nothing the site shows
            var onSite = await reader.PublishAsync(request.Action != ShopBulkActions.Supplier && changed.Any(c => c.Was.Status == ShopItemStatuses.Active || c.Item.Status == ShopItemStatuses.Active), cancellationToken);
            // Read after the publish, which notes on each item what the edge was given
            return new(changed.Count, skipped, shownPrices, prices.Count, [.. changed.Select(c => c.Was with { ChangedAt = c.Item.ModifiedAt })],
                await reader.CatalogAsync(onSite, cancellationToken));
        }

        /// <summary>Changes one item. Whether anything changed, or why it was left alone.</summary>
        private static (bool Did, string? Problem) Apply(ShopItem item, BulkShopItemsCommand request, List<ShopBulkPrice> prices)
        {
            var variants = item.Variants.Where(v => !v.IsDeleted).ToList();
            switch (request.Action)
            {
                case ShopBulkActions.Show:
                    if (item.Status == ShopItemStatuses.Active)
                    {
                        return (false, null);
                    }
                    if (ShopBulk.Blocker(item) is { } blocker)
                    {
                        return (false, blocker);
                    }
                    item.Status = ShopItemStatuses.Active;
                    return (true, null);

                case ShopBulkActions.Hide:
                    var shown = item.Status == ShopItemStatuses.Active;
                    item.Status = ShopItemStatuses.Hidden;
                    return (shown, null);

                case ShopBulkActions.SoldOut or ShopBulkActions.OnSale:
                    var soldOut = request.Action == ShopBulkActions.SoldOut;
                    var differ = variants.Where(v => v.IsSoldOut != soldOut).ToList();
                    differ.ForEach(v => v.IsSoldOut = soldOut);
                    return (differ.Count > 0, null);

                case ShopBulkActions.Price:
                    var before = variants.Select(v => v.PriceCents).ToList();
                    var (problem, changed) = ShopBulk.Reprice(item, request.PriceHow!, request.PriceBy);
                    prices.AddRange(changed);
                    return (changed.Count > 0 || !before.SequenceEqual(variants.Select(v => v.PriceCents)), problem);

                case ShopBulkActions.Category:
                    var moved = item.ShopCategoryId != request.CategoryId;
                    item.ShopCategoryId = request.CategoryId;
                    return (moved, null);

                case ShopBulkActions.Supplier:
                    if (item.Kind == ShopItemKinds.Service)
                    {
                        return (false, "It is a service, so nobody supplies it.");
                    }
                    var other = item.ShopSupplierId != request.SupplierId;
                    item.ShopSupplierId = request.SupplierId;
                    return (other, null);

                case ShopBulkActions.Tax:
                    var taxed = item.Taxable != request.On;
                    item.Taxable = request.On;
                    return (taxed, null);

                case ShopBulkActions.Pickup or ShopBulkActions.Delivery or ShopBulkActions.Shipping:
                    if (item.Kind == ShopItemKinds.Service)
                    {
                        return (false, ShopBulk.ServiceHasNoWay);
                    }
                    var (pickup, delivery, shipping) = request.Action switch
                    {
                        ShopBulkActions.Pickup => (request.On, item.Delivery, item.Shipping),
                        ShopBulkActions.Delivery => (item.Pickup, request.On, item.Shipping),
                        _ => (item.Pickup, item.Delivery, request.On),
                    };
                    if (!(pickup || delivery || shipping))
                    {
                        return (false, ShopCatalogs.NeedsWay);
                    }
                    var differs = (pickup, delivery, shipping) != (item.Pickup, item.Delivery, item.Shipping);
                    (item.Pickup, item.Delivery, item.Shipping) = (pickup, delivery, shipping);
                    return (differs, null);

                case ShopBulkActions.Delete:
                    item.IsDeleted = true;
                    variants.ForEach(v => v.IsDeleted = true);
                    return (true, null);

                default:
                    return (false, null);
            }
        }
    }

    /// <summary>
    /// Puts items back as they were before an action, the deleted ones too. One that somebody has changed
    /// since is left as it is and named.
    /// </summary>
    [Authorize(Policy = PolicyNames.ProductWrite)]
    public record UndoShopItemsCommand(IReadOnlyList<ShopItemWas>? Items) : IRequest<ShopBulkResult>;

    public class UndoShopItemsCommandValidator : AbstractValidator<UndoShopItemsCommand>
    {
        private static bool Priced(long? cents) => cents is null or (>= 0 and <= ShopItem.MaxPriceCents);

        public UndoShopItemsCommandValidator()
        {
            RuleFor(v => v.Items)
                .Must(items => items is { Count: > 0 and <= ShopItem.MaxPerSite } && items.Select(i => i.Id).Distinct().Count() == items.Count
                    && items.All(i => ShopItemStatuses.All.Contains(i.Status) && Priced(i.PriceCents) && i.Variants != null && i.Variants.All(v => Priced(v.PriceCents))
                        && (i.PhotoIds?.Count ?? 0) <= ShopItem.MaxPhotos))
                .WithMessage("That can't be undone any more.");
        }
    }

    public class UndoShopItemsCommandHandler(ElysianContext context, ShopCatalogReader reader) : IRequestHandler<UndoShopItemsCommand, ShopBulkResult>
    {
        public async Task<ShopBulkResult> Handle(UndoShopItemsCommand request, CancellationToken cancellationToken)
        {
            var wanted = request.Items!;
            var ids = wanted.Select(i => i.Id).ToList();
            // Deleted ones too, and only this site's: naming the one filter leaves the tenant's in place
            var items = (await context.ShopItems.IgnoreQueryFilters([Extensions.SoftDeleteFilter]).Where(i => ids.Contains(i.ShopItemId)).ToListAsync(cancellationToken))
                .ToDictionary(i => i.ShopItemId);
            var variants = (await context.ShopVariants.IgnoreQueryFilters([Extensions.SoftDeleteFilter]).Where(v => ids.Contains(v.ShopItemId)).ToListAsync(cancellationToken))
                .ToLookup(v => v.ShopItemId);
            var categories = (await context.ShopCategories.Select(c => c.ShopCategoryId).ToListAsync(cancellationToken)).ToHashSet();
            var suppliers = (await context.ShopSuppliers.Select(s => s.ShopSupplierId).ToListAsync(cancellationToken)).ToHashSet();
            var photoIds = wanted.SelectMany(i => i.PhotoIds ?? []).Distinct().ToList();
            var library = (await context.Photos.Where(p => photoIds.Contains(p.PhotoId)).Select(p => p.PhotoId).ToListAsync(cancellationToken)).ToHashSet();
            var room = ShopItem.MaxPerSite - await context.ShopItems.CountAsync(cancellationToken);
            var taken = wanted.Any(i => i.Deleted) ? (await context.ShopItems.Select(i => i.Slug).ToListAsync(cancellationToken)).ToHashSet() : [];

            var skipped = new List<ShopBulkSkipped>();
            var restored = new List<ShopItem>();
            var shown = false;
            foreach (var was in wanted)
            {
                if (!items.TryGetValue(was.Id, out var item) || item.IsDeleted != was.Deleted)
                {
                    skipped.Add(new(was.Id, item?.Name ?? "An item", item == null || item.IsDeleted ? ShopBulk.Gone : ShopBulk.ChangedSince));
                    continue;
                }
                if (item.ModifiedAt != was.ChangedAt)
                {
                    skipped.Add(new(was.Id, item.Name, ShopBulk.ChangedSince));
                    continue;
                }
                if (was.Deleted && room-- <= 0)
                {
                    skipped.Add(new(was.Id, item.Name, ShopCatalogs.TooManyItems));
                    continue;
                }

                shown |= item.Status == ShopItemStatuses.Active && !item.IsDeleted;
                var mine = variants[was.Id].ToDictionary(v => v.ShopVariantId);
                foreach (var variant in was.Variants)
                {
                    if (mine.TryGetValue(variant.Id, out var row) && (was.Deleted || !row.IsDeleted))
                    {
                        (row.PriceCents, row.IsSoldOut, row.IsDeleted) = (variant.PriceCents, variant.SoldOut, false);
                    }
                }
                if (was.Deleted)
                {
                    item.IsDeleted = false;
                    // Something else may have been given its address meanwhile
                    item.Slug = ShopCatalogs.Unique(item.Slug, taken);
                    taken.Add(item.Slug);
                    context.ShopItemPhotos.AddRange((was.PhotoIds ?? []).Distinct().Where(library.Contains)
                        .Select((id, i) => new ShopItemPhoto { ShopItemPhotoId = Guid.NewGuid(), ShopItemId = item.ShopItemId, PhotoId = id, SortOrder = i }));
                }
                item.PriceCents = was.PriceCents;
                item.Taxable = was.Taxable;
                // Its category may have been deleted meanwhile
                item.ShopCategoryId = was.CategoryId is { } category && categories.Contains(category) ? category : null;
                item.ShopSupplierId = was.SupplierId is { } supplier && suppliers.Contains(supplier) ? supplier : null;
                if (item.Kind != ShopItemKinds.Service && (was.Pickup || was.Delivery || was.Shipping))
                {
                    (item.Pickup, item.Delivery, item.Shipping) = (was.Pickup, was.Delivery, was.Shipping);
                }
                // What came back with it is on it already: EF joins each combination to its item
                item.Status = was.Status == ShopItemStatuses.Active && ShopBulk.Blocker(item) == null ? ShopItemStatuses.Active : ShopItemStatuses.Hidden;
                shown |= item.Status == ShopItemStatuses.Active;
                item.ModifiedAt = DateTimeOffset.UtcNow;
                restored.Add(item);
            }
            if (restored.Count > 0)
            {
                await context.SaveChangesAsync(cancellationToken);
            }
            return new(restored.Count, skipped, [], 0, [], await reader.CatalogAsync(await reader.PublishAsync(shown, cancellationToken), cancellationToken));
        }
    }
}
