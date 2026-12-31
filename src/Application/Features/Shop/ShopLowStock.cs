using Elysian.Application.Features.Booking;
using Elysian.Domain.Data;
using Elysian.Infrastructure.Context;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Elysian.Application.Features.Shop
{
    /// <summary>One thing running low, as the email to the shop says it</summary>
    public sealed record ShopLowLine(string Name, string? Options, string Location, int Left);

    public static class ShopLowStock
    {
        /// <summary>
        /// What is running low, at each location that counts it and sells it: at or under the item's own number, or
        /// the shop's. With neither number nothing is ever low, so a shop that never asked is never told.
        /// </summary>
        public static async Task<IQueryable<ShopStock>> RunningLowAsync(this ElysianContext context, CancellationToken cancellationToken)
        {
            var at = await context.ShopSettings.AsNoTracking().Select(s => s.LowStockAt).FirstOrDefaultAsync(cancellationToken);
            return from stock in context.ShopStock
                   join variant in context.ShopVariants on stock.ShopVariantId equals variant.ShopVariantId
                   join item in context.ShopItems on variant.ShopItemId equals item.ShopItemId
                   join place in context.BusinessLocations on stock.BusinessLocationId equals place.BusinessLocationId
                   where item.TracksStock && item.Kind == ShopItemKinds.Good && !variant.IsHidden && !stock.NotSold
                       && stock.Available != null && stock.Available <= (item.LowStockAt ?? at)
                   select stock;
        }

        /// <summary>The items with something running low somewhere</summary>
        public static async Task<HashSet<Guid>> LowItemsAsync(this ElysianContext context, CancellationToken cancellationToken)
        {
            var low = await context.RunningLowAsync(cancellationToken);
            return [.. await context.ShopVariants.AsNoTracking().Where(v => low.Any(s => s.ShopVariantId == v.ShopVariantId)).Select(v => v.ShopItemId).Distinct().ToListAsync(cancellationToken)];
        }

        /// <summary>How many combinations are running low somewhere. For the home page.</summary>
        public static async Task<int> LowCountAsync(this ElysianContext context, CancellationToken cancellationToken) =>
            await (await context.RunningLowAsync(cancellationToken)).AsNoTracking().Select(s => s.ShopVariantId).Distinct().CountAsync(cancellationToken);
    }

    /// <summary>
    /// Tells the shop what has begun to run low since it was last told: one email a day at most, and none when
    /// nothing is new. Something is said again only after there has been more of it. Only things on the site.
    /// </summary>
    public record TellShopLowStockCommand : IRequest<string>;

    public class TellShopLowStockCommandHandler(ElysianContext context, BookingMailer mailer, ShopPayments payments, TimeProvider clock, ILogger<TellShopLowStockCommandHandler> logger)
        : IRequestHandler<TellShopLowStockCommand, string>
    {
        /// <summary>The most one email lists; the rest are counted, and on the Stock page</summary>
        public const int MaxListed = 50;

        public async Task<string> Handle(TellShopLowStockCommand request, CancellationToken cancellationToken)
        {
            var low = await context.RunningLowAsync(cancellationToken);
            var now = clock.GetUtcNow();

            // There is more of these again: the next time they run low is news
            var more = await context.ShopStock.Where(s => s.LowToldAt != null && !low.Any(l => l.ShopStockId == s.ShopStockId)).ToListAsync(cancellationToken);
            foreach (var row in more)
            {
                row.LowToldAt = null;
            }
            await context.SaveChangesAsync(cancellationToken);

            var today = await context.ShopTodayAsync(clock, cancellationToken);
            var setting = await context.ShopSettings.FirstOrDefaultAsync(cancellationToken);
            if (setting?.LowStockToldOn == today)
            {
                return "already told today";
            }
            var fresh = await low.Where(s => s.LowToldAt == null).ToListAsync(cancellationToken);
            var ids = fresh.Select(s => s.ShopVariantId).ToList();
            var variants = await context.ShopVariants.AsNoTracking().Include(v => v.Item).Where(v => ids.Contains(v.ShopVariantId) && v.Item.Status == ShopItemStatuses.Active)
                .ToDictionaryAsync(v => v.ShopVariantId, cancellationToken);
            fresh = [.. fresh.Where(s => variants.ContainsKey(s.ShopVariantId))];
            if (fresh.Count == 0)
            {
                return "nothing new is low";
            }

            var places = await context.BusinessLocations.AsNoTracking().ToDictionaryAsync(l => l.BusinessLocationId, l => l.Name, cancellationToken);
            var lines = fresh.Select(s =>
            {
                var variant = variants[s.ShopVariantId];
                var label = ShopOptions.Label(ShopOptions.Read(variant.Item.OptionsJson), variant.Key);
                return new ShopLowLine(variant.Item.Name, label.Length == 0 ? null : label, places[s.BusinessLocationId], s.Available!.Value);
            }).OrderBy(l => l.Name, StringComparer.OrdinalIgnoreCase).ThenBy(l => l.Options).ThenBy(l => l.Location).ToList();

            // Marked first: the same email twice is worse than one late. When it couldn't be sent the marks come off, and tomorrow's says it.
            if (setting == null)
            {
                setting = new ShopSetting { ShopSettingId = Guid.NewGuid() };
                context.ShopSettings.Add(setting);
            }
            var before = setting.LowStockToldOn;
            setting.LowStockToldOn = today;
            fresh.ForEach(s => s.LowToldAt = now);
            await context.SaveChangesAsync(cancellationToken);
            if (await mailer.TellOwnerAsync(to => ShopEmails.OwnerLowStock(payments.SiteName, lines, places.Count > 1, today, to, mailer.Settings), cancellationToken))
            {
                return $"{lines.Count} newly low";
            }
            setting.LowStockToldOn = before;
            fresh.ForEach(s => s.LowToldAt = null);
            await context.SaveChangesAsync(cancellationToken);
            logger.LogWarning("The email about {Count} things running low couldn't be sent", lines.Count);
            return "couldn't be sent";
        }
    }
}
