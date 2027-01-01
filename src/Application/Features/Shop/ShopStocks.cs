using Elysian.Application.Exceptions;
using Elysian.Application.Features.Business;
using Elysian.Application.Interfaces;
using Elysian.Application.Features.Testimonials;
using Elysian.Domain.Security;
using Elysian.Domain.Data;
using Elysian.Infrastructure.Context;
using FluentValidation;
using FluentValidation.Results;
using MediatR;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace Elysian.Application.Features.Shop
{
    /// <summary>One combination of one item at one location, as the stock page's table shows it</summary>
    /// <param name="Available">How many can still be sold; null when this location doesn't count it. Below zero when more are promised than there are.</param>
    /// <param name="SoldOutEverywhere">The item's own switch, which no location can undo</param>
    public sealed record ShopStockRow(Guid ItemId, string ItemName, Guid VariantId, string Label, bool Counted, int? Available, bool SoldOut, bool NotSold,
        bool SoldOutEverywhere, bool OnSite)
    {
        public string? Sku { get; init; }
        public string? Barcode { get; init; }

        /// <summary>On orders that haven't left the shop, one being paid for now included</summary>
        public int Promised { get; init; }

        /// <summary>There, and not for sale</summary>
        public int SetAside { get; init; }

        /// <summary>What is physically there; null when this location doesn't count it</summary>
        public int? OnHand => Available == null ? null : Available + Promised + SetAside;

        public int Incoming { get; init; }
        public DateOnly? IncomingOn { get; init; }

        /// <summary>What suppliers still owe, on top of what was typed, and when the first of it is expected</summary>
        public int Owed { get; init; }
        public DateOnly? OwedOn { get; init; }

        /// <summary>How many people asked to be told when it is back</summary>
        public int Waiting { get; init; }

        /// <summary>At this many or fewer it is running low; null when nobody asked to be told</summary>
        public int? LowAt { get; init; }

        public bool Low => LowAt is { } at && Available is { } left && left <= at;
    }

    public sealed record ShopStockModel(Guid LocationId, IReadOnlyList<ShopStockRow> Rows)
    {
        /// <summary>The shop's own number for "running low"; null when it hasn't set one</summary>
        public int? LowStockAt { get; init; }
    }

    /// <param name="OrderNumber">The order that took it or gave it back, when one did</param>
    /// <param name="After">What the number came to; null where that wasn't kept</param>
    public sealed record ShopStockHistoryLine(Guid Id, DateTimeOffset At, Guid ItemId, string ItemName, string Label, Guid LocationId, string LocationName, string Bucket,
        int Quantity, int? After, string Reason, string? Note, string? By, Guid? OrderId, int? OrderNumber)
    {
        /// <summary>For a thing moved between two locations: the other one</summary>
        public string? OtherLocation { get; init; }

        /// <summary>The supplier order it came with, when it did</summary>
        public Guid? PurchaseId { get; init; }
        public int? PurchaseNumber { get; init; }
    }

    public sealed record ShopStockHistoryModel(IReadOnlyList<ShopStockHistoryLine> Lines, int Page, bool More);

    public static class ShopStocks
    {
        public const string NoSuchVariant = "One of those isn't in your shop any more. Reload the page and try again.";
        public const string OldPage = "This page is out of date. Reload it, then change the count again. Nothing was changed.";
        public const string NotCounted = "That isn't counted at this location. Type how many there are first.";
        public const string NotCountedItem = "That item isn't counted. Turn counting on on its Stock page first.";
        public const string AlreadyCounted = "Someone else just started counting that here. Look at the number and try again.";
        public const string TooManyTaken = "There aren't that many there.";
        public const string TooManyAside = "There aren't that many free to set aside.";
        public const string TooManyBack = "There aren't that many set aside.";
        public const string TooMany = "That would be more than can be counted.";
        public const int HistoryPage = 50;

        /// <summary>
        /// The orders whose things are still on the shelf: not yet paid for, being made, or waiting to be
        /// collected. One that was shipped or is out for delivery has left, though its order isn't finished.
        /// </summary>
        public static IQueryable<ShopOrder> StillHere(this IQueryable<ShopOrder> orders) => orders.Where(o =>
            o.Status == ShopOrderStatuses.Pending || o.Status == ShopOrderStatuses.New || o.Status == ShopOrderStatuses.Preparing
            || (o.Status == ShopOrderStatuses.Ready && o.Method == ShopMethods.Pickup));

        /// <summary>How many of a line are still to leave the shop</summary>
        public static int ToSend(this ShopOrderLine line) => Math.Max(0, line.Quantity - line.RefundedQuantity - line.SentQuantity);

        /// <summary>The first count of something this location has never had a row for, with its line in the history</summary>
        public static void CountNew(this ElysianContext context, Guid variantId, Guid locationId, int quantity, string reason, string? by, DateTimeOffset at)
        {
            context.ShopStock.Add(new ShopStock { ShopStockId = Guid.NewGuid(), ShopVariantId = variantId, BusinessLocationId = locationId, Available = quantity });
            context.ShopStockMoves.Add(new ShopStockMove
            {
                ShopStockMoveId = Guid.NewGuid(), ShopVariantId = variantId, BusinessLocationId = locationId, Bucket = ShopStockBuckets.Sell, Quantity = quantity, After = quantity,
                Reason = reason, By = by, At = at,
            });
        }

        /// <summary>How many of each combination a location has promised to orders</summary>
        public static async Task<Dictionary<Guid, int>> PromisedAsync(this ElysianContext context, Guid locationId, IReadOnlyList<Guid>? variants, CancellationToken cancellationToken)
        {
            var lines = context.ShopOrders.AsNoTracking().Where(o => o.BusinessLocationId == locationId).StillHere()
                .SelectMany(o => o.Lines).Where(l => l.StockHeld);
            if (variants != null)
            {
                lines = lines.Where(l => variants.Contains(l.ShopVariantId));
            }
            var promised = await lines.GroupBy(l => l.ShopVariantId).Select(g => new { g.Key, Count = g.Sum(l => l.Quantity - l.RefundedQuantity - l.SentQuantity) })
                .ToDictionaryAsync(g => g.Key, g => g.Count, cancellationToken);
            // And what is held for a change to an order while its customer pays the difference: on the shelf, and spoken for
            var waiting = await context.ShopOrderChanges.AsNoTracking().Where(c => c.Status == ShopOrderChangeStatuses.Waiting && c.InJson != null
                && context.ShopOrders.Any(o => o.ShopOrderId == c.ShopOrderId && o.BusinessLocationId == locationId)).ToListAsync(cancellationToken);
            foreach (var thing in waiting.SelectMany(c => c.Ins()).Where(i => i.Held && (variants == null || variants.Contains(i.VariantId))))
            {
                promised[thing.VariantId] = promised.GetValueOrDefault(thing.VariantId) + thing.Quantity;
            }
            return promised;
        }

        public static async Task<ShopStockModel> ShopStockAsync(this ElysianContext context, Guid locationId, CancellationToken cancellationToken, Guid? itemId = null)
        {
            var items = await context.ShopItems.AsNoTracking().Include(i => i.Variants).Where(i => i.Kind == ShopItemKinds.Good && (itemId == null || i.ShopItemId == itemId))
                .OrderBy(i => i.SortOrder).ThenBy(i => i.Name).ThenBy(i => i.ShopItemId).ToListAsync(cancellationToken);
            var stock = (await context.ShopStock.AsNoTracking().Where(s => s.BusinessLocationId == locationId).ToListAsync(cancellationToken))
                .ToDictionary(s => s.ShopVariantId);
            var promised = await context.PromisedAsync(locationId, null, cancellationToken);
            var lowAt = await context.ShopSettings.AsNoTracking().Select(s => s.LowStockAt).FirstOrDefaultAsync(cancellationToken);
            var owed = await context.OwedAsync(locationId, cancellationToken);
            var waiting = await context.ShopStockWatches.AsNoTracking().Where(w => w.ToldAt == null).GroupBy(w => w.ShopVariantId).Select(g => new { g.Key, Count = g.Count() })
                .ToDictionaryAsync(g => g.Key, g => g.Count, cancellationToken);
            var rows = new List<ShopStockRow>();
            foreach (var item in items)
            {
                var groups = ShopOptions.Read(item.OptionsJson);
                foreach (var variant in item.Variants.Where(v => !v.IsDeleted && !v.IsHidden).OrderBy(v => v.SortOrder).ThenBy(v => v.ShopVariantId))
                {
                    var row = stock.GetValueOrDefault(variant.ShopVariantId);
                    rows.Add(new ShopStockRow(item.ShopItemId, item.Name, variant.ShopVariantId, ShopOptions.Label(groups, variant.Key), item.TracksStock,
                        item.TracksStock ? row?.Available : null, row?.IsSoldOut ?? false, row?.NotSold ?? false, variant.IsSoldOut, item.Status == ShopItemStatuses.Active)
                    {
                        Sku = variant.Sku, Barcode = variant.Barcode, Promised = promised.GetValueOrDefault(variant.ShopVariantId), SetAside = row?.SetAside ?? 0,
                        Incoming = row?.Incoming ?? 0, IncomingOn = row?.IncomingOn, LowAt = item.LowStockAt ?? lowAt,
                        Owed = owed.GetValueOrDefault(new(locationId, variant.ShopVariantId))?.Quantity ?? 0, OwedOn = owed.GetValueOrDefault(new(locationId, variant.ShopVariantId))?.On,
                        Waiting = waiting.GetValueOrDefault(variant.ShopVariantId),
                    });
                }
            }
            return new ShopStockModel(locationId, rows) { LowStockAt = lowAt };
        }
    }

    /// <summary>What one location has of everything: the counts, and its own "sold out" and "not sold here" switches</summary>
    /// <param name="ItemId">Only this item's rows, for its own page</param>
    [Authorize(Policy = PolicyNames.OrderRead)]
    public record GetShopStockQuery(Guid LocationId, Guid? ItemId = null) : IRequest<ShopStockModel>;

    public class GetShopStockQueryHandler(ElysianContext context) : IRequestHandler<GetShopStockQuery, ShopStockModel>
    {
        public async Task<ShopStockModel> Handle(GetShopStockQuery request, CancellationToken cancellationToken)
        {
            var location = await context.BusinessLocationAsync(request.LocationId, cancellationToken);
            return await context.ShopStockAsync(location.BusinessLocationId, cancellationToken, request.ItemId);
        }
    }

    /// <param name="Available">Only ever sent by a page left open from before counts were changed by <see cref="ChangeShopStockCommand"/>, and refused</param>
    public sealed record ShopStockInput(Guid VariantId, int? Available, bool SoldOut, bool NotSold);

    /// <summary>
    /// The switches of one location, for the rows given: sold out, not sold here. The order desk's own switch
    /// too ("we've run out of the lemon ones"), so whoever is behind the counter can use it. It never sets a
    /// count: a number from a page is only right for the moment the page was read.
    /// </summary>
    [Authorize(Policy = PolicyNames.OrderWrite)]
    public record SaveShopStockCommand(Guid LocationId, IReadOnlyList<ShopStockInput>? Rows) : IRequest<ShopStockModel>;

    public class SaveShopStockCommandValidator : AbstractValidator<SaveShopStockCommand>
    {
        public SaveShopStockCommandValidator()
        {
            RuleFor(v => v.Rows).NotEmpty().WithMessage("Nothing was changed.")
                .Must(r => (r?.Count ?? 0) <= ShopItem.MaxPerSite * 4).WithMessage("That is too many at once. Save a few at a time.")
                .Must(r => (r ?? []).All(x => x.Available == null)).WithMessage(ShopStocks.OldPage)
                .Must(r => (r ?? []).Select(x => x.VariantId).Distinct().Count() == (r?.Count ?? 0)).WithMessage("Something is in the list twice.");
        }
    }

    public class SaveShopStockCommandHandler(ElysianContext context) : IRequestHandler<SaveShopStockCommand, ShopStockModel>
    {
        public async Task<ShopStockModel> Handle(SaveShopStockCommand request, CancellationToken cancellationToken)
        {
            var location = await context.BusinessLocationAsync(request.LocationId, cancellationToken);
            var rows = request.Rows!;
            var ids = rows.Select(r => r.VariantId).ToList();
            if (await context.ShopVariants.CountAsync(v => ids.Contains(v.ShopVariantId), cancellationToken) != ids.Count)
            {
                throw new CustomValidationException([new ValidationFailure(nameof(request.Rows), ShopStocks.NoSuchVariant)]);
            }

            var stock = await context.ShopStock.Where(s => s.BusinessLocationId == location.BusinessLocationId && ids.Contains(s.ShopVariantId))
                .ToDictionaryAsync(s => s.ShopVariantId, cancellationToken);
            foreach (var input in rows)
            {
                if (!stock.TryGetValue(input.VariantId, out var row))
                {
                    row = new ShopStock { ShopStockId = Guid.NewGuid(), ShopVariantId = input.VariantId, BusinessLocationId = location.BusinessLocationId };
                    context.ShopStock.Add(row);
                }
                (row.IsSoldOut, row.NotSold) = (input.SoldOut, input.NotSold);
            }
            await context.SaveChangesAsync(cancellationToken);
            return await context.ShopStockAsync(location.BusinessLocationId, cancellationToken);
        }
    }

    public static class ShopStockChanges
    {
        /// <summary>So many more: a delivery, or something brought back</summary>
        public const string Add = "add";

        /// <summary>So many fewer: broken, lost, used, or sold at the counter</summary>
        public const string Take = "take";

        /// <summary>What is on the shelf, counted. Also how counting begins at a location.</summary>
        public const string Count = "count";
        public const string SetAside = "set-aside";
        public const string PutBack = "put-back";

        /// <summary>How many are on the way, and when</summary>
        public const string Expect = "expect";

        /// <summary>This location stops counting it</summary>
        public const string Stop = "stop";

        public static readonly IReadOnlyList<string> All = [Add, Take, Count, SetAside, PutBack, Expect, Stop];
    }

    /// <param name="Kind">One of <see cref="ShopStockChanges"/></param>
    /// <param name="Quantity">How many; for a count, how many are on the shelf</param>
    /// <param name="Shown">For a count: the number on the shelf the page was showing, null when it wasn't counted</param>
    /// <param name="Reason">For adding and taking away: one of <see cref="ShopStockReasons.ForAdding"/> or <see cref="ShopStockReasons.ForTaking"/></param>
    /// <param name="On">For what is on the way: the day it is expected</param>
    public sealed record ShopStockChange(Guid VariantId, string? Kind, int Quantity, int? Shown = null, string? Reason = null, DateOnly? On = null);

    /// <summary>
    /// Changes what one location has. Each change is a difference, never a number to put in place of another:
    /// a count is the difference from the number its page was showing, so what was sold while someone was
    /// counting is still sold. All of it is saved with its history, or none of it.
    /// </summary>
    /// <param name="Key">Made by the page for one press of the button: the same change arriving again is made once</param>
    [Authorize(Policy = PolicyNames.OrderWrite)]
    public record ChangeShopStockCommand(Guid LocationId, string? Key, IReadOnlyList<ShopStockChange>? Changes, string? Note = null) : IRequest<ShopStockModel>;

    public class ChangeShopStockCommandValidator : AbstractValidator<ChangeShopStockCommand>
    {
        public ChangeShopStockCommandValidator()
        {
            RuleFor(v => v.Key).Must(k => k != null && Stays.StayGuests.RequestId().IsMatch(k)).WithMessage("Something went wrong. Reload the page and try again.");
            RuleFor(v => v.Note).Must(n => (SiteTestimonials.CleanLine(n)?.Length ?? 0) <= ShopStockMove.MaxNoteLength)
                .WithMessage($"A note must be {ShopStockMove.MaxNoteLength} characters or fewer.");
            RuleFor(v => v.Changes).NotEmpty().WithMessage("Nothing was changed.")
                .Must(c => (c?.Count ?? 0) <= 200).WithMessage("That is too many at once. Save a few at a time.")
                .Must(c => (c ?? []).Select(x => x.VariantId).Distinct().Count() == (c?.Count ?? 0)).WithMessage("Something is in the list twice.");
            RuleForEach(v => v.Changes).ChildRules(change =>
            {
                change.RuleFor(c => c.Kind).Must(k => k != null && ShopStockChanges.All.Contains(k)).WithMessage("Choose what to change.");
                change.RuleFor(c => c.Quantity).InclusiveBetween(1, ShopStock.MaxCount)
                    .When(c => c.Kind is ShopStockChanges.Add or ShopStockChanges.Take or ShopStockChanges.SetAside or ShopStockChanges.PutBack)
                    .WithMessage($"Type a whole number between 1 and {ShopStock.MaxCount:N0}.");
                change.RuleFor(c => c.Quantity).InclusiveBetween(0, ShopStock.MaxCount).When(c => c.Kind is ShopStockChanges.Count or ShopStockChanges.Expect)
                    .WithMessage($"Type a whole number between 0 and {ShopStock.MaxCount:N0}.");
                change.RuleFor(c => c.Reason).Must(r => r != null && ShopStockReasons.ForAdding.Contains(r)).When(c => c.Kind == ShopStockChanges.Add).WithMessage("Choose why.");
                change.RuleFor(c => c.Reason).Must(r => r != null && ShopStockReasons.ForTaking.Contains(r)).When(c => c.Kind == ShopStockChanges.Take).WithMessage("Choose why.");
            });
        }
    }

    public class ChangeShopStockCommandHandler(ElysianContext context, IClaimsPrincipalAccessor user, TimeProvider timeProvider)
        : IRequestHandler<ChangeShopStockCommand, ShopStockModel>
    {
        public async Task<ShopStockModel> Handle(ChangeShopStockCommand request, CancellationToken cancellationToken)
        {
            var location = (await context.BusinessLocationAsync(request.LocationId, cancellationToken)).BusinessLocationId;
            var changes = request.Changes!;
            var ids = changes.Select(c => c.VariantId).ToList();
            var counted = await context.ShopVariants.AsNoTracking().Where(v => ids.Contains(v.ShopVariantId)).Select(v => new { v.ShopVariantId, v.Item.TracksStock })
                .ToDictionaryAsync(v => v.ShopVariantId, v => v.TracksStock, cancellationToken);
            if (counted.Count != ids.Count)
            {
                throw Refused(ShopStocks.NoSuchVariant);
            }
            if (counted.Values.Any(tracks => !tracks))
            {
                throw Refused(ShopStocks.NotCountedItem);
            }

            await EnsureRowsAsync(location, ids, cancellationToken);
            if (!context.Database.IsRelational())
            {
                if (!await context.ShopStockMoves.AnyAsync(m => m.RequestKey == request.Key, cancellationToken))
                {
                    await ApplyAsync(request, location, ids, cancellationToken);
                }
                return await context.ShopStockAsync(location, cancellationToken);
            }

            try
            {
                await context.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
                {
                    Forget();
                    await using var transaction = await context.Database.BeginTransactionAsync(cancellationToken);
                    // Holds the rows until this is over: an order taking one of them waits, and what is read next is the truth
                    await context.ShopStock.Where(s => s.BusinessLocationId == location && ids.Contains(s.ShopVariantId))
                        .ExecuteUpdateAsync(set => set.SetProperty(s => s.SetAside, s => s.SetAside), cancellationToken);
                    if (await context.ShopStockMoves.AnyAsync(m => m.RequestKey == request.Key, cancellationToken))
                    {
                        return;
                    }
                    await ApplyAsync(request, location, ids, cancellationToken);
                    await transaction.CommitAsync(cancellationToken);
                });
            }
            catch (DbUpdateException ex) when (ex.InnerException is SqlException { Number: 2601 or 2627 } sql && sql.Message.Contains(ShopStockMove.RequestIndex, StringComparison.Ordinal))
            {
                // The same press, twice at once: the other one made the change
                Forget();
            }
            return await context.ShopStockAsync(location, cancellationToken);
        }

        private async Task ApplyAsync(ChangeShopStockCommand request, Guid location, List<Guid> ids, CancellationToken cancellationToken)
        {
            var rows = await context.ShopStock.Where(s => s.BusinessLocationId == location && ids.Contains(s.ShopVariantId)).ToDictionaryAsync(s => s.ShopVariantId, cancellationToken);
            var promised = await context.PromisedAsync(location, ids, cancellationToken);
            var (now, by, note) = (timeProvider.GetUtcNow(), SiteTestimonials.CleanLine(user.UserName), SiteTestimonials.CleanLine(request.Note));
            foreach (var change in request.Changes!)
            {
                var row = rows[change.VariantId];
                void Write(string bucket, int quantity, int? after, string reason) => context.ShopStockMoves.Add(new ShopStockMove
                {
                    ShopStockMoveId = Guid.NewGuid(), ShopVariantId = change.VariantId, BusinessLocationId = location, Bucket = bucket, Quantity = quantity, After = after,
                    Reason = reason, Note = note, By = by, At = now, RequestKey = request.Key,
                });
                void Sell(int difference, string reason)
                {
                    row.Available += difference;
                    if (row.Available > ShopStock.MaxCount)
                    {
                        throw Refused(ShopStocks.TooMany);
                    }
                    Write(ShopStockBuckets.Sell, difference, row.Available, reason);
                }

                var onHand = row.Available + promised.GetValueOrDefault(change.VariantId) + row.SetAside;
                if (row.Available == null && change.Kind is not (ShopStockChanges.Count or ShopStockChanges.Expect or ShopStockChanges.Stop))
                {
                    throw Refused(ShopStocks.NotCounted);
                }
                switch (change.Kind)
                {
                    case ShopStockChanges.Add:
                        Sell(change.Quantity, change.Reason!);
                        if (change.Reason == ShopStockReasons.Received && row.Incoming > 0)
                        {
                            // What was on the way has come, or some of it
                            var came = Math.Min(row.Incoming, change.Quantity);
                            row.Incoming -= came;
                            row.IncomingOn = row.Incoming == 0 ? null : row.IncomingOn;
                            Write(ShopStockBuckets.Incoming, -came, row.Incoming, ShopStockReasons.Received);
                        }
                        break;

                    case ShopStockChanges.Take:
                        // What is promised can be broken too, and then the shop is short. What isn't there can't be.
                        if (change.Quantity > onHand - row.SetAside)
                        {
                            throw Refused(ShopStocks.TooManyTaken);
                        }
                        Sell(-change.Quantity, change.Reason!);
                        break;

                    case ShopStockChanges.Count when row.Available == null:
                        if (change.Shown != null)
                        {
                            throw Refused(ShopStocks.NotCounted);
                        }
                        row.Available = 0;
                        Sell(change.Quantity - promised.GetValueOrDefault(change.VariantId) - row.SetAside, ShopStockReasons.Counted);
                        break;

                    case ShopStockChanges.Count:
                        if (change.Shown is not { } shown)
                        {
                            throw Refused(ShopStocks.AlreadyCounted);
                        }
                        if (change.Quantity != shown)
                        {
                            Sell(change.Quantity - shown, ShopStockReasons.Counted);
                        }
                        break;

                    case ShopStockChanges.SetAside:
                        if (change.Quantity > row.Available)
                        {
                            throw Refused(ShopStocks.TooManyAside);
                        }
                        Sell(-change.Quantity, ShopStockReasons.SetAside);
                        row.SetAside += change.Quantity;
                        Write(ShopStockBuckets.Aside, change.Quantity, row.SetAside, ShopStockReasons.SetAside);
                        break;

                    case ShopStockChanges.PutBack:
                        if (change.Quantity > row.SetAside)
                        {
                            throw Refused(ShopStocks.TooManyBack);
                        }
                        Sell(change.Quantity, ShopStockReasons.PutBack);
                        row.SetAside -= change.Quantity;
                        Write(ShopStockBuckets.Aside, -change.Quantity, row.SetAside, ShopStockReasons.PutBack);
                        break;

                    case ShopStockChanges.Expect:
                        var on = change.Quantity == 0 ? null : change.On;
                        if (row.Incoming != change.Quantity || row.IncomingOn != on)
                        {
                            Write(ShopStockBuckets.Incoming, change.Quantity - row.Incoming, change.Quantity, ShopStockReasons.Expected);
                            (row.Incoming, row.IncomingOn) = (change.Quantity, on);
                        }
                        break;

                    case ShopStockChanges.Stop when row.Available is { } left:
                        Write(ShopStockBuckets.Sell, -left, null, ShopStockReasons.Stopped);
                        (row.Available, row.SetAside, row.LowToldAt) = (null, 0, null);
                        break;
                }
            }
            await context.SaveChangesAsync(cancellationToken);
        }

        /// <summary>The rows the change locks have to be there first; another request may make one in the same moment</summary>
        private async Task EnsureRowsAsync(Guid location, List<Guid> ids, CancellationToken cancellationToken)
        {
            for (var attempt = 0; attempt < 2; attempt++)
            {
                var have = await context.ShopStock.AsNoTracking().Where(s => s.BusinessLocationId == location && ids.Contains(s.ShopVariantId)).Select(s => s.ShopVariantId).ToListAsync(cancellationToken);
                if (have.Count == ids.Count)
                {
                    return;
                }
                context.ShopStock.AddRange(ids.Except(have).Select(id => new ShopStock { ShopStockId = Guid.NewGuid(), ShopVariantId = id, BusinessLocationId = location }));
                try
                {
                    await context.SaveChangesAsync(cancellationToken);
                    return;
                }
                catch (DbUpdateException) when (attempt == 0)
                {
                    Forget();
                }
            }
        }

        /// <summary>Lets go of what this request read or meant to save, so the next attempt reads the rows as they are</summary>
        private void Forget()
        {
            foreach (var entry in context.ChangeTracker.Entries().Where(e => e.Entity is ShopStock or ShopStockMove).ToList())
            {
                entry.State = EntityState.Detached;
            }
        }

        private static CustomValidationException Refused(string message) => new([new ValidationFailure(nameof(ChangeShopStockCommand.Changes), message)]);
    }

    /// <summary>What changed the counts: when, what, how many, why and who. For one location or all, one item or all, newest first.</summary>
    [Authorize(Policy = PolicyNames.OrderRead)]
    public record GetShopStockHistoryQuery(Guid? LocationId = null, Guid? ItemId = null, int Page = 1) : IRequest<ShopStockHistoryModel>;

    public class GetShopStockHistoryQueryHandler(ElysianContext context) : IRequestHandler<GetShopStockHistoryQuery, ShopStockHistoryModel>
    {
        public async Task<ShopStockHistoryModel> Handle(GetShopStockHistoryQuery request, CancellationToken cancellationToken)
        {
            var page = Math.Clamp(request.Page, 1, 1000);
            // Setting aside changes two numbers and is one thing done: its other half isn't shown
            var moves = context.ShopStockMoves.AsNoTracking()
                .Where(m => !(m.Bucket == ShopStockBuckets.Sell && (m.Reason == ShopStockReasons.SetAside || m.Reason == ShopStockReasons.PutBack))
                    && !(m.Bucket == ShopStockBuckets.Incoming && m.Reason == ShopStockReasons.Received));
            if (request.LocationId is { } location)
            {
                moves = moves.Where(m => m.BusinessLocationId == location);
            }
            if (request.ItemId is { } item)
            {
                var ids = await context.ShopVariants.AsNoTracking().Where(v => v.ShopItemId == item).Select(v => v.ShopVariantId).ToListAsync(cancellationToken);
                moves = moves.Where(m => ids.Contains(m.ShopVariantId));
            }
            var found = await moves.OrderByDescending(m => m.At).ThenByDescending(m => m.ShopStockMoveId).Skip((page - 1) * ShopStocks.HistoryPage).Take(ShopStocks.HistoryPage + 1)
                .ToListAsync(cancellationToken);
            var lines = found.Take(ShopStocks.HistoryPage).ToList();

            var variantIds = lines.Select(m => m.ShopVariantId).Distinct().ToList();
            var variants = await context.ShopVariants.AsNoTracking().Where(v => variantIds.Contains(v.ShopVariantId))
                .Select(v => new { v.ShopVariantId, v.Key, v.ShopItemId, v.Item.Name, v.Item.OptionsJson }).ToDictionaryAsync(v => v.ShopVariantId, cancellationToken);
            var orderIds = lines.Where(m => m.ShopOrderId != null).Select(m => m.ShopOrderId!.Value).Distinct().ToList();
            var orders = await context.ShopOrders.AsNoTracking().Where(o => orderIds.Contains(o.ShopOrderId)).ToDictionaryAsync(o => o.ShopOrderId, o => o.Number, cancellationToken);
            var locations = await context.BusinessLocations.AsNoTracking().ToDictionaryAsync(l => l.BusinessLocationId, l => l.Name, cancellationToken);
            var sources = lines.Where(m => m.SourceId != null).Select(m => m.SourceId!.Value).Distinct().ToList();
            var purchases = await context.ShopPurchases.AsNoTracking().Where(p => sources.Contains(p.ShopPurchaseId)).ToDictionaryAsync(p => p.ShopPurchaseId, p => p.Number, cancellationToken);

            return new ShopStockHistoryModel([.. lines.Select(m =>
            {
                var variant = variants.GetValueOrDefault(m.ShopVariantId);
                return new ShopStockHistoryLine(m.ShopStockMoveId, m.At, variant?.ShopItemId ?? Guid.Empty, variant?.Name ?? "Something that was deleted",
                    variant == null ? string.Empty : ShopOptions.Label(ShopOptions.Read(variant.OptionsJson), variant.Key), m.BusinessLocationId,
                    locations.GetValueOrDefault(m.BusinessLocationId) ?? "A location that was removed", m.Bucket, m.Quantity, m.After, m.Reason, m.Note, m.By, m.ShopOrderId,
                    m.ShopOrderId is { } order && orders.TryGetValue(order, out var number) ? number : null)
                {
                    OtherLocation = m.OtherLocationId is { } other ? locations.GetValueOrDefault(other) ?? "A location that was removed" : null,
                    PurchaseId = m.SourceId is { } source && purchases.ContainsKey(source) ? source : null,
                    PurchaseNumber = m.SourceId is { } bought && purchases.TryGetValue(bought, out var its) ? its : null,
                };
            })], page, found.Count > ShopStocks.HistoryPage);
        }
    }
}
