using System.Text.Json.Serialization;
using Elysian.Application.Exceptions;
using Elysian.Application.Features.Stays;
using Elysian.Application.Features.Testimonials;
using Elysian.Application.Interfaces;
using Elysian.Domain.Data;
using Elysian.Domain.Security;
using Elysian.Infrastructure.Context;
using FluentValidation;
using MediatR;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace Elysian.Application.Features.Shop
{
    public sealed record ShopParcelLineModel(string Name, string? Options, int Quantity);

    /// <summary>One parcel of an order, for the shop</summary>
    /// <param name="Id">Null for an order that was sent before parcels were kept: everything left at once then</param>
    /// <param name="CanUndo">It was marked as sent within the last hour, and nothing has happened to what is in it since</param>
    public sealed record ShopParcelModel(Guid? Id, int Number, string? Carrier, string? TrackingNumber, string? TrackingUrl, DateTimeOffset? SentAt, string? By,
        IReadOnlyList<ShopParcelLineModel> Lines, bool CanUndo);

    /// <summary>One parcel of an order, as the customer sees it</summary>
    public sealed record ShopCustomerParcel(int Number, string? Carrier, string? TrackingNumber, string? TrackingUrl, IReadOnlyList<ShopParcelLineModel> Lines);

    /// <summary>How an order leaves the shop: which of its things have gone, in which parcel, and what is still to go</summary>
    public static class ShopParcels
    {
        public const string PartSent = "Part of this order has already left, so it can't be cancelled. Refund what is still here, or start a return for what was sent.";
        public const string SeveralParcels = "This order went out in several parcels. Undo them one at a time.";
        public const string PartSentNew = "Part of this order has already left, so it can't go back to new.";
        public const string HasReturn = "Something in this order has come back since, so it can't be put back.";
        public const string TooLate = "A parcel can be undone for an hour after it is marked as sent.";
        public const string ShippedOnly = "Only an order that is shipped can be sent in parts.";
        public const string MoreThanLeft = "That is more of something than is left to send. Reload the order and try again.";
        public const string ChangeWaits = "A change to this order is waiting for the customer to pay the difference. Call it off first, or wait until it is paid.";

        public static Task<List<ShopParcel>> ParcelsAsync(this ElysianContext context, Guid orderId, CancellationToken cancellationToken) =>
            context.ShopParcels.Include(p => p.Lines).Where(p => p.ShopOrderId == orderId).OrderBy(p => p.Number).ToListAsync(cancellationToken);

        public static Task<bool> HasReturnAsync(this ElysianContext context, Guid orderId, CancellationToken cancellationToken) =>
            context.ShopReturnCases.AnyAsync(r => r.ShopOrderId == orderId && r.Status != ShopReturnStatuses.Dropped, cancellationToken);

        /// <summary>Refuses while a change to the order waits to be paid for: what is in it isn't settled</summary>
        public static async Task NoChangeWaitsAsync(this ElysianContext context, Guid orderId, CancellationToken cancellationToken)
        {
            if (await context.ShopOrderChanges.AnyAsync(c => c.ShopOrderId == orderId && c.Status == ShopOrderChangeStatuses.Waiting, cancellationToken))
            {
                throw new ConflictException(ChangeWaits);
            }
        }

        public static bool AnySent(this ShopOrder order) => order.Lines.Any(l => l.SentQuantity > 0);

        /// <summary>Some of it has been sent and some of it hasn't</summary>
        public static bool PartlySent(this ShopOrder order) => ShopOrderStatuses.Open.Contains(order.Status) && order.AnySent() && order.Lines.Any(l => l.ToSend() > 0);

        /// <summary>Where the shop can move an order by hand from where it is now</summary>
        public static IReadOnlyList<string> MoveTo(this ShopOrder order, int parcels, bool hasReturn) => [.. ShopOrderStatuses.All.Where(to =>
            ShopOrderStatuses.CanMove(order.Status, to, order.Method) && WhyNot(order, to, parcels, hasReturn) == null)];

        /// <summary>Why an order can't be moved somewhere its status alone would let it go; null when it can</summary>
        public static string? WhyNot(ShopOrder order, string to, int parcels, bool hasReturn)
        {
            var shipped = order.Method == ShopMethods.Shipping;
            return (order.Status, to) switch
            {
                (ShopOrderStatuses.Preparing, ShopOrderStatuses.New) when order.AnySent() => PartSentNew,
                (ShopOrderStatuses.Ready, ShopOrderStatuses.Preparing) when shipped && hasReturn => HasReturn,
                (ShopOrderStatuses.Ready, ShopOrderStatuses.Preparing) when shipped && parcels > 1 => SeveralParcels,
                (ShopOrderStatuses.Completed, _) when !shipped && hasReturn => HasReturn,
                _ => null,
            };
        }

        /// <summary>A new parcel, with its things marked as gone. Added, not saved.</summary>
        public static ShopParcel Send(this ElysianContext context, ShopOrder order, IReadOnlyList<ShopParcel> before, IReadOnlyList<(ShopOrderLine Line, int Quantity)> things,
            string? carrier, string? tracking, string? by, string key, DateTimeOffset now)
        {
            var parcel = new ShopParcel
            {
                ShopParcelId = Guid.NewGuid(), ShopOrderId = order.ShopOrderId, Number = before.Count == 0 ? 1 : before.Max(p => p.Number) + 1, Carrier = carrier,
                TrackingNumber = tracking, SentAt = now, By = by, RequestKey = key,
                Lines = [.. things.Select(t => new ShopParcelLine
                {
                    ShopParcelLineId = Guid.NewGuid(), ShopOrderLineId = t.Line.ShopOrderLineId, Name = t.Line.Name, Options = t.Line.Options, Quantity = t.Quantity,
                })],
            };
            foreach (var (line, quantity) in things)
            {
                line.SentQuantity += quantity;
            }
            context.ShopParcels.Add(parcel);
            (order.TrackingCarrier, order.TrackingNumber) = (carrier, tracking);
            return parcel;
        }

        /// <summary>Takes a parcel back: its things are here after all. Not saved.</summary>
        public static void Undo(this ElysianContext context, ShopOrder order, ShopParcel parcel, IReadOnlyList<ShopParcel> all)
        {
            foreach (var thing in parcel.Lines)
            {
                if (order.Lines.FirstOrDefault(l => l.ShopOrderLineId == thing.ShopOrderLineId) is { } line)
                {
                    line.SentQuantity = Math.Max(0, line.SentQuantity - thing.Quantity);
                }
            }
            context.ShopParcels.Remove(parcel);
            var last = all.Where(p => p != parcel).MaxBy(p => p.Number);
            (order.TrackingCarrier, order.TrackingNumber) = (last?.Carrier, last?.TrackingNumber);
        }

        public static bool CanUndo(ShopOrder order, ShopParcel parcel, bool hasReturn, DateTimeOffset now) =>
            !hasReturn && order.Status is ShopOrderStatuses.Preparing or ShopOrderStatuses.Ready && parcel.SentAt.AddMinutes(ShopParcel.UndoMinutes) > now
            && parcel.Lines.All(t => order.Lines.Any(l => l.ShopOrderLineId == t.ShopOrderLineId && l.SentQuantity >= t.Quantity));

        private static ShopParcelLineModel Model(ShopParcelLine line) => new(line.Name, line.Options, line.Quantity);

        public static IReadOnlyList<ShopParcelModel> Models(ShopOrder order, IReadOnlyList<ShopParcel> parcels, bool hasReturn, DateTimeOffset now)
        {
            if (parcels.Count == 0)
            {
                // Sent before there were parcels: it reads as one
                return order.Method != ShopMethods.Shipping || !order.AnySent() ? []
                    : [new(null, 1, order.TrackingCarrier, order.TrackingNumber, ShopLinks.Tracking(order.TrackingCarrier, order.TrackingNumber), order.ReadyAt ?? order.CompletedAt, null,
                        [.. order.Lines.Where(l => l.SentQuantity > 0).OrderBy(l => l.SortOrder).Select(l => new ShopParcelLineModel(l.Name, l.Options, l.SentQuantity))], false)];
            }
            return [.. parcels.Select(p => new ShopParcelModel(p.ShopParcelId, p.Number, p.Carrier, p.TrackingNumber, ShopLinks.Tracking(p.Carrier, p.TrackingNumber), p.SentAt, p.By,
                [.. p.Lines.Select(Model)], CanUndo(order, p, hasReturn, now)))];
        }

        /// <summary>For the customer's page: null for an order that left whole, whose tracking is on the order as it always was</summary>
        public static IReadOnlyList<ShopCustomerParcel>? ForCustomer(ShopOrder order, IReadOnlyList<ShopParcel> parcels) =>
            parcels.Count == 0 || (parcels.Count == 1 && !order.PartlySent()) ? null
                : [.. parcels.Select(p => new ShopCustomerParcel(p.Number, p.Carrier == null ? null : ShopLinks.CarrierNames.GetValueOrDefault(p.Carrier), p.TrackingNumber,
                    ShopLinks.Tracking(p.Carrier, p.TrackingNumber), [.. p.Lines.Select(Model)]))];

        /// <summary>What is still to be sent, for an order some of which has been</summary>
        public static IReadOnlyList<ShopParcelLineModel> ToCome(ShopOrder order) =>
            [.. order.Lines.Where(l => l.ToSend() > 0).OrderBy(l => l.SortOrder).Select(l => new ShopParcelLineModel(l.Name, l.Options, l.ToSend()))];

        /// <summary>The same press was dealt with already, or another parcel was made in the same moment</summary>
        public static bool IsTwice(DbUpdateException ex) => ex.InnerException is SqlException { Number: 2601 or 2627 };
    }

    /// <summary>
    /// Sends some of an order that is shipped, or the last of it, as a parcel of its own. The customer is emailed what is
    /// in it, how to follow it and what is still to come. The order is "sent" once nothing is left.
    /// </summary>
    /// <param name="Key">Made up by the admin app for one press: the same request twice is one parcel</param>
    /// <param name="Lines">Which things and how many of each</param>
    /// <param name="Carrier">One of <see cref="ShopSetting.Carriers"/>, or nothing with no tracking number</param>
    [Authorize(Policy = PolicyNames.OrderWrite)]
    public record SendShopParcelCommand(Guid Id, string? Key, IReadOnlyList<ShopRefundLine>? Lines, string? Carrier = null, string? TrackingNumber = null) : IRequest<ShopOrderModel>;

    public class SendShopParcelCommandValidator : AbstractValidator<SendShopParcelCommand>
    {
        public SendShopParcelCommandValidator()
        {
            RuleFor(v => v.Key).Must(id => id != null && StayGuests.RequestId().IsMatch(id)).WithMessage("Something went wrong sending that. Reload the page and try again.");
            RuleFor(v => v.Lines).Must(l => (l ?? []).Any(x => x.Quantity > 0)).WithMessage("Choose what is in this parcel.")
                .Must(l => (l ?? []).All(x => x.Quantity >= 0)).WithMessage("Choose what is in this parcel.")
                .Must(l => (l ?? []).Select(x => x.LineId).Distinct().Count() == (l?.Count ?? 0)).WithMessage("Something is in the list twice.");
            When(v => !string.IsNullOrWhiteSpace(v.Carrier) || !string.IsNullOrWhiteSpace(v.TrackingNumber), () =>
            {
                RuleFor(v => v.Carrier).Must(c => ShopSetting.Carriers.Contains(c)).WithMessage("Choose who is carrying it.");
                RuleFor(v => v.TrackingNumber).Must(SetShopOrderTrackingCommandValidator.IsNumber).WithMessage(SetShopOrderTrackingCommandValidator.NotANumber);
            });
        }
    }

    public class SendShopParcelCommandHandler(ElysianContext context, ShopPayments payments, ShopHolds holds, IClaimsPrincipalAccessor user, TimeProvider clock)
        : IRequestHandler<SendShopParcelCommand, ShopOrderModel>
    {
        public async Task<ShopOrderModel> Handle(SendShopParcelCommand request, CancellationToken cancellationToken)
        {
            var order = await context.ShopOrderAsync(request.Id, cancellationToken);
            if (await context.ShopParcels.AnyAsync(p => p.RequestKey == request.Key, cancellationToken))
            {
                return await context.ToModelAsync(order, cancellationToken, clock);
            }
            if (order.Method != ShopMethods.Shipping)
            {
                throw new ConflictException(ShopParcels.ShippedOnly);
            }
            if (order.Status is not (ShopOrderStatuses.New or ShopOrderStatuses.Preparing))
            {
                throw new ConflictException(ShopOrders.ChangedMeanwhile);
            }
            await context.NoChangeWaitsAsync(order.ShopOrderId, cancellationToken);

            var things = request.Lines!.Where(l => l.Quantity > 0).Select(l => (Line: order.Lines.FirstOrDefault(x => x.ShopOrderLineId == l.LineId)!, l.Quantity)).ToList();
            if (things.Any(t => t.Line == null || t.Quantity > t.Line.ToSend()))
            {
                throw ShopStockBook.Refused(ShopParcels.MoreThanLeft, "Lines");
            }

            var now = clock.GetUtcNow();
            var by = SiteTestimonials.CleanLine(user.UserName);
            var before = await context.ParcelsAsync(order.ShopOrderId, cancellationToken);
            var number = string.IsNullOrWhiteSpace(request.TrackingNumber) ? null : request.TrackingNumber.Trim();
            var parcel = context.Send(order, before, things, number == null ? null : request.Carrier, number, by, request.Key!, now);
            var whole = !order.Lines.Any(l => l.ToSend() > 0);
            order.AcceptedAt ??= now;
            order.Status = whole ? ShopOrderStatuses.Ready : ShopOrderStatuses.Preparing;
            if (whole)
            {
                order.ReadyAt ??= now;
            }
            payments.Note(order, ShopOrderEventKinds.Parcel, $"Parcel {parcel.Number} sent: {string.Join(", ", parcel.Lines.Select(l => $"{l.Quantity} x {l.Name}"))}."
                + (whole ? "" : " There is more to send."), ShopActors.Shop, by);
            try
            {
                if (!await holds.SaveAsync(cancellationToken))
                {
                    throw new ConflictException(ShopOrders.ChangedMeanwhile);
                }
            }
            catch (DbUpdateException ex) when (ShopParcels.IsTwice(ex))
            {
                context.ChangeTracker.Clear();
                if (!await context.ShopParcels.AnyAsync(p => p.RequestKey == request.Key, cancellationToken))
                {
                    // Someone else sent another parcel of it in the same moment
                    throw new ConflictException(ShopOrders.ChangedMeanwhile);
                }
                return await context.ToModelAsync(await context.ShopOrderAsync(request.Id, cancellationToken), cancellationToken, clock);
            }

            await payments.TellSentAsync(order, parcel, first: before.Count == 0, cancellationToken);
            return await context.ToModelAsync(order, cancellationToken, clock);
        }
    }

    /// <summary>Takes back a parcel that was marked as sent by mistake. Its email has gone and can't be taken back.</summary>
    [Authorize(Policy = PolicyNames.OrderWrite)]
    public record UndoShopParcelCommand(Guid Id, Guid ParcelId) : IRequest<ShopOrderModel>;

    public class UndoShopParcelCommandHandler(ElysianContext context, ShopPayments payments, ShopHolds holds, IClaimsPrincipalAccessor user, TimeProvider clock)
        : IRequestHandler<UndoShopParcelCommand, ShopOrderModel>
    {
        public async Task<ShopOrderModel> Handle(UndoShopParcelCommand request, CancellationToken cancellationToken)
        {
            var order = await context.ShopOrderAsync(request.Id, cancellationToken);
            var parcels = await context.ParcelsAsync(order.ShopOrderId, cancellationToken);
            if (parcels.FirstOrDefault(p => p.ShopParcelId == request.ParcelId) is not { } parcel)
            {
                // Undone already
                return await context.ToModelAsync(order, cancellationToken, clock);
            }
            await context.NoChangeWaitsAsync(order.ShopOrderId, cancellationToken);
            var hasReturn = await context.HasReturnAsync(order.ShopOrderId, cancellationToken);
            if (!ShopParcels.CanUndo(order, parcel, hasReturn, clock.GetUtcNow()))
            {
                throw new ConflictException(hasReturn ? ShopParcels.HasReturn
                    : parcel.SentAt.AddMinutes(ShopParcel.UndoMinutes) <= clock.GetUtcNow() ? ShopParcels.TooLate : ShopOrders.ChangedMeanwhile);
            }

            context.Undo(order, parcel, parcels);
            order.Status = ShopOrderStatuses.Preparing;
            payments.Note(order, ShopOrderEventKinds.Parcel, $"Parcel {parcel.Number} undone: it hasn't been sent after all.", ShopActors.Shop, SiteTestimonials.CleanLine(user.UserName));
            if (!await holds.SaveAsync(cancellationToken))
            {
                throw new ConflictException(ShopOrders.ChangedMeanwhile);
            }
            return await context.ToModelAsync(order, cancellationToken, clock);
        }
    }
}
