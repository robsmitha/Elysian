using System.Text.Json.Serialization;
using Elysian.Application.Exceptions;
using Elysian.Application.Features.Booking;
using Elysian.Application.Features.Business;
using Elysian.Application.Features.Sites;
using Elysian.Application.Features.Stays;
using Elysian.Application.Features.Testimonials;
using Elysian.Application.Interfaces;
using Elysian.Domain.Data;
using Elysian.Domain.Security;
using Elysian.Infrastructure.Context;
using FluentValidation;
using FluentValidation.Results;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace Elysian.Application.Features.Shop
{
    /// <summary>A change to an order, for the shop</summary>
    public sealed record ShopOrderChangeModel(Guid Id, long DifferenceCents, long NewTotalCents, string? Reason, DateTimeOffset RequestedAt, string? By, DateTimeOffset? HoldEndsAt,
        IReadOnlyList<ShopParcelLineModel> TakenOut, IReadOnlyList<ShopParcelLineModel> Added);

    /// <summary>A change waiting for its customer, on their order's page</summary>
    /// <param name="Until">When it is let go, in words</param>
    public sealed record ShopCustomerChange(long DifferenceCents, long NewTotalCents, string PayUrl, string Until, IReadOnlyList<ShopParcelLineModel> TakenOut,
        IReadOnlyList<ShopParcelLineModel> Added)
    {
        // Keeps the address of the page to pay on out of logs
        public override string ToString() => nameof(ShopCustomerChange);
    }

    /// <summary>One thing being added, as it would be: its price today, and why it can't be when it can't</summary>
    public sealed record ShopChangeAddedModel(Guid ItemId, Guid VariantId, string Name, string? Options, IReadOnlyList<ShopQuoteAddOn> AddOns, long UnitCents, int Quantity,
        long TotalCents, string? Waits, string? Problem);

    /// <summary>What a change would do, before it is made</summary>
    /// <param name="AskCents">What the customer would be asked to pay; 0 for nothing</param>
    /// <param name="RefundCents">What would go back to their card; 0 for nothing</param>
    /// <param name="LetGoCents">Too little to charge to a card, so it is let go</param>
    public sealed record ShopChangePreviewModel(long OldTotalCents, long NewTotalCents, long AskCents, long RefundCents, long LetGoCents, IReadOnlyList<ShopChangeAddedModel> Added,
        string? Problem, string CustomerEmail)
    {
        public override string ToString() => $"{nameof(ShopChangePreviewModel)} {{ NewTotalCents = {NewTotalCents} }}";
    }

    public static class ShopOrderChanges
    {
        public const string OnInvoice = "This order's money is on its invoice, so it is changed there.";
        public const string IsService = "An appointment can't be changed here. Cancel it and book it again.";
        public const string Left = "This order has already left, so what is in it can't be changed. Start a return instead.";
        public const string NotNow = "This order can't be changed any more.";
        public const string Nothing = "Choose what to change.";
        public const string Empty = "That would leave nothing in the order. Cancel it instead.";
        public const string MoreThanLeft = "That is more of something than is still here to take out. Reload the order and try again.";
        public const string PriceMoved = "Something changed while you were looking at this. Look at the new total before you save.";
        public const string NoPayments = "The customer would have to pay the difference by card, and card payments aren't ready on this site yet.";
        public const string NotStarted = "The page to pay the difference on couldn't be made just now, so nothing was changed. Try again in a moment.";
        public const string Problems = "Something you're adding can't be. Look at it above.";

        /// <summary>Why what is in an order can't be changed; null when it can</summary>
        public static string? WhyNot(ShopOrder order) => order.InvoiceId != null ? OnInvoice
            : order.Method == ShopMethods.Service ? IsService
            : !ShopOrderStatuses.Open.Contains(order.Status) ? NotNow
            // Collected orders wait on the shelf when they are ready; any other has gone by then
            : order.Status == ShopOrderStatuses.Ready && order.Method != ShopMethods.Pickup ? Left : null;

        public static IReadOnlyList<ShopParcelLineModel> InThings(ShopOrderChange change) => [.. change.Ins().Select(i => new ShopParcelLineModel(i.Name, i.Options, i.Quantity))];

        /// <summary>By the names the order's lines have, so this is asked while they are still there</summary>
        public static IReadOnlyList<ShopParcelLineModel> OutThings(ShopOrder order, ShopOrderChange change) => [.. change.Outs().Where(o => order.Lines.Any(l => l.ShopOrderLineId == o.LineId))
            .Select(o => (Line: order.Lines.First(l => l.ShopOrderLineId == o.LineId), o.Quantity)).Select(o => new ShopParcelLineModel(o.Line.Name, o.Line.Options, o.Quantity))];

        public static ShopOrderChangeModel ToModel(ShopOrder order, ShopOrderChange change) => new(change.ShopOrderChangeId, change.DifferenceCents, order.TotalCents + change.DifferenceCents,
            change.Reason, change.RequestedAt, change.By, change.HoldEndsAt, OutThings(order, change), InThings(change));
    }

    /// <summary>
    /// Works a change out and makes it. Shared by a change to what is in an order and an exchange, which is one whose
    /// things taken out have already been with the customer.
    /// </summary>
    public class ShopOrderChanger(ElysianContext context, ShopCarts carts, ShopPayments payments, ShopHolds holds, TimeProvider clock)
    {
        public sealed record Plan(IReadOnlyList<ShopChangeOut> Outs, IReadOnlyList<ShopChangeIn> Ins, IReadOnlyList<(Guid VariantId, int Quantity, int Least)> Takes, long Difference,
            long PlatformFee, ShopChangePreviewModel Preview);

        public TimeProvider Clock => clock;

        public async Task<Plan> PlanAsync(ShopOrder order, IReadOnlyList<ShopChangeOut> outs, IReadOnlyList<ShopCartLineInput> adds, CancellationToken cancellationToken)
        {
            outs = [.. outs.Where(o => o.Quantity > 0).GroupBy(o => o.LineId).Select(g => g.First() with { Quantity = g.Sum(o => o.Quantity) })];
            if (outs.Any(o => order.Lines.FirstOrDefault(l => l.ShopOrderLineId == o.LineId) is not { } line || o.Quantity > (o.Sent ? line.SentQuantity : line.ToSend())))
            {
                throw ShopStockBook.Refused(ShopOrderChanges.MoreThanLeft, "TakeOut");
            }

            var found = await carts.ForOrderAsync(order, adds, cancellationToken);
            var from = DateOnly.FromDateTime(clock.GetUtcNow().UtcDateTime);
            var added = found.Select(f => new ShopChangeAddedModel(f.Shown.ItemId, f.Shown.VariantId, f.Shown.Name, f.Shown.Options, f.Shown.AddOns, f.Shown.UnitCents, f.Shown.Quantity,
                f.Shown.TotalCents, ShopPromises.Words(f.Shown.ReadyFrom, f.Shown.Preorder == true, from), f.Shown.Problem == ShopCarts.GoneLine ? "This isn't for sale any more." : f.Shown.Problem)).ToList();
            List<ShopChangeIn> ins = [.. found.Where(f => f.Line != null && f.Shown.Problem == null).Select(f => new ShopChangeIn(f.Line!.Item.ShopItemId, f.Line.Variant.ShopVariantId, f.Line.Item.Name,
                f.Line.Options, f.Line.AddOns.Count == 0 ? null : f.Line.AddOns, f.Line.UnitCents, f.Line.Quantity, f.Line.Note, f.Line.Item.NoteLabel, f.Line.Item.Taxable, f.Line.Counted,
                f.Line.Variant.CostCents, f.Line.Promise?.ReadyFrom, f.Line.Promise?.Preorder == true))];
            var takes = found.Where(f => f.Line is { Counted: true } && f.Shown.Problem == null).GroupBy(f => f.Line!.Variant.ShopVariantId)
                .Select(g => (g.Key, g.Sum(f => f.Line!.Quantity), ShopPromises.LeastToTake(g.Sum(f => f.Line!.Quantity), g.First().Line!.Promise, g.First().Line!.Item.MostPastZero))).ToList();

            var before = ShopChangeSums.Pieces(order);
            var after = ShopChangeSums.After(before, outs, ins);
            var (was, now) = (ShopChangeSums.Sum(order, before), ShopChangeSums.Sum(order, after));
            var difference = now.TotalCents - was.TotalCents;
            var ask = difference >= ShopPayments.MinCents ? difference : 0;
            // The platform's share is of the goods the difference is for: not of the tax on them
            var fee = ask == 0 || order.IsTest || carts.PlatformFeeBps <= 0 ? 0
                : Math.Min(ask, ShopQuoteCalculator.Share(Math.Max(0, now.GoodsCents - was.GoodsCents), Math.Min(carts.PlatformFeeBps, 10_000), 10_000));
            var problem = outs.Count == 0 && adds.Count == 0 ? ShopOrderChanges.Nothing
                : added.Any(a => a.Problem != null) ? ShopOrderChanges.Problems
                : after.Count == 0 ? ShopOrderChanges.Empty
                : after.Count > ShopOrder.MaxLines ? $"An order can have {ShopOrder.MaxLines} different things at most."
                : ask > ShopPayments.MaxCents ? "That is more than can be paid for by card at once." : null;
            return new Plan(outs, ins, takes, difference, fee, new ShopChangePreviewModel(order.TotalCents, order.TotalCents + difference, ask,
                Math.Min(Math.Max(0, -difference), Math.Max(0, order.PaidCents - order.RefundedCents)), difference > 0 && ask == 0 ? difference : 0, added, problem, order.CustomerEmail));
        }

        /// <summary>Makes the change, or asks the customer to pay for it first. The same key twice is one change.</summary>
        /// <param name="expected">The new total whoever pressed was looking at</param>
        /// <param name="returned">The return it is an exchange for</param>
        public async Task MakeAsync(ShopOrder order, IReadOnlyList<ShopChangeOut> outs, IReadOnlyList<ShopCartLineInput> adds, long expected, string? reason, string key, string? by,
            Guid? returned, CancellationToken cancellationToken)
        {
            if (await context.ShopOrderChanges.FirstOrDefaultAsync(c => c.RequestKey == key, cancellationToken) is { } before)
            {
                if (before.Status == ShopOrderChangeStatuses.Waiting && !ShopPayments.Asks(before))
                {
                    // Cut short the first time: it carries on from there
                    await payments.FinishChangeAsync(order, before, by, cancellationToken);
                }
                return;
            }
            var plan = await PlanAsync(order, outs, adds, cancellationToken);
            if (plan.Preview.Problem != null)
            {
                throw ShopStockBook.Refused(plan.Preview.Problem, "Change");
            }
            if (plan.Preview.NewTotalCents != expected)
            {
                throw new ConflictException(ShopOrderChanges.PriceMoved);
            }

            var asks = plan.Preview.AskCents > 0;
            var site = asks ? await context.PrimaryUrlAsync(cancellationToken) : null;
            var account = asks ? await payments.AccountAsync(order.IsTest, cancellationToken) : null;
            if (asks && (site == null || account == null))
            {
                throw new ConflictException(ShopOrderChanges.NoPayments);
            }

            var now = clock.GetUtcNow();
            var change = new ShopOrderChange
            {
                ShopOrderChangeId = Guid.NewGuid(), ShopOrderId = order.ShopOrderId, OutJson = ShopChangeSums.Write(plan.Outs), InJson = ShopChangeSums.Write(plan.Ins),
                DifferenceCents = plan.Difference, PlatformFeeCents = plan.PlatformFee, Reason = reason, RequestedAt = now, By = by, RequestKey = key, ShopReturnCaseId = returned,
                HoldEndsAt = now.AddMinutes(asks ? ShopOrderChange.HoldMinutes : ShopPayments.CutShortMinutes),
            };
            try
            {
                if (!await holds.TakeForChangeAsync(order.BusinessLocationId, change, plan.Takes, by, cancellationToken))
                {
                    return;
                }
            }
            catch (ShopTakenException)
            {
                throw ShopStockBook.Refused("Someone just bought the last of something you're adding. Look at it again.", "Change");
            }

            if (!asks)
            {
                await payments.FinishChangeAsync(order, change, by, cancellationToken);
                return;
            }
            if (!await payments.StartChangeAsync(order, change, account!, site!, cancellationToken))
            {
                await payments.CallOffChangeAsync(order, change, ShopActors.System, by, cancellationToken);
                throw new ConflictException(ShopOrderChanges.NotStarted);
            }
            payments.Note(order, ShopOrderEventKinds.Change, $"A change was sent to the customer to pay {ShopEmails.Money(change.DifferenceCents)} for. The order is as it was until they do.",
                ShopActors.Shop, by);
            await context.SaveChangesAsync(cancellationToken);
            await AskAsync(order, change, null, cancellationToken);
        }

        /// <param name="again">For a second sending: a name of its own, so the provider doesn't take it for the first and drop it</param>
        public Task<bool> AskAsync(ShopOrder order, ShopOrderChange change, string? again, CancellationToken cancellationToken)
        {
            var (outs, ins, until) = (ShopOrderChanges.OutThings(order, change), ShopOrderChanges.InThings(change), ShopEmails.Until(order, change));
            return payments.TellAsync(order, (o, link) =>
            {
                var mail = ShopEmails.CustomerChangeToPay(o, order.ShopOrderId, change, outs, ins, until, link, payments.MailSettings);
                return again == null ? mail : mail with { IdempotencyKey = $"{mail.IdempotencyKey}-{again}" };
            }, null, cancellationToken);
        }
    }

    /// <summary>What a change to an order would come to. Changes nothing.</summary>
    /// <param name="TakeOut">Which lines, and how many fewer of each</param>
    /// <param name="Add">Things from the catalogue, at today's price</param>
    [Authorize(Policy = PolicyNames.OrderRefund)]
    public record GetShopOrderChangeQuery(Guid Id, IReadOnlyList<ShopRefundLine>? TakeOut, IReadOnlyList<ShopCartLineInput>? Add) : IRequest<ShopChangePreviewModel>
    {
        public override string ToString() => $"{nameof(GetShopOrderChangeQuery)} {{ Id = {Id} }}";
    }

    public class GetShopOrderChangeQueryHandler(ElysianContext context, ShopOrderChanger changer) : IRequestHandler<GetShopOrderChangeQuery, ShopChangePreviewModel>
    {
        public async Task<ShopChangePreviewModel> Handle(GetShopOrderChangeQuery request, CancellationToken cancellationToken)
        {
            var order = await context.ShopOrderAsync(request.Id, cancellationToken);
            if (ShopOrderChanges.WhyNot(order) is { } why)
            {
                throw new ConflictException(why);
            }
            return (await changer.PlanAsync(order, [.. (request.TakeOut ?? []).Select(o => new ShopChangeOut(o.LineId, o.Quantity))], request.Add ?? [], cancellationToken)).Preview;
        }
    }

    /// <summary>
    /// Changes what is in an order before it leaves. Costing the same it is made at once; costing less, the difference
    /// goes back to the card first; costing more, the customer is emailed and it is made when they have paid.
    /// </summary>
    /// <param name="Key">Made up by the admin app for one press: the same request twice is one change</param>
    /// <param name="ExpectedTotalCents">The new total that was on the page</param>
    /// <param name="Reason">Shown to the customer</param>
    [Authorize(Policy = PolicyNames.OrderRefund)]
    public record ChangeShopOrderCommand(Guid Id, string? Key, IReadOnlyList<ShopRefundLine>? TakeOut, IReadOnlyList<ShopCartLineInput>? Add, long ExpectedTotalCents, string? Reason)
        : IRequest<ShopOrderModel>
    {
        public override string ToString() => $"{nameof(ChangeShopOrderCommand)} {{ Id = {Id} }}";
    }

    public class ChangeShopOrderCommandValidator : AbstractValidator<ChangeShopOrderCommand>
    {
        public ChangeShopOrderCommandValidator()
        {
            RuleFor(v => v.Key).Must(id => id != null && StayGuests.RequestId().IsMatch(id)).WithMessage("Something went wrong sending that. Reload the page and try again.");
            RuleFor(v => v.TakeOut).Must(l => (l ?? []).All(x => x.Quantity >= 0)).WithMessage(ShopOrderChanges.Nothing);
            RuleFor(v => v.Add).Must(l => (l?.Count ?? 0) <= ShopOrder.MaxLines).WithMessage($"An order can have {ShopOrder.MaxLines} different things at most.");
            RuleFor(v => v.Reason).Must(r => (StayProperties.CleanText(r)?.Length ?? 0) <= ShopOrder.MaxNoteLength)
                .WithMessage($"A reason must be {ShopOrder.MaxNoteLength} characters or fewer.");
        }
    }

    public class ChangeShopOrderCommandHandler(ElysianContext context, ShopOrderChanger changer, IClaimsPrincipalAccessor user) : IRequestHandler<ChangeShopOrderCommand, ShopOrderModel>
    {
        public async Task<ShopOrderModel> Handle(ChangeShopOrderCommand request, CancellationToken cancellationToken)
        {
            var order = await context.ShopOrderAsync(request.Id, cancellationToken);
            // A press that arrives again after the change is made may find an order that couldn't be changed now
            if (!await context.ShopOrderChanges.AnyAsync(c => c.RequestKey == request.Key, cancellationToken) && ShopOrderChanges.WhyNot(order) is { } why)
            {
                throw new ConflictException(why);
            }
            await changer.MakeAsync(order, [.. (request.TakeOut ?? []).Select(o => new ShopChangeOut(o.LineId, o.Quantity))], request.Add ?? [], request.ExpectedTotalCents,
                StayProperties.CleanText(request.Reason), request.Key!, SiteTestimonials.CleanLine(user.UserName), null, cancellationToken);
            return await context.ToModelAsync(order, cancellationToken, changer.Clock);
        }
    }

    /// <summary>Calls off a change that is waiting to be paid for. If the customer paid in that moment it is made instead, and the order says so.</summary>
    [Authorize(Policy = PolicyNames.OrderRefund)]
    public record DropShopOrderChangeCommand(Guid Id) : IRequest<ShopOrderModel>;

    public class DropShopOrderChangeCommandHandler(ElysianContext context, ShopPayments payments, IClaimsPrincipalAccessor user, TimeProvider clock)
        : IRequestHandler<DropShopOrderChangeCommand, ShopOrderModel>
    {
        public async Task<ShopOrderModel> Handle(DropShopOrderChangeCommand request, CancellationToken cancellationToken)
        {
            var order = await context.ShopOrderAsync(request.Id, cancellationToken);
            if (await payments.WaitingChangeAsync(order.ShopOrderId, cancellationToken) is { } change)
            {
                if (!ShopPayments.Asks(change))
                {
                    // Its money may have gone back already: it is finished, never dropped
                    await payments.FinishChangeAsync(order, change, SiteTestimonials.CleanLine(user.UserName), cancellationToken);
                }
                else
                {
                    await payments.CallOffChangeAsync(order, change, ShopActors.Shop, SiteTestimonials.CleanLine(user.UserName), cancellationToken);
                }
            }
            return await context.ToModelAsync(order, cancellationToken, clock);
        }
    }

    /// <summary>Sends the customer the link to pay the difference again</summary>
    [Authorize(Policy = PolicyNames.OrderWrite)]
    public record ResendShopOrderChangeCommand(Guid Id) : IRequest<ShopOrderModel>;

    public class ResendShopOrderChangeCommandHandler(ElysianContext context, ShopPayments payments, ShopOrderChanger changer, IClaimsPrincipalAccessor user)
        : IRequestHandler<ResendShopOrderChangeCommand, ShopOrderModel>
    {
        public async Task<ShopOrderModel> Handle(ResendShopOrderChangeCommand request, CancellationToken cancellationToken)
        {
            var order = await context.ShopOrderAsync(request.Id, cancellationToken);
            var change = await payments.WaitingChangeAsync(order.ShopOrderId, cancellationToken);
            if (change == null || !ShopPayments.Asks(change))
            {
                throw new ConflictException(ShopOrders.ChangedMeanwhile);
            }
            if (!await changer.AskAsync(order, change, $"{changer.Clock.GetUtcNow():yyyyMMddHHmm}", cancellationToken))
            {
                throw new ConflictException(ResendShopOrderEmailCommandHandler.NotSent);
            }
            payments.Note(order, ShopOrderEventKinds.Email, "The link to pay the difference was sent again.", ShopActors.Shop, SiteTestimonials.CleanLine(user.UserName));
            await context.SaveChangesAsync(cancellationToken);
            return await context.ToModelAsync(order, cancellationToken, changer.Clock);
        }
    }

    // ---- When it is collected or delivered, and where it goes

    /// <summary>The times an order could be moved to</summary>
    public sealed record ShopOrderTimesModel(string TimeZone, IReadOnlyList<ShopQuoteWindow> Windows);

    /// <summary>The rules an order's times come from, and those on offer for it now</summary>
    public static class ShopOrderTimes
    {
        public const string NoTime = "This order has no time to change.";

        public static async Task<(IReadOnlyList<ShopWindow> Offered, int Limit)> TimesForAsync(this ElysianContext context, ShopOrder order, DateTimeOffset now, CancellationToken cancellationToken)
        {
            if (ShopOrderChanges.WhyNot(order) is { } why)
            {
                throw new ConflictException(why);
            }
            var location = await context.BusinessLocations.AsNoTracking().FirstOrDefaultAsync(l => l.BusinessLocationId == order.BusinessLocationId, cancellationToken);
            if (order.Method is not (ShopMethods.Pickup or ShopMethods.Delivery) || location == null)
            {
                throw new ConflictException(NoTime);
            }
            var row = await context.ShopLocations.AsNoTracking().FirstOrDefaultAsync(l => l.BusinessLocationId == order.BusinessLocationId, cancellationToken) ?? new ShopLocation();
            // The shop knows how far along it is, so any time from now will do; a customer's own rules on notice aren't its
            var rules = ShopWindowRules.For(row, order.Method) with { PrepMinutes = 0, Cutoff = null };
            var taken = await context.ShopSlots.AsNoTracking().Where(s => s.BusinessLocationId == order.BusinessLocationId && s.Method == order.Method && s.Start >= now && s.Taken > 0)
                .ToDictionaryAsync(s => s.Start, s => s.Taken, cancellationToken);
            return (ShopWindows.Offer(BusinessHours.ReadWeek(location.HoursJson), BusinessHours.ReadSpecial(location.SpecialDaysJson), location.Zone(), rules, now, taken, 0,
                order.ReadyAt == null ? order.ReadyFrom : null), rules.PerSlot);
        }
    }

    [Authorize(Policy = PolicyNames.OrderRefund)]
    public record GetShopOrderTimesQuery(Guid Id) : IRequest<ShopOrderTimesModel>;

    public class GetShopOrderTimesQueryHandler(ElysianContext context, TimeProvider clock) : IRequestHandler<GetShopOrderTimesQuery, ShopOrderTimesModel>
    {
        public async Task<ShopOrderTimesModel> Handle(GetShopOrderTimesQuery request, CancellationToken cancellationToken)
        {
            var order = await context.ShopOrderAsync(request.Id, cancellationToken);
            return new(order.TimeZone, [.. (await context.TimesForAsync(order, clock.GetUtcNow(), cancellationToken)).Offered.Select(w => new ShopQuoteWindow(w.Start, w.End, w.Full))]);
        }
    }

    /// <summary>Gives an order another time, when it has a place free. The customer is told.</summary>
    [Authorize(Policy = PolicyNames.OrderRefund)]
    public record SetShopOrderTimeCommand(Guid Id, DateTimeOffset Start) : IRequest<ShopOrderModel>;

    public class SetShopOrderTimeCommandHandler(ElysianContext context, ShopPayments payments, ShopHolds holds, IClaimsPrincipalAccessor user, TimeProvider clock)
        : IRequestHandler<SetShopOrderTimeCommand, ShopOrderModel>
    {
        public async Task<ShopOrderModel> Handle(SetShopOrderTimeCommand request, CancellationToken cancellationToken)
        {
            var order = await context.ShopOrderAsync(request.Id, cancellationToken);
            if (order.WindowStart == request.Start)
            {
                return await context.ToModelAsync(order, cancellationToken, clock);
            }
            var (offered, limit) = await context.TimesForAsync(order, clock.GetUtcNow(), cancellationToken);
            if (ShopWindows.Find(offered, request.Start) is not { Full: false } window)
            {
                throw ShopStockBook.Refused(ShopCarts.TimeGone, nameof(request.Start));
            }

            var by = SiteTestimonials.CleanLine(user.UserName);
            var (was, name) = (ShopEmails.When(order), clock.GetUtcNow().ToString("yyyyMMddHHmmss"));
            payments.Note(order, ShopOrderEventKinds.Change, $"Its time was changed. It was {was ?? "not set"}.", ShopActors.Shop, by);
            try
            {
                if (!await holds.MoveTimeAsync(order, window, limit, by, cancellationToken))
                {
                    throw new ConflictException(ShopOrders.ChangedMeanwhile);
                }
            }
            catch (ShopTakenException taken)
            {
                throw ShopStockBook.Refused(taken.Message, nameof(request.Start));
            }

            await payments.TellAsync(order, (o, link) => ShopEmails.CustomerDetailsChanged(o, order.ShopOrderId, "A new time",
                $"Your order #{o.Number} is now {(order.Method == ShopMethods.Pickup ? $"for pickup at {o.LocationName}" : "for delivery")} on {o.When}.", $"time-{name}", link, payments.MailSettings),
                null, cancellationToken);
            return await context.ToModelAsync(order, cancellationToken, clock);
        }
    }

    /// <summary>Puts right where an order goes, as long as it costs and is taxed the same there. The customer is told.</summary>
    [Authorize(Policy = PolicyNames.OrderRefund)]
    public record SetShopOrderAddressCommand(Guid Id, string? AddressLine1, string? AddressLine2, string? City, string? Region, string? PostalCode) : IRequest<ShopOrderModel>
    {
        // Keeps a customer's address out of request logging
        public override string ToString() => $"{nameof(SetShopOrderAddressCommand)} {{ Id = {Id} }}";
    }

    public class SetShopOrderAddressCommandValidator : AbstractValidator<SetShopOrderAddressCommand>
    {
        public SetShopOrderAddressCommandValidator()
        {
            RuleFor(v => v.AddressLine1).Must(a => SiteTestimonials.CleanLine(a) is { Length: <= 120 }).WithMessage("Give the street address.");
            RuleFor(v => v.AddressLine2).Must(a => (SiteTestimonials.CleanLine(a)?.Length ?? 0) <= 120).WithMessage("That line of the address is too long.");
            RuleFor(v => v.City).Must(c => SiteTestimonials.CleanLine(c) is { Length: <= 80 }).WithMessage("Give the town or city.");
            RuleFor(v => v.Region).Must(r => ShopStates.Code(r) != null).WithMessage("Choose the state.");
            RuleFor(v => v.PostalCode).Must(z => ShopOrdering.CleanZip(z) != null).WithMessage("Give a five-digit ZIP code.");
        }
    }

    public class SetShopOrderAddressCommandHandler(ElysianContext context, ShopPayments payments, ShopHolds holds, IClaimsPrincipalAccessor user, TimeProvider clock)
        : IRequestHandler<SetShopOrderAddressCommand, ShopOrderModel>
    {
        public const string NoAddress = "This order isn't sent anywhere, so it has no address to change.";
        public const string OtherCharge = "Delivery there has a different charge or sales tax, so the order would cost something else. Cancel this order and take a new one for that address.";

        public async Task<ShopOrderModel> Handle(SetShopOrderAddressCommand request, CancellationToken cancellationToken)
        {
            var order = await context.ShopOrderAsync(request.Id, cancellationToken);
            if (ShopOrderChanges.WhyNot(order) is { } why)
            {
                throw new ConflictException(why);
            }
            if (order.Method is not (ShopMethods.Delivery or ShopMethods.Shipping))
            {
                throw new ConflictException(NoAddress);
            }

            var (region, zip) = (ShopStates.Code(request.Region)!, ShopOrdering.CleanZip(request.PostalCode)!);
            if (!await SameChargeAsync(order, region, zip, cancellationToken))
            {
                throw new CustomValidationException([new ValidationFailure(nameof(request.PostalCode), OtherCharge)]);
            }

            var was = ShopEmails.AddressOf(order);
            (order.AddressLine1, order.AddressLine2, order.City, order.Region, order.PostalCode) = (SiteTestimonials.CleanLine(request.AddressLine1), SiteTestimonials.CleanLine(request.AddressLine2),
                SiteTestimonials.CleanLine(request.City), region, zip);
            if (ShopEmails.AddressOf(order) == was)
            {
                return await context.ToModelAsync(order, cancellationToken, clock);
            }
            payments.Note(order, ShopOrderEventKinds.Change, $"Its address was changed. It was {was}.", ShopActors.Shop, SiteTestimonials.CleanLine(user.UserName));
            if (!await holds.SaveAsync(cancellationToken))
            {
                throw new ConflictException(ShopOrders.ChangedMeanwhile);
            }
            var name = clock.GetUtcNow().ToString("yyyyMMddHHmmss");
            await payments.TellAsync(order, (o, link) => ShopEmails.CustomerDetailsChanged(o, order.ShopOrderId, "A new address", $"Your order #{o.Number} is now going to {o.Address}.",
                $"address-{name}", link, payments.MailSettings), null, cancellationToken);
            return await context.ToModelAsync(order, cancellationToken, clock);
        }

        private async Task<bool> SameChargeAsync(ShopOrder order, string region, string zip, CancellationToken cancellationToken)
        {
            if (order.Method == ShopMethods.Shipping)
            {
                // One rate wherever it goes; the state decides whether tax is charged
                return region == order.Region;
            }
            if (zip == order.PostalCode)
            {
                return region == order.Region;
            }
            var zones = await context.ShopDeliveryZones.AsNoTracking().Where(z => z.BusinessLocationId == order.BusinessLocationId && z.Zip == zip).ToListAsync(cancellationToken);
            if (zones.FirstOrDefault() is not { } zone)
            {
                return false;
            }
            var row = await context.ShopLocations.AsNoTracking().FirstOrDefaultAsync(l => l.BusinessLocationId == order.BusinessLocationId, cancellationToken) ?? new ShopLocation();
            var free = row.DeliveryFreeOverCents is { } over && order.SubtotalCents >= over;
            // Nothing was charged because the order was big enough, or because delivery there is free: the same is true of the new one, or it isn't
            return (free ? 0 : zone.FeeCents) == order.FeeCents && (zone.TaxRate ?? row.TaxRate) == order.TaxRate;
        }
    }
}
