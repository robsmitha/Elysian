using Elysian.Application.Exceptions;
using Elysian.Application.Features.Photos.Models;
using Elysian.Application.Features.Sites;
using Elysian.Application.Features.Stays;
using Elysian.Application.Features.Testimonials;
using Elysian.Application.Interfaces;
using Elysian.Domain.Data;
using Elysian.Domain.Security;
using Elysian.Infrastructure.Context;
using Finbuckle.MultiTenant.Abstractions;
using FluentValidation;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace Elysian.Application.Features.Shop
{
    /// <summary>
    /// What the catalogue's requests share: reading the catalogue and an item back as the admin app shows
    /// them, and putting a change on the live site
    /// </summary>
    public class ShopCatalogReader(ElysianContext context, IPhotoStorage photoStorage,
        IMultiTenantContextAccessor<ElysianTenantInfo> multiTenantContextAccessor, SiteExtrasPublisher? publisher = null,
        Samples.SampleEdge? samples = null, ITenantModuleService? modules = null, TimeProvider? clock = null)
    {
        /// <summary>Whether the site books services at all: it has the module for them</summary>
        public async Task<bool> ServesAsync(CancellationToken cancellationToken) =>
            modules == null || await modules.IsEnabledAsync(Domain.Platforms.ModuleNames.Services, cancellationToken);

        private string TenantIdentifier => multiTenantContextAccessor.MultiTenantContext.TenantInfo!.Identifier!;

        public async Task<bool> IsCurrentAsync(CancellationToken cancellationToken) =>
            publisher == null || await publisher.IsCurrentAsync(cancellationToken);

        /// <summary>
        /// Puts what was just saved on the live site, when it changes what visitors see. A site that has never
        /// been published shows nothing new until it is: that is "not on the site yet", and not an error.
        /// </summary>
        /// <param name="shown">Whether the change touched something that is, or was, on the site</param>
        public async Task<bool?> PublishAsync(bool shown, CancellationToken cancellationToken)
        {
            if (!shown || publisher == null)
            {
                return null;
            }
            var onSite = await publisher.PublishAsync(cancellationToken);
            // A shop that began with made-up items shows them only while it has none of its own on the site,
            // and that may just have changed. (Before its first publish the publisher has seen to it already.)
            if (onSite && samples != null)
            {
                await samples.RefreshQuietlyAsync(cancellationToken);
            }
            return onSite;
        }

        /// <summary>Each item's photos that are still in the library, in the item's own order</summary>
        public async Task<ILookup<Guid, StayPhotoModel>> PhotosAsync(IReadOnlyCollection<Guid> itemIds, CancellationToken cancellationToken)
        {
            var links = await context.ShopItemPhotos.AsNoTracking()
                .Where(l => itemIds.Contains(l.ShopItemId))
                .OrderBy(l => l.SortOrder)
                .Select(l => new { l.ShopItemId, l.PhotoId })
                .ToListAsync(cancellationToken);
            var photoIds = links.Select(l => l.PhotoId).Distinct().ToList();
            // Only this site's photos: the tenant filter leaves out everyone else's
            var photos = (await context.Photos.AsNoTracking().Where(p => photoIds.Contains(p.PhotoId)).ToListAsync(cancellationToken))
                .ToDictionary(p => p.PhotoId, p => new StayPhotoModel(p.PhotoId, p.AltText, p.Width, p.Height, p.SrcBase(photoStorage, TenantIdentifier),
                    [.. p.VariantWidths.Order()], p.Status.ToString(), p.Placeholder));
            return links.Where(l => photos.ContainsKey(l.PhotoId)).ToLookup(l => l.ShopItemId, l => photos[l.PhotoId]);
        }

        public async Task<IReadOnlyList<ShopCategoryModel>> CategoriesAsync(CancellationToken cancellationToken)
        {
            var counts = (await context.ShopItems.AsNoTracking().Where(i => i.ShopCategoryId != null)
                    .GroupBy(i => i.ShopCategoryId!.Value).Select(g => new { Id = g.Key, Count = g.Count() }).ToListAsync(cancellationToken))
                .ToDictionary(c => c.Id, c => c.Count);
            return [.. (await context.ShopCategories.AsNoTracking()
                    .OrderBy(c => c.SortOrder).ThenBy(c => c.Name).ThenBy(c => c.ShopCategoryId).ToListAsync(cancellationToken))
                .Select(c => new ShopCategoryModel(c.ShopCategoryId, c.Slug, c.Name, c.Description, c.IsHidden, counts.GetValueOrDefault(c.ShopCategoryId)))];
        }

        /// <param name="onSite">What is already known about the live site; left out, it is looked at</param>
        public async Task<ShopCatalogModel> CatalogAsync(bool? onSite, CancellationToken cancellationToken)
        {
            var items = await context.ShopItems.AsNoTracking().Include(i => i.Variants)
                .OrderBy(i => i.SortOrder).ThenBy(i => i.Name).ThenBy(i => i.ShopItemId)
                .ToListAsync(cancellationToken);
            var photos = await PhotosAsync([.. items.Select(i => i.ShopItemId)], cancellationToken);
            var low = items.Any(i => i.TracksStock) ? await context.LowItemsAsync(cancellationToken) : [];
            return new ShopCatalogModel(await CategoriesAsync(cancellationToken), [.. items.Select(i => i.ToSummary(photos[i.ShopItemId], low.Contains(i.ShopItemId)))],
                onSite ?? await IsCurrentAsync(cancellationToken), await context.PrimaryUrlAsync(cancellationToken), ShopCatalogs.Limits)
            {
                Services = await ServesAsync(cancellationToken),
                Locations = await context.ShopLocationNamesAsync(cancellationToken),
            };
        }

        private async Task<ShopItemWhenOutModel> RunningOutAsync(ShopItem item, CancellationToken cancellationToken)
        {
            ShopItemWaiting? waiting = null;
            var orders = await context.WaitingFor(item.ShopItemId).CountAsync(cancellationToken);
            if (orders > 0)
            {
                // Only a day still to come is one to tell anybody
                var day = item.WhenOut == ShopWhenOut.Preorder && item.AvailableOn > await context.ShopTodayAsync(clock ?? TimeProvider.System, cancellationToken) ? item.AvailableOn : null;
                waiting = new ShopItemWaiting(orders, day is { } moved ? await context.PromisedAnotherDay(item.ShopItemId, moved).CountAsync(cancellationToken) : 0);
            }
            return new ShopItemWhenOutModel(item.WhenOut, item.LeadDays, item.AvailableOn, item.MostPastZero, item.LowStockAt,
                (await context.ShopSettingAsync(cancellationToken)).LowStockAt, waiting);
        }

        /// <param name="onSite">What is already known about the live site; left out, it is looked at</param>
        public async Task<ShopItemModel> ModelAsync(ShopItem item, bool? onSite, CancellationToken cancellationToken)
        {
            var photos = await PhotosAsync([item.ShopItemId], cancellationToken);
            var groups = ShopOptions.Read(item.OptionsJson);
            return new ShopItemModel(item.ShopItemId, item.Slug, item.Name, item.Summary, item.Description, item.ShopCategoryId, item.Kind, item.Status,
                item.PriceCents, item.Taxable, item.TracksStock, item.NoteLabel, item.NoteRequired, item.Pickup, item.Delivery, item.Shipping, item.PrepMinutes,
                item.DurationMinutes, groups,
                [.. item.Variants.Where(v => !v.IsDeleted).OrderBy(v => v.SortOrder).ThenBy(v => v.ShopVariantId).Select(v => v.ToModel(groups))],
                ShopOptions.ReadAddOns(item.AddOnsJson), [.. photos[item.ShopItemId]], item.ModifiedAt,
                onSite ?? await IsCurrentAsync(cancellationToken), await context.PrimaryUrlAsync(cancellationToken),
                await CategoriesAsync(cancellationToken), ShopCatalogs.Limits)
            {
                ServicePlace = item.Kind == ShopItemKinds.Service ? item.ServicePlace ?? ShopServicePlaces.Shop : null,
                DepositCents = item.Kind == ShopItemKinds.Service ? item.DepositCents : null,
                Sale = item.HasSale() ? new ShopItemSaleModel(item.SalePriceCents, item.SaleStartsOn, item.SaleEndsOn, item.SaleOn) : null,
                RunningOut = item.Kind == ShopItemKinds.Service ? null : await RunningOutAsync(item, cancellationToken),
                Locations = await context.ShopLocationNamesAsync(cancellationToken),
                SupplierId = item.ShopSupplierId,
            };
        }
    }

    public static class ShopCatalogRules
    {
        public static void Photos<T>(IRuleBuilderInitial<T, IReadOnlyList<Guid>?> rule) => rule
            .Must(ids => (ids?.Count ?? 0) <= ShopItem.MaxPhotos).WithMessage($"An item can show up to {ShopItem.MaxPhotos} photos.")
            .Must(ids => ids == null || ids.Distinct().Count() == ids.Count).WithMessage("A photo can only be on an item once.");

        public static void Name<T>(IRuleBuilderInitial<T, string?> rule, string what, int max) => rule
            .Must(t => SiteTestimonials.CleanLine(t) != null).WithMessage($"Give the {what} a name.")
            .Must(t => (SiteTestimonials.CleanLine(t)?.Length ?? 0) <= max).WithMessage($"A name must be {max} characters or fewer.")
            .Must(t => !(t ?? string.Empty).Any(char.IsControl)).WithMessage("A name must be a single line.");

        public static void Slug<T>(IRuleBuilderInitial<T, string?> rule, int max) => rule
            .Must(s => s == null || ShopCatalogs.IsSlug(s.Trim().ToLowerInvariant(), max))
            .WithMessage("An address is lowercase letters, numbers and hyphens, such as sourdough-loaf.");

        public static void Lines<T>(IRuleBuilderInitial<T, string?> rule, string what, int max) => rule
            .Must(t => (StayProperties.CleanText(t)?.Length ?? 0) <= max).WithMessage($"{what} must be {max} characters or fewer.");

        public static void Line<T>(IRuleBuilderInitial<T, string?> rule, string what, int max) => rule
            .Must(t => (SiteTestimonials.CleanLine(t)?.Length ?? 0) <= max).WithMessage($"{what} must be {max} characters or fewer.")
            .Must(t => !(t ?? string.Empty).Any(char.IsControl)).WithMessage($"{what} must be a single line.");

        public static void Price<T>(IRuleBuilderInitial<T, long> rule) => rule
            .Must(p => p >= 0 && p <= ShopItem.MaxPriceCents).WithMessage($"A price is between nothing and {ShopMoney.Format(ShopItem.MaxPriceCents)}.");
    }

    // ---- The catalogue, and its headings

    /// <summary>Every heading and item of the shop, hidden ones too, in the order the site lists them</summary>
    [Authorize(Policy = PolicyNames.ProductRead)]
    public record GetShopCatalogQuery : IRequest<ShopCatalogModel>;

    public class GetShopCatalogQueryHandler(ShopCatalogReader reader) : IRequestHandler<GetShopCatalogQuery, ShopCatalogModel>
    {
        public Task<ShopCatalogModel> Handle(GetShopCatalogQuery request, CancellationToken cancellationToken) => reader.CatalogAsync(null, cancellationToken);
    }

    /// <summary>Adds a heading, or changes one. A new one goes last, and is shown unless <paramref name="Hidden"/>.</summary>
    /// <param name="Id">Left out for a new one</param>
    /// <param name="Slug">The last part of its page's address; left out, it is made from the name (or kept)</param>
    [Authorize(Policy = PolicyNames.ProductWrite)]
    public record SaveShopCategoryCommand(Guid? Id, string? Name, string? Slug, string? Description, bool Hidden = false) : IRequest<ShopCatalogModel>;

    public class SaveShopCategoryCommandValidator : AbstractValidator<SaveShopCategoryCommand>
    {
        public SaveShopCategoryCommandValidator()
        {
            ShopCatalogRules.Name(RuleFor(v => v.Name), "category", ShopCategory.MaxNameLength);
            ShopCatalogRules.Slug(RuleFor(v => v.Slug), ShopCategory.MaxSlugLength);
            ShopCatalogRules.Lines(RuleFor(v => v.Description), "A description", ShopCategory.MaxDescriptionLength);
        }
    }

    public class SaveShopCategoryCommandHandler(ElysianContext context, ShopCatalogReader reader) : IRequestHandler<SaveShopCategoryCommand, ShopCatalogModel>
    {
        public async Task<ShopCatalogModel> Handle(SaveShopCategoryCommand request, CancellationToken cancellationToken)
        {
            var name = SiteTestimonials.CleanLine(request.Name)!;
            var slug = request.Slug?.Trim().ToLowerInvariant();
            ShopCategory category;
            if (request.Id is { } id)
            {
                category = await context.ShopCategoryAsync(id, cancellationToken);
                if (slug != null && slug != category.Slug && await context.ShopCategories.AnyAsync(c => c.Slug == slug && c.ShopCategoryId != id, cancellationToken))
                {
                    throw new ConflictException(ShopCatalogs.SlugTaken);
                }
                category.Slug = slug ?? category.Slug;
            }
            else
            {
                var order = await context.ShopCategories.AsNoTracking().Select(c => (int?)c.SortOrder).ToListAsync(cancellationToken);
                if (order.Count >= ShopCategory.MaxPerSite)
                {
                    throw new ConflictException(ShopCatalogs.TooManyCategories);
                }
                if (slug != null && await context.ShopCategories.AnyAsync(c => c.Slug == slug, cancellationToken))
                {
                    throw new ConflictException(ShopCatalogs.SlugTaken);
                }
                category = new ShopCategory
                {
                    ShopCategoryId = Guid.NewGuid(),
                    Slug = slug ?? await context.UniqueCategorySlugAsync(ShopCatalogs.SlugFrom(name, "category"), cancellationToken),
                    SortOrder = (order.Max() ?? -1) + 1,
                };
                context.ShopCategories.Add(category);
            }
            category.Name = name;
            category.Description = StayProperties.CleanText(request.Description);
            category.IsHidden = request.Hidden;
            await context.SaveChangesAsync(cancellationToken);

            return await reader.CatalogAsync(await reader.PublishAsync(true, cancellationToken), cancellationToken);
        }
    }

    /// <summary>Puts the headings in the order given. One that isn't named keeps its place after those that are.</summary>
    [Authorize(Policy = PolicyNames.ProductWrite)]
    public record ReorderShopCategoriesCommand(IReadOnlyList<Guid>? Ids) : IRequest<ShopCatalogModel>;

    public class ReorderShopCategoriesCommandHandler(ElysianContext context, ShopCatalogReader reader) : IRequestHandler<ReorderShopCategoriesCommand, ShopCatalogModel>
    {
        public async Task<ShopCatalogModel> Handle(ReorderShopCategoriesCommand request, CancellationToken cancellationToken)
        {
            var wanted = (request.Ids ?? []).Distinct().ToList();
            var categories = await context.ShopCategories.OrderBy(c => c.SortOrder).ThenBy(c => c.Name).ToListAsync(cancellationToken);
            var ordered = wanted.Select(id => categories.FirstOrDefault(c => c.ShopCategoryId == id)).Where(c => c != null)
                .Concat(categories.Where(c => !wanted.Contains(c.ShopCategoryId))).ToList();
            for (var i = 0; i < ordered.Count; i++)
            {
                ordered[i]!.SortOrder = i;
            }
            await context.SaveChangesAsync(cancellationToken);

            return await reader.CatalogAsync(await reader.PublishAsync(true, cancellationToken), cancellationToken);
        }
    }

    /// <summary>Removes a heading. Its items are kept, listed under no heading.</summary>
    [Authorize(Policy = PolicyNames.ProductWrite)]
    public record DeleteShopCategoryCommand(Guid Id) : IRequest<ShopCatalogModel>;

    public class DeleteShopCategoryCommandHandler(ElysianContext context, ShopCatalogReader reader) : IRequestHandler<DeleteShopCategoryCommand, ShopCatalogModel>
    {
        public async Task<ShopCatalogModel> Handle(DeleteShopCategoryCommand request, CancellationToken cancellationToken)
        {
            var category = await context.ShopCategoryAsync(request.Id, cancellationToken);
            foreach (var item in await context.ShopItems.Where(i => i.ShopCategoryId == category.ShopCategoryId).ToListAsync(cancellationToken))
            {
                item.ShopCategoryId = null;
            }
            category.IsDeleted = true;
            await context.SaveChangesAsync(cancellationToken);

            return await reader.CatalogAsync(await reader.PublishAsync(true, cancellationToken), cancellationToken);
        }
    }

    // ---- An item

    [Authorize(Policy = PolicyNames.ProductRead)]
    public record GetShopItemQuery(Guid Id) : IRequest<ShopItemModel>;

    public class GetShopItemQueryHandler(ElysianContext context, ShopCatalogReader reader) : IRequestHandler<GetShopItemQuery, ShopItemModel>
    {
        public async Task<ShopItemModel> Handle(GetShopItemQuery request, CancellationToken cancellationToken) =>
            await reader.ModelAsync(await context.ShopItemAsync(request.Id, cancellationToken), null, cancellationToken);
    }

    /// <param name="Quantity">How many are there; an item with a number for any location is counted</param>
    public sealed record ShopNewCount(Guid LocationId, int Quantity);

    /// <summary>
    /// Adds an item, last under its heading, with nothing to choose: everything given is saved together, or
    /// nothing is. It starts hidden unless it is asked for on the site, which needs a price.
    /// </summary>
    /// <param name="Kind">"service" for something booked for a time; left out, something sold</param>
    /// <param name="PhotoIds">Photos already in the site's library, in order</param>
    /// <param name="Counts">How many each location has; left out, the item isn't counted</param>
    [Authorize(Policy = PolicyNames.ProductWrite)]
    public record CreateShopItemCommand(string? Name, Guid? CategoryId = null, long PriceCents = 0, string? Kind = null, string? Description = null,
        IReadOnlyList<Guid>? PhotoIds = null, IReadOnlyList<ShopNewCount>? Counts = null, string? Barcode = null, string? Sku = null, bool OnSite = false) : IRequest<ShopItemModel>;

    public class CreateShopItemCommandValidator : AbstractValidator<CreateShopItemCommand>
    {
        public CreateShopItemCommandValidator()
        {
            ShopCatalogRules.Name(RuleFor(v => v.Name), "item", ShopItem.MaxNameLength);
            ShopCatalogRules.Price(RuleFor(v => v.PriceCents));
            RuleFor(v => v.Kind).Must(k => k is null or ShopItemKinds.Good or ShopItemKinds.Service).WithMessage("Choose something you sell or a service you book.");
            ShopCatalogRules.Lines(RuleFor(v => v.Description), "A description", ShopItem.MaxDescriptionLength);
            ShopCatalogRules.Photos(RuleFor(v => v.PhotoIds));
            RuleFor(v => v.Sku).Must(s => (SiteTestimonials.CleanLine(s)?.Length ?? 0) <= ShopVariant.MaxSkuLength).WithMessage($"A code must be {ShopVariant.MaxSkuLength} characters or fewer.");
            RuleFor(v => v.Barcode).Must(b => ShopBarcodes.Problem(b) == null).WithMessage(v => ShopBarcodes.Problem(v.Barcode)!);
            RuleFor(v => v.Counts)
                .Must(c => (c ?? []).All(x => x.Quantity is >= 0 and <= ShopStock.MaxCount)).WithMessage($"Type a whole number between 0 and {ShopStock.MaxCount:N0}.")
                .Must(c => (c ?? []).Select(x => x.LocationId).Distinct().Count() == (c?.Count ?? 0)).WithMessage("Something is in the list twice.");
        }
    }

    public class CreateShopItemCommandHandler(ElysianContext context, ShopCatalogReader reader, IClaimsPrincipalAccessor? user = null, TimeProvider? timeProvider = null)
        : IRequestHandler<CreateShopItemCommand, ShopItemModel>
    {
        public async Task<ShopItemModel> Handle(CreateShopItemCommand request, CancellationToken cancellationToken)
        {
            if (await context.ShopItems.CountAsync(cancellationToken) >= ShopItem.MaxPerSite)
            {
                throw new ConflictException(ShopCatalogs.TooManyItems);
            }
            // Only this site's headings: the tenant filter leaves out everyone else's
            if (request.CategoryId is { } categoryId && !await context.ShopCategories.AnyAsync(c => c.ShopCategoryId == categoryId, cancellationToken))
            {
                throw new ConflictException(ShopCatalogs.NoSuchCategory);
            }

            var service = request.Kind == ShopItemKinds.Service;
            if (service && !await reader.ServesAsync(cancellationToken))
            {
                throw new ConflictException(ShopCatalogs.NoServices);
            }
            if (request.OnSite && request.PriceCents == 0)
            {
                throw new CustomValidationException([new FluentValidation.Results.ValidationFailure(nameof(request.PriceCents), ShopCatalogs.NeedsPrice)]);
            }
            var photos = request.PhotoIds ?? [];
            if (photos.Count > 0 && await context.Photos.CountAsync(p => photos.Contains(p.PhotoId), cancellationToken) != photos.Count)
            {
                throw new ConflictException(ShopCatalogs.NoSuchPhoto);
            }
            // Nothing of a service is counted: its time is what is held
            var counts = service ? [] : request.Counts ?? [];
            var places = counts.Select(c => c.LocationId).ToList();
            if (await context.BusinessLocations.CountAsync(l => places.Contains(l.BusinessLocationId), cancellationToken) != places.Count)
            {
                throw new ConflictException(ShopCatalogs.NoSuchLocation);
            }

            var name = SiteTestimonials.CleanLine(request.Name)!;
            var last = await context.ShopItems.AsNoTracking().Select(i => (int?)i.SortOrder).MaxAsync(cancellationToken);
            var item = new ShopItem
            {
                ShopItemId = Guid.NewGuid(),
                Name = name,
                Slug = await context.UniqueItemSlugAsync(ShopCatalogs.SlugFrom(name, "item"), cancellationToken),
                ShopCategoryId = request.CategoryId,
                PriceCents = request.PriceCents,
                Description = StayProperties.CleanText(request.Description),
                Status = request.OnSite ? ShopItemStatuses.Active : ShopItemStatuses.Hidden,
                TracksStock = counts.Count > 0,
                SortOrder = (last ?? -1) + 1,
            };
            if (service)
            {
                // An hour at the business's own place, paid in full, until its owner says otherwise
                (item.Kind, item.DurationMinutes, item.ServicePlace) = (ShopItemKinds.Service, 60, ShopServicePlaces.Shop);
                (item.Pickup, item.Delivery, item.Shipping) = (false, false, false);
            }
            item.Reconcile([]);
            var only = item.Variants.Single();
            (only.Sku, only.Barcode) = (SiteTestimonials.CleanLine(request.Sku), ShopBarcodes.Clean(request.Barcode));
            context.ShopItems.Add(item);
            context.ShopItemPhotos.AddRange(photos.Select((id, i) => new ShopItemPhoto { ShopItemPhotoId = Guid.NewGuid(), ShopItemId = item.ShopItemId, PhotoId = id, SortOrder = i }));
            var now = (timeProvider ?? TimeProvider.System).GetUtcNow();
            foreach (var count in counts)
            {
                context.CountNew(only.ShopVariantId, count.LocationId, count.Quantity, ShopStockReasons.Counted, SiteTestimonials.CleanLine(user?.UserName), now);
            }
            await context.SaveChangesAsync(cancellationToken);

            return await reader.ModelAsync(item, await reader.PublishAsync(request.OnSite, cancellationToken), cancellationToken);
        }
    }

    /// <summary>
    /// Saves an item's words, price, heading and how it can reach a customer: everything but its choices,
    /// extras, photos and whether it is on the site. An item on the site is there as saved when this returns.
    /// </summary>
    /// <param name="Slug">The last part of its page's address; left out, it keeps the one it has</param>
    /// <param name="NoteLabel">What a customer is asked to write with it; left out, it asks nothing</param>
    [Authorize(Policy = PolicyNames.ProductWrite)]
    public record UpdateShopItemCommand(Guid Id, string? Name, string? Slug, string? Summary, string? Description, Guid? CategoryId, long PriceCents,
        bool Taxable = true, bool TracksStock = false, string? NoteLabel = null, bool NoteRequired = false, bool Pickup = true, bool Delivery = true,
        bool Shipping = false, int? PrepMinutes = null) : IRequest<ShopItemModel>;

    public class UpdateShopItemCommandValidator : AbstractValidator<UpdateShopItemCommand>
    {
        /// <summary>The longest an item can take to have ready: two weeks, for a cake made to order</summary>
        public const int MaxPrepMinutes = 14 * 24 * 60;

        public UpdateShopItemCommandValidator()
        {
            ShopCatalogRules.Name(RuleFor(v => v.Name), "item", ShopItem.MaxNameLength);
            ShopCatalogRules.Slug(RuleFor(v => v.Slug), ShopItem.MaxSlugLength);
            ShopCatalogRules.Line(RuleFor(v => v.Summary), "A summary", ShopItem.MaxSummaryLength);
            ShopCatalogRules.Lines(RuleFor(v => v.Description), "A description", ShopItem.MaxDescriptionLength);
            ShopCatalogRules.Line(RuleFor(v => v.NoteLabel), "What you ask the customer", ShopItem.MaxNoteLabelLength);
            ShopCatalogRules.Price(RuleFor(v => v.PriceCents));
            RuleFor(v => v.PrepMinutes).Must(m => m is null or (>= 0 and <= MaxPrepMinutes)).WithMessage("The time to have it ready is between nothing and 14 days.");
            // A service has no way of being handed over: its handler leaves these alone, and the check is made there for goods
            RuleFor(v => v.NoteRequired).Must((v, required) => !required || SiteTestimonials.CleanLine(v.NoteLabel) != null)
                .WithMessage("Say what to ask the customer before making it required.");
        }
    }

    public class UpdateShopItemCommandHandler(ElysianContext context, ShopCatalogReader reader) : IRequestHandler<UpdateShopItemCommand, ShopItemModel>
    {
        public async Task<ShopItemModel> Handle(UpdateShopItemCommand request, CancellationToken cancellationToken)
        {
            var item = await context.ShopItemAsync(request.Id, cancellationToken);
            var slug = request.Slug?.Trim().ToLowerInvariant();
            if (slug != null && slug != item.Slug && await context.ShopItems.AnyAsync(i => i.Slug == slug && i.ShopItemId != item.ShopItemId, cancellationToken))
            {
                throw new ConflictException(ShopCatalogs.SlugTaken);
            }
            if (request.CategoryId is { } categoryId && categoryId != item.ShopCategoryId
                && !await context.ShopCategories.AnyAsync(c => c.ShopCategoryId == categoryId, cancellationToken))
            {
                throw new ConflictException(ShopCatalogs.NoSuchCategory);
            }
            var active = item.Status == ShopItemStatuses.Active;
            if (active && request.PriceCents == 0 && item.Variants.Where(v => !v.IsDeleted && !v.IsHidden).All(v => (v.PriceCents ?? 0) == 0))
            {
                throw new ConflictException(ShopCatalogs.NeedsPrice);
            }
            var service = item.Kind == ShopItemKinds.Service;
            if (!service && !(request.Pickup || request.Delivery || request.Shipping))
            {
                throw new CustomValidationException([new FluentValidation.Results.ValidationFailure(nameof(request.Pickup), ShopCatalogs.NeedsWay)]);
            }

            item.Name = SiteTestimonials.CleanLine(request.Name)!;
            item.Slug = slug ?? item.Slug;
            item.Summary = SiteTestimonials.CleanLine(request.Summary);
            item.Description = StayProperties.CleanText(request.Description);
            item.ShopCategoryId = request.CategoryId;
            item.PriceCents = request.PriceCents;
            item.Taxable = request.Taxable;
            // Nothing of a service is counted, handed over or made ahead: its time is what is held
            item.TracksStock = request.TracksStock && !service;
            item.NoteLabel = SiteTestimonials.CleanLine(request.NoteLabel);
            item.NoteRequired = request.NoteRequired && item.NoteLabel != null;
            if (!service)
            {
                item.Pickup = request.Pickup;
                item.Delivery = request.Delivery;
                item.Shipping = request.Shipping;
                item.PrepMinutes = request.PrepMinutes;
            }
            await context.SaveChangesAsync(cancellationToken);

            var onSite = await reader.PublishAsync(active, cancellationToken);
            return await reader.ModelAsync(item, onSite, cancellationToken);
        }
    }

    /// <summary>
    /// Saves what makes a service a service: how long it takes, where it is done, and what is paid online to
    /// book it. A booking already made keeps the time and the deposit it was made with.
    /// </summary>
    /// <param name="DepositCents">What is paid online to book, the rest being paid in person; left out, it is paid for in full</param>
    [Authorize(Policy = PolicyNames.ProductWrite)]
    public record SaveShopItemServiceCommand(Guid Id, int DurationMinutes, string? Place, long? DepositCents = null) : IRequest<ShopItemModel>;

    public class SaveShopItemServiceCommandValidator : AbstractValidator<SaveShopItemServiceCommand>
    {
        public SaveShopItemServiceCommandValidator()
        {
            RuleFor(v => v.DurationMinutes).InclusiveBetween(ShopAppointments.MinDurationMinutes, ShopAppointments.MaxDurationMinutes)
                .WithMessage($"A service takes between {ShopAppointments.MinDurationMinutes} minutes and {ShopAppointments.MaxDurationMinutes / 60} hours.")
                .Must(m => m % ShopAppointments.MarkMinutes == 0).WithMessage($"Give its length to the nearest {ShopAppointments.MarkMinutes} minutes.");
            RuleFor(v => v.Place).Must(p => ShopServicePlaces.All.Contains(p ?? string.Empty)).WithMessage("Choose where it is done.");
            RuleFor(v => v.DepositCents).Must(c => c is null or (>= ShopPayments.MinCents and <= ShopItem.MaxPriceCents))
                .WithMessage($"A deposit is {ShopMoney.Format(ShopPayments.MinCents)} or more. Leave it empty to take the whole price.");
        }
    }

    public class SaveShopItemServiceCommandHandler(ElysianContext context, ShopCatalogReader reader) : IRequestHandler<SaveShopItemServiceCommand, ShopItemModel>
    {
        public const string DepositTooMuch = "The deposit is as much as the service costs. Leave it empty to take the whole price.";

        public async Task<ShopItemModel> Handle(SaveShopItemServiceCommand request, CancellationToken cancellationToken)
        {
            var item = await context.ShopItemAsync(request.Id, cancellationToken);
            if (item.Kind != ShopItemKinds.Service)
            {
                throw new ConflictException(ShopCatalogs.NotAService);
            }
            // Against the least it can be booked for: a deposit the cheapest choice doesn't cover would be the whole price there
            var least = item.Offered().Select(v => v.Price(item)).DefaultIfEmpty(item.PriceCents).Min();
            if (request.DepositCents is { } deposit && least > 0 && deposit >= least)
            {
                throw new CustomValidationException([new FluentValidation.Results.ValidationFailure(nameof(request.DepositCents), DepositTooMuch)]);
            }

            (item.DurationMinutes, item.ServicePlace, item.DepositCents) = (request.DurationMinutes, request.Place, request.DepositCents);
            item.ModifiedAt = DateTimeOffset.UtcNow;
            await context.SaveChangesAsync(cancellationToken);

            var onSite = await reader.PublishAsync(item.Status == ShopItemStatuses.Active, cancellationToken);
            return await reader.ModelAsync(item, onSite, cancellationToken);
        }
    }

    /// <summary>
    /// Saves what a customer chooses between on an item (a size, a colour), and makes its combinations match.
    /// A combination that is still possible keeps its price; a new one costs what the item does.
    /// </summary>
    [Authorize(Policy = PolicyNames.ProductWrite)]
    public record SaveShopItemOptionsCommand(Guid Id, IReadOnlyList<ShopOptionGroupInput>? Groups) : IRequest<ShopItemModel>;

    public class SaveShopItemOptionsCommandValidator : AbstractValidator<SaveShopItemOptionsCommand>
    {
        public SaveShopItemOptionsCommandValidator() =>
            RuleFor(v => v.Groups).Custom((groups, context) =>
            {
                if (ShopOptions.Problem(groups) is { } problem)
                {
                    context.AddFailure("Groups", problem);
                }
            });
    }

    public class SaveShopItemOptionsCommandHandler(ElysianContext context, ShopCatalogReader reader) : IRequestHandler<SaveShopItemOptionsCommand, ShopItemModel>
    {
        public async Task<ShopItemModel> Handle(SaveShopItemOptionsCommand request, CancellationToken cancellationToken)
        {
            var item = await context.ShopItemAsync(request.Id, cancellationToken);
            var groups = ShopOptions.Clean(request.Groups, ShopOptions.Read(item.OptionsJson));
            item.OptionsJson = ShopOptions.ToJson(groups);
            item.Reconcile(groups);
            item.ModifiedAt = DateTimeOffset.UtcNow;
            await context.SaveChangesAsync(cancellationToken);

            var onSite = await reader.PublishAsync(item.Status == ShopItemStatuses.Active, cancellationToken);
            return await reader.ModelAsync(item, onSite, cancellationToken);
        }
    }

    /// <param name="PriceCents">A price of its own; left out, it costs what the item does</param>
    /// <param name="CostCents">What it cost the shop; left out, nothing is kept</param>
    public sealed record ShopVariantInput(Guid Id, long? PriceCents, string? Sku, bool Hidden = false, bool SoldOut = false, string? Barcode = null, long? CostCents = null);

    /// <summary>Saves each combination's own price, code, and whether it is offered or sold out. One that isn't named is left as it is.</summary>
    [Authorize(Policy = PolicyNames.ProductWrite)]
    public record SaveShopVariantsCommand(Guid Id, IReadOnlyList<ShopVariantInput>? Variants) : IRequest<ShopItemModel>;

    public class SaveShopVariantsCommandValidator : AbstractValidator<SaveShopVariantsCommand>
    {
        public SaveShopVariantsCommandValidator()
        {
            RuleFor(v => v.Variants)
                .Must(list => (list?.Count ?? 0) <= ShopItem.MaxVariants).WithMessage($"An item has up to {ShopItem.MaxVariants} combinations.")
                .Must(list => list == null || list.Select(v => v.Id).Distinct().Count() == list.Count).WithMessage("A combination is listed twice.")
                .Must(list => list == null || list.All(v => v.PriceCents is null or (>= 0 and <= ShopItem.MaxPriceCents)))
                .WithMessage($"A price is between nothing and {ShopMoney.Format(ShopItem.MaxPriceCents)}.")
                .Must(list => list == null || list.All(v => v.CostCents is null or (>= 0 and <= ShopItem.MaxPriceCents)))
                .WithMessage($"What it cost you is between nothing and {ShopMoney.Format(ShopItem.MaxPriceCents)}.")
                .Must(list => list == null || list.All(v => ShopBarcodes.Problem(v.Barcode) == null))
                .WithMessage(v => ShopBarcodes.Problem(v.Variants!.First(x => ShopBarcodes.Problem(x.Barcode) != null).Barcode)!)
                .Must(list => list == null || list.All(v => (SiteTestimonials.CleanLine(v.Sku)?.Length ?? 0) <= ShopVariant.MaxSkuLength))
                .WithMessage($"A code must be {ShopVariant.MaxSkuLength} characters or fewer.");
        }
    }

    public class SaveShopVariantsCommandHandler(ElysianContext context, ShopCatalogReader reader) : IRequestHandler<SaveShopVariantsCommand, ShopItemModel>
    {
        public async Task<ShopItemModel> Handle(SaveShopVariantsCommand request, CancellationToken cancellationToken)
        {
            var item = await context.ShopItemAsync(request.Id, cancellationToken);
            var current = item.Variants.Where(v => !v.IsDeleted).ToDictionary(v => v.ShopVariantId);
            var wanted = request.Variants ?? [];
            // Only this item's own: an id from another item, or another site, is not one of them
            if (wanted.Any(v => !current.ContainsKey(v.Id)))
            {
                throw new ConflictException(ShopCatalogs.NoSuchVariant);
            }
            // Checked against what it would become, before anything is changed: a refused save leaves nothing half done
            var active = item.Status == ShopItemStatuses.Active;
            var typed = wanted.ToDictionary(v => v.Id);
            var offered = current.Values
                .Select(v => typed.TryGetValue(v.ShopVariantId, out var input)
                    ? (Hidden: input.Hidden, Price: input.PriceCents ?? item.PriceCents)
                    : (Hidden: v.IsHidden, Price: v.Price(item)))
                .Where(v => !v.Hidden).ToList();
            if (active && offered.Count == 0)
            {
                throw new ConflictException(ShopCatalogs.AllHidden);
            }
            if (active && offered.All(v => v.Price == 0))
            {
                throw new ConflictException(ShopCatalogs.NeedsPrice);
            }
            foreach (var input in wanted)
            {
                var variant = current[input.Id];
                variant.PriceCents = input.PriceCents;
                variant.Sku = SiteTestimonials.CleanLine(input.Sku);
                variant.Barcode = ShopBarcodes.Clean(input.Barcode);
                variant.CostCents = input.CostCents;
                variant.IsHidden = input.Hidden;
                variant.IsSoldOut = input.SoldOut;
            }
            item.ModifiedAt = DateTimeOffset.UtcNow;
            await context.SaveChangesAsync(cancellationToken);

            var onSite = await reader.PublishAsync(active, cancellationToken);
            return await reader.ModelAsync(item, onSite, cancellationToken);
        }
    }

    /// <summary>Saves an item's paid extras: sets a customer picks from, each with how few and how many</summary>
    [Authorize(Policy = PolicyNames.ProductWrite)]
    public record SaveShopItemAddOnsCommand(Guid Id, IReadOnlyList<ShopAddOnGroupInput>? Groups) : IRequest<ShopItemModel>;

    public class SaveShopItemAddOnsCommandValidator : AbstractValidator<SaveShopItemAddOnsCommand>
    {
        public SaveShopItemAddOnsCommandValidator() =>
            RuleFor(v => v.Groups).Custom((groups, context) =>
            {
                if (ShopOptions.Problem(groups) is { } problem)
                {
                    context.AddFailure("Groups", problem);
                }
            });
    }

    public class SaveShopItemAddOnsCommandHandler(ElysianContext context, ShopCatalogReader reader) : IRequestHandler<SaveShopItemAddOnsCommand, ShopItemModel>
    {
        public async Task<ShopItemModel> Handle(SaveShopItemAddOnsCommand request, CancellationToken cancellationToken)
        {
            var item = await context.ShopItemAsync(request.Id, cancellationToken);
            item.AddOnsJson = ShopOptions.ToJson(ShopOptions.Clean(request.Groups, ShopOptions.ReadAddOns(item.AddOnsJson)));
            item.ModifiedAt = DateTimeOffset.UtcNow;
            await context.SaveChangesAsync(cancellationToken);

            var onSite = await reader.PublishAsync(item.Status == ShopItemStatuses.Active, cancellationToken);
            return await reader.ModelAsync(item, onSite, cancellationToken);
        }
    }

    /// <summary>Sets which of the site's photos an item shows, in order. The first is the one a list shows.</summary>
    [Authorize(Policy = PolicyNames.ProductWrite)]
    public record SetShopItemPhotosCommand(Guid Id, IReadOnlyList<Guid>? PhotoIds) : IRequest<ShopItemModel>;

    public class SetShopItemPhotosCommandValidator : AbstractValidator<SetShopItemPhotosCommand>
    {
        public SetShopItemPhotosCommandValidator()
        {
            ShopCatalogRules.Photos(RuleFor(v => v.PhotoIds));
        }
    }

    public class SetShopItemPhotosCommandHandler(ElysianContext context, ShopCatalogReader reader) : IRequestHandler<SetShopItemPhotosCommand, ShopItemModel>
    {
        public async Task<ShopItemModel> Handle(SetShopItemPhotosCommand request, CancellationToken cancellationToken)
        {
            var item = await context.ShopItemAsync(request.Id, cancellationToken);
            var wanted = request.PhotoIds ?? [];

            // Only this site's photos: the tenant filter leaves out everyone else's
            if (wanted.Count > 0 && await context.Photos.CountAsync(p => wanted.Contains(p.PhotoId), cancellationToken) != wanted.Count)
            {
                throw new ConflictException(ShopCatalogs.NoSuchPhoto);
            }

            var current = await context.ShopItemPhotos.Where(l => l.ShopItemId == item.ShopItemId).ToListAsync(cancellationToken);
            var byPhoto = current.ToDictionary(l => l.PhotoId);
            context.ShopItemPhotos.RemoveRange(current.Where(l => !wanted.Contains(l.PhotoId)));
            for (var i = 0; i < wanted.Count; i++)
            {
                if (byPhoto.TryGetValue(wanted[i], out var link))
                {
                    link.SortOrder = i;
                }
                else
                {
                    context.ShopItemPhotos.Add(new ShopItemPhoto { ShopItemPhotoId = Guid.NewGuid(), ShopItemId = item.ShopItemId, PhotoId = wanted[i], SortOrder = i });
                }
            }
            // So the list shows it as changed, and two people editing at once see each other's change
            item.ModifiedAt = DateTimeOffset.UtcNow;
            await context.SaveChangesAsync(cancellationToken);

            var onSite = await reader.PublishAsync(item.Status == ShopItemStatuses.Active, cancellationToken);
            return await reader.ModelAsync(item, onSite, cancellationToken);
        }
    }

    /// <summary>Puts an item on the site, or takes it off. Its page is whatever was last saved. An item needs a price before it can be shown.</summary>
    /// <param name="Status">One of <see cref="ShopItemStatuses"/></param>
    [Authorize(Policy = PolicyNames.ProductWrite)]
    public record SetShopItemStatusCommand(Guid Id, string? Status) : IRequest<ShopItemModel>;

    public class SetShopItemStatusCommandValidator : AbstractValidator<SetShopItemStatusCommand>
    {
        public SetShopItemStatusCommandValidator() =>
            RuleFor(v => v.Status).Must(s => ShopItemStatuses.All.Contains(s)).WithMessage("Choose active or hidden.");
    }

    public class SetShopItemStatusCommandHandler(ElysianContext context, ShopCatalogReader reader) : IRequestHandler<SetShopItemStatusCommand, ShopItemModel>
    {
        public async Task<ShopItemModel> Handle(SetShopItemStatusCommand request, CancellationToken cancellationToken)
        {
            var item = await context.ShopItemAsync(request.Id, cancellationToken);
            if (item.Status == request.Status)
            {
                return await reader.ModelAsync(item, null, cancellationToken);
            }
            if (request.Status == ShopItemStatuses.Active)
            {
                var offered = item.Offered();
                if (offered.Count == 0)
                {
                    throw new ConflictException(ShopCatalogs.AllHidden);
                }
                if (offered.All(v => v.Price(item) == 0))
                {
                    throw new ConflictException(ShopCatalogs.NeedsPrice);
                }
            }
            item.Status = request.Status!;
            await context.SaveChangesAsync(cancellationToken);

            var onSite = await reader.PublishAsync(true, cancellationToken);
            return await reader.ModelAsync(item, onSite, cancellationToken);
        }
    }

    /// <summary>
    /// Marks an item sold out everywhere, or back on sale: every combination of it at once. The quick switch
    /// on the list, for a shop that has run out of something for the day.
    /// </summary>
    [Authorize(Policy = PolicyNames.ProductWrite)]
    public record SetShopItemSoldOutCommand(Guid Id, bool SoldOut) : IRequest<ShopCatalogModel>;

    public class SetShopItemSoldOutCommandHandler(ElysianContext context, ShopCatalogReader reader) : IRequestHandler<SetShopItemSoldOutCommand, ShopCatalogModel>
    {
        public async Task<ShopCatalogModel> Handle(SetShopItemSoldOutCommand request, CancellationToken cancellationToken)
        {
            var item = await context.ShopItemAsync(request.Id, cancellationToken);
            foreach (var variant in item.Variants.Where(v => !v.IsDeleted))
            {
                variant.IsSoldOut = request.SoldOut;
            }
            item.ModifiedAt = DateTimeOffset.UtcNow;
            await context.SaveChangesAsync(cancellationToken);

            return await reader.CatalogAsync(await reader.PublishAsync(item.Status == ShopItemStatuses.Active, cancellationToken), cancellationToken);
        }
    }

    /// <summary>Puts items in the order given. One that isn't named keeps its place after those that are.</summary>
    [Authorize(Policy = PolicyNames.ProductWrite)]
    public record ReorderShopItemsCommand(IReadOnlyList<Guid>? Ids) : IRequest<ShopCatalogModel>;

    public class ReorderShopItemsCommandHandler(ElysianContext context, ShopCatalogReader reader) : IRequestHandler<ReorderShopItemsCommand, ShopCatalogModel>
    {
        public async Task<ShopCatalogModel> Handle(ReorderShopItemsCommand request, CancellationToken cancellationToken)
        {
            var wanted = (request.Ids ?? []).Distinct().ToList();
            var items = await context.ShopItems.OrderBy(i => i.SortOrder).ThenBy(i => i.Name).ToListAsync(cancellationToken);
            var ordered = wanted.Select(id => items.FirstOrDefault(i => i.ShopItemId == id)).Where(i => i != null)
                .Concat(items.Where(i => !wanted.Contains(i.ShopItemId))).ToList();
            for (var i = 0; i < ordered.Count; i++)
            {
                ordered[i]!.SortOrder = i;
            }
            await context.SaveChangesAsync(cancellationToken);

            return await reader.CatalogAsync(await reader.PublishAsync(items.Any(i => i.Status == ShopItemStatuses.Active), cancellationToken), cancellationToken);
        }
    }

    /// <summary>
    /// Removes an item from the catalogue and the site. Orders that were made for it keep what they say: an
    /// order holds its own copy of an item's name and price.
    /// </summary>
    [Authorize(Policy = PolicyNames.ProductWrite)]
    public record DeleteShopItemCommand(Guid Id) : IRequest<ShopCatalogModel>;

    public class DeleteShopItemCommandHandler(ElysianContext context, ShopCatalogReader reader) : IRequestHandler<DeleteShopItemCommand, ShopCatalogModel>
    {
        public async Task<ShopCatalogModel> Handle(DeleteShopItemCommand request, CancellationToken cancellationToken)
        {
            var item = await context.ShopItemAsync(request.Id, cancellationToken);
            var active = item.Status == ShopItemStatuses.Active;
            item.IsDeleted = true;
            foreach (var variant in item.Variants)
            {
                variant.IsDeleted = true;
            }
            // The library keeps the photos: only where they were used is forgotten
            context.ShopItemPhotos.RemoveRange(await context.ShopItemPhotos.Where(l => l.ShopItemId == item.ShopItemId).ToListAsync(cancellationToken));
            await context.SaveChangesAsync(cancellationToken);

            return await reader.CatalogAsync(await reader.PublishAsync(active, cancellationToken), cancellationToken);
        }
    }
}
