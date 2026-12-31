using Elysian.Application.Exceptions;
using Elysian.Domain.Data;
using Elysian.Domain.Security;
using Elysian.Infrastructure.Context;
using FluentValidation;
using FluentValidation.Results;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace Elysian.Application.Features.Shop
{
    public static class ShopSales
    {
        /// <summary>The item, or a combination with a price of its own, has a sale price</summary>
        public static bool HasSale(this ShopItem item) =>
            item.SalePriceCents != null || item.Variants.Any(v => !v.IsDeleted && v.PriceCents != null && v.SalePriceCents != null);

        /// <summary>Whether its sale should be on, on a day</summary>
        public static bool SaleRuns(this ShopItem item, DateOnly today) =>
            item.HasSale() && (item.SaleStartsOn == null || item.SaleStartsOn <= today) && (item.SaleEndsOn == null || item.SaleEndsOn >= today);

        /// <summary>
        /// What a combination costs right now. The page and the cart both ask here. A sale price that is no longer
        /// less than the price (the price came down since) is no sale at all.
        /// </summary>
        public static long PriceNow(this ShopVariant variant, ShopItem item)
        {
            var price = variant.Price(item);
            var sale = variant.PriceCents != null ? variant.SalePriceCents : item.SalePriceCents;
            return item.SaleOn && sale is { } less && less < price ? less : price;
        }

        /// <summary>What it cost before the sale; null when it isn't on sale</summary>
        public static long? PriceBefore(this ShopVariant variant, ShopItem item) => variant.PriceNow(item) < variant.Price(item) ? variant.Price(item) : null;
    }

    /// <param name="SalePriceCents">Left out, it isn't on sale</param>
    public sealed record ShopVariantSaleInput(Guid Id, long? SalePriceCents);

    /// <summary>Puts an item on sale, for some days or until it is taken off, or takes it off</summary>
    /// <param name="SalePriceCents">For the item and every combination that costs what it does; left out, those aren't on sale</param>
    /// <param name="Variants">For combinations with a price of their own. One that isn't named is left as it is.</param>
    [Authorize(Policy = PolicyNames.ProductWrite)]
    public record SaveShopItemSaleCommand(Guid Id, long? SalePriceCents, DateOnly? StartsOn = null, DateOnly? EndsOn = null, IReadOnlyList<ShopVariantSaleInput>? Variants = null)
        : IRequest<ShopItemModel>;

    public class SaveShopItemSaleCommandValidator : AbstractValidator<SaveShopItemSaleCommand>
    {
        public const string AtLeast = "A sale price is one cent or more. Leave it empty for no sale.";

        public SaveShopItemSaleCommandValidator()
        {
            RuleFor(v => v.SalePriceCents).Must(p => p is null or (> 0 and <= ShopItem.MaxPriceCents)).WithMessage(AtLeast);
            RuleFor(v => v.EndsOn).Must((v, ends) => ends == null || v.StartsOn == null || ends >= v.StartsOn).WithMessage("The sale ends before it starts.");
            RuleFor(v => v.Variants)
                .Must(list => (list?.Count ?? 0) <= ShopItem.MaxVariants).WithMessage($"An item has up to {ShopItem.MaxVariants} combinations.")
                .Must(list => list == null || list.Select(v => v.Id).Distinct().Count() == list.Count).WithMessage("A combination is listed twice.")
                .Must(list => list == null || list.All(v => v.SalePriceCents is null or (> 0 and <= ShopItem.MaxPriceCents))).WithMessage(AtLeast);
        }
    }

    public class SaveShopItemSaleCommandHandler(ElysianContext context, ShopCatalogReader reader, TimeProvider clock) : IRequestHandler<SaveShopItemSaleCommand, ShopItemModel>
    {
        public const string NotLess = "A sale price has to be less than the price.";
        public const string Ended = "That day has passed. Choose a later one, or leave it empty.";

        public async Task<ShopItemModel> Handle(SaveShopItemSaleCommand request, CancellationToken cancellationToken)
        {
            var item = await context.ShopItemAsync(request.Id, cancellationToken);
            var own = item.Variants.Where(v => !v.IsDeleted).ToDictionary(v => v.ShopVariantId);
            var wanted = request.Variants ?? [];
            if (wanted.Any(v => !own.ContainsKey(v.Id)))
            {
                throw new ConflictException(ShopCatalogs.NoSuchVariant);
            }
            var today = await context.ShopTodayAsync(clock, cancellationToken);
            var wrong = new List<ValidationFailure>();
            if (request.SalePriceCents >= item.PriceCents)
            {
                wrong.Add(new(nameof(request.SalePriceCents), NotLess));
            }
            if (wanted.Any(v => own[v.Id].PriceCents is { } price && v.SalePriceCents >= price))
            {
                wrong.Add(new(nameof(request.Variants), NotLess));
            }
            if (request.EndsOn < today)
            {
                wrong.Add(new(nameof(request.EndsOn), Ended));
            }
            if (wrong.Count > 0)
            {
                throw new CustomValidationException(wrong);
            }

            item.SalePriceCents = request.SalePriceCents;
            foreach (var input in wanted)
            {
                // One that costs what the item does is on sale when the item is
                own[input.Id].SalePriceCents = own[input.Id].PriceCents == null ? null : input.SalePriceCents;
            }
            (item.SaleStartsOn, item.SaleEndsOn) = item.HasSale() ? (request.StartsOn, request.EndsOn) : (null, null);
            item.SaleOn = item.SaleRuns(today);
            item.ModifiedAt = DateTimeOffset.UtcNow;
            await context.SaveChangesAsync(cancellationToken);

            return await reader.ModelAsync(item, await reader.PublishAsync(item.Status == ShopItemStatuses.Active, cancellationToken), cancellationToken);
        }
    }

    /// <summary>
    /// What the days change by themselves: a sale or an offer begins or ends, and a preorder whose day has come goes back to
    /// stopping when it runs out. Run every quarter of an hour. The site's pages are drawn from what was
    /// published, so this publishes; when that fails everything is put back as it was, the old price stays on both
    /// the page and the cart, and the next run tries again.
    /// </summary>
    public record RunShopDatesCommand : IRequest<string>;

    public class RunShopDatesCommandHandler(ElysianContext context, ShopCatalogReader reader, TimeProvider clock) : IRequestHandler<RunShopDatesCommand, string>
    {
        public async Task<string> Handle(RunShopDatesCommand request, CancellationToken cancellationToken)
        {
            var today = await context.ShopTodayAsync(clock, cancellationToken);
            var dated = await context.ShopItems.Include(i => i.Variants)
                .Where(i => i.SaleOn || i.SaleStartsOn != null || i.SaleEndsOn != null || (i.WhenOut == ShopWhenOut.Preorder && i.AvailableOn <= today))
                .ToListAsync(cancellationToken);
            var before = new List<(ShopItem Item, bool SaleOn, string WhenOut)>();
            foreach (var item in dated)
            {
                var (sale, came) = (item.SaleRuns(today), item.WhenOut == ShopWhenOut.Preorder && item.AvailableOn <= today);
                if (sale == item.SaleOn && !came)
                {
                    continue;
                }
                before.Add((item, item.SaleOn, item.WhenOut));
                item.SaleOn = sale;
                item.WhenOut = came ? ShopWhenOut.Stop : item.WhenOut;
            }
            var offers = (await context.ShopDiscounts.Where(d => d.Code == null).ToListAsync(cancellationToken)).Where(d => d.IsRunning != d.Runs(today)).ToList();
            offers.ForEach(o => o.IsRunning = !o.IsRunning);
            if (before.Count == 0 && offers.Count == 0)
            {
                return "nothing to change";
            }
            await context.SaveChangesAsync(cancellationToken);

            var shown = before.Any(b => b.Item.Status == ShopItemStatuses.Active) || offers.Any(o => o.IsShown());
            if (await reader.PublishAsync(shown, cancellationToken) == false && await context.SiteContentVersions.AsNoTracking().AnyAsync(cancellationToken))
            {
                foreach (var (item, saleOn, whenOut) in before)
                {
                    (item.SaleOn, item.WhenOut) = (saleOn, whenOut);
                }
                offers.ForEach(o => o.IsRunning = !o.IsRunning);
                await context.SaveChangesAsync(cancellationToken);
                throw new InvalidOperationException("The site couldn't be published, so the day's changes to its shop were put back. The next run tries again.");
            }
            return $"{before.Count + offers.Count} changed";
        }
    }
}
