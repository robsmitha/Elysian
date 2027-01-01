using Elysian.Application.Exceptions;
using Elysian.Application.Features.Business;
using Elysian.Application.Features.Stays;
using Elysian.Application.Features.Testimonials;
using Elysian.Application.Interfaces;
using Elysian.Domain.Data;
using Elysian.Domain.Security;
using Elysian.Infrastructure.Context;
using FluentValidation;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace Elysian.Application.Features.Shop
{
    /// <param name="Kinds">How many different things it is of, and how many of those have been counted</param>
    public sealed record ShopCountSummary(Guid Id, Guid LocationId, string LocationName, string Scope, string ScopeName, string Status, DateTimeOffset StartedAt, string? StartedBy,
        DateTimeOffset? EndedAt, string? EndedBy, int Kinds, int Counted);

    public sealed record ShopCountEntryModel(Guid Id, int Quantity, DateTimeOffset At, string? By);

    /// <param name="Total">What the entries add up to; null when nobody has counted it</param>
    /// <param name="Expected">What the shelf should have held as it was last counted; null when it wasn't being counted here. Only for whoever approves.</param>
    /// <param name="Moved">Some of it was sold or came in between one entry and the next, so the sum may be out: worth counting again</param>
    public sealed record ShopCountRow(Guid ItemId, Guid VariantId, string Name, string Label, string? Sku, string? Barcode, int? Total, IReadOnlyList<ShopCountEntryModel> Entries,
        int? Expected, int? Difference, long? CostCents, bool Moved);

    /// <param name="CanApprove">Whoever is asking may put the differences in stock, and is sent what was expected and what things cost</param>
    public sealed record ShopCountModel(ShopCountSummary Summary, IReadOnlyList<ShopCountRow> Rows, bool CanApprove);

    public static class ShopCounts
    {
        public const string NotFound = "That count isn't here any more.";
        public const string Over = "This count is finished. Reload the page.";
        public const string AlreadyOpen = "A count is already open at this location. Join it, or finish it first.";
        public const string NothingToCount = "Nothing there is being counted. Turn counting on for an item on its Stock page first.";
        public const string NothingCounted = "Nothing has been counted yet.";

        public static async Task<ShopCount> ShopCountAsync(this ElysianContext context, Guid id, CancellationToken cancellationToken) =>
            await context.ShopCounts.FirstOrDefaultAsync(c => c.ShopCountId == id, cancellationToken) ?? throw new NotFoundException(NotFound);

        /// <summary>What a count is of. Hidden choices and services aren't on a shelf anyone looks at.</summary>
        public static IQueryable<ShopVariant> In(this IQueryable<ShopVariant> variants, string scope, Guid? id) => variants
            .Where(v => !v.IsHidden && v.Item.TracksStock && v.Item.Kind == ShopItemKinds.Good
                && (scope == ShopCountScopes.All || (scope == ShopCountScopes.Category && v.Item.ShopCategoryId == id) || (scope == ShopCountScopes.Supplier && v.Item.ShopSupplierId == id)));

        /// <summary>
        /// How far the shelf is from what it should have held: the entries together, against what was expected as the last of
        /// them was made. What sells after that lowers the shelf and the number alike.
        /// </summary>
        public static int? Difference(IReadOnlyList<ShopCountEntry> entries) =>
            entries.Count == 0 || entries.MaxBy(e => e.At)!.Expected is not { } expected ? null : entries.Sum(e => e.Quantity) - expected;

        public static bool Moved(IReadOnlyList<ShopCountEntry> entries) => entries.Select(e => e.Expected).Distinct().Count() > 1;

        public static async Task<ShopCountModel> ToModelAsync(this ElysianContext context, ShopCount count, bool approves, CancellationToken cancellationToken)
        {
            var entries = (await context.ShopCountEntries.AsNoTracking().Where(e => e.ShopCountId == count.ShopCountId).OrderBy(e => e.At).ToListAsync(cancellationToken)).ToLookup(e => e.ShopVariantId);
            var variants = await context.ShopVariants.AsNoTracking().Include(v => v.Item).In(count.Scope, count.ScopeId).ToListAsync(cancellationToken);
            // Something found on the shelf that isn't part of what is being counted, and was counted all the same
            var others = entries.Select(e => e.Key).Except(variants.Select(v => v.ShopVariantId)).ToList();
            variants.AddRange(await context.ShopVariants.AsNoTracking().Include(v => v.Item).Where(v => others.Contains(v.ShopVariantId)).ToListAsync(cancellationToken));
            var place = await context.BusinessLocations.AsNoTracking().Where(l => l.BusinessLocationId == count.BusinessLocationId).Select(l => l.Name).FirstOrDefaultAsync(cancellationToken);
            var rows = variants.OrderBy(v => v.Item.SortOrder).ThenBy(v => v.Item.Name, StringComparer.OrdinalIgnoreCase).ThenBy(v => v.ShopItemId).ThenBy(v => v.SortOrder).Select(v =>
            {
                var mine = entries[v.ShopVariantId].ToList();
                return new ShopCountRow(v.ShopItemId, v.ShopVariantId, v.Item.Name, ShopOptions.Label(ShopOptions.Read(v.Item.OptionsJson), v.Key), v.Sku, v.Barcode,
                    mine.Count == 0 ? null : mine.Sum(e => e.Quantity), [.. mine.Select(e => new ShopCountEntryModel(e.ShopCountEntryId, e.Quantity, e.At, e.By))],
                    approves ? mine.MaxBy(e => e.At)?.Expected : null, approves ? Difference(mine) : null, approves ? v.CostCents : null, Moved(mine));
            }).ToList();
            return new(new(count.ShopCountId, count.BusinessLocationId, place ?? "A location that was removed", count.Scope, count.ScopeName, count.Status, count.StartedAt, count.StartedBy,
                count.EndedAt, count.EndedBy, rows.Count, rows.Count(r => r.Total != null)), rows, approves);
        }

        /// <summary>Counts nobody finished are closed after a month. They change nothing.</summary>
        public static async Task CloseOldCountsAsync(this ElysianContext context, DateTimeOffset now, CancellationToken cancellationToken)
        {
            var old = now.AddDays(-ShopCount.KeepOpenDays);
            foreach (var count in await context.ShopCounts.Where(c => c.Status == ShopCountStatuses.Open && c.StartedAt < old).ToListAsync(cancellationToken))
            {
                (count.Status, count.EndedAt) = (ShopCountStatuses.Dropped, now);
            }
            await context.SaveChangesAsync(cancellationToken);
        }
    }

    /// <summary>The counts being made, and the last fifty that ended</summary>
    [Authorize(Policy = PolicyNames.OrderRead)]
    public record GetShopCountsQuery : IRequest<IReadOnlyList<ShopCountSummary>>;

    public class GetShopCountsQueryHandler(ElysianContext context) : IRequestHandler<GetShopCountsQuery, IReadOnlyList<ShopCountSummary>>
    {
        public async Task<IReadOnlyList<ShopCountSummary>> Handle(GetShopCountsQuery request, CancellationToken cancellationToken)
        {
            var counts = await context.ShopCounts.AsNoTracking().OrderByDescending(c => c.Status == ShopCountStatuses.Open).ThenByDescending(c => c.StartedAt).Take(50).ToListAsync(cancellationToken);
            var ids = counts.Select(c => c.ShopCountId).ToList();
            var counted = await context.ShopCountEntries.AsNoTracking().Where(e => ids.Contains(e.ShopCountId)).Select(e => new { e.ShopCountId, e.ShopVariantId }).Distinct()
                .GroupBy(e => e.ShopCountId).Select(g => new { g.Key, Count = g.Count() }).ToDictionaryAsync(g => g.Key, g => g.Count, cancellationToken);
            var places = await context.BusinessLocations.AsNoTracking().ToDictionaryAsync(l => l.BusinessLocationId, l => l.Name, cancellationToken);
            var list = new List<ShopCountSummary>();
            foreach (var c in counts)
            {
                var kinds = c.Status == ShopCountStatuses.Open ? await context.ShopVariants.In(c.Scope, c.ScopeId).CountAsync(cancellationToken) : 0;
                list.Add(new(c.ShopCountId, c.BusinessLocationId, places.GetValueOrDefault(c.BusinessLocationId) ?? "A location that was removed", c.Scope, c.ScopeName, c.Status, c.StartedAt,
                    c.StartedBy, c.EndedAt, c.EndedBy, kinds, counted.GetValueOrDefault(c.ShopCountId)));
            }
            return list;
        }
    }

    [Authorize(Policy = PolicyNames.OrderRead)]
    public record GetShopCountQuery(Guid Id) : IRequest<ShopCountModel>;

    public class GetShopCountQueryHandler(ElysianContext context, IClaimsPrincipalAccessor user, IIdentityService identity) : IRequestHandler<GetShopCountQuery, ShopCountModel>
    {
        public async Task<ShopCountModel> Handle(GetShopCountQuery request, CancellationToken cancellationToken) =>
            await context.ToModelAsync(await context.ShopCountAsync(request.Id, cancellationToken), await identity.MayAsync(user, PolicyNames.ProductWrite), cancellationToken);
    }

    /// <summary>Starts counting the shelves of one location. One count at a time there, which anyone on the desk can join.</summary>
    /// <param name="Scope">One of <see cref="ShopCountScopes"/></param>
    [Authorize(Policy = PolicyNames.OrderWrite)]
    public record StartShopCountCommand(Guid LocationId, string? Scope, Guid? ScopeId = null) : IRequest<ShopCountModel>;

    public class StartShopCountCommandValidator : AbstractValidator<StartShopCountCommand>
    {
        public StartShopCountCommandValidator()
        {
            RuleFor(v => v.Scope).Must(s => ShopCountScopes.Every.Contains(s)).WithMessage("Choose what to count.");
            RuleFor(v => v.ScopeId).NotNull().When(v => v.Scope == ShopCountScopes.Category).WithMessage("Choose a category.");
            RuleFor(v => v.ScopeId).NotNull().When(v => v.Scope == ShopCountScopes.Supplier).WithMessage("Choose a supplier.");
        }
    }

    public class StartShopCountCommandHandler(ElysianContext context, IClaimsPrincipalAccessor user, IIdentityService identity, TimeProvider clock)
        : IRequestHandler<StartShopCountCommand, ShopCountModel>
    {
        public async Task<ShopCountModel> Handle(StartShopCountCommand request, CancellationToken cancellationToken)
        {
            var location = await context.BusinessLocationAsync(request.LocationId, cancellationToken);
            await context.CloseOldCountsAsync(clock.GetUtcNow(), cancellationToken);
            var id = request.Scope == ShopCountScopes.All ? null : request.ScopeId;
            var name = request.Scope switch
            {
                ShopCountScopes.Category => await context.ShopCategories.Where(c => c.ShopCategoryId == id).Select(c => c.Name).FirstOrDefaultAsync(cancellationToken)
                    ?? throw ShopStockBook.Refused(ShopCatalogs.NoSuchCategory, nameof(request.ScopeId)),
                ShopCountScopes.Supplier => await context.ShopSuppliers.Where(s => s.ShopSupplierId == id).Select(s => s.Name).FirstOrDefaultAsync(cancellationToken)
                    ?? throw ShopStockBook.Refused(ShopSuppliers.NotFound, nameof(request.ScopeId)),
                _ => "Everything",
            };
            if (!await context.ShopVariants.In(request.Scope!, id).AnyAsync(cancellationToken))
            {
                throw new ConflictException(ShopCounts.NothingToCount);
            }
            if (await context.ShopCounts.AnyAsync(c => c.BusinessLocationId == location.BusinessLocationId && c.Status == ShopCountStatuses.Open, cancellationToken))
            {
                throw new ConflictException(ShopCounts.AlreadyOpen);
            }
            var count = new ShopCount
            {
                ShopCountId = Guid.NewGuid(), BusinessLocationId = location.BusinessLocationId, Scope = request.Scope!, ScopeId = id, ScopeName = name, StartedAt = clock.GetUtcNow(),
                StartedBy = SiteTestimonials.CleanLine(user.UserName),
            };
            context.ShopCounts.Add(count);
            try
            {
                await context.SaveChangesAsync(cancellationToken);
            }
            catch (DbUpdateException)
            {
                context.Entry(count).State = EntityState.Detached;
                throw new ConflictException(ShopCounts.AlreadyOpen);
            }
            return await context.ToModelAsync(count, await identity.MayAsync(user, PolicyNames.ProductWrite), cancellationToken);
        }
    }

    public sealed record ShopCounted(Guid VariantId, int Quantity);

    /// <summary>
    /// Writes down what someone found. Each is another entry: the same thing in two places adds up. What the shelf should
    /// have held is kept with it, read while nothing can be sold for a moment.
    /// </summary>
    /// <param name="Key">Made by the page for each thing written down</param>
    [Authorize(Policy = PolicyNames.OrderWrite)]
    public record AddToShopCountCommand(Guid Id, string? Key, IReadOnlyList<ShopCounted>? Entries) : IRequest<ShopCountModel>;

    public class AddToShopCountCommandValidator : AbstractValidator<AddToShopCountCommand>
    {
        public AddToShopCountCommandValidator()
        {
            RuleFor(v => v.Key).Must(k => k != null && StayGuests.RequestId().IsMatch(k)).WithMessage("Something went wrong. Reload the page and try again.");
            RuleFor(v => v.Entries).NotEmpty().WithMessage("Say how many there are.").Must(e => (e?.Count ?? 0) <= 200).WithMessage("That is too many at once. Save a few at a time.")
                .Must(e => (e ?? []).All(x => x.Quantity is >= 0 and <= ShopStock.MaxCount)).WithMessage($"Type a whole number between 0 and {ShopStock.MaxCount:N0}.")
                .Must(e => (e ?? []).Select(x => x.VariantId).Distinct().Count() == (e?.Count ?? 0)).WithMessage("Something is in the list twice.");
        }
    }

    public class AddToShopCountCommandHandler(ElysianContext context, IClaimsPrincipalAccessor user, IIdentityService identity, TimeProvider clock)
        : IRequestHandler<AddToShopCountCommand, ShopCountModel>
    {
        public async Task<ShopCountModel> Handle(AddToShopCountCommand request, CancellationToken cancellationToken)
        {
            var location = (await context.ShopCountAsync(request.Id, cancellationToken)).BusinessLocationId;
            var ids = request.Entries!.Select(e => e.VariantId).ToList();
            var known = await context.ShopVariants.AsNoTracking().Where(v => ids.Contains(v.ShopVariantId)).Select(v => v.Item.TracksStock).ToListAsync(cancellationToken);
            if (known.Count != ids.Count || known.Contains(false))
            {
                throw ShopStockBook.Refused(known.Count != ids.Count ? ShopStocks.NoSuchVariant : ShopStocks.NotCountedItem, nameof(request.Entries));
            }
            var by = SiteTestimonials.CleanLine(user.UserName);
            await new ShopStockBook(context, clock).OnceAsync([.. ids.Select(id => new ShopStockAt(location, id))],
                () => context.ShopCountEntries.AnyAsync(e => e.RequestKey == request.Key, cancellationToken), async sheet =>
                {
                    if (!await context.ShopCounts.AnyAsync(c => c.ShopCountId == request.Id && c.Status == ShopCountStatuses.Open, cancellationToken))
                    {
                        throw new ConflictException(ShopCounts.Over);
                    }
                    var promised = await context.PromisedAsync(location, ids, cancellationToken);
                    foreach (var entry in request.Entries!)
                    {
                        var row = sheet.Row(location, entry.VariantId);
                        context.ShopCountEntries.Add(new ShopCountEntry
                        {
                            ShopCountEntryId = Guid.NewGuid(), ShopCountId = request.Id, ShopVariantId = entry.VariantId, Quantity = entry.Quantity, At = sheet.Now, By = by, RequestKey = request.Key!,
                            Expected = row.Available + promised.GetValueOrDefault(entry.VariantId) + row.SetAside,
                        });
                    }
                }, request.Key, by, null, cancellationToken, ShopCountEntry.RequestIndex);
            return await context.ToModelAsync(await context.ShopCountAsync(request.Id, cancellationToken), await identity.MayAsync(user, PolicyNames.ProductWrite), cancellationToken);
        }
    }

    /// <summary>Takes entries back out: one written down by mistake, or everything counted of some things, to count them again</summary>
    /// <param name="EntryId">One entry</param>
    /// <param name="VariantIds">Or every entry of these</param>
    [Authorize(Policy = PolicyNames.OrderWrite)]
    public record RemoveFromShopCountCommand(Guid Id, Guid? EntryId = null, IReadOnlyList<Guid>? VariantIds = null) : IRequest<ShopCountModel>;

    public class RemoveFromShopCountCommandHandler(ElysianContext context, IClaimsPrincipalAccessor user, IIdentityService identity) : IRequestHandler<RemoveFromShopCountCommand, ShopCountModel>
    {
        public async Task<ShopCountModel> Handle(RemoveFromShopCountCommand request, CancellationToken cancellationToken)
        {
            var count = await context.ShopCountAsync(request.Id, cancellationToken);
            if (count.Status != ShopCountStatuses.Open)
            {
                throw new ConflictException(ShopCounts.Over);
            }
            var variants = request.VariantIds ?? [];
            context.ShopCountEntries.RemoveRange(await context.ShopCountEntries
                .Where(e => e.ShopCountId == count.ShopCountId && (e.ShopCountEntryId == request.EntryId || variants.Contains(e.ShopVariantId))).ToListAsync(cancellationToken));
            try
            {
                await context.SaveChangesAsync(cancellationToken);
            }
            catch (DbUpdateConcurrencyException)
            {
                // Somebody else took it out in the same moment
                context.ChangeTracker.Clear();
            }
            return await context.ToModelAsync(count, await identity.MayAsync(user, PolicyNames.ProductWrite), cancellationToken);
        }
    }

    /// <param name="Reason">One of <see cref="ApproveShopCountCommandValidator.Why"/>; left out, it isn't known</param>
    public sealed record ShopCountWhy(Guid VariantId, string? Reason);

    /// <summary>
    /// Puts what a count found in stock, as differences, so whatever was sold during it or since is still sold. What nobody
    /// counted is left alone. Pressed twice, it is done once.
    /// </summary>
    [Authorize(Policy = PolicyNames.ProductWrite)]
    public record ApproveShopCountCommand(Guid Id, IReadOnlyList<ShopCountWhy>? Reasons = null) : IRequest<ShopCountModel>;

    public class ApproveShopCountCommandValidator : AbstractValidator<ApproveShopCountCommand>
    {
        public static readonly IReadOnlyList<string> Why = [ShopStockReasons.Damaged, ShopStockReasons.Lost, ShopStockReasons.Found, ShopStockReasons.Counted];

        public ApproveShopCountCommandValidator() => RuleFor(v => v.Reasons).Must(r => (r ?? []).All(x => x.Reason == null || Why.Contains(x.Reason))).WithMessage("Choose why.")
            .Must(r => (r ?? []).Select(x => x.VariantId).Distinct().Count() == (r?.Count ?? 0)).WithMessage("Something is in the list twice.");
    }

    public class ApproveShopCountCommandHandler(ElysianContext context, IClaimsPrincipalAccessor user, TimeProvider clock) : IRequestHandler<ApproveShopCountCommand, ShopCountModel>
    {
        public async Task<ShopCountModel> Handle(ApproveShopCountCommand request, CancellationToken cancellationToken)
        {
            var look = await context.ShopCounts.AsNoTracking().FirstOrDefaultAsync(c => c.ShopCountId == request.Id, cancellationToken) ?? throw new NotFoundException(ShopCounts.NotFound);
            var location = look.BusinessLocationId;
            // Of things that are still there and still counted: something deleted during the count has no stock to change
            var ids = await context.ShopCountEntries.AsNoTracking().Where(e => e.ShopCountId == request.Id).Select(e => e.ShopVariantId).Distinct()
                .Where(id => context.ShopVariants.Any(v => v.ShopVariantId == id && v.Item.TracksStock)).ToListAsync(cancellationToken);
            if (look.Status == ShopCountStatuses.Dropped)
            {
                throw new ConflictException(ShopCounts.Over);
            }
            if (ids.Count == 0 && look.Status == ShopCountStatuses.Open)
            {
                throw new ConflictException(ShopCounts.NothingCounted);
            }
            var why = (request.Reasons ?? []).ToDictionary(r => r.VariantId, r => r.Reason);
            var by = SiteTestimonials.CleanLine(user.UserName);
            await new ShopStockBook(context, clock).OnceAsync([.. ids.Select(id => new ShopStockAt(location, id))],
                () => context.ShopCounts.AnyAsync(c => c.ShopCountId == request.Id && c.Status == ShopCountStatuses.Done, cancellationToken), async sheet =>
                {
                    var count = await context.ShopCountAsync(request.Id, cancellationToken);
                    if (count.Status != ShopCountStatuses.Open)
                    {
                        throw new ConflictException(ShopCounts.Over);
                    }
                    var entries = (await context.ShopCountEntries.AsNoTracking().Where(e => e.ShopCountId == request.Id).ToListAsync(cancellationToken)).ToLookup(e => e.ShopVariantId);
                    var promised = await context.PromisedAsync(location, ids, cancellationToken);
                    foreach (var id in ids)
                    {
                        var mine = entries[id].ToList();
                        if (mine.Count == 0)
                        {
                            continue;
                        }
                        var row = sheet.Row(location, id);
                        // Not counted here before: what is on the shelf less what is spoken for is where counting begins
                        var difference = row.Available == null ? mine.Sum(e => e.Quantity) - promised.GetValueOrDefault(id) - row.SetAside
                            : ShopCounts.Difference(mine) ?? mine.Sum(e => e.Quantity) - (row.Available.Value + promised.GetValueOrDefault(id) + row.SetAside);
                        if (difference == 0 && row.Available != null)
                        {
                            continue;
                        }
                        var reason = why.GetValueOrDefault(id) ?? ShopStockReasons.Counted;
                        // More than expected is never damaged or lost, and fewer is never found
                        reason = difference > 0 && reason != ShopStockReasons.Found || difference < 0 && reason == ShopStockReasons.Found || difference == 0 ? ShopStockReasons.Counted : reason;
                        sheet.Sell(location, id, difference, reason, count.ShopCountId);
                    }
                    (count.Status, count.EndedAt, count.EndedBy) = (ShopCountStatuses.Done, sheet.Now, by);
                }, null, by, null, cancellationToken);
            return await context.ToModelAsync(await context.ShopCountAsync(request.Id, cancellationToken), true, cancellationToken);
        }
    }

    /// <summary>Ends a count without changing anything</summary>
    [Authorize(Policy = PolicyNames.OrderWrite)]
    public record DropShopCountCommand(Guid Id) : IRequest<IReadOnlyList<ShopCountSummary>>;

    public class DropShopCountCommandHandler(ElysianContext context, ShopHolds holds, IClaimsPrincipalAccessor user, TimeProvider clock)
        : IRequestHandler<DropShopCountCommand, IReadOnlyList<ShopCountSummary>>
    {
        public async Task<IReadOnlyList<ShopCountSummary>> Handle(DropShopCountCommand request, CancellationToken cancellationToken)
        {
            var count = await context.ShopCountAsync(request.Id, cancellationToken);
            if (count.Status == ShopCountStatuses.Done)
            {
                throw new ConflictException(ShopCounts.Over);
            }
            (count.Status, count.EndedAt, count.EndedBy) = (ShopCountStatuses.Dropped, clock.GetUtcNow(), SiteTestimonials.CleanLine(user.UserName));
            if (!await holds.SaveAsync(cancellationToken))
            {
                throw new ConflictException(ShopCounts.Over);
            }
            return await new GetShopCountsQueryHandler(context).Handle(new(), cancellationToken);
        }
    }

    public sealed record ShopMoveLine(Guid VariantId, int Quantity);

    /// <summary>
    /// Moves stock from one location to another: one place goes down and the other up together, each with a line in the
    /// history that names the other. Only what can be sold moves, so nothing promised to an order leaves.
    /// </summary>
    [Authorize(Policy = PolicyNames.OrderWrite)]
    public record MoveShopStockCommand(Guid FromId, Guid ToId, string? Key, IReadOnlyList<ShopMoveLine>? Lines, string? Note = null) : IRequest<ShopStockModel>;

    public class MoveShopStockCommandValidator : AbstractValidator<MoveShopStockCommand>
    {
        public MoveShopStockCommandValidator()
        {
            RuleFor(v => v.Key).Must(k => k != null && StayGuests.RequestId().IsMatch(k)).WithMessage("Something went wrong. Reload the page and try again.");
            RuleFor(v => v.ToId).NotEqual(v => v.FromId).WithMessage("Choose two different locations.");
            RuleFor(v => v.Lines).NotEmpty().WithMessage("Choose what to move.").Must(l => (l?.Count ?? 0) <= 200).WithMessage("That is too many at once. Move a few at a time.")
                .Must(l => (l ?? []).All(x => x.Quantity is >= 1 and <= ShopStock.MaxCount)).WithMessage("Say how many of each to move, from 1.")
                .Must(l => (l ?? []).Select(x => x.VariantId).Distinct().Count() == (l?.Count ?? 0)).WithMessage("Something is in the list twice.");
            ShopCatalogRules.Line(RuleFor(v => v.Note), "A note", ShopStockMove.MaxNoteLength);
        }
    }

    public class MoveShopStockCommandHandler(ElysianContext context, IClaimsPrincipalAccessor user, TimeProvider clock) : IRequestHandler<MoveShopStockCommand, ShopStockModel>
    {
        public const string TooMany = "There aren't that many of {0} that can be sold there. What is promised to orders stays.";

        public async Task<ShopStockModel> Handle(MoveShopStockCommand request, CancellationToken cancellationToken)
        {
            var (from, to) = ((await context.BusinessLocationAsync(request.FromId, cancellationToken)).BusinessLocationId, (await context.BusinessLocationAsync(request.ToId, cancellationToken)).BusinessLocationId);
            var lines = request.Lines!;
            var ids = lines.Select(l => l.VariantId).ToList();
            var names = await context.ShopVariants.AsNoTracking().Where(v => ids.Contains(v.ShopVariantId)).Select(v => new { v.ShopVariantId, v.Item.Name, v.Item.TracksStock })
                .ToDictionaryAsync(v => v.ShopVariantId, cancellationToken);
            if (names.Count != ids.Count || names.Values.Any(n => !n.TracksStock))
            {
                throw ShopStockBook.Refused(names.Count != ids.Count ? ShopStocks.NoSuchVariant : ShopStocks.NotCountedItem, nameof(request.Lines));
            }
            await new ShopStockBook(context, clock).OnceAsync([.. ids.SelectMany(id => new[] { new ShopStockAt(from, id), new ShopStockAt(to, id) })],
                () => context.ShopStockMoves.AnyAsync(m => m.RequestKey == request.Key, cancellationToken), sheet =>
                {
                    foreach (var line in lines)
                    {
                        if ((sheet.Row(from, line.VariantId).Available ?? 0) < line.Quantity)
                        {
                            throw ShopStockBook.Refused(string.Format(TooMany, names[line.VariantId].Name), nameof(request.Lines));
                        }
                        sheet.Sell(from, line.VariantId, -line.Quantity, ShopStockReasons.Moved, other: to);
                        sheet.Sell(to, line.VariantId, line.Quantity, ShopStockReasons.Moved, other: from);
                    }
                    return Task.CompletedTask;
                }, request.Key, SiteTestimonials.CleanLine(user.UserName), SiteTestimonials.CleanLine(request.Note), cancellationToken);
            return await context.ShopStockAsync(from, cancellationToken);
        }
    }
}
