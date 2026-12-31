using System.Globalization;
using System.Text.Json.Serialization;
using Elysian.Application.Exceptions;
using Elysian.Application.Features.Business;
using Elysian.Domain.Data;
using Elysian.Domain.Security;
using Elysian.Infrastructure.Context;
using FluentValidation;
using FluentValidation.Results;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace Elysian.Application.Features.Shop
{
    /// <summary>What a customer is promised when a thing is sold beyond what a location has</summary>
    /// <param name="ReadyFrom">The day it is ready from; null when the shop gave no idea</param>
    public sealed record ShopPromise(DateOnly? ReadyFrom, bool Preorder);

    /// <summary>
    /// What happens when a location has none of a counted thing left: it stops (as everything did before), or
    /// orders are still taken and say when they will be ready. The cart, the hold that takes the stock and the
    /// item's page all ask here, so they can't disagree.
    /// </summary>
    public static class ShopPromises
    {
        public const int MaxLeadDays = 365;
        public const int MaxPastZero = 100_000;

        /// <summary>How far ahead a preorder can be for: two years, so a slip of the year is refused</summary>
        public const int MaxDaysAhead = 730;

        /// <summary>What selling beyond the count promises; null when it can't be sold beyond it</summary>
        /// <param name="today">The day it is at the location</param>
        public static ShopPromise? PastZero(this ShopItem item, DateOnly today) => item.WhenOut switch
        {
            ShopWhenOut.Continue => new ShopPromise(item.LeadDays is { } days ? today.AddDays(days) : null, false),
            // Once the day has come it is like anything else, whether or not the job that says so has run
            ShopWhenOut.Preorder when item.AvailableOn > today => new ShopPromise(item.AvailableOn, true),
            _ => null,
        };

        /// <summary>How many more can be sold beyond the count; null for no limit</summary>
        public static int? RoomPastZero(this ShopItem item, int available) => item.MostPastZero is { } most ? Math.Max(0, available + most) : null;

        /// <summary>
        /// The fewest a location must have for the hold to take so many. A thing promised from the shelf needs that
        /// many there: if someone else took the last, the customer is shown the new day, never moved to it unasked.
        /// </summary>
        public static int LeastToTake(int quantity, ShopPromise? promise, int? mostPastZero) =>
            promise == null ? quantity : mostPastZero is { } most ? quantity - most : int.MinValue;

        /// <summary>"March 3", or "March 3, 2027" when it isn't this year</summary>
        public static string Say(DateOnly day, DateOnly from) =>
            day.ToString(day.Year == from.Year ? "MMMM d" : "MMMM d, yyyy", CultureInfo.GetCultureInfo("en-US"));

        /// <summary>What a line of an order says of when it is ready: "Preorder, ready from March 3"; null for one that was there</summary>
        public static string? Words(DateOnly? readyFrom, bool preorder, DateOnly from) =>
            readyFrom is { } day ? preorder ? $"Preorder, ready from {Say(day, from)}" : $"Ready from about {Say(day, from)}" : null;

        /// <summary>The day it is for the shop as a whole: at its first location, or in UTC when it has none</summary>
        public static async Task<DateOnly> ShopTodayAsync(this ElysianContext context, TimeProvider clock, CancellationToken cancellationToken)
        {
            var first = await context.BusinessLocations.AsNoTracking().OrderBy(l => l.IsHidden).ThenBy(l => l.SortOrder).ThenBy(l => l.Name).FirstOrDefaultAsync(cancellationToken);
            return first?.Today(clock) ?? DateOnly.FromDateTime(clock.GetUtcNow().UtcDateTime);
        }

        /// <summary>Paid orders the shop still has to send or hand over that have a preorder of this item in them</summary>
        public static IQueryable<ShopOrder> WaitingFor(this ElysianContext context, Guid itemId) => context.ShopOrders
            .Where(o => (o.Status == ShopOrderStatuses.New || o.Status == ShopOrderStatuses.Preparing)
                && o.Lines.Any(l => l.ShopItemId == itemId && l.Preorder && l.Quantity > l.RefundedQuantity));

        /// <summary>Those of them that were given a different day from the one it is ready from now</summary>
        public static IQueryable<ShopOrder> PromisedAnotherDay(this ElysianContext context, Guid itemId, DateOnly day) => context.WaitingFor(itemId)
            .Where(o => o.Lines.Any(l => l.ShopItemId == itemId && l.Preorder && l.Quantity > l.RefundedQuantity && l.ReadyFrom != day));
    }

    /// <param name="Orders">Paid orders with a preorder of it in them, not yet handed over or sent</param>
    /// <param name="AnotherDay">How many of those were promised a different day from the one it is ready from now</param>
    public sealed record ShopItemWaiting(int Orders, int AnotherDay);

    // ---- What an item does when it runs out, and when it is running low

    /// <summary>What happens to an item when a location has none left, and at how many it is running low</summary>
    /// <param name="WhenOut">One of <see cref="ShopWhenOut"/></param>
    /// <param name="LeadDays">For one that keeps taking orders: how many days those take</param>
    /// <param name="AvailableOn">For a preorder: the day it is ready from</param>
    /// <param name="MostPastZero">The most each location sells beyond what it has; null for no limit</param>
    /// <param name="LowStockAt">Null for the shop's own number</param>
    [Authorize(Policy = PolicyNames.ProductWrite)]
    public record SaveShopItemWhenOutCommand(Guid Id, string? WhenOut, int? LeadDays = null, DateOnly? AvailableOn = null, int? MostPastZero = null, int? LowStockAt = null)
        : IRequest<ShopItemModel>;

    public class SaveShopItemWhenOutCommandValidator : AbstractValidator<SaveShopItemWhenOutCommand>
    {
        public SaveShopItemWhenOutCommandValidator()
        {
            RuleFor(v => v.WhenOut).Must(w => w != null && ShopWhenOut.All.Contains(w)).WithMessage("Choose what happens when it runs out.");
            RuleFor(v => v.LeadDays).Must(d => d is >= 1 and <= ShopPromises.MaxLeadDays).When(v => v.WhenOut == ShopWhenOut.Continue)
                .WithMessage($"Say how many days those orders take, from 1 to {ShopPromises.MaxLeadDays}.");
            RuleFor(v => v.AvailableOn).NotNull().When(v => v.WhenOut == ShopWhenOut.Preorder).WithMessage("Choose the day it will be ready from.");
            RuleFor(v => v.MostPastZero).Must(m => m is null or (>= 1 and <= ShopPromises.MaxPastZero)).When(v => v.WhenOut != ShopWhenOut.Stop)
                .WithMessage($"The most to take is between 1 and {ShopPromises.MaxPastZero:N0}. Leave it empty for no limit.");
            RuleFor(v => v.LowStockAt).Must(IsLowNumber).WithMessage(LowNumber);
        }

        public const string LowNumber = "Running low is a whole number between 0 and 1,000,000. Leave it empty for none.";

        public static bool IsLowNumber(int? value) => value is null or (>= 0 and <= ShopStock.MaxCount);
    }

    public class SaveShopItemWhenOutCommandHandler(ElysianContext context, ShopCatalogReader reader, TimeProvider clock) : IRequestHandler<SaveShopItemWhenOutCommand, ShopItemModel>
    {
        public const string DayPassed = "Choose a day after today.";
        public const string DayTooFar = "Choose a day in the next two years.";
        public const string ServiceHasNone = "A service is booked for a time, so there is no stock of it to run out.";

        public async Task<ShopItemModel> Handle(SaveShopItemWhenOutCommand request, CancellationToken cancellationToken)
        {
            var item = await context.ShopItemAsync(request.Id, cancellationToken);
            if (item.Kind == ShopItemKinds.Service)
            {
                throw new ConflictException(ServiceHasNone);
            }
            if (request.WhenOut == ShopWhenOut.Preorder)
            {
                var today = await context.ShopTodayAsync(clock, cancellationToken);
                var problem = request.AvailableOn <= today ? DayPassed : request.AvailableOn > today.AddDays(ShopPromises.MaxDaysAhead) ? DayTooFar : null;
                if (problem != null)
                {
                    throw new CustomValidationException([new ValidationFailure(nameof(request.AvailableOn), problem)]);
                }
            }

            // What belongs to another choice isn't kept: an item says one thing about running out
            item.WhenOut = request.WhenOut!;
            item.LeadDays = request.WhenOut == ShopWhenOut.Continue ? request.LeadDays : null;
            item.AvailableOn = request.WhenOut == ShopWhenOut.Preorder ? request.AvailableOn : null;
            item.MostPastZero = request.WhenOut == ShopWhenOut.Stop ? null : request.MostPastZero;
            item.LowStockAt = request.LowStockAt;
            item.ModifiedAt = DateTimeOffset.UtcNow;
            await context.SaveChangesAsync(cancellationToken);

            return await reader.ModelAsync(item, await reader.PublishAsync(item.Status == ShopItemStatuses.Active, cancellationToken), cancellationToken);
        }
    }

    /// <param name="Told">How many customers were emailed this time</param>
    /// <param name="Left">How many are still to be told: the page asks again until there are none</param>
    /// <param name="Failed">Of those told, how many emails couldn't be sent. Their orders say so.</param>
    public sealed record ShopWaitingTold(int Told, int Failed, int Left, ShopItemModel Item);

    /// <summary>
    /// Emails the customers waiting for a preorder whose day has moved: the new day, and how to cancel for a full
    /// refund. Only ever when the owner presses the button. An order says the day its customer was given, so it
    /// changes here and not when the item's day does. A few at a time; each is moved before its email goes, so a
    /// run cut short carries on from where it stopped and nobody is told twice.
    /// </summary>
    [Authorize(Policy = PolicyNames.ProductWrite)]
    public record TellShopItemWaitingCommand(Guid Id) : IRequest<ShopWaitingTold>;

    public class TellShopItemWaitingCommandHandler(ElysianContext context, ShopCatalogReader reader, ShopPayments payments, ShopHolds holds, TimeProvider clock)
        : IRequestHandler<TellShopItemWaitingCommand, ShopWaitingTold>
    {
        public const int AtOnce = 25;
        public const string NoDay = "This item isn't a preorder for a day to come, so there is no new day to tell anyone.";

        public async Task<ShopWaitingTold> Handle(TellShopItemWaitingCommand request, CancellationToken cancellationToken)
        {
            var item = await context.ShopItemAsync(request.Id, cancellationToken);
            if (item.WhenOut != ShopWhenOut.Preorder || item.AvailableOn is not { } day || day <= await context.ShopTodayAsync(clock, cancellationToken))
            {
                throw new ConflictException(NoDay);
            }

            var orders = await context.PromisedAnotherDay(item.ShopItemId, day).Include(o => o.Lines).OrderBy(o => o.Number).Take(AtOnce).ToListAsync(cancellationToken);
            var (told, failed) = (0, 0);
            foreach (var order in orders)
            {
                var was = order.ReadyFrom;
                foreach (var line in order.Lines.Where(l => l.ShopItemId == item.ShopItemId && l.Preorder))
                {
                    line.ReadyFrom = day;
                }
                order.ReadyFrom = order.Lines.Where(l => l.Quantity > l.RefundedQuantity).Max(l => l.ReadyFrom);
                payments.Note(order, ShopOrderEventKinds.Status, $"{item.Name} is now ready from {ShopPromises.Say(day, DateOnly.FromDateTime(clock.GetUtcNow().UtcDateTime))}. The customer is emailed the new date.",
                    ShopActors.Shop, null);
                if (!await holds.SaveAsync(cancellationToken))
                {
                    // Someone changed the order in the same moment; it is still one of those to tell
                    continue;
                }
                told++;
                if (!await payments.TellAsync(order, (o, link) => ShopEmails.CustomerDayMoved(o, order.ShopOrderId, item.Name, was, day, order, link, payments.MailSettings), null, cancellationToken))
                {
                    failed++;
                }
            }
            return new ShopWaitingTold(told, failed, await context.PromisedAnotherDay(item.ShopItemId, day).CountAsync(cancellationToken),
                await reader.ModelAsync(item, null, cancellationToken));
        }
    }

    // ---- The shop's own numbers

    /// <summary>At how many a thing is running low, for the whole shop, and whether an item's page says "Only 4 left"</summary>
    /// <param name="LowStockAt">Null for a shop that doesn't want to be told</param>
    [Authorize(Policy = PolicyNames.ProductWrite)]
    /// <param name="ReorderWeeks">How many weeks past a supplier's own days an order should last; left out, it stays as it is</param>
    public record SaveShopStockSettingsCommand(int? LowStockAt, bool ShowFewLeft, int? ReorderWeeks = null, bool? TellWhenBack = null) : IRequest<ShopOrderingModel>;

    public class SaveShopStockSettingsCommandValidator : AbstractValidator<SaveShopStockSettingsCommand>
    {
        public SaveShopStockSettingsCommandValidator()
        {
            RuleFor(v => v.LowStockAt).Must(SaveShopItemWhenOutCommandValidator.IsLowNumber).WithMessage(SaveShopItemWhenOutCommandValidator.LowNumber);
            RuleFor(v => v.ReorderWeeks).Must(w => w is null or (>= 1 and <= ShopSetting.MaxReorderWeeks)).WithMessage($"Weeks are from 1 to {ShopSetting.MaxReorderWeeks}.");
        }
    }

    public class SaveShopStockSettingsCommandHandler(ElysianContext context, ShopOrderingReader reader) : IRequestHandler<SaveShopStockSettingsCommand, ShopOrderingModel>
    {
        public async Task<ShopOrderingModel> Handle(SaveShopStockSettingsCommand request, CancellationToken cancellationToken)
        {
            var took = await context.OrderMarkAsync(cancellationToken);
            var row = await context.ShopSettings.FirstOrDefaultAsync(cancellationToken);
            if (row == null)
            {
                row = new ShopSetting { ShopSettingId = Guid.NewGuid() };
                context.ShopSettings.Add(row);
            }
            (row.LowStockAt, row.ShowFewLeft) = (request.LowStockAt, request.ShowFewLeft);
            (row.ReorderWeeks, row.TellWhenBack) = (request.ReorderWeeks ?? row.ReorderWeeks, request.TellWhenBack ?? row.TellWhenBack);
            return await reader.SaveAsync(took, cancellationToken);
        }
    }

    // ---- What an item's public page asks once it is drawn

    /// <summary>How one combination stands across the shop right now</summary>
    /// <param name="Left">Said only when the shop chose to say it and few are left</param>
    /// <param name="ReadyFrom">None are there, and an order made today is ready from this day</param>
    public sealed record ShopVariantNow(Guid Id)
    {
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public int? Left { get; init; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public DateOnly? ReadyFrom { get; init; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public bool? Preorder { get; init; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public bool? SoldOut { get; init; }
    }

    public sealed record ShopItemNowModel(IReadOnlyList<ShopVariantNow> Variants);

    /// <summary>
    /// How an item on the site stands now: whether a combination is there, waited for, or down to its last few.
    /// Asked by the item's page after it is drawn, and only for an item with something to say. No count is
    /// ever told unless the shop chose to say how few are left. Changes nothing.
    /// </summary>
    public record GetShopItemNowQuery(Guid Id) : IRequest<ShopItemNowModel>;

    public class GetShopItemNowQueryHandler(ElysianContext context, TimeProvider clock) : IRequestHandler<GetShopItemNowQuery, ShopItemNowModel>
    {
        public async Task<ShopItemNowModel> Handle(GetShopItemNowQuery request, CancellationToken cancellationToken)
        {
            var item = await context.ShopItems.AsNoTracking().Include(i => i.Variants).FirstOrDefaultAsync(i => i.ShopItemId == request.Id && i.Status == ShopItemStatuses.Active, cancellationToken)
                ?? throw new NotFoundException();
            if (!item.TracksStock)
            {
                return new ShopItemNowModel([]);
            }
            var offered = item.Offered();
            var ids = offered.Select(v => v.ShopVariantId).ToList();
            var places = await context.BusinessLocations.AsNoTracking().Where(l => !l.IsHidden).Select(l => l.BusinessLocationId).ToListAsync(cancellationToken);
            var stock = (await context.ShopStock.AsNoTracking().Where(s => ids.Contains(s.ShopVariantId)).ToListAsync(cancellationToken)).ToLookup(s => s.ShopVariantId);
            var setting = await context.ShopSettingAsync(cancellationToken);
            var promise = item.PastZero(await context.ShopTodayAsync(clock, cancellationToken));
            var few = setting.ShowFewLeft ? item.LowStockAt ?? setting.LowStockAt : null;

            var said = new List<ShopVariantNow>();
            foreach (var variant in offered.Where(v => !v.IsSoldOut))
            {
                var rows = stock[variant.ShopVariantId].ToDictionary(s => s.BusinessLocationId);
                // A location with no row, or that doesn't count it, has it for all anyone knows
                var here = places.Select(p => rows.GetValueOrDefault(p)).Where(s => s is not ({ NotSold: true } or { IsSoldOut: true })).ToList();
                if (here.Any(s => s?.Available == null) && here.Count > 0)
                {
                    continue;
                }
                var left = here.Sum(s => Math.Max(0, s!.Available!.Value));
                if (left > 0)
                {
                    if (few is { } at && left <= at)
                    {
                        said.Add(new ShopVariantNow(variant.ShopVariantId) { Left = left });
                    }
                }
                else if (promise != null && here.Any(s => item.RoomPastZero(s!.Available!.Value) is null or > 0))
                {
                    said.Add(new ShopVariantNow(variant.ShopVariantId) { ReadyFrom = promise.ReadyFrom, Preorder = promise.Preorder ? true : null });
                }
                else
                {
                    said.Add(new ShopVariantNow(variant.ShopVariantId) { SoldOut = true });
                }
            }
            return new ShopItemNowModel(said);
        }
    }
}
