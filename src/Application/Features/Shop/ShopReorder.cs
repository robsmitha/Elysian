using Elysian.Application.Features.Business;
using Elysian.Application.Interfaces;
using Elysian.Domain.Data;
using Elysian.Domain.Security;
using Elysian.Infrastructure.Context;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace Elysian.Application.Features.Shop
{
    /// <param name="Weekly">How many sell a week; null when there is too little to go on</param>
    /// <param name="DaysLeft">How long what can be sold will last at that rate</param>
    /// <param name="Suggested">How many to buy; null for no guess</param>
    /// <param name="Waiting">How many people asked to be told when it is back</param>
    public sealed record ShopReorderRow(Guid ItemId, Guid VariantId, string Name, string Label, string? Code, int Available, int OnTheWay, DateOnly? OnTheWayOn, decimal? Weekly,
        int? DaysLeft, int? Suggested, long? CostCents, bool Low, int Waiting);

    /// <param name="Id">Null for what has no supplier</param>
    public sealed record ShopReorderGroup(Guid? Id, string? Name, int? LeadDays, long? MinimumCents, IReadOnlyList<ShopReorderRow> Rows);

    /// <param name="Weeks">How many weeks past the supplier's own days an order is meant to last</param>
    public sealed record ShopReorderModel(Guid LocationId, int Weeks, IReadOnlyList<ShopReorderGroup> Groups, bool SeesCosts);

    /// <summary>
    /// What to buy next, by arithmetic alone: what sold in the last eight weeks, over the days there was any to
    /// sell, for as long as the supplier takes and the weeks the shop wants covered.
    /// </summary>
    public static class ShopReorder
    {
        public const int LookBackDays = 56;

        /// <summary>With fewer days on sale than this, or nothing sold, there is no guess: the shop types its own number</summary>
        public const int LeastDays = 14;

        /// <param name="days">Days it was on sale and there was some to sell</param>
        public static decimal? Weekly(int sold, double days) => sold <= 0 || days < LeastDays ? null : Math.Round((decimal)(sold / (days / 7d)), 1, MidpointRounding.AwayFromZero);

        public static int? Suggested(decimal? weekly, int? leadDays, int weeks, int available, int onTheWay) =>
            weekly is { } rate ? Math.Max(0, (int)Math.Ceiling(rate * ((leadDays ?? 0) / 7m + weeks)) - available - onTheWay) : null;

        public static int? DaysLeft(decimal? weekly, int available) => weekly is > 0 and { } rate ? (int)Math.Floor(Math.Max(0, available) / rate * 7) : null;

        /// <summary>
        /// How many of the days there was some to sell. The history is walked back from what there is now, so a line
        /// that didn't keep what the number came to is no trouble.
        /// </summary>
        /// <param name="moves">Every change to what could be sold since <paramref name="from"/>, in any order</param>
        public static double DaysInStock(int available, IEnumerable<(DateTimeOffset At, int Quantity)> moves, DateTimeOffset from, DateTimeOffset now)
        {
            var (days, level, until) = (0d, available, now);
            foreach (var (at, quantity) in moves.Where(m => m.At > from && m.At <= now).OrderByDescending(m => m.At))
            {
                if (level > 0)
                {
                    days += (until - at).TotalDays;
                }
                (level, until) = (level - quantity, at);
            }
            return level > 0 ? days + (until - from).TotalDays : days;
        }

        /// <summary>
        /// Orders that brought something in: paid, or from an invoice; not a test, and not one that was called off. What was
        /// refunded is taken off line by line.
        /// </summary>
        public static IQueryable<ShopOrder> Sold(this IQueryable<ShopOrder> orders) => orders.Where(o => !o.IsTest
            && (o.Status == ShopOrderStatuses.New || o.Status == ShopOrderStatuses.Preparing || o.Status == ShopOrderStatuses.Ready || o.Status == ShopOrderStatuses.Completed));
    }

    /// <summary>What is low at a location or soon will be, by who it is bought from, with how many to buy</summary>
    [Authorize(Policy = PolicyNames.OrderRead)]
    public record GetShopReorderQuery(Guid LocationId) : IRequest<ShopReorderModel>;

    public class GetShopReorderQueryHandler(ElysianContext context, IClaimsPrincipalAccessor user, IIdentityService identity, TimeProvider clock)
        : IRequestHandler<GetShopReorderQuery, ShopReorderModel>
    {
        public async Task<ShopReorderModel> Handle(GetShopReorderQuery request, CancellationToken cancellationToken)
        {
            var location = (await context.BusinessLocationAsync(request.LocationId, cancellationToken)).BusinessLocationId;
            var costs = await identity.MayAsync(user, PolicyNames.ProductWrite);
            var setting = await context.ShopSettingAsync(cancellationToken);
            var (now, from) = (clock.GetUtcNow(), clock.GetUtcNow().AddDays(-ShopReorder.LookBackDays));

            var stock = await context.ShopStock.AsNoTracking().Where(s => s.BusinessLocationId == location && s.Available != null && !s.NotSold).ToDictionaryAsync(s => s.ShopVariantId, cancellationToken);
            var variants = await context.ShopVariants.AsNoTracking().Include(v => v.Item)
                .Where(v => !v.IsHidden && v.Item.TracksStock && v.Item.Kind == ShopItemKinds.Good && v.Item.Status == ShopItemStatuses.Active).ToListAsync(cancellationToken);
            var suppliers = await context.ShopSuppliers.AsNoTracking().ToDictionaryAsync(s => s.ShopSupplierId, cancellationToken);
            var owed = await context.OwedAsync(location, cancellationToken);
            var waiting = await context.ShopStockWatches.AsNoTracking().Where(w => w.ToldAt == null).GroupBy(w => w.ShopVariantId).Select(g => new { g.Key, Count = g.Count() })
                .ToDictionaryAsync(g => g.Key, g => g.Count, cancellationToken);
            var sold = await context.ShopOrders.AsNoTracking().Sold().Where(o => o.BusinessLocationId == location && o.CreatedAt > from).SelectMany(o => o.Lines)
                .GroupBy(l => l.ShopVariantId).Select(g => new { g.Key, Count = g.Sum(l => l.Quantity - l.RefundedQuantity) }).ToDictionaryAsync(g => g.Key, g => g.Count, cancellationToken);
            var moves = (await context.ShopStockMoves.AsNoTracking().Where(m => m.BusinessLocationId == location && m.At > from && m.Bucket == ShopStockBuckets.Sell)
                .Select(m => new { m.ShopVariantId, m.At, m.Quantity, m.Reason }).ToListAsync(cancellationToken)).ToLookup(m => m.ShopVariantId);

            var rows = new List<(Guid? Supplier, ShopReorderRow Row)>();
            foreach (var variant in variants.OrderBy(v => v.Item.Name, StringComparer.OrdinalIgnoreCase).ThenBy(v => v.SortOrder))
            {
                if (!stock.TryGetValue(variant.ShopVariantId, out var row))
                {
                    continue;
                }
                var item = variant.Item;
                var available = row.Available!.Value;
                var due = owed.GetValueOrDefault(new(location, variant.ShopVariantId));
                var coming = row.Incoming + (due?.Quantity ?? 0);
                var count = sold.GetValueOrDefault(variant.ShopVariantId) - moves[variant.ShopVariantId].Where(m => m.Reason == ShopStockReasons.SoldInPerson).Sum(m => m.Quantity);
                var began = item.CreatedAt > from ? item.CreatedAt : from;
                // One that keeps selling past nothing is wanted on every day; one that stops can't be, on a day there is none
                var days = item.WhenOut == ShopWhenOut.Stop
                    ? ShopReorder.DaysInStock(available, moves[variant.ShopVariantId].Select(m => (m.At, m.Quantity)), began, now) : (now - began).TotalDays;
                var weekly = ShopReorder.Weekly(count, days);
                var supplier = item.ShopSupplierId is { } id ? suppliers.GetValueOrDefault(id) : null;
                var suggested = ShopReorder.Suggested(weekly, supplier?.LeadDays, setting.ReorderWeeks, available, coming);
                var low = available < 0 || (item.LowStockAt ?? setting.LowStockAt) is { } at && available <= at;
                if (!low && suggested is not > 0)
                {
                    continue;
                }
                rows.Add((supplier?.ShopSupplierId, new ShopReorderRow(item.ShopItemId, variant.ShopVariantId, item.Name, ShopOptions.Label(ShopOptions.Read(item.OptionsJson), variant.Key),
                    variant.SupplierCode, available, coming, new[] { row.IncomingOn, due?.On }.Min(), weekly, ShopReorder.DaysLeft(weekly, available), suggested,
                    costs ? variant.CostCents : null, low, waiting.GetValueOrDefault(variant.ShopVariantId))));
            }
            return new(location, setting.ReorderWeeks,
                [.. rows.GroupBy(r => r.Supplier).Select(g => (Supplier: g.Key is { } id ? suppliers[id] : null, Rows: g.Select(r => r.Row).ToList()))
                    .OrderBy(g => g.Supplier == null).ThenBy(g => g.Supplier?.Name, StringComparer.OrdinalIgnoreCase)
                    .Select(g => new ShopReorderGroup(g.Supplier?.ShopSupplierId, g.Supplier?.Name, g.Supplier?.LeadDays, costs ? g.Supplier?.MinimumCents : null, g.Rows))], costs);
        }
    }
}
