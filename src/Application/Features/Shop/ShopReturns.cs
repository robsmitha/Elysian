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
    /// <param name="Outcome">One of <see cref="ShopReturnOutcomes"/>, once it has been looked at</param>
    public sealed record ShopReturnLineModel(Guid Id, Guid LineId, Guid VariantId, string Name, string? Options, int Quantity, string? Outcome);

    /// <summary>Things a customer is giving back</summary>
    /// <param name="Wants">One of <see cref="ShopReturnWants"/></param>
    /// <param name="Arrived">They have been looked at and put where they belong</param>
    /// <param name="Settled">The customer has their money, or what they get instead is in the order</param>
    /// <param name="WorthCents">What they paid for these things, with the tax on them</param>
    public sealed record ShopReturnModel(Guid Id, string Status, string Wants, string? Reason, string? Carrier, string? TrackingNumber, string? TrackingUrl, DateTimeOffset StartedAt, string? By,
        DateTimeOffset? EndedAt, bool Arrived, bool Settled, long KeptCents, string? KeptWhy, long RefundedCents, long WorthCents, IReadOnlyList<ShopReturnLineModel> Lines);

    /// <summary>A return as its customer's page shows it</summary>
    public sealed record ShopCustomerReturn(string Status, string Wants, bool Arrived, bool Settled, long RefundedCents, long KeptCents, string? KeptWhy, IReadOnlyList<ShopParcelLineModel> Lines);

    public static class ShopReturns
    {
        public const string NotFound = "That return isn't here.";
        public const string Open = "Another return for this order isn't finished. Finish or close it first.";
        public const string MoreThanSent = "That is more of something than the customer has. Reload the order and try again.";
        public const string NothingSent = "Nothing in this order has left yet. Change what is in it, or refund it, instead.";
        public const string Settled = "This return has been dealt with already.";
        public const string MoneyWent = "The money for this return has gone back already. Press Refund once more to finish it.";
        public const string RefundThere = "That is part of a return. Refund it from the return, so it is counted once.";
        public const string SayAll = "Say what happens to each thing.";
        public const string NoneLeft = "There isn't another one to send. Give their money back, or choose something else instead.";
        public const string KeepsAll = "That keeps back everything they paid. Close the return instead, or keep back less.";
        public const string SayWhy = "Say why some of the money is kept back. The customer is shown it.";

        public static bool HasArrived(this ShopReturnCase returned) => returned.Lines.All(l => l.Outcome != null);

        /// <summary>The customer has what they wanted for it; it is finished once the things are back too</summary>
        public static void Settle(ShopReturnCase returned, DateTimeOffset now)
        {
            returned.IsSettled = true;
            EndIfDone(returned, now);
        }

        public static void EndIfDone(ShopReturnCase returned, DateTimeOffset now)
        {
            if (returned.IsSettled && returned.HasArrived() && returned.Status == ShopReturnStatuses.Waiting)
            {
                (returned.Status, returned.EndedAt) = (ShopReturnStatuses.Done, now);
            }
        }

        public static async Task<ShopReturnCase> ReturnAsync(this ElysianContext context, Guid orderId, Guid returnId, CancellationToken cancellationToken) =>
            await context.ShopReturnCases.Include(r => r.Lines).FirstOrDefaultAsync(r => r.ShopReturnCaseId == returnId && r.ShopOrderId == orderId, cancellationToken)
                ?? throw new NotFoundException(NotFound);

        /// <summary>What was paid for the things in a return: their price less their part of any discount, and the tax on it</summary>
        public static long Worth(ShopOrder order, ShopReturnCase returned)
        {
            var picked = returned.Lines.Select(r => (Line: order.Lines.FirstOrDefault(l => l.ShopOrderLineId == r.ShopOrderLineId)!, r.Quantity)).Where(p => p.Line != null).ToList();
            return picked.Count == 0 ? 0 : ShopQuoteCalculator.RefundFor(order, [.. order.Lines], picked, Math.Max(0, order.PaidCents - order.RefundedCents));
        }

        public static ShopReturnModel ToModel(ShopOrder order, ShopReturnCase r) => new(r.ShopReturnCaseId, r.Status, r.Wants, r.Reason, r.Carrier, r.TrackingNumber,
            ShopLinks.Tracking(r.Carrier, r.TrackingNumber), r.StartedAt, r.By, r.EndedAt, r.HasArrived(), r.IsSettled, r.KeptCents, r.KeptWhy, r.RefundedCents, r.IsSettled ? 0 : Worth(order, r),
            [.. r.Lines.Select(l => new ShopReturnLineModel(l.ShopReturnLineId, l.ShopOrderLineId, l.ShopVariantId, l.Name, l.Options, l.Quantity, l.Outcome))]);

        public static ShopCustomerReturn ForCustomer(ShopReturnCase r) => new(r.Status, r.Wants, r.HasArrived(), r.IsSettled, r.RefundedCents, r.KeptCents, r.KeptWhy, Things(r));

        public static IReadOnlyList<ShopParcelLineModel> Things(ShopReturnCase r) => [.. r.Lines.Select(l => new ShopParcelLineModel(l.Name, l.Options, l.Quantity))];
    }

    /// <summary>
    /// Starts a return: which things are coming back, why, and what the customer wants for them. Nothing else changes yet.
    /// The customer is emailed the shop's own words on returns.
    /// </summary>
    /// <param name="Key">Made up by the admin app for one press: the same request twice is one return</param>
    [Authorize(Policy = PolicyNames.OrderWrite)]
    public record StartShopReturnCommand(Guid Id, string? Key, IReadOnlyList<ShopRefundLine>? Lines, string? Wants, string? Reason, string? Carrier = null, string? TrackingNumber = null)
        : IRequest<ShopOrderModel>;

    public class StartShopReturnCommandValidator : AbstractValidator<StartShopReturnCommand>
    {
        public StartShopReturnCommandValidator()
        {
            RuleFor(v => v.Key).Must(id => id != null && StayGuests.RequestId().IsMatch(id)).WithMessage("Something went wrong sending that. Reload the page and try again.");
            RuleFor(v => v.Lines).Must(l => (l ?? []).Any(x => x.Quantity > 0) && l!.All(x => x.Quantity >= 0)).WithMessage("Choose what is coming back.")
                .Must(l => (l ?? []).Select(x => x.LineId).Distinct().Count() == (l?.Count ?? 0)).WithMessage("Something is in the list twice.");
            RuleFor(v => v.Wants).Must(w => w != null && ShopReturnWants.All.Contains(w)).WithMessage("Choose what the customer would like.");
            RuleFor(v => v.Reason).Must(r => (StayProperties.CleanText(r)?.Length ?? 0) <= ShopOrder.MaxNoteLength)
                .WithMessage($"A reason must be {ShopOrder.MaxNoteLength} characters or fewer.");
            When(v => !string.IsNullOrWhiteSpace(v.Carrier) || !string.IsNullOrWhiteSpace(v.TrackingNumber), () =>
            {
                RuleFor(v => v.Carrier).Must(c => ShopSetting.Carriers.Contains(c)).WithMessage("Choose who is carrying it.");
                RuleFor(v => v.TrackingNumber).Must(SetShopOrderTrackingCommandValidator.IsNumber).WithMessage(SetShopOrderTrackingCommandValidator.NotANumber);
            });
        }
    }

    public class StartShopReturnCommandHandler(ElysianContext context, ShopPayments payments, IClaimsPrincipalAccessor user, TimeProvider clock)
        : IRequestHandler<StartShopReturnCommand, ShopOrderModel>
    {
        public async Task<ShopOrderModel> Handle(StartShopReturnCommand request, CancellationToken cancellationToken)
        {
            var order = await context.ShopOrderAsync(request.Id, cancellationToken);
            if (await context.ShopReturnCases.AnyAsync(r => r.RequestKey == request.Key, cancellationToken))
            {
                return await context.ToModelAsync(order, cancellationToken, clock);
            }
            if (order.InvoiceId != null)
            {
                throw new ConflictException(ShopOrders.MoneyOnInvoice);
            }
            if (order.Method == ShopMethods.Service || !ShopOrderStatuses.Paid.Contains(order.Status) || !order.AnySent())
            {
                throw new ConflictException(ShopReturns.NothingSent);
            }
            if (await context.ShopReturnCases.AnyAsync(r => r.ShopOrderId == order.ShopOrderId && r.Status == ShopReturnStatuses.Waiting, cancellationToken))
            {
                throw new ConflictException(ShopReturns.Open);
            }
            var things = request.Lines!.Where(l => l.Quantity > 0).Select(l => (Line: order.Lines.FirstOrDefault(x => x.ShopOrderLineId == l.LineId)!, l.Quantity)).ToList();
            if (things.Any(t => t.Line == null || t.Quantity > t.Line.SentQuantity))
            {
                throw ShopStockBook.Refused(ShopReturns.MoreThanSent, "Lines");
            }

            var by = SiteTestimonials.CleanLine(user.UserName);
            var number = string.IsNullOrWhiteSpace(request.TrackingNumber) ? null : request.TrackingNumber.Trim();
            var returned = new ShopReturnCase
            {
                ShopReturnCaseId = Guid.NewGuid(), ShopOrderId = order.ShopOrderId, Wants = request.Wants!, Reason = StayProperties.CleanText(request.Reason),
                Carrier = number == null ? null : request.Carrier, TrackingNumber = number, StartedAt = clock.GetUtcNow(), By = by, RequestKey = request.Key!,
                Lines = [.. things.Select(t => new ShopReturnLine
                {
                    ShopReturnLineId = Guid.NewGuid(), ShopOrderLineId = t.Line.ShopOrderLineId, ShopVariantId = t.Line.ShopVariantId, Name = t.Line.Name, Options = t.Line.Options, Quantity = t.Quantity,
                })],
            };
            context.ShopReturnCases.Add(returned);
            payments.Note(order, ShopOrderEventKinds.Return, $"A return was started: {string.Join(", ", things.Select(t => $"{t.Quantity} x {t.Line.Name}"))}."
                + (returned.Reason == null ? "" : $" {returned.Reason}"), ShopActors.Shop, by);
            try
            {
                await context.SaveChangesAsync(cancellationToken);
            }
            catch (DbUpdateException ex) when (ex.InnerException is SqlException { Number: 2601 or 2627 } sql)
            {
                context.ChangeTracker.Clear();
                if (!sql.Message.Contains(ShopReturnCase.RequestIndex, StringComparison.Ordinal))
                {
                    throw new ConflictException(ShopReturns.Open);
                }
                return await context.ToModelAsync(await context.ShopOrderAsync(request.Id, cancellationToken), cancellationToken, clock);
            }

            var words = (await context.ShopSettingAsync(cancellationToken)).ReturnsText;
            await payments.TellAsync(order, (o, link) => ShopEmails.CustomerReturnStarted(o, order.ShopOrderId, returned, words, link, payments.MailSettings), null, cancellationToken);
            return await context.ToModelAsync(order, cancellationToken, clock);
        }
    }

    /// <param name="Outcome">One of <see cref="ShopReturnOutcomes"/></param>
    /// <param name="Quantity">How many of them; left out, all. One thing can be named more than once when some are fine and some aren't.</param>
    public sealed record ShopReturnLook(Guid ReturnLineId, string? Outcome, int? Quantity = null);

    /// <summary>The things are back and have been looked at: each goes on the shelf, is set aside as damaged, or is written off</summary>
    [Authorize(Policy = PolicyNames.OrderWrite)]
    public record ArriveShopReturnCommand(Guid Id, Guid ReturnId, IReadOnlyList<ShopReturnLook>? Lines) : IRequest<ShopOrderModel>;

    public class ArriveShopReturnCommandValidator : AbstractValidator<ArriveShopReturnCommand>
    {
        public ArriveShopReturnCommandValidator()
        {
            RuleFor(v => v.Lines).Must(l => (l ?? []).All(x => x.Outcome != null && ShopReturnOutcomes.All.Contains(x.Outcome) && x.Quantity is null or > 0)).WithMessage(ShopReturns.SayAll)
                .Must(l => (l ?? []).Select(x => (x.ReturnLineId, x.Outcome)).Distinct().Count() == (l?.Count ?? 0)).WithMessage("Something is in the list twice.");
        }
    }

    public class ArriveShopReturnCommandHandler(ElysianContext context, ShopStockBook book, IClaimsPrincipalAccessor user, TimeProvider clock)
        : IRequestHandler<ArriveShopReturnCommand, ShopOrderModel>
    {
        public async Task<ShopOrderModel> Handle(ArriveShopReturnCommand request, CancellationToken cancellationToken)
        {
            var order = await context.ShopOrderAsync(request.Id, cancellationToken);
            var returned = await context.ReturnAsync(request.Id, request.ReturnId, cancellationToken);
            if (returned.HasArrived())
            {
                return await context.ToModelAsync(order, cancellationToken, clock);
            }
            if (returned.Lines.Any(l => (request.Lines ?? []).Where(x => x.ReturnLineId == l.ShopReturnLineId).Sum(x => x.Quantity ?? l.Quantity) != l.Quantity))
            {
                throw ShopStockBook.Refused(ShopReturns.SayAll, "Lines");
            }

            var (id, location, by) = (returned.ShopReturnCaseId, order.BusinessLocationId, SiteTestimonials.CleanLine(user.UserName));
            var places = returned.Lines.Select(l => new ShopStockAt(location, l.ShopVariantId)).ToList();
            await book.OnceAsync(places,
                async () => await context.ShopReturnLines.AnyAsync(l => l.ShopReturnCaseId == id && l.Outcome != null, cancellationToken),
                async sheet =>
                {
                    var fresh = await context.ReturnAsync(request.Id, id, cancellationToken);
                    foreach (var line in fresh.Lines.ToList())
                    {
                        var looks = request.Lines!.Where(x => x.ReturnLineId == line.ShopReturnLineId).ToList();
                        (line.Outcome, line.Quantity) = (looks[0].Outcome, looks[0].Quantity ?? line.Quantity);
                        // Some are fine and some aren't: a line for each
                        context.ShopReturnLines.AddRange(looks.Skip(1).Select(look => new ShopReturnLine
                        {
                            ShopReturnLineId = Guid.NewGuid(), ShopReturnCaseId = id, ShopOrderLineId = line.ShopOrderLineId, ShopVariantId = line.ShopVariantId, Name = line.Name,
                            Options = line.Options, Quantity = look.Quantity!.Value, Outcome = look.Outcome,
                        }));
                    }
                    foreach (var thing in fresh.Lines.GroupBy(l => (l.ShopVariantId, l.Outcome)).Select(g => (g.Key.ShopVariantId, g.Key.Outcome, Count: g.Sum(l => l.Quantity))))
                    {
                        // Something the location doesn't count has no number to raise
                        if (sheet.Row(location, thing.ShopVariantId).Available == null)
                        {
                            continue;
                        }
                        if (thing.Outcome == ShopReturnOutcomes.Shelf)
                        {
                            sheet.Sell(location, thing.ShopVariantId, thing.Count, ShopStockReasons.BroughtBack, id, null, request.Id);
                        }
                        else if (thing.Outcome == ShopReturnOutcomes.Damaged)
                        {
                            sheet.Aside(location, thing.ShopVariantId, thing.Count, ShopStockReasons.Damaged, id, request.Id);
                        }
                    }
                    ShopReturns.EndIfDone(fresh, sheet.Now);
                    context.ShopOrderEvents.Add(new ShopOrderEvent
                    {
                        ShopOrderEventId = Guid.NewGuid(), ShopOrderId = request.Id, At = sheet.Now, Kind = ShopOrderEventKinds.Return, By = ShopActors.Shop, ByName = by,
                        Detail = "What was returned is back: " + string.Join(", ", fresh.Lines.Select(l => $"{l.Quantity} x {l.Name} ({l.Outcome switch
                        {
                            ShopReturnOutcomes.Shelf => "on the shelf",
                            ShopReturnOutcomes.Damaged => "damaged, set aside",
                            _ => "not kept",
                        }})")) + ".",
                    });
                }, $"return-{id:N}", by, null, cancellationToken,
                hold: () => context.ShopReturnCases.Where(r => r.ShopReturnCaseId == id).ExecuteUpdateAsync(set => set.SetProperty(r => r.KeptCents, r => r.KeptCents), cancellationToken));
            context.ChangeTracker.Clear();
            return await context.ToModelAsync(await context.ShopOrderAsync(request.Id, cancellationToken), cancellationToken, clock);
        }
    }

    /// <summary>
    /// Gives the customer what they want for a return, whether or not the things are back yet: their money, less anything
    /// kept back and why; another of the same; or something else, asking for or giving back any difference.
    /// </summary>
    /// <param name="Wants">One of <see cref="ShopReturnWants"/>: it can be something other than what was said at first</param>
    /// <param name="KeepCents">Kept back from the money</param>
    /// <param name="Instead">What they get instead, for something else</param>
    /// <param name="ExpectedTotalCents">For something else: the order's new total that was on the page</param>
    /// <param name="Key">For something else: made up by the admin app for one press</param>
    [Authorize(Policy = PolicyNames.OrderRefund)]
    public record SettleShopReturnCommand(Guid Id, Guid ReturnId, string? Wants, long KeepCents = 0, string? KeepWhy = null, IReadOnlyList<ShopCartLineInput>? Instead = null,
        long ExpectedTotalCents = 0, string? Key = null) : IRequest<ShopOrderModel>;

    public class SettleShopReturnCommandValidator : AbstractValidator<SettleShopReturnCommand>
    {
        public SettleShopReturnCommandValidator()
        {
            RuleFor(v => v.Wants).Must(w => w != null && ShopReturnWants.All.Contains(w)).WithMessage("Choose what the customer gets.");
            RuleFor(v => v.KeepCents).GreaterThanOrEqualTo(0).WithMessage("An amount kept back can't be below zero.");
            RuleFor(v => v.KeepWhy).Must(w => SiteTestimonials.CleanLine(w) is { Length: <= 200 }).When(v => v.KeepCents > 0 && v.Wants == ShopReturnWants.Money).WithMessage(ShopReturns.SayWhy);
            RuleFor(v => v.Instead).Must(i => i is { Count: > 0 and <= ShopOrder.MaxLines }).When(v => v.Wants == ShopReturnWants.Other).WithMessage("Choose what they get instead.");
            RuleFor(v => v.Key).Must(id => id != null && StayGuests.RequestId().IsMatch(id)).When(v => v.Wants == ShopReturnWants.Other)
                .WithMessage("Something went wrong sending that. Reload the page and try again.");
        }
    }

    public class SettleShopReturnCommandHandler(ElysianContext context, ShopPayments payments, ShopHolds holds, ShopOrderChanger changer, IClaimsPrincipalAccessor user, TimeProvider clock)
        : IRequestHandler<SettleShopReturnCommand, ShopOrderModel>
    {
        public async Task<ShopOrderModel> Handle(SettleShopReturnCommand request, CancellationToken cancellationToken)
        {
            var order = await context.ShopOrderAsync(request.Id, cancellationToken);
            var returned = await context.ReturnAsync(request.Id, request.ReturnId, cancellationToken);
            if (returned.IsSettled)
            {
                // The same press again, or someone else's: it has been given once
                return await context.ToModelAsync(order, cancellationToken, clock);
            }
            if (returned.Status != ShopReturnStatuses.Waiting)
            {
                throw new ConflictException(ShopReturns.Settled);
            }
            var by = SiteTestimonials.CleanLine(user.UserName);
            if (request.Wants != ShopReturnWants.Other || !await context.ShopOrderChanges.AnyAsync(c => c.RequestKey == request.Key, cancellationToken))
            {
                await context.NoChangeWaitsAsync(order.ShopOrderId, cancellationToken);
            }

            if (request.Wants != ShopReturnWants.Money)
            {
                await payments.NoMoneyForAsync(order, returned, cancellationToken);
            }

            returned.Wants = request.Wants!;
            if (request.Wants == ShopReturnWants.Money)
            {
                await payments.RefundReturnAsync(order, returned, request.KeepCents, SiteTestimonials.CleanLine(request.KeepWhy), by, cancellationToken);
            }
            else if (request.Wants == ShopReturnWants.Another)
            {
                await SendAnotherAsync(order, returned, by, cancellationToken);
            }
            else
            {
                await context.SaveChangesAsync(cancellationToken);
                await changer.MakeAsync(order, [.. returned.Lines.Select(l => new ShopChangeOut(l.ShopOrderLineId, l.Quantity, Sent: true))], request.Instead!, request.ExpectedTotalCents,
                    returned.Reason, request.Key!, by, returned.ShopReturnCaseId, cancellationToken);
            }
            return await context.ToModelAsync(order, cancellationToken, clock);
        }

        /// <summary>The same thing again costs nothing: the line is to be sent once more, and one is taken from the shelf for it</summary>
        private async Task SendAnotherAsync(ShopOrder order, ShopReturnCase returned, string? by, CancellationToken cancellationToken)
        {
            foreach (var thing in returned.Lines)
            {
                var line = order.Lines.FirstOrDefault(l => l.ShopOrderLineId == thing.ShopOrderLineId);
                if (line == null || line.SentQuantity < thing.Quantity)
                {
                    throw new ConflictException(ShopReturns.MoreThanSent);
                }
                line.SentQuantity -= thing.Quantity;
            }
            (order.Status, order.CompletedAt, order.ReadyAt) = (ShopOrderStatuses.Preparing, null, null);
            ShopReturns.Settle(returned, clock.GetUtcNow());
            payments.Note(order, ShopOrderEventKinds.Return, "The customer gets the same again, at no charge. It is to be made up and sent.", ShopActors.Shop, by);

            var takes = returned.Lines.Where(l => order.Lines.First(x => x.ShopOrderLineId == l.ShopOrderLineId).StockHeld).GroupBy(l => l.ShopVariantId)
                .Select(g => (g.Key, g.Sum(l => l.Quantity))).ToList();
            try
            {
                if (!await holds.SaveTakingAsync(order, takes, by, cancellationToken))
                {
                    throw new ConflictException(ShopOrders.ChangedMeanwhile);
                }
            }
            catch (ShopTakenException)
            {
                throw ShopStockBook.Refused(ShopReturns.NoneLeft, "Wants");
            }
            await payments.TellAsync(order, (o, link) => ShopEmails.CustomerAnother(o, order.ShopOrderId, returned, link, payments.MailSettings), null, cancellationToken);
        }
    }

    /// <summary>What an exchange for something else would come to. Changes nothing.</summary>
    [Authorize(Policy = PolicyNames.OrderRefund)]
    public record GetShopReturnExchangeQuery(Guid Id, Guid ReturnId, IReadOnlyList<ShopCartLineInput>? Instead) : IRequest<ShopChangePreviewModel>;

    public class GetShopReturnExchangeQueryHandler(ElysianContext context, ShopOrderChanger changer) : IRequestHandler<GetShopReturnExchangeQuery, ShopChangePreviewModel>
    {
        public async Task<ShopChangePreviewModel> Handle(GetShopReturnExchangeQuery request, CancellationToken cancellationToken)
        {
            var order = await context.ShopOrderAsync(request.Id, cancellationToken);
            var returned = await context.ReturnAsync(request.Id, request.ReturnId, cancellationToken);
            if (returned.IsSettled || returned.Status != ShopReturnStatuses.Waiting)
            {
                throw new ConflictException(ShopReturns.Settled);
            }
            return (await changer.PlanAsync(order, [.. returned.Lines.Select(l => new ShopChangeOut(l.ShopOrderLineId, l.Quantity, Sent: true))], request.Instead ?? [], cancellationToken)).Preview;
        }
    }

    /// <summary>Closes a return that isn't going ahead: the customer kept it, or nothing came. Nothing is given for it.</summary>
    [Authorize(Policy = PolicyNames.OrderWrite)]
    public record DropShopReturnCommand(Guid Id, Guid ReturnId) : IRequest<ShopOrderModel>;

    public class DropShopReturnCommandHandler(ElysianContext context, ShopPayments payments, ShopHolds holds, IClaimsPrincipalAccessor user, TimeProvider clock)
        : IRequestHandler<DropShopReturnCommand, ShopOrderModel>
    {
        public async Task<ShopOrderModel> Handle(DropShopReturnCommand request, CancellationToken cancellationToken)
        {
            var order = await context.ShopOrderAsync(request.Id, cancellationToken);
            var returned = await context.ReturnAsync(request.Id, request.ReturnId, cancellationToken);
            if (returned.Status != ShopReturnStatuses.Waiting)
            {
                return await context.ToModelAsync(order, cancellationToken, clock);
            }
            await context.NoChangeWaitsAsync(order.ShopOrderId, cancellationToken);
            // Things that came back, or money that went, happened: that return is finished. One where neither did never was.
            var happened = returned.IsSettled || returned.HasArrived();
            (returned.Status, returned.EndedAt) = (happened ? ShopReturnStatuses.Done : ShopReturnStatuses.Dropped, clock.GetUtcNow());
            payments.Note(order, ShopOrderEventKinds.Return, happened ? "The return was closed." : "The return was closed: it isn't going ahead.", ShopActors.Shop, SiteTestimonials.CleanLine(user.UserName));
            if (!await holds.SaveAsync(cancellationToken))
            {
                throw new ConflictException(ShopOrders.ChangedMeanwhile);
            }
            return await context.ToModelAsync(order, cancellationToken, clock);
        }
    }

    /// <summary>The shop's own words on returns, shown on every order's page and in the email that starts one</summary>
    [Authorize(Policy = PolicyNames.ProductWrite)]
    public record SaveShopReturnsTextCommand(string? Text) : IRequest<ShopOrderingModel>;

    public class SaveShopReturnsTextCommandValidator : AbstractValidator<SaveShopReturnsTextCommand>
    {
        public SaveShopReturnsTextCommandValidator()
        {
            RuleFor(v => v.Text).Must(t => (StayProperties.CleanText(t)?.Length ?? 0) <= ShopSetting.MaxReturnsTextLength)
                .WithMessage($"This must be {ShopSetting.MaxReturnsTextLength} characters or fewer.");
        }
    }

    public class SaveShopReturnsTextCommandHandler(ElysianContext context, ShopOrderingReader reader) : IRequestHandler<SaveShopReturnsTextCommand, ShopOrderingModel>
    {
        public async Task<ShopOrderingModel> Handle(SaveShopReturnsTextCommand request, CancellationToken cancellationToken)
        {
            var took = await context.OrderMarkAsync(cancellationToken);
            var row = await context.ShopSettings.FirstOrDefaultAsync(cancellationToken);
            if (row == null)
            {
                row = new ShopSetting { ShopSettingId = Guid.NewGuid() };
                context.ShopSettings.Add(row);
            }
            row.ReturnsText = StayProperties.CleanText(request.Text);
            return await reader.SaveAsync(took, cancellationToken);
        }
    }
}
