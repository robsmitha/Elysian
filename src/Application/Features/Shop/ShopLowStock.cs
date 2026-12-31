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
            var ids = (await context.LowAsync(cancellationToken)).Select(r => r.StockId).ToList();
            return context.ShopStock.Where(s => ids.Contains(s.ShopStockId));
        }

        /// <summary>
        /// Read in small steps, each by key: the low counts first, then only the combinations they are of. Asked for as one
        /// join, the database compares every count with every item, which in a shop of 500 took half a second each
        /// time the Items page or the home page was read.
        /// </summary>
        private static async Task<List<(Guid StockId, Guid VariantId, Guid ItemId)>> LowAsync(this ElysianContext context, CancellationToken cancellationToken)
        {
            var at = await context.ShopSettings.AsNoTracking().Select(s => s.LowStockAt).FirstOrDefaultAsync(cancellationToken);
            var own = await context.ShopItems.AsNoTracking().Where(i => i.LowStockAt != null).MaxAsync(i => i.LowStockAt, cancellationToken);
            if (Math.Max(at ?? -1, own ?? -1) is var most && most < 0)
            {
                return [];
            }
            var counts = await context.ShopStock.AsNoTracking().Where(s => !s.NotSold && s.Available != null && s.Available <= most)
                .Select(s => new { s.ShopStockId, s.ShopVariantId, s.BusinessLocationId, s.Available }).ToListAsync(cancellationToken);
            if (counts.Count == 0)
            {
                return [];
            }
            var ids = counts.Select(s => s.ShopVariantId).Distinct().ToList();
            var numbers = await context.ShopVariants.AsNoTracking()
                .Where(v => ids.Contains(v.ShopVariantId) && !v.IsHidden && v.Item.TracksStock && v.Item.Kind == ShopItemKinds.Good)
                .Select(v => new { v.ShopVariantId, v.ShopItemId, v.Item.LowStockAt }).ToDictionaryAsync(v => v.ShopVariantId, cancellationToken);
            var places = (await context.BusinessLocations.AsNoTracking().Select(l => l.BusinessLocationId).ToListAsync(cancellationToken)).ToHashSet();
            return [.. counts.Where(s => places.Contains(s.BusinessLocationId) && numbers.TryGetValue(s.ShopVariantId, out var v) && s.Available <= (v.LowStockAt ?? at))
                .Select(s => (s.ShopStockId, s.ShopVariantId, numbers[s.ShopVariantId].ShopItemId))];
        }

        /// <summary>The items with something running low somewhere</summary>
        public static async Task<HashSet<Guid>> LowItemsAsync(this ElysianContext context, CancellationToken cancellationToken) =>
            [.. (await context.LowAsync(cancellationToken)).Select(r => r.ItemId)];

        /// <summary>How many combinations are running low somewhere. For the home page.</summary>
        public static async Task<int> LowCountAsync(this ElysianContext context, CancellationToken cancellationToken) =>
            (await context.LowAsync(cancellationToken)).Select(r => r.VariantId).Distinct().Count();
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
