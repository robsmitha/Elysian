using System.Globalization;
using System.Text;
using Elysian.Application.Features.Business;
using Elysian.Domain.Constants;
using Elysian.Domain.Data;
using Elysian.Domain.Security;
using Elysian.Infrastructure.Context;
using FluentValidation;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace Elysian.Application.Features.Shop
{
    /// <summary>One thing that sold, over the report's days</summary>
    /// <param name="ItemId">Null for a line written by hand on an invoice, which is nothing in the catalogue</param>
    /// <param name="SalesCents">What it brought in, after discounts and what was refunded; no tax</param>
    /// <param name="CostCents">What the ones whose cost was known when they sold cost the shop; null when none was</param>
    /// <param name="ProfitCents">Sales less cost; null unless every one's cost was known</param>
    /// <param name="NoCost">How many sold with no cost known</param>
    public sealed record ShopSoldRow(Guid? ItemId, Guid? VariantId, string Name, string? Options, string? Code, int Sold, long SalesCents, long? CostCents, long? ProfitCents, int NoCost);

    /// <summary>
    /// What sold over some days, on the shop's own clock. An order counts on the day it was paid, an invoice on
    /// the day the last of it was, and what was refunded comes off the day it was sold.
    /// </summary>
    /// <param name="ProfitCents">Of the things whose cost was known, before card fees</param>
    /// <param name="NoCostSalesCents">What the rest brought in: in the sales, and out of the profit</param>
    /// <param name="OtherRefundsCents">Refunded from these orders as an amount, tied to no one thing: not taken off the sales above</param>
    /// <param name="InPerson">How many were taken off the count as sold in person. Nobody said for how much, so they are in no sum.</param>
    /// <param name="Things">How many different things sold; <paramref name="Rows"/> has the first of them, the most sales first</param>
    public sealed record ShopSalesReportModel(DateOnly From, DateOnly To, int Orders, int Sold, long SalesCents, long CostCents, long ProfitCents, long NoCostSalesCents, long OtherRefundsCents,
        int InPerson, int Things, IReadOnlyList<ShopSoldRow> Rows);

    /// <param name="LastSold">Null when it never has</param>
    /// <param name="TiedUpCents">What the ones there cost; null when nobody has said</param>
    public sealed record ShopIdleRow(Guid ItemId, Guid VariantId, string Name, string? Options, string? Code, int Available, DateOnly? LastSold, long? TiedUpCents, bool OnSale);

    /// <param name="Things">How many things haven't sold; <paramref name="Rows"/> has the first of them, the most money first</param>
    public sealed record ShopIdleReportModel(int Days, int Things, long TiedUpCents, int NoCost, IReadOnlyList<ShopIdleRow> Rows);

    public static class ShopReports
    {
        public const int MaxDays = 366;
        public const int IdleDays = 60;

        /// <summary>The most rows a page is sent. The file has them all.</summary>
        public const int MaxRows = 100;

        internal static async Task<TimeZoneInfo> ZoneAsync(this ElysianContext context, Guid? location, CancellationToken cancellationToken) => location is { } id
            ? (await context.BusinessLocationAsync(id, cancellationToken)).Zone()
            : (await context.BusinessLocations.AsNoTracking().OrderBy(l => l.IsHidden).ThenBy(l => l.SortOrder).ThenBy(l => l.Name).FirstOrDefaultAsync(cancellationToken))?.Zone() ?? TimeZoneInfo.Utc;

        /// <summary>The moment a day begins somewhere, on the two days a year its clocks change too</summary>
        public static DateTimeOffset Start(DateOnly day, TimeZoneInfo zone)
        {
            var midnight = day.ToDateTime(TimeOnly.MinValue, DateTimeKind.Unspecified);
            // Where the clocks go forward at midnight there is no midnight: the day begins when they have
            while (zone.IsInvalidTime(midnight))
            {
                midnight = midnight.AddMinutes(15);
            }
            return new DateTimeOffset(midnight, zone.IsAmbiguousTime(midnight) ? zone.GetAmbiguousTimeOffsets(midnight).Max() : zone.GetUtcOffset(midnight)).ToUniversalTime();
        }

        /// <summary>The orders whose money came in over some time</summary>
        private static IQueryable<ShopOrder> PaidBetween(this ElysianContext context, Guid? location, DateTimeOffset from, DateTimeOffset to) =>
            context.ShopOrders.AsNoTracking().Sold().Where(o => (location == null || o.BusinessLocationId == location)
                && ((o.InvoiceId == null && (o.PaidAt ?? o.CreatedAt) >= from && (o.PaidAt ?? o.CreatedAt) < to)
                    || (o.InvoiceId != null && context.Invoices.Any(i => i.InvoiceId == o.InvoiceId && i.Status == InvoiceStatuses.Paid && i.PaidAt >= from && i.PaidAt < to))));

        internal static async Task<ShopSalesReportModel> SalesAsync(this ElysianContext context, Guid? location, DateOnly first, DateOnly last, int most, CancellationToken cancellationToken)
        {
            var zone = await context.ZoneAsync(location, cancellationToken);
            var (from, to) = (Start(first, zone), Start(last.AddDays(1), zone));
            var orders = context.PaidBetween(location, from, to);
            // A line's own sums, to the cent as its refunds were worked out: the price of what was kept, less its part of
            // the discount, of which a refund took its share (ShopQuoteCalculator.Share, half a cent rounded up)
            var lines = await orders.SelectMany(o => o.Lines, (o, l) => new
                {
                    l.ShopItemId, l.ShopVariantId, Name = l.ShopItemId == Guid.Empty ? l.Name : string.Empty, l.UnitCents, l.UnitCostCents, Quantity = (long)l.Quantity, Back = (long)l.RefundedQuantity,
                    Off = l.DiscountCents ?? (o.SubtotalCents == 0 ? 0 : o.DiscountCents * l.TotalCents / o.SubtotalCents),
                })
                .Where(l => l.Quantity > l.Back)
                .Select(l => new { l.ShopItemId, l.ShopVariantId, l.Name, l.UnitCostCents, Kept = l.Quantity - l.Back, Sales = l.UnitCents * (l.Quantity - l.Back) - (l.Off - (l.Off * l.Back * 2 + l.Quantity) / (l.Quantity * 2)) })
                .GroupBy(l => new { l.ShopItemId, l.ShopVariantId, l.Name })
                .Select(g => new
                {
                    g.Key.ShopItemId, g.Key.ShopVariantId, g.Key.Name, Sold = g.Sum(l => l.Kept), Sales = g.Sum(l => l.Sales),
                    Cost = g.Sum(l => l.UnitCostCents == null ? 0 : l.UnitCostCents.Value * l.Kept),
                    Unknown = g.Sum(l => l.UnitCostCents == null ? l.Kept : 0), UnknownSales = g.Sum(l => l.UnitCostCents == null ? l.Sales : 0),
                }).ToListAsync(cancellationToken);
            var count = await orders.CountAsync(cancellationToken);
            var other = await context.ShopRefunds.AsNoTracking().Where(r => r.Status == ShopRefundStatuses.Done && r.LinesJson == null && orders.Any(o => o.ShopOrderId == r.ShopOrderId))
                .SumAsync(r => r.AmountCents, cancellationToken);
            var inPerson = await context.ShopStockMoves.AsNoTracking().Where(m => m.Reason == ShopStockReasons.SoldInPerson && m.Bucket == ShopStockBuckets.Sell && m.At >= from && m.At < to
                && (location == null || m.BusinessLocationId == location)).SumAsync(m => -m.Quantity, cancellationToken);

            var ordered = lines.OrderByDescending(l => l.Sales).ThenByDescending(l => l.Sold).ThenBy(l => l.ShopVariantId).ThenBy(l => l.Name).Take(most).ToList();
            var names = await context.NamesAsync([.. ordered.Select(l => l.ShopVariantId).Where(id => id != Guid.Empty).Distinct()], cancellationToken);
            // One that has been deleted since is called what its orders call it
            var lost = ordered.Select(l => l.ShopVariantId).Where(id => id != Guid.Empty && !names.ContainsKey(id)).Distinct().ToList();
            var called = lost.Count == 0 ? [] : await context.ShopOrderLines.AsNoTracking().Where(l => lost.Contains(l.ShopVariantId)).GroupBy(l => l.ShopVariantId)
                .Select(g => new { g.Key, Name = g.Max(l => l.Name), Options = g.Max(l => l.Options) }).ToDictionaryAsync(g => g.Key, g => (g.Name, g.Options), cancellationToken);
            return new(first, last, count, (int)lines.Sum(l => l.Sold), lines.Sum(l => l.Sales), lines.Sum(l => l.Cost), lines.Sum(l => l.Sales - l.UnknownSales - l.Cost), lines.Sum(l => l.UnknownSales),
                other, inPerson, lines.Count,
                [.. ordered.Select(l =>
                {
                    var known = names.GetValueOrDefault(l.ShopVariantId);
                    var (name, options) = known != null ? (known.Item.Name, ShopOptions.Label(ShopOptions.Read(known.Item.OptionsJson), known.Key))
                        : called.TryGetValue(l.ShopVariantId, out var was) ? was : (l.Name, (string?)null);
                    return new ShopSoldRow(known?.ShopItemId, known?.ShopVariantId, name!, string.IsNullOrEmpty(options) ? null : options, known?.Sku, (int)l.Sold, l.Sales,
                        l.Unknown == l.Sold ? null : l.Cost, l.Unknown > 0 ? null : l.Sales - l.Cost, (int)l.Unknown);
                })]);
        }

        private static Task<Dictionary<Guid, ShopVariant>> NamesAsync(this ElysianContext context, List<Guid> ids, CancellationToken cancellationToken) =>
            context.ShopVariants.AsNoTracking().Include(v => v.Item).Where(v => ids.Contains(v.ShopVariantId)).ToDictionaryAsync(v => v.ShopVariantId, cancellationToken);

        internal static async Task<ShopIdleReportModel> IdleAsync(this ElysianContext context, Guid? location, int most, TimeProvider clock, CancellationToken cancellationToken)
        {
            var zone = await context.ZoneAsync(location, cancellationToken);
            var since = clock.GetUtcNow().AddDays(-IdleDays);
            // One added since then hasn't had its chance
            var there = await context.ShopStock.AsNoTracking().Where(s => s.Available > 0 && !s.NotSold && (location == null || s.BusinessLocationId == location))
                .Join(context.ShopVariants.Where(v => !v.IsHidden && v.Item.TracksStock && v.Item.Kind == ShopItemKinds.Good && v.Item.CreatedAt < since), s => s.ShopVariantId, v => v.ShopVariantId,
                    (s, v) => new { v.ShopVariantId, v.CostCents, Available = s.Available!.Value })
                .GroupBy(s => new { s.ShopVariantId, s.CostCents }).Select(g => new { g.Key.ShopVariantId, g.Key.CostCents, Available = g.Sum(s => s.Available) }).ToListAsync(cancellationToken);
            var last = await context.ShopOrders.AsNoTracking().Sold().Where(o => location == null || o.BusinessLocationId == location)
                .SelectMany(o => o.Lines, (o, l) => new { l.ShopVariantId, l.Quantity, l.RefundedQuantity, o.CreatedAt }).Where(l => l.ShopVariantId != Guid.Empty && l.Quantity > l.RefundedQuantity)
                .GroupBy(l => l.ShopVariantId).Select(g => new { g.Key, At = g.Max(l => l.CreatedAt) }).ToDictionaryAsync(g => g.Key, g => g.At, cancellationToken);
            foreach (var hand in await context.ShopStockMoves.AsNoTracking().Where(m => m.Reason == ShopStockReasons.SoldInPerson && (location == null || m.BusinessLocationId == location))
                .GroupBy(m => m.ShopVariantId).Select(g => new { g.Key, At = g.Max(m => m.At) }).ToListAsync(cancellationToken))
            {
                last[hand.Key] = last.TryGetValue(hand.Key, out var at) && at > hand.At ? at : hand.At;
            }

            var idle = there.Where(t => !last.TryGetValue(t.ShopVariantId, out var at) || at < since)
                .OrderByDescending(t => (t.CostCents ?? 0) * t.Available).ThenByDescending(t => t.Available).ThenBy(t => t.ShopVariantId).ToList();
            var shown = idle.Take(most).ToList();
            var names = await context.NamesAsync([.. shown.Select(t => t.ShopVariantId)], cancellationToken);
            return new(IdleDays, idle.Count, idle.Sum(t => (t.CostCents ?? 0) * t.Available), idle.Count(t => t.CostCents == null),
                [.. shown.Select(t =>
                {
                    var thing = names[t.ShopVariantId];
                    var label = ShopOptions.Label(ShopOptions.Read(thing.Item.OptionsJson), thing.Key);
                    return new ShopIdleRow(thing.ShopItemId, t.ShopVariantId, thing.Item.Name, string.IsNullOrEmpty(label) ? null : label, thing.Sku, t.Available,
                        last.TryGetValue(t.ShopVariantId, out var at) ? DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(at, zone).DateTime) : null, t.CostCents * t.Available, thing.PriceBefore(thing.Item) != null);
                })]);
        }
    }

    /// <summary>What sold and what it made. Costs are in it, so it is never sent to staff.</summary>
    /// <param name="LocationId">Left out for every location together</param>
    [Authorize(Policy = PolicyNames.ProductWrite)]
    public record GetShopSalesReportQuery(DateOnly From, DateOnly To, Guid? LocationId = null) : IRequest<ShopSalesReportModel>;

    public class ShopReportDays<T> : AbstractValidator<T>
    {
        protected ShopReportDays(Func<T, DateOnly> from, Func<T, DateOnly> to)
        {
            RuleFor(v => v).Must(v => to(v) >= from(v)).OverridePropertyName("To").WithMessage("The last day must be on or after the first.")
                .Must(v => to(v).DayNumber - from(v).DayNumber < ShopReports.MaxDays).OverridePropertyName("To").WithMessage("Choose a year or less at a time.")
                .Must(v => from(v).Year is >= 2020 and < 2200 && to(v).Year < 2200).OverridePropertyName("From").WithMessage("Choose the first day again.");
        }
    }

    public class GetShopSalesReportQueryValidator() : ShopReportDays<GetShopSalesReportQuery>(v => v.From, v => v.To);

    public class GetShopSalesReportQueryHandler(ElysianContext context) : IRequestHandler<GetShopSalesReportQuery, ShopSalesReportModel>
    {
        public Task<ShopSalesReportModel> Handle(GetShopSalesReportQuery request, CancellationToken cancellationToken) =>
            context.SalesAsync(request.LocationId, request.From, request.To, ShopReports.MaxRows, cancellationToken);
    }

    /// <summary>What is on the shelf and hasn't sold in sixty days</summary>
    [Authorize(Policy = PolicyNames.ProductWrite)]
    public record GetShopIdleReportQuery(Guid? LocationId = null) : IRequest<ShopIdleReportModel>;

    public class GetShopIdleReportQueryHandler(ElysianContext context, TimeProvider clock) : IRequestHandler<GetShopIdleReportQuery, ShopIdleReportModel>
    {
        public Task<ShopIdleReportModel> Handle(GetShopIdleReportQuery request, CancellationToken cancellationToken) =>
            context.IdleAsync(request.LocationId, ShopReports.MaxRows, clock, cancellationToken);
    }

    /// <summary>All of what sold, as a file for a spreadsheet</summary>
    [Authorize(Policy = PolicyNames.ProductWrite)]
    public record DownloadShopSalesReportQuery(DateOnly From, DateOnly To, Guid? LocationId = null) : IRequest<ShopItemsFile>;

    public class DownloadShopSalesReportQueryValidator() : ShopReportDays<DownloadShopSalesReportQuery>(v => v.From, v => v.To);

    public class DownloadShopSalesReportQueryHandler(ElysianContext context) : IRequestHandler<DownloadShopSalesReportQuery, ShopItemsFile>
    {
        public async Task<ShopItemsFile> Handle(DownloadShopSalesReportQuery request, CancellationToken cancellationToken)
        {
            var report = await context.SalesAsync(request.LocationId, request.From, request.To, int.MaxValue, cancellationToken);
            var text = new StringBuilder(ShopItemFiles.Row(["Item", "Options", "Your code", "Sold", "Sales", "Cost", "Profit before card fees", "Sold with no cost known"]));
            foreach (var r in report.Rows)
            {
                text.Append(ShopItemFiles.Row([r.Name, r.Options, r.Code, r.Sold.ToString(CultureInfo.InvariantCulture), ShopItemFiles.Money(r.SalesCents), ShopItemFiles.Money(r.CostCents),
                    ShopItemFiles.Money(r.ProfitCents), r.NoCost > 0 ? r.NoCost.ToString(CultureInfo.InvariantCulture) : null]));
            }
            return new($"sales-{request.From:yyyy-MM-dd}-to-{request.To:yyyy-MM-dd}.csv", text.ToString());
        }
    }

    [Authorize(Policy = PolicyNames.ProductWrite)]
    public record DownloadShopIdleReportQuery(Guid? LocationId = null) : IRequest<ShopItemsFile>;

    public class DownloadShopIdleReportQueryHandler(ElysianContext context, TimeProvider clock) : IRequestHandler<DownloadShopIdleReportQuery, ShopItemsFile>
    {
        public async Task<ShopItemsFile> Handle(DownloadShopIdleReportQuery request, CancellationToken cancellationToken)
        {
            var report = await context.IdleAsync(request.LocationId, int.MaxValue, clock, cancellationToken);
            var text = new StringBuilder(ShopItemFiles.Row(["Item", "Options", "Your code", "Can sell", "Last sold", "What they cost you"]));
            foreach (var r in report.Rows)
            {
                text.Append(ShopItemFiles.Row([r.Name, r.Options, r.Code, r.Available.ToString(CultureInfo.InvariantCulture), r.LastSold?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                    ShopItemFiles.Money(r.TiedUpCents)]));
            }
            return new("not-selling.csv", text.ToString());
        }
    }
}
