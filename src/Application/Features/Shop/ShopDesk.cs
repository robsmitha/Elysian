using Elysian.Application.Exceptions;
using Elysian.Application.Features.Stays;
using Elysian.Application.Features.Testimonials;
using Elysian.Application.Interfaces;
using Elysian.Domain.Constants;
using Elysian.Domain.Data;
using Elysian.Domain.Security;
using Elysian.Infrastructure.Context;
using FluentValidation;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Elysian.Application.Features.Shop
{
    /// <summary>An order as one row of the order desk</summary>
    /// <param name="NeedsAccepting">Paid, and waiting for the shop to take it on</param>
    /// <param name="NeedsALook">Money was taken for an order that isn't going ahead: paid as its time ran out, or disputed</param>
    public sealed record ShopOrderSummaryModel(Guid Id, int Number, string Status, string Method, Guid LocationId, string LocationName, string CustomerName,
        DateTimeOffset? WindowStart, DateTimeOffset? WindowEnd, string TimeZone, string? When, int Items, long TotalCents, long RefundedCents, DateTimeOffset? PaidAt,
        bool NeedsAccepting, bool NeedsALook, bool Test)
    {
        /// <summary>For a booked service: its name, which is what the desk and the calendar call the row</summary>
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        public string? What { get; init; }

        /// <summary>For a booked service: where it is done, one of <see cref="ShopServicePlaces"/></summary>
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        public string? ServiceAt { get; init; }

        /// <summary>Some of it has been sent and some hasn't</summary>
        public bool PartlySent { get; init; }

        /// <summary>For an order that came from an invoice: which, and what is still owed on it</summary>
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        public ShopOrderInvoice? Invoice { get; init; }

        /// <summary>Something in it wasn't there when it was ordered: the day the whole order is ready from. Left out once it is ready.</summary>
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        public DateOnly? ReadyFrom { get; init; }
    }

    /// <summary>The invoice an order is from, as the desk says it. What is owed and nothing more: the rest is for those who can open the invoice.</summary>
    /// <param name="Withdrawn">The invoice was withdrawn and the shop kept the order</param>
    public sealed record ShopOrderInvoice(Guid Id, int Number, bool Test, long OwedCents, bool Withdrawn);

    public sealed record ShopDeskLocation(Guid Id, string Name, bool Paused);

    public static class ShopOrderViews
    {
        /// <summary>Paid for and not finished, and anything that needs a look: what the desk keeps on screen</summary>
        public const string Open = "open";

        /// <summary>Finished, cancelled or refunded, newest first</summary>
        public const string Done = "done";

        public static readonly IReadOnlyList<string> All = [Open, Done];
        public const int PageSize = 50;
        public const int MaxOpen = 300;
    }

    /// <param name="Total">How many there are in this view, of which <c>Orders</c> is one page</param>
    /// <param name="AsOf">When this was read: the desk asks again every few seconds and compares</param>
    public sealed record ShopOrderListModel(IReadOnlyList<ShopOrderSummaryModel> Orders, int Total, int Page, DateTimeOffset AsOf, bool AcceptByHand,
        IReadOnlyList<ShopDeskLocation> Locations);

    public sealed record ShopOrderLineModel(Guid Id, string Name, string? Options, IReadOnlyList<ShopQuoteAddOn> AddOns, long UnitCents, int Quantity, long TotalCents,
        string? NoteLabel, string? Note, bool Taxable, int RefundedQuantity)
    {
        /// <summary>It wasn't there when it was ordered: "Preorder, ready from March 3"</summary>
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        public string? Waits { get; init; }

        /// <summary>How many have left the shop</summary>
        public int SentQuantity { get; init; }

        /// <summary>How many are still to go</summary>
        public int ToSend { get; init; }
    }

    public sealed record ShopOrderEventModel(DateTimeOffset At, string Kind, string? Detail, string By, string? ByName);

    public sealed record ShopRefundModel(Guid Id, long AmountCents, string Status, string? Reason, bool Restocked, DateTimeOffset RequestedAt, string? ByName);

    public sealed record ShopDisputeModel(long AmountCents, string? Reason, string Status, DateTimeOffset? RespondBy, DateTimeOffset OpenedAt);

    /// <summary>Everything about one order, for the shop</summary>
    /// <param name="MoveTo">The statuses it can be moved to from here</param>
    /// <param name="RefundableCents">What is left of what the customer paid</param>
    public sealed record ShopOrderModel(ShopOrderSummaryModel Summary, string CustomerEmail, string? CustomerPhone, string? Address, string? RecipientName,
        string? RecipientPhone, string? CardMessage, bool HidePrices, string? Instructions, IReadOnlyList<ShopOrderLineModel> Lines, long SubtotalCents, long DiscountCents,
        string? DiscountCode, long FeeCents, long TaxCents, long TipCents, long PaidCents, long RefundableCents, IReadOnlyList<string> MoveTo, bool CanCancel,
        string? CancelReason, string? CancelledBy, string? TrackingCarrier, string? TrackingNumber, string? TrackingUrl, IReadOnlyList<ShopOrderEventModel> Events,
        IReadOnlyList<ShopRefundModel> Refunds, IReadOnlyList<ShopDisputeModel> Disputes, IReadOnlyList<string> Carriers)
    {
        /// <summary>For a service booked with a deposit: what is still to be paid to the business in person</summary>
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        public long? DueLaterCents { get; init; }

        /// <summary>What has been sent so far, for an order that is shipped</summary>
        public IReadOnlyList<ShopParcelModel> Parcels { get; init; } = [];

        /// <summary>What took something off, by name, when it was more than one code</summary>
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        public IReadOnlyList<ShopOfferLine>? Offers { get; init; }

        /// <summary>What has come back or is coming back, newest first</summary>
        public IReadOnlyList<ShopReturnModel> Returns { get; init; } = [];

        /// <summary>A return can be started: something is with the customer, and no other return is unfinished</summary>
        public bool CanReturn { get; init; }

        /// <summary>What is in it can be changed: nothing stands in the way but what each change itself needs</summary>
        public bool CanChange { get; init; }

        /// <summary>A change waiting for its customer to pay the difference; the order is as it was until they do</summary>
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        public ShopOrderChangeModel? Change { get; init; }

        public override string ToString() => $"{nameof(ShopOrderModel)} {{ Number = {Summary.Number} }}";
    }

    public static class ShopDesk
    {
        public const string NotFound = "That order isn't here.";

        public static async Task<ShopOrder> ShopOrderAsync(this ElysianContext context, Guid id, CancellationToken cancellationToken) =>
            await context.ShopOrders.Include(o => o.Lines).FirstOrDefaultAsync(o => o.ShopOrderId == id, cancellationToken) ?? throw new NotFoundException(NotFound);

        /// <summary>The invoices these orders are from, by invoice</summary>
        public static async Task<Dictionary<Guid, ShopOrderInvoice>> InvoicesOfAsync(this ElysianContext context, IEnumerable<ShopOrder> orders, CancellationToken cancellationToken)
        {
            var ids = orders.Where(o => o.InvoiceId != null).Select(o => o.InvoiceId!.Value).ToList();
            if (ids.Count == 0)
            {
                return [];
            }
            var paid = await context.InvoicePayments.AsNoTracking().Where(p => ids.Contains(p.InvoiceId) && p.PaidAt != null)
                .GroupBy(p => p.InvoiceId).Select(g => new { g.Key, Cents = g.Sum(p => p.Amount) }).ToDictionaryAsync(g => g.Key, g => g.Cents, cancellationToken);
            return await context.Invoices.AsNoTracking().Where(i => ids.Contains(i.InvoiceId))
                .Select(i => new { i.InvoiceId, i.Number, i.IsTest, i.Total, i.Status })
                .ToDictionaryAsync(i => i.InvoiceId, i => new ShopOrderInvoice(i.InvoiceId, i.Number, i.IsTest,
                    i.Status == InvoiceStatuses.Void ? 0 : Math.Max(0, i.Total - paid.GetValueOrDefault(i.InvoiceId)), i.Status == InvoiceStatuses.Void), cancellationToken);
        }

        public static bool NeedsALook(this ShopOrder o, bool disputed = false) =>
            disputed || (o.Status is ShopOrderStatuses.Expired or ShopOrderStatuses.Cancelled && o.PaidCents > o.RefundedCents);

        public static ShopOrderSummaryModel ToSummary(this ShopOrder o, bool disputed = false, IReadOnlyDictionary<Guid, ShopOrderInvoice>? invoices = null) => new(o.ShopOrderId, o.Number, o.Status, o.Method, o.BusinessLocationId,
            o.LocationName, o.CustomerName, o.WindowStart, o.WindowEnd, o.TimeZone, ShopEmails.When(o), o.Lines.Sum(l => l.Quantity), o.TotalCents, o.RefundedCents,
            o.PaidAt, o.Status == ShopOrderStatuses.New && o.AcceptedAt == null, o.NeedsALook(disputed), o.IsTest)
        {
            What = o.Method == ShopMethods.Service ? o.Lines.OrderBy(l => l.SortOrder).Select(l => l.Name).FirstOrDefault() : null,
            ServiceAt = o.ServiceAt,
            PartlySent = o.PartlySent(),
            ReadyFrom = o.ReadyAt == null && ShopOrderStatuses.Open.Contains(o.Status) ? o.ReadyFrom : null,
            Invoice = o.InvoiceId is { } invoice ? invoices?.GetValueOrDefault(invoice) : null,
        };

        public static async Task<ShopOrderModel> ToModelAsync(this ElysianContext context, ShopOrder o, CancellationToken cancellationToken, TimeProvider? clock = null)
        {
            var now = (clock ?? TimeProvider.System).GetUtcNow();
            var parcels = o.Method == ShopMethods.Shipping ? await context.ParcelsAsync(o.ShopOrderId, cancellationToken) : [];
            var returns = await context.ShopReturnCases.AsNoTracking().Include(r => r.Lines).Where(r => r.ShopOrderId == o.ShopOrderId).OrderByDescending(r => r.StartedAt).ToListAsync(cancellationToken);
            var hasReturn = returns.Any(r => r.Status != ShopReturnStatuses.Dropped);
            var change = await context.ShopOrderChanges.AsNoTracking().FirstOrDefaultAsync(c => c.ShopOrderId == o.ShopOrderId && c.Status == ShopOrderChangeStatuses.Waiting, cancellationToken);
            var events = await context.ShopOrderEvents.AsNoTracking().Where(e => e.ShopOrderId == o.ShopOrderId).OrderBy(e => e.At).ToListAsync(cancellationToken);
            var refunds = await context.ShopRefunds.AsNoTracking().Where(r => r.ShopOrderId == o.ShopOrderId).OrderBy(r => r.RequestedAt).ToListAsync(cancellationToken);
            var disputes = await context.ShopDisputes.AsNoTracking().Where(d => d.ShopOrderId == o.ShopOrderId).OrderBy(d => d.OpenedAt).ToListAsync(cancellationToken);
            var open = disputes.Any(d => d.Status is not ("won" or "lost" or "warning_closed"));
            return new ShopOrderModel(o.ToSummary(open, await context.InvoicesOfAsync([o], cancellationToken)), o.CustomerEmail, o.CustomerPhone, ShopEmails.AddressOf(o), o.RecipientName, o.RecipientPhone, o.CardMessage,
                o.HidePrices, o.Instructions,
                [.. o.Lines.OrderBy(l => l.SortOrder).Select(l => new ShopOrderLineModel(l.ShopOrderLineId, l.Name, l.Options, ShopEmails.AddOns(l.AddOnsJson), l.UnitCents,
                    l.Quantity, l.TotalCents, l.NoteLabel, l.Note, l.Taxable, l.RefundedQuantity)
                    {
                        Waits = ShopEmails.Waits(l, o), SentQuantity = l.SentQuantity, ToSend = l.ToSend(),
                    })],
                o.SubtotalCents, o.DiscountCents, o.DiscountCode, o.FeeCents, o.TaxCents, o.TipCents, o.PaidCents, Math.Max(0, o.PaidCents - o.RefundedCents),
                o.MoveTo(parcels.Count, hasReturn),
                o.Status == ShopOrderStatuses.Pending || (ShopOrderStatuses.Open.Contains(o.Status) && !o.AnySent()), o.CancelReason, o.CancelledBy, o.TrackingCarrier, o.TrackingNumber,
                ShopLinks.Tracking(o.TrackingCarrier, o.TrackingNumber),
                [.. events.Select(e => new ShopOrderEventModel(e.At, e.Kind, e.Detail, e.By, e.ByName))],
                [.. refunds.Select(r => new ShopRefundModel(r.ShopRefundId, r.AmountCents, r.Status, r.Reason, r.Restocked, r.RequestedAt, r.ByName))],
                [.. disputes.Select(d => new ShopDisputeModel(d.AmountCents, d.Reason, d.Status, d.RespondBy, d.OpenedAt))], ShopSetting.Carriers)
            {
                DueLaterCents = o.DepositCents is { } deposit && ShopOrderStatuses.Paid.Contains(o.Status) ? Math.Max(0, o.TotalCents - deposit) : null,
                Parcels = ShopParcels.Models(o, parcels, hasReturn, now), CanChange = change == null && ShopOrderChanges.WhyNot(o) == null,
                Change = change == null ? null : ShopOrderChanges.ToModel(o, change),
                Returns = [.. returns.Select(r => ShopReturns.ToModel(o, r))], Offers = o.Named(),
                CanReturn = o.InvoiceId == null && o.Method != ShopMethods.Service && ShopOrderStatuses.Paid.Contains(o.Status) && o.AnySent() && returns.All(r => r.Status != ShopReturnStatuses.Waiting),
            };
        }
    }

    /// <summary>
    /// The order desk's list. "open" is everything paid for and not finished, soonest first, with anything
    /// that needs a look; the desk asks for it every few seconds. "done" is the rest that was ever paid for,
    /// newest first, a page at a time. An order nobody paid for is in neither.
    /// </summary>
    /// <param name="Search">An order's number, or part of a customer's name or email address</param>
    [Authorize(Policy = PolicyNames.OrderRead)]
    public record GetShopOrdersQuery(string? View = null, Guid? LocationId = null, string? Search = null, int Page = 1) : IRequest<ShopOrderListModel>
    {
        public override string ToString() => $"{nameof(GetShopOrdersQuery)} {{ View = {View}, Page = {Page} }}";
    }

    public class GetShopOrdersQueryHandler(ElysianContext context, TimeProvider timeProvider) : IRequestHandler<GetShopOrdersQuery, ShopOrderListModel>
    {
        public async Task<ShopOrderListModel> Handle(GetShopOrdersQuery request, CancellationToken cancellationToken)
        {
            var open = request.View != ShopOrderViews.Done;
            var orders = context.ShopOrders.AsNoTracking().Include(o => o.Lines).AsQueryable();
            if (request.LocationId is { } location)
            {
                orders = orders.Where(o => o.BusinessLocationId == location);
            }
            orders = open
                ? orders.Where(o => ShopOrderStatuses.Open.Contains(o.Status)
                    || ((o.Status == ShopOrderStatuses.Expired || o.Status == ShopOrderStatuses.Cancelled) && o.PaidCents > o.RefundedCents))
                : orders.Where(o => o.Status == ShopOrderStatuses.Completed || (o.Status == ShopOrderStatuses.Cancelled && o.PaidCents > 0 && o.PaidCents <= o.RefundedCents)
                    // An invoice's order never has money of its own
                    || (o.Status == ShopOrderStatuses.Cancelled && o.InvoiceId != null)
                    || (o.Status == ShopOrderStatuses.Expired && o.PaidCents > 0 && o.PaidCents <= o.RefundedCents));

            var search = SiteTestimonials.CleanLine(request.Search);
            if (search != null)
            {
                var number = int.TryParse(search.TrimStart('#'), out var n) ? n : -1;
                orders = orders.Where(o => o.Number == number || o.CustomerName.Contains(search) || o.CustomerEmail.Contains(search));
            }

            var total = await orders.CountAsync(cancellationToken);
            var page = Math.Max(1, request.Page);
            var rows = open
                ? await orders.OrderBy(o => o.WindowStart ?? o.PaidAt).ThenBy(o => o.Number).Take(ShopOrderViews.MaxOpen).ToListAsync(cancellationToken)
                : await orders.OrderByDescending(o => o.Number).Skip((page - 1) * ShopOrderViews.PageSize).Take(ShopOrderViews.PageSize).ToListAsync(cancellationToken);

            var ids = rows.Select(o => o.ShopOrderId).ToList();
            var disputed = (await context.ShopDisputes.AsNoTracking()
                    .Where(d => ids.Contains(d.ShopOrderId) && d.Status != "won" && d.Status != "lost" && d.Status != "warning_closed")
                    .Select(d => d.ShopOrderId).ToListAsync(cancellationToken)).ToHashSet();
            var paused = (await context.ShopLocations.AsNoTracking().Where(l => l.IsPaused).Select(l => l.BusinessLocationId).ToListAsync(cancellationToken)).ToHashSet();
            var locations = await context.BusinessLocations.AsNoTracking().OrderBy(l => l.SortOrder).ThenBy(l => l.Name)
                .Select(l => new { l.BusinessLocationId, l.Name }).ToListAsync(cancellationToken);
            var invoices = await context.InvoicesOfAsync(rows, cancellationToken);
            return new ShopOrderListModel([.. rows.Select(o => o.ToSummary(disputed.Contains(o.ShopOrderId), invoices))], total, open ? 1 : page, timeProvider.GetUtcNow(),
                (await context.ShopSettingAsync(cancellationToken)).AcceptByHand,
                [.. locations.Select(l => new ShopDeskLocation(l.BusinessLocationId, l.Name, paused.Contains(l.BusinessLocationId)))]);
        }
    }

    [Authorize(Policy = PolicyNames.OrderRead)]
    public record GetShopOrderDetailQuery(Guid Id) : IRequest<ShopOrderModel>;

    public class GetShopOrderDetailQueryHandler(ElysianContext context, TimeProvider? clock = null) : IRequestHandler<GetShopOrderDetailQuery, ShopOrderModel>
    {
        public async Task<ShopOrderModel> Handle(GetShopOrderDetailQuery request, CancellationToken cancellationToken) =>
            await context.ToModelAsync(await context.ShopOrderAsync(request.Id, cancellationToken), cancellationToken, clock);
    }

    /// <summary>Moves a paid order along: accepted and being prepared, ready (the customer is told), completed; or a step back when one was pressed by mistake</summary>
    /// <param name="Status">One of <see cref="ShopOrderStatuses"/></param>
    [Authorize(Policy = PolicyNames.OrderWrite)]
    public record MoveShopOrderCommand(Guid Id, string? Status) : IRequest<ShopOrderModel>;

    public class MoveShopOrderCommandValidator : AbstractValidator<MoveShopOrderCommand>
    {
        public MoveShopOrderCommandValidator()
        {
            RuleFor(v => v.Status).Must(s => s is ShopOrderStatuses.New or ShopOrderStatuses.Preparing or ShopOrderStatuses.Ready or ShopOrderStatuses.Completed)
                .WithMessage("Choose where this order is up to.");
        }
    }

    public class MoveShopOrderCommandHandler(ElysianContext context, ShopOrderActions actions, IClaimsPrincipalAccessor user)
        : IRequestHandler<MoveShopOrderCommand, ShopOrderModel>
    {
        public async Task<ShopOrderModel> Handle(MoveShopOrderCommand request, CancellationToken cancellationToken)
        {
            var order = await context.ShopOrderAsync(request.Id, cancellationToken);
            await actions.MoveAsync(order, request.Status!, SiteTestimonials.CleanLine(user.UserName), cancellationToken);
            return await context.ToModelAsync(order, cancellationToken, actions.Clock);
        }
    }

    /// <summary>
    /// The shop calls an order off: something has run out, or it can't be made in time. Whatever the customer
    /// paid goes back to their card and they are told, with the shop's reason when it gives one. Anyone who
    /// works the order desk can do this; giving back part of an order is <see cref="RefundShopOrderCommand"/>.
    /// </summary>
    /// <param name="Restock">Whether what was held for it goes back on sale</param>
    [Authorize(Policy = PolicyNames.OrderWrite)]
    public record CancelShopOrderByShopCommand(Guid Id, string? Reason, bool Restock = true) : IRequest<ShopOrderModel>;

    public class CancelShopOrderByShopCommandValidator : AbstractValidator<CancelShopOrderByShopCommand>
    {
        public CancelShopOrderByShopCommandValidator()
        {
            RuleFor(v => v.Reason).Must(r => (StayProperties.CleanText(r)?.Length ?? 0) <= ShopOrder.MaxNoteLength)
                .WithMessage($"A reason must be {ShopOrder.MaxNoteLength} characters or fewer.");
        }
    }

    public class CancelShopOrderByShopCommandHandler(ElysianContext context, ShopOrderActions actions, IClaimsPrincipalAccessor user)
        : IRequestHandler<CancelShopOrderByShopCommand, ShopOrderModel>
    {
        public async Task<ShopOrderModel> Handle(CancelShopOrderByShopCommand request, CancellationToken cancellationToken)
        {
            var order = await context.ShopOrderAsync(request.Id, cancellationToken);
            await actions.CancelAsync(order, ShopActors.Shop, SiteTestimonials.CleanLine(user.UserName), StayProperties.CleanText(request.Reason), refund: true,
                request.Restock, cancellationToken);
            return await context.ToModelAsync(order, cancellationToken);
        }
    }

    /// <summary>
    /// Gives money back for an order without calling it off: for particular things (each line's price, less
    /// its share of any discount, plus the tax charged on it), for an amount, or with neither for everything
    /// that is left. The customer is told. Works on an order in any state that still has money to give back.
    /// </summary>
    /// <param name="ClientRequestId">Made up by the admin app for one press of the button: the same request twice is one refund</param>
    [Authorize(Policy = PolicyNames.OrderRefund)]
    public record RefundShopOrderCommand(Guid Id, long? AmountCents, IReadOnlyList<ShopRefundLine>? Lines, bool Restock, string? Reason, string? ClientRequestId)
        : IRequest<ShopOrderModel>;

    public class RefundShopOrderCommandValidator : AbstractValidator<RefundShopOrderCommand>
    {
        public RefundShopOrderCommandValidator()
        {
            RuleFor(v => v.AmountCents).Must(a => a is null or > 0).WithMessage("Say how much to refund.");
            RuleFor(v => v.Lines).Must(l => (l ?? []).Select(x => x.LineId).Distinct().Count() == (l?.Count ?? 0)).WithMessage("Something is in the list twice.")
                .Must((v, l) => (l?.Count ?? 0) == 0 || v.AmountCents == null).WithMessage("Refund particular things or an amount, not both.");
            RuleFor(v => v.Reason).Must(r => (StayProperties.CleanText(r)?.Length ?? 0) <= ShopOrder.MaxNoteLength)
                .WithMessage($"A reason must be {ShopOrder.MaxNoteLength} characters or fewer.");
            RuleFor(v => v.ClientRequestId).Must(id => id != null && StayGuests.RequestId().IsMatch(id)).WithMessage("Something went wrong sending that. Reload the page and try again.");
        }
    }

    public class RefundShopOrderCommandHandler(ElysianContext context, ShopPayments payments, IClaimsPrincipalAccessor user)
        : IRequestHandler<RefundShopOrderCommand, ShopOrderModel>
    {
        public async Task<ShopOrderModel> Handle(RefundShopOrderCommand request, CancellationToken cancellationToken)
        {
            var order = await context.ShopOrderAsync(request.Id, cancellationToken);
            if (order.InvoiceId != null)
            {
                throw new ConflictException(ShopOrders.MoneyOnInvoice);
            }
            if (request.Lines is { Count: > 0 })
            {
                await context.NoChangeWaitsAsync(order.ShopOrderId, cancellationToken);
                var asked = request.Lines.Select(l => l.LineId).ToList();
                if (await context.ShopReturnCases.AnyAsync(r => r.ShopOrderId == order.ShopOrderId && r.Status == ShopReturnStatuses.Waiting && !r.IsSettled
                    && r.Lines.Any(l => asked.Contains(l.ShopOrderLineId)), cancellationToken))
                {
                    throw new ConflictException(ShopReturns.RefundThere);
                }
            }
            await payments.RefundAsync(order, request.AmountCents, request.Lines, request.Restock, StayProperties.CleanText(request.Reason), request.ClientRequestId,
                SiteTestimonials.CleanLine(user.UserName), tell: true, cancellationToken);
            return await context.ToModelAsync(order, cancellationToken);
        }
    }

    /// <summary>Says who is carrying an order that is shipped, and its number. The customer's "sent" email and their order page link to the carrier's own page.</summary>
    /// <param name="Carrier">One of <see cref="ShopSetting.Carriers"/>; empty to take the tracking off</param>
    [Authorize(Policy = PolicyNames.OrderWrite)]
    /// <param name="ParcelId">Which parcel; left out, the last one sent, or the order itself when nothing has been sent yet</param>
    public record SetShopOrderTrackingCommand(Guid Id, string? Carrier, string? Number, Guid? ParcelId = null) : IRequest<ShopOrderModel>;

    public class SetShopOrderTrackingCommandValidator : AbstractValidator<SetShopOrderTrackingCommand>
    {
        public const string NotANumber = "A tracking number is 6 to 40 letters and numbers.";

        public static bool IsNumber(string? number) =>
            (number ?? string.Empty).Trim() is { Length: >= 6 and <= 40 } t && t.All(c => char.IsAsciiLetterOrDigit(c) || c == ' ' || c == '-');

        public SetShopOrderTrackingCommandValidator()
        {
            When(v => !string.IsNullOrWhiteSpace(v.Carrier) || !string.IsNullOrWhiteSpace(v.Number), () =>
            {
                RuleFor(v => v.Carrier).Must(c => ShopSetting.Carriers.Contains(c)).WithMessage("Choose who is carrying it.");
                RuleFor(v => v.Number).Must(IsNumber).WithMessage(NotANumber);
            });
        }
    }

    public class SetShopOrderTrackingCommandHandler(ElysianContext context, ShopPayments payments, ShopHolds holds, IClaimsPrincipalAccessor user)
        : IRequestHandler<SetShopOrderTrackingCommand, ShopOrderModel>
    {
        public async Task<ShopOrderModel> Handle(SetShopOrderTrackingCommand request, CancellationToken cancellationToken)
        {
            var order = await context.ShopOrderAsync(request.Id, cancellationToken);
            var number = string.IsNullOrWhiteSpace(request.Number) ? null : request.Number.Trim();
            var carrier = number == null ? null : request.Carrier;
            var parcels = await context.ParcelsAsync(order.ShopOrderId, cancellationToken);
            var parcel = request.ParcelId is { } wanted ? parcels.FirstOrDefault(p => p.ShopParcelId == wanted) ?? throw new NotFoundException(ShopDesk.NotFound) : parcels.LastOrDefault();
            if (parcel != null)
            {
                (parcel.Carrier, parcel.TrackingNumber) = (carrier, number);
            }
            if (parcel == null || parcel == parcels[^1])
            {
                (order.TrackingCarrier, order.TrackingNumber) = (carrier, number);
            }
            var which = parcels.Count > 1 ? $"Parcel {parcel!.Number}. " : "";
            payments.Note(order, ShopOrderEventKinds.Tracking, number == null ? $"{which}Tracking removed."
                : $"{which}Tracking: {ShopLinks.CarrierNames.GetValueOrDefault(request.Carrier!, request.Carrier!)} {number}.", ShopActors.Shop, SiteTestimonials.CleanLine(user.UserName));
            if (!await holds.SaveAsync(cancellationToken))
            {
                throw new ConflictException(ShopOrders.ChangedMeanwhile);
            }
            return await context.ToModelAsync(order, cancellationToken);
        }
    }

    /// <summary>A note on an order, for the shop's own eyes: it is in the order's history and nowhere a customer sees</summary>
    [Authorize(Policy = PolicyNames.OrderWrite)]
    public record AddShopOrderNoteCommand(Guid Id, string? Note) : IRequest<ShopOrderModel>;

    public class AddShopOrderNoteCommandValidator : AbstractValidator<AddShopOrderNoteCommand>
    {
        public AddShopOrderNoteCommandValidator()
        {
            RuleFor(v => v.Note).Must(n => StayProperties.CleanText(n) is { Length: <= ShopOrder.MaxNoteLength })
                .WithMessage($"Write a note of up to {ShopOrder.MaxNoteLength} characters.");
        }
    }

    public class AddShopOrderNoteCommandHandler(ElysianContext context, ShopPayments payments, IClaimsPrincipalAccessor user)
        : IRequestHandler<AddShopOrderNoteCommand, ShopOrderModel>
    {
        public async Task<ShopOrderModel> Handle(AddShopOrderNoteCommand request, CancellationToken cancellationToken)
        {
            var order = await context.ShopOrderAsync(request.Id, cancellationToken);
            payments.Note(order, ShopOrderEventKinds.Note, StayProperties.CleanText(request.Note), ShopActors.Shop, SiteTestimonials.CleanLine(user.UserName));
            await context.SaveChangesAsync(cancellationToken);
            return await context.ToModelAsync(order, cancellationToken);
        }
    }

    /// <summary>Sends the customer their receipt again, with a new link to their order: for one who says it never arrived</summary>
    [Authorize(Policy = PolicyNames.OrderWrite)]
    public record ResendShopOrderEmailCommand(Guid Id) : IRequest<ShopOrderModel>;

    public class ResendShopOrderEmailCommandHandler(ElysianContext context, ShopPayments payments, IClaimsPrincipalAccessor user, TimeProvider timeProvider)
        : IRequestHandler<ResendShopOrderEmailCommand, ShopOrderModel>
    {
        public const string NotSent = "The email couldn't be sent just now. Try again in a moment.";
        public const string NotPaid = "This order was never paid for, so there is no receipt to send.";

        public async Task<ShopOrderModel> Handle(ResendShopOrderEmailCommand request, CancellationToken cancellationToken)
        {
            var order = await context.ShopOrderAsync(request.Id, cancellationToken);
            if (order.InvoiceId != null)
            {
                throw new ConflictException(ShopOrders.MoneyOnInvoice);
            }
            if (order.PaidAt == null)
            {
                throw new ConflictException(NotPaid);
            }

            // A new name each minute: the provider sends an email it has seen before only once a day, and this one is meant to go again
            var again = $"shop-{order.ShopOrderId:N}-again-{timeProvider.GetUtcNow():yyyyMMddHHmm}";
            var sent = await payments.TellAsync(order, (o, link) =>
                ShopEmails.CustomerReceived(o, order.ShopOrderId, link, order.Status == ShopOrderStatuses.New && order.AcceptedAt == null, payments.MailSettings) with
                {
                    IdempotencyKey = again,
                }, null, cancellationToken);
            if (!sent)
            {
                throw new ConflictException(NotSent);
            }
            payments.Note(order, ShopOrderEventKinds.Email, "Receipt sent again.", ShopActors.Shop, SiteTestimonials.CleanLine(user.UserName));
            await context.SaveChangesAsync(cancellationToken);
            return await context.ToModelAsync(order, cancellationToken);
        }
    }

    /// <summary>
    /// The site's part of the sweep, and what runs when Stripe says something happened on the site's account.
    /// Every order waiting to be paid for is brought level with Stripe; one whose time has run out has its
    /// page closed and, unless it was paid in that moment, lets go of what it held. And a shop that accepts
    /// orders by hand is reminded, once, of one that has waited too long. Safe to run at any time, any
    /// number of times.
    /// </summary>
    public record SettleShopOrdersCommand : IRequest<string>;

    public class SettleShopOrdersCommandHandler(ElysianContext context, ShopPayments payments, TimeProvider timeProvider, ILogger<SettleShopOrdersCommandHandler> logger)
        : IRequestHandler<SettleShopOrdersCommand, string>
    {
        public async Task<string> Handle(SettleShopOrdersCommand request, CancellationToken cancellationToken)
        {
            var pending = await context.ShopOrders.Include(o => o.Lines).Where(o => o.Status == ShopOrderStatuses.Pending)
                .OrderBy(o => o.HoldEndsAt).Take(200).ToListAsync(cancellationToken);
            var (settled, failed, reminded) = (0, 0, 0);
            foreach (var order in pending)
            {
                try
                {
                    if (order.HoldEndsAt == null || order.HoldEndsAt <= timeProvider.GetUtcNow())
                    {
                        if (!await payments.ClosePendingAsync(order, cancellationToken))
                        {
                            await payments.ReleaseAsync(order, cancelled: false, null, cancellationToken);
                        }
                    }
                    else
                    {
                        await payments.SettleAsync(order, cancellationToken);
                    }
                    settled++;
                }
                catch (Exception ex) when (ex is PaymentGatewayException or ConflictException or DbUpdateException)
                {
                    // Left as it is: the next run asks again
                    failed++;
                    logger.LogWarning(ex, "Order {Number} couldn't be settled this time", order.Number);
                }
            }

            var (changes, again) = await payments.SettleChangesAsync(cancellationToken);
            (settled, failed) = (settled + changes, failed + again);

            var waited = timeProvider.GetUtcNow().AddMinutes(-ShopSetting.AcceptMinutes);
            var unaccepted = await context.ShopOrders.Include(o => o.Lines)
                .Where(o => o.Status == ShopOrderStatuses.New && o.AcceptedAt == null && o.UnacceptedToldAt == null && o.PaidAt <= waited)
                .OrderBy(o => o.PaidAt).Take(50).ToListAsync(cancellationToken);
            foreach (var order in unaccepted)
            {
                // Marked first: a reminder that is sent twice is worse than one that is missed, and the order is on the desk either way
                order.UnacceptedToldAt = timeProvider.GetUtcNow();
                await context.SaveChangesAsync(cancellationToken);
                if (await payments.TellAsync(order, null, (o, to) => ShopEmails.OwnerUnaccepted(o, order.ShopOrderId, to, ShopSetting.AcceptMinutes, payments.MailSettings), cancellationToken))
                {
                    reminded++;
                }
            }

            // A customer with an appointment in the next day is reminded of it, once. Marked first, for the same reason.
            var now = timeProvider.GetUtcNow();
            var (soon, settledBefore) = (now.AddHours(ShopReminders.HoursBefore), now.AddHours(-ShopReminders.QuietHoursAfterBooking));
            var coming = await context.ShopOrders.Include(o => o.Lines)
                .Where(o => o.Method == ShopMethods.Service && o.Status == ShopOrderStatuses.New && o.RemindedAt == null && o.WindowStart > now && o.WindowStart <= soon
                    && o.PaidAt <= settledBefore)
                .OrderBy(o => o.WindowStart).Take(50).ToListAsync(cancellationToken);
            foreach (var order in coming)
            {
                order.RemindedAt = now;
                await context.SaveChangesAsync(cancellationToken);
                if (await payments.TellAsync(order, (o, link) => ShopEmails.CustomerReminder(o, order.ShopOrderId, link, payments.MailSettings), null, cancellationToken))
                {
                    reminded++;
                }
            }

            // And the business's own calendar, when it follows one: a copy that couldn't be written before is written now
            await payments.LevelCalendarAsync(cancellationToken);
            return $"{settled} settled, {failed} to ask about again, {reminded} reminders";
        }
    }

    public static class ShopReminders
    {
        /// <summary>A customer is reminded of an appointment this long before it</summary>
        public const int HoursBefore = 24;

        /// <summary>Nobody is reminded of what they booked a moment ago</summary>
        public const int QuietHoursAfterBooking = 2;
    }

    /// <summary>One appointment on the shop's calendar</summary>
    /// <param name="Held">Being paid for this minute: the time is taken, and is given back if it isn't paid</param>
    /// <param name="DueLaterCents">What is still to be paid in person, for one booked with a deposit</param>
    public sealed record ShopAppointmentModel(Guid Id, int Number, string Status, Guid LocationId, string LocationName, DateTimeOffset Start, DateTimeOffset End,
        string TimeZone, string? What, string CustomerName, string? CustomerPhone, string? ServiceAt, string? Address, bool Held, long? DueLaterCents, bool Test)
    {
        public override string ToString() => $"{nameof(ShopAppointmentModel)} {{ Number = {Number} }}";
    }

    /// <param name="FollowsCalendar">The business's own calendar takes times away and is given a copy of each appointment</param>
    public sealed record ShopCalendarModel(IReadOnlyList<ShopAppointmentModel> Appointments, IReadOnlyList<ShopDeskLocation> Locations, DateTimeOffset AsOf, bool FollowsCalendar);

    /// <summary>
    /// The appointments between two moments, soonest first, for the admin app's calendar: everything booked
    /// and paid for, done or still to come, and anything being paid for right now. Cancelled ones are not
    /// here; they are on the order desk's finished list.
    /// </summary>
    [Authorize(Policy = PolicyNames.OrderRead)]
    public record GetShopCalendarQuery(DateTimeOffset From, DateTimeOffset To, Guid? LocationId = null) : IRequest<ShopCalendarModel>;

    public class GetShopCalendarQueryValidator : AbstractValidator<GetShopCalendarQuery>
    {
        public const int MaxDays = 62;

        public GetShopCalendarQueryValidator()
        {
            RuleFor(v => v.To).GreaterThan(v => v.From).WithMessage("Choose a range of days.")
                .Must((v, to) => (to - v.From).TotalDays <= MaxDays).WithMessage($"A calendar shows {MaxDays} days at most.");
        }
    }

    public class GetShopCalendarQueryHandler(ElysianContext context, TimeProvider timeProvider) : IRequestHandler<GetShopCalendarQuery, ShopCalendarModel>
    {
        public async Task<ShopCalendarModel> Handle(GetShopCalendarQuery request, CancellationToken cancellationToken)
        {
            var (from, to) = (request.From, request.To);
            var orders = context.ShopOrders.AsNoTracking().Include(o => o.Lines)
                .Where(o => o.Method == ShopMethods.Service && o.WindowStart < to && o.WindowEnd > from
                    && (o.Status == ShopOrderStatuses.Pending || o.Status == ShopOrderStatuses.New || o.Status == ShopOrderStatuses.Preparing
                        || o.Status == ShopOrderStatuses.Ready || o.Status == ShopOrderStatuses.Completed));
            if (request.LocationId is { } location)
            {
                orders = orders.Where(o => o.BusinessLocationId == location);
            }

            var rows = await orders.OrderBy(o => o.WindowStart).ThenBy(o => o.Number).Take(2000).ToListAsync(cancellationToken);
            var paused = (await context.ShopLocations.AsNoTracking().Where(l => l.IsPaused).Select(l => l.BusinessLocationId).ToListAsync(cancellationToken)).ToHashSet();
            var serving = (await context.ShopLocations.AsNoTracking().Where(l => l.ServicesEnabled).Select(l => l.BusinessLocationId).ToListAsync(cancellationToken)).ToHashSet();
            var locations = await context.BusinessLocations.AsNoTracking().OrderBy(l => l.SortOrder).ThenBy(l => l.Name)
                .Select(l => new { l.BusinessLocationId, l.Name }).ToListAsync(cancellationToken);
            return new ShopCalendarModel(
                [.. rows.Select(o => new ShopAppointmentModel(o.ShopOrderId, o.Number, o.Status, o.BusinessLocationId, o.LocationName, o.WindowStart!.Value, o.WindowEnd!.Value,
                    o.TimeZone, o.Lines.OrderBy(l => l.SortOrder).Select(l => l.Name).FirstOrDefault(), o.CustomerName, o.CustomerPhone, o.ServiceAt, ShopEmails.AddressOf(o),
                    o.Status == ShopOrderStatuses.Pending, o.DepositCents is { } deposit && o.Status != ShopOrderStatuses.Pending ? Math.Max(0, o.TotalCents - deposit) : null,
                    o.IsTest))],
                [.. locations.Where(l => serving.Contains(l.BusinessLocationId)).Select(l => new ShopDeskLocation(l.BusinessLocationId, l.Name, paused.Contains(l.BusinessLocationId)))],
                timeProvider.GetUtcNow(), (await context.ShopSettingAsync(cancellationToken)).ServicesFollowCalendar);
        }
    }

    /// <summary>Brings the record of what was refunded level with Stripe: an owner can refund in their Stripe dashboard, and nothing here is told</summary>
    public record CheckShopRefundsCommand : IRequest<string>;

    public class CheckShopRefundsCommandHandler(ShopPayments payments) : IRequestHandler<CheckShopRefundsCommand, string>
    {
        public async Task<string> Handle(CheckShopRefundsCommand request, CancellationToken cancellationToken)
        {
            var (looked, changed, failed) = await payments.CheckRefundsAsync(cancellationToken);
            return $"{looked} payments asked about, {changed} changed, {failed} couldn't be asked";
        }
    }

    /// <summary>Reads the disputes on the site's Stripe account and tells the shop about a new one on an order</summary>
    public record CheckShopDisputesCommand : IRequest<string>;

    public class CheckShopDisputesCommandHandler(ShopPayments payments, Invoices.InvoicePayments? invoices = null) : IRequestHandler<CheckShopDisputesCommand, string>
    {
        public async Task<string> Handle(CheckShopDisputesCommand request, CancellationToken cancellationToken)
        {
            var (seen, fresh) = await payments.CheckDisputesAsync(cancellationToken);
            var (onInvoices, freshOnInvoices) = invoices == null ? (0, 0) : await invoices.CheckDisputesAsync(cancellationToken);
            return $"{seen} disputes on orders, {fresh} new" + (onInvoices == 0 ? string.Empty : $"; {onInvoices} on invoices, {freshOnInvoices} new");
        }
    }
}
