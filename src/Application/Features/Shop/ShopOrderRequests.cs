using System.Text.Json.Serialization;
using Elysian.Application.Exceptions;
using Elysian.Application.Features.Booking;
using Elysian.Application.Features.Business;
using Elysian.Application.Features.Payments;
using Elysian.Application.Features.Sites;
using Elysian.Application.Features.Stays;
using Elysian.Application.Features.Testimonials;
using Elysian.Application.Interfaces;
using Elysian.Domain.Data;
using Elysian.Infrastructure.Context;
using FluentValidation;
using FluentValidation.Results;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Elysian.Application.Features.Shop
{
    public static class ShopOrderOutcomes
    {
        /// <summary>The order is held: send the customer to <c>PayUrl</c></summary>
        public const string Pay = "pay";

        /// <summary>It is already paid for: show the order</summary>
        public const string Paid = "paid";

        /// <summary>Something has to be put right first; <c>Message</c> says what and <c>Quote</c> shows the cart as it now is</summary>
        public const string Problem = "problem";

        /// <summary>What it comes to is no longer what the customer was shown: <c>Quote</c> has the new sums, to look at before pressing again</summary>
        public const string Changed = "changed";

        /// <summary>The site can't take an order right now</summary>
        public const string Unavailable = "unavailable";

        /// <summary>What a bot is told</summary>
        public const string Received = "received";
    }

    /// <param name="Token">The key to the order's own page, for the customer's browser to keep while they are away paying</param>
    public sealed record ShopOrderStartModel(string Outcome, string? PayUrl = null, string? Token = null, string? Message = null, ShopQuoteModel? Quote = null)
    {
        // Keeps the key and the address of the page to pay on out of logs
        public override string ToString() => $"{nameof(ShopOrderStartModel)} {{ Outcome = {Outcome} }}";
    }

    public sealed record ShopCustomerLine(string Name, string? Options, IReadOnlyList<ShopQuoteAddOn> AddOns, int Quantity, long TotalCents, string? NoteLabel, string? Note,
        int RefundedQuantity)
    {
        /// <summary>It wasn't there when it was ordered: "Preorder, ready from March 3"</summary>
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? Waits { get; init; }
    }

    /// <summary>An order as its customer's own page shows it</summary>
    /// <param name="When">Its time in words, on the location's own clock</param>
    /// <param name="PayUrl">Where to pay, while it is still waiting to be paid for and its page is open</param>
    /// <param name="Waits">Paid, and waiting for the shop to accept it</param>
    /// <param name="CanCancel">The customer can still call it off themselves</param>
    public sealed record ShopCustomerOrderModel(int Number, string Status, string Method, string LocationName, string? LocationAddress, string? LocationPhone,
        DateTimeOffset? WindowStart, DateTimeOffset? WindowEnd, string TimeZone, string? When, string CustomerName, string? Address, string? RecipientName,
        IReadOnlyList<ShopCustomerLine> Lines, long SubtotalCents, long DiscountCents, string? DiscountCode, long FeeCents, long TaxCents, long TipCents, long TotalCents,
        long RefundedCents, string? PayUrl, DateTimeOffset? HoldEndsAt, bool Waits, bool CanCancel, string? TrackingCarrier, string? TrackingNumber, string? TrackingUrl,
        bool Test, string Currency)
    {
        /// <summary>For a service booked with a deposit: what was paid online. The rest of the total is paid to the business in person.</summary>
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public long? DepositCents { get; init; }

        /// <summary>For a service: where it is done, one of <see cref="ShopServicePlaces"/></summary>
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? ServiceAt { get; init; }

        /// <summary>The day the whole order is ready from, in words. Left out for one with nothing to wait for, and once it is ready.</summary>
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? ReadyFrom { get; init; }

        /// <summary>For an order sent in parts: what has gone so far. Left out for one that went whole.</summary>
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public IReadOnlyList<ShopCustomerParcel>? Parcels { get; init; }

        /// <summary>What took something off, by name, when it was more than one code</summary>
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public IReadOnlyList<ShopOfferLine>? Offers { get; init; }

        /// <summary>The shop's own words on returns, when it has written any</summary>
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? ReturnsText { get; init; }

        /// <summary>What they are sending back or have sent back</summary>
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public IReadOnlyList<ShopCustomerReturn>? Returns { get; init; }

        /// <summary>A change the shop has worked out with them, waiting for the difference to be paid</summary>
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public ShopCustomerChange? Change { get; init; }

        /// <summary>For an order sent in parts: what is still to be sent</summary>
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public IReadOnlyList<ShopParcelLineModel>? ToCome { get; init; }

        public override string ToString() => $"{nameof(ShopCustomerOrderModel)} {{ Number = {Number}, Status = {Status} }}";
    }

    public static class ShopOrders
    {
        public const string NotHuman = "We couldn't verify you're human. Please complete the verification again and resubmit.";
        public const string PaymentNotStarted = "We couldn't start your payment just now, and your card was not charged. Please try again in a moment.";
        public const string RanOut = "The time to pay for that order ran out, so it was let go. Your cart is still here: please order again.";
        public const string Started = "We've already started on your order, so it can't be cancelled here. Please get in touch and we'll help.";
        public const string Over = "This order is already finished.";
        public const string ChangedMeanwhile = "Something else changed this order a moment ago. Look at it again.";
        public const string TotalChanged = "Something in your order changed while you were filling this in. Please look at the total again before you pay.";
        public const string DayChanged = "Something in your order is ready on a different day now. Please look at it again before you pay.";
        public const string FromInvoice = "This order was arranged with us directly, so it can't be cancelled here. Please get in touch and we'll help.";
        public const string MoneyOnInvoice = "This order's money is on its invoice. Payments, receipts and refunds are all there.";
        public const string TooClose = "It's too close to your appointment to cancel it here. Please get in touch and we'll help.";

        /// <summary>
        /// Whether a customer may still call a paid order off themselves: goods until the shop starts on them, an
        /// appointment until the hours before it the business asks for.
        /// </summary>
        public static bool CustomerMayCancel(ShopOrder order, ShopSetting setting, DateTimeOffset now) =>
            order.Status == ShopOrderStatuses.New && order.InvoiceId == null
            && (order.Method != ShopMethods.Service || order.WindowStart is not { } start
                || now <= start.AddHours(-Math.Clamp(setting.ServiceCancelHours, 0, ShopSetting.MaxServiceCancelHours)));

        /// <summary>The order a key opens. A key that is no key, or opens nothing on this site, finds nothing: the two are never told apart.</summary>
        public static async Task<ShopOrder> ShopOrderByTokenAsync(this ElysianContext context, string? token, CancellationToken cancellationToken)
        {
            if (!BookingLinkTokens.IsWellFormed(token))
            {
                throw new NotFoundException();
            }

            var hash = BookingLinkTokens.Hash(token!);
            var id = await context.ShopOrderLinks.AsNoTracking().Where(l => l.TokenHash == hash).Select(l => (Guid?)l.ShopOrderId).FirstOrDefaultAsync(cancellationToken)
                ?? throw new NotFoundException();
            return await context.ShopOrders.Include(o => o.Lines).FirstOrDefaultAsync(o => o.ShopOrderId == id, cancellationToken) ?? throw new NotFoundException();
        }

        /// <summary>
        /// A new key to an order's own page, for a browser or an email. Added, not saved: the caller saves it
        /// with whatever it is for. Keys given out before keep working, so an older email's link still opens.
        /// </summary>
        public static string NewShopLink(this ElysianContext context, ShopOrder order, TimeProvider timeProvider)
        {
            var token = BookingLinkTokens.New();
            context.ShopOrderLinks.Add(NewLink(order, token, timeProvider));
            return token;
        }

        public static ShopOrderLink NewLink(ShopOrder order, string token, TimeProvider timeProvider) => new()
        {
            ShopOrderLinkId = Guid.NewGuid(),
            ShopOrderId = order.ShopOrderId,
            TokenHash = BookingLinkTokens.Hash(token),
            CreatedAt = timeProvider.GetUtcNow(),
        };

        public static async Task<ShopCustomerOrderModel> ToCustomerModelAsync(this ElysianContext context, ShopOrder order, string? payUrl, CancellationToken cancellationToken,
            TimeProvider? timeProvider = null, string? changeUrl = null)
        {
            var change = changeUrl == null ? null : await context.ShopOrderChanges.AsNoTracking()
                .FirstOrDefaultAsync(c => c.ShopOrderId == order.ShopOrderId && c.Status == ShopOrderChangeStatuses.Waiting, cancellationToken);
            var setting = await context.ShopSettingAsync(cancellationToken);
            var returns = ShopOrderStatuses.Paid.Contains(order.Status) ? await context.ShopReturnCases.AsNoTracking().Include(r => r.Lines)
                .Where(r => r.ShopOrderId == order.ShopOrderId && r.Status != ShopReturnStatuses.Dropped).OrderByDescending(r => r.StartedAt).ToListAsync(cancellationToken) : [];
            var mayCancel = order.Status == ShopOrderStatuses.Pending
                || CustomerMayCancel(order, setting, (timeProvider ?? TimeProvider.System).GetUtcNow());
            var parcels = order.Method == ShopMethods.Shipping ? ShopParcels.ForCustomer(order, await context.ParcelsAsync(order.ShopOrderId, cancellationToken)) : null;
            var location = await context.BusinessLocations.AsNoTracking().FirstOrDefaultAsync(l => l.BusinessLocationId == order.BusinessLocationId, cancellationToken);
            var address = location == null || !(order.Method == ShopMethods.Pickup || (order.Method == ShopMethods.Service && order.ServiceAt != ShopServicePlaces.Customer)) ? null
                : string.Join(", ", new[] { location.AddressLine1, location.AddressLine2, location.City, $"{location.Region} {location.PostalCode}".Trim() }.Where(s => !string.IsNullOrWhiteSpace(s)));
            return new ShopCustomerOrderModel(order.Number, order.Status, order.Method, order.LocationName, string.IsNullOrEmpty(address) ? null : address, location?.Phone,
                order.WindowStart, order.WindowEnd, order.TimeZone, ShopEmails.When(order), order.CustomerName, ShopEmails.AddressOf(order), order.RecipientName,
                [.. order.Lines.OrderBy(l => l.SortOrder).Select(l => new ShopCustomerLine(l.Name, l.Options, ShopEmails.AddOns(l.AddOnsJson), l.Quantity, l.TotalCents,
                    l.NoteLabel, l.Note, l.RefundedQuantity) { Waits = ShopEmails.Waits(l, order) })],
                order.SubtotalCents, order.DiscountCents, order.DiscountCode, order.FeeCents, order.TaxCents, order.TipCents, order.TotalCents, order.RefundedCents,
                order.Status == ShopOrderStatuses.Pending ? payUrl : null, order.Status == ShopOrderStatuses.Pending ? order.HoldEndsAt : null,
                order.Status == ShopOrderStatuses.New && order.AcceptedAt == null, mayCancel,
                ShopLinks.CarrierNames.GetValueOrDefault(order.TrackingCarrier ?? string.Empty, order.TrackingCarrier!), order.TrackingNumber, ShopLinks.Tracking(order.TrackingCarrier, order.TrackingNumber), order.IsTest, order.Currency)
            {
                DepositCents = order.DepositCents, ServiceAt = order.ServiceAt, ReadyFrom = ShopEmails.ReadyFrom(order), Parcels = parcels,
                Offers = order.Named(),
                ReturnsText = order.Method != ShopMethods.Service && ShopOrderStatuses.Paid.Contains(order.Status) ? setting.ReturnsText : null,
                Returns = returns.Count == 0 ? null : [.. returns.Select(ShopReturns.ForCustomer)],
                ToCome = parcels != null && order.PartlySent() ? ShopParcels.ToCome(order) : null,
                Change = change == null ? null : new ShopCustomerChange(change.DifferenceCents, order.TotalCents + change.DifferenceCents, changeUrl!, ShopEmails.Until(order, change),
                    ShopOrderChanges.OutThings(order, change), ShopOrderChanges.InThings(change)),
            };
        }
    }

    /// <summary>
    /// What is done to an order after it is made: moving it along, and calling it off. Shared by the shop's
    /// order desk and the customer's own page.
    /// </summary>
    public class ShopOrderActions(ElysianContext context, ShopPayments payments, ShopHolds holds, TimeProvider timeProvider)
    {
        public TimeProvider Clock => timeProvider;

        /// <summary>
        /// Calls an order off. One still waiting to be paid for has its page closed and lets go of what it
        /// held. One that was paid is refunded whatever is left of it, its time is freed, and its things go
        /// back on the shelf when asked. The customer is told, with what is going back to their card.
        /// </summary>
        /// <param name="by">One of <see cref="ShopActors"/></param>
        /// <returns>The cents that went back to the customer's card</returns>
        public async Task<long> CancelAsync(ShopOrder order, string by, string? byName, string? reason, bool refund, bool restock, CancellationToken cancellationToken)
        {
            if (order.Status == ShopOrderStatuses.Pending)
            {
                if (await payments.ClosePendingAsync(order, cancellationToken))
                {
                    throw new ConflictException(ShopPayments.PaidJustNow);
                }
                await payments.ReleaseAsync(order, cancelled: true, by, cancellationToken);
                return 0;
            }
            if (!ShopOrderStatuses.Open.Contains(order.Status))
            {
                throw new ConflictException(ShopOrders.Over);
            }
            if (order.AnySent())
            {
                throw new ConflictException(ShopParcels.PartSent);
            }
            // A change still waiting to be paid for goes first, so its page can't be paid after the order is over
            if (await payments.WaitingChangeAsync(order.ShopOrderId, cancellationToken) is { } change)
            {
                await payments.CallOffChangeAsync(order, change, by, byName, cancellationToken);
            }

            long refunded = 0;
            if (refund && order.PaidCents - order.RefundedCents > 0)
            {
                refunded = await payments.RefundAsync(order, null, null, restock: false, reason, null, byName, tell: false, cancellationToken);
            }

            var now = timeProvider.GetUtcNow();
            (order.Status, order.CancelledAt, order.CancelReason, order.CancelledBy) = (ShopOrderStatuses.Cancelled, now, reason, by);
            payments.Note(order, ShopOrderEventKinds.Status, by == ShopActors.Customer ? "Cancelled by the customer." : "Cancelled.", by, byName);
            if (!await payments.GiveBackAsync(order, ShopStockReasons.Returned, restock, discount: false, byName, cancellationToken))
            {
                throw new ConflictException(ShopOrders.ChangedMeanwhile);
            }

            if (order.InvoiceId != null)
            {
                // Its invoice still stands and nothing went back to anyone, so there is nothing this email could truly say
                return 0;
            }

            var settings = payments.MailSettings;
            var byCustomer = by == ShopActors.Customer;
            await payments.TellAsync(order, (o, _) => ShopEmails.CustomerCancelled(o, order.ShopOrderId, refunded, reason, byCustomer, settings),
                byCustomer ? (o, to) => ShopEmails.OwnerCustomerCancelled(o, order.ShopOrderId, refunded, to, settings) : null, cancellationToken);
            if (order.Method == ShopMethods.Service)
            {
                await payments.LevelCalendarAsync(cancellationToken);
            }
            return refunded;
        }

        /// <summary>
        /// Moves a paid order to another status by the shop's hand. Taking one on (anything after "new")
        /// accepts it. The first time it is ready the customer is told: ready to collect, on its way, or sent.
        /// </summary>
        public async Task MoveAsync(ShopOrder order, string to, string? byName, CancellationToken cancellationToken)
        {
            if (order.Status == to)
            {
                return;
            }
            if (!ShopOrderStatuses.CanMove(order.Status, to, order.Method))
            {
                throw new ConflictException(ShopOrders.ChangedMeanwhile);
            }

            if (to is ShopOrderStatuses.Ready or ShopOrderStatuses.Completed)
            {
                await context.NoChangeWaitsAsync(order.ShopOrderId, cancellationToken);
            }
            var lines = await payments.LinesAsync(order, cancellationToken);
            var shipped = order.Method == ShopMethods.Shipping;
            var parcels = shipped ? await context.ParcelsAsync(order.ShopOrderId, cancellationToken) : [];
            if (ShopParcels.WhyNot(order, to, parcels.Count, await context.HasReturnAsync(order.ShopOrderId, cancellationToken)) is { } why)
            {
                throw new ConflictException(why);
            }

            var now = timeProvider.GetUtcNow();
            var firstReady = to == ShopOrderStatuses.Ready && order.ReadyAt == null;
            var left = lines.Where(l => l.ToSend() > 0).Select(l => (l, l.ToSend())).ToList();
            ShopParcel? parcel = null;
            if (shipped && to is ShopOrderStatuses.Ready or ShopOrderStatuses.Completed && left.Count > 0)
            {
                // Everything that is left goes in one parcel, with the tracking that was typed for it
                var (carrier, tracking) = parcels.Count == 0 ? (order.TrackingCarrier, order.TrackingNumber) : (null, null);
                parcel = context.Send(order, parcels, left, carrier, tracking, byName, Guid.NewGuid().ToString("N"), now);
            }
            else if (shipped && to == ShopOrderStatuses.Preparing && order.Status == ShopOrderStatuses.Ready)
            {
                if (parcels.Count == 1)
                {
                    // Its tracking is kept for when it does go
                    var (carrier, tracking) = (parcels[0].Carrier, parcels[0].TrackingNumber);
                    context.Undo(order, parcels[0], parcels);
                    (order.TrackingCarrier, order.TrackingNumber) = (carrier, tracking);
                }
                lines.ForEach(l => l.SentQuantity = 0);
            }
            else if (!shipped && to == ShopOrderStatuses.Completed)
            {
                lines.ForEach(l => l.SentQuantity += l.ToSend());
            }
            else if (!shipped && order.Status == ShopOrderStatuses.Completed)
            {
                lines.ForEach(l => l.SentQuantity = 0);
            }
            order.Status = to;
            if (to != ShopOrderStatuses.New)
            {
                order.AcceptedAt ??= now;
            }
            if (to == ShopOrderStatuses.Ready)
            {
                order.ReadyAt ??= now;
            }
            order.CompletedAt = to == ShopOrderStatuses.Completed ? now : null;
            payments.Note(order, ShopOrderEventKinds.Status, to switch
            {
                ShopOrderStatuses.Preparing => "Being prepared.",
                ShopOrderStatuses.Ready => order.Method switch { ShopMethods.Pickup => "Ready to collect.", ShopMethods.Delivery => "Out for delivery.", _ => "Sent." },
                ShopOrderStatuses.Completed => order.Method switch { ShopMethods.Pickup => "Collected.", ShopMethods.Delivery => "Delivered.", ShopMethods.Service => "Done.", _ => "Completed." },
                _ => "Moved back to new.",
            }, ShopActors.Shop, byName);
            try
            {
                if (!await holds.SaveAsync(cancellationToken))
                {
                    throw new ConflictException(ShopOrders.ChangedMeanwhile);
                }
            }
            catch (DbUpdateException ex) when (parcel != null && ShopParcels.IsTwice(ex))
            {
                // Another parcel of it was made in the same moment
                holds.Forget();
                throw new ConflictException(ShopOrders.ChangedMeanwhile);
            }

            if (parcel != null && parcels.Count > 0 && to == ShopOrderStatuses.Ready)
            {
                await payments.TellSentAsync(order, parcel, first: false, cancellationToken);
            }
            else if (firstReady)
            {
                var settings = payments.MailSettings;
                await payments.TellAsync(order, (o, link) => ShopEmails.CustomerReady(o, order.ShopOrderId, link, settings), null, cancellationToken);
            }
        }
    }

    /// <summary>
    /// A customer places an order from the public site. The cart is priced again here from the catalogue;
    /// nothing the browser said about a price is used, and when what it comes to isn't what the customer was
    /// shown they are shown the new total instead of being charged it. The order holds its stock and its
    /// time for half an hour while the customer pays on Stripe's own page.
    /// Hosts should also rate limit the endpoint per client.
    /// </summary>
    /// <param name="ExpectedTotalCents">The total the customer was looking at when they pressed the button</param>
    /// <param name="ClientRequestId">Made up by the customer's browser for one press of the button: the same request twice is the same order</param>
    /// <param name="Website">Honeypot</param>
    public record CreateShopOrderCommand(IReadOnlyList<ShopCartLineInput>? Lines, string? Method, Guid? LocationId, string? PostalCode, string? Region, string? DiscountCode,
        int? TipPercent, long? TipCents, DateTimeOffset? WindowStart, string? Name, string? Email, string? Phone, string? AddressLine1, string? AddressLine2, string? City,
        string? RecipientName, string? RecipientPhone, string? CardMessage, bool HidePrices, string? Instructions, long ExpectedTotalCents, string? ClientRequestId,
        string? TurnstileToken, string? Website)
        : ShopCartInput(Lines, Method, LocationId, PostalCode, Region, DiscountCode, TipPercent, TipCents, WindowStart), IRequest<ShopOrderStartModel>
    {
        /// <summary>The day the customer was told the whole order is ready from; null when nothing in it was waited for</summary>
        public DateOnly? ExpectedReadyFrom { get; init; }

        /// <summary>Caller's IP, passed to the verification provider. Set by the host, never read from the request body.</summary>
        [JsonIgnore]
        public string? RemoteIp { get; init; }

        /// <summary>The key of the site's test link, when the visitor's browser holds one. Set by the host from a header. Never log it.</summary>
        [JsonIgnore]
        public string? TestKey { get; init; }

        public bool IsBot => !string.IsNullOrWhiteSpace(Website);

        // Keeps the customer's details, the test key and the single-use token out of request logging
        public override string ToString() => $"{nameof(CreateShopOrderCommand)} {{ Lines = {Lines?.Count ?? 0}, Method = {Method}, IsBot = {IsBot} }}";
    }

    public class CreateShopOrderCommandValidator : AbstractValidator<CreateShopOrderCommand>
    {
        public CreateShopOrderCommandValidator()
        {
            // Bots get a quiet success from the handler rather than a list of what to fix
            When(v => !v.IsBot, () =>
            {
                RuleFor(v => v.Lines).NotEmpty().WithMessage(ShopCarts.EmptyCart)
                    .Must(l => (l?.Count ?? 0) <= ShopOrder.MaxLines).WithMessage($"An order can have {ShopOrder.MaxLines} different things at most.");
                // A booking's way is worked out from what is in it; anything else has to say how it is wanted
                RuleFor(v => v.Method).Must(m => m == null || ShopMethods.All.Contains(m)).WithMessage("Choose how you'd like to get your order.");
                RuleFor(v => v.Name)
                    .Must(n => SiteTestimonials.CleanLine(n) != null).WithMessage("Please tell us your name.")
                    .Must(n => (SiteTestimonials.CleanLine(n)?.Length ?? 0) <= 120).WithMessage("A name must be 120 characters or fewer.");
                RuleFor(v => v.Email)
                    .NotEmpty().WithMessage("Please give an email address, so your receipt can reach you.")
                    .EmailAddress().WithMessage("That email address doesn't look right.")
                    .MaximumLength(254).WithMessage("That email address is too long.");
                RuleFor(v => v.Phone).Must(p => (SiteTestimonials.CleanLine(p)?.Length ?? 0) <= 40).WithMessage("A phone number must be 40 characters or fewer.")
                    .Must((v, p) => v.Method != ShopMethods.Delivery || BusinessLocations.IsPhone(p)).WithMessage("Please give a phone number, in case there's a question at the door.");
                When(v => v.Method is ShopMethods.Delivery or ShopMethods.Shipping, () =>
                {
                    RuleFor(v => v.AddressLine1).Must(a => SiteTestimonials.CleanLine(a) is { Length: <= 120 }).WithMessage("Please give the street address.");
                    RuleFor(v => v.AddressLine2).Must(a => (SiteTestimonials.CleanLine(a)?.Length ?? 0) <= 120).WithMessage("That line of the address is too long.");
                    RuleFor(v => v.City).Must(c => SiteTestimonials.CleanLine(c) is { Length: <= 80 }).WithMessage("Please give the town or city.");
                    RuleFor(v => v.PostalCode).Must(z => ShopOrdering.CleanZip(z) != null).WithMessage("Please give a five-digit ZIP code.");
                });
                RuleFor(v => v.Region).Must(r => ShopStates.Code(r) != null).When(v => v.Method == ShopMethods.Shipping).WithMessage("Choose the state your order is going to.");
                RuleFor(v => v.RecipientName).Must(n => (SiteTestimonials.CleanLine(n)?.Length ?? 0) <= 120).WithMessage("A name must be 120 characters or fewer.");
                RuleFor(v => v.RecipientPhone).Must(p => (SiteTestimonials.CleanLine(p)?.Length ?? 0) <= 40).WithMessage("A phone number must be 40 characters or fewer.");
                RuleFor(v => v.CardMessage).Must(m => (StayProperties.CleanText(m)?.Length ?? 0) <= ShopOrder.MaxCardMessageLength)
                    .WithMessage($"A card message must be {ShopOrder.MaxCardMessageLength} characters or fewer.");
                RuleFor(v => v.Instructions).Must(m => (StayProperties.CleanText(m)?.Length ?? 0) <= ShopOrder.MaxNoteLength)
                    .WithMessage($"Instructions must be {ShopOrder.MaxNoteLength} characters or fewer.");
                RuleFor(v => v.ClientRequestId).Must(id => id != null && StayGuests.RequestId().IsMatch(id)).WithMessage("Something went wrong sending your order. Please reload the page and try again.");
                RuleFor(v => v.TurnstileToken).NotEmpty().WithMessage("Please complete the verification.").MaximumLength(2048);
            });
        }
    }

    public class CreateShopOrderCommandHandler(ElysianContext context, ShopCarts carts, ShopPayments payments, ShopHolds holds,
        IHumanVerificationService humanVerificationService, TimeProvider timeProvider, ILogger<CreateShopOrderCommandHandler> logger)
        : IRequestHandler<CreateShopOrderCommand, ShopOrderStartModel>
    {
        public async Task<ShopOrderStartModel> Handle(CreateShopOrderCommand request, CancellationToken cancellationToken)
        {
            if (request.IsBot)
            {
                logger.LogInformation("Shop order dropped by honeypot");
                return new ShopOrderStartModel(ShopOrderOutcomes.Received);
            }

            // The same press of the button, arriving again: its human check was spent the first time and passed
            if (await FindAsync(request.ClientRequestId!, cancellationToken) is { } before)
            {
                return await AgainAsync(before, cancellationToken);
            }

            if (!await humanVerificationService.VerifyAsync(request.TurnstileToken!, request.RemoteIp, cancellationToken))
            {
                throw new CustomValidationException([new ValidationFailure(nameof(request.TurnstileToken), ShopOrders.NotHuman)]);
            }

            // A site with no address has nowhere for a customer to come back to, or for an email's link to lead
            var site = await context.PrimaryUrlAsync(cancellationToken);
            if (site == null)
            {
                return new ShopOrderStartModel(ShopOrderOutcomes.Unavailable, Message: ShopCarts.NotOpen);
            }

            var email = request.Email!.Trim().ToLowerInvariant();
            var cart = await carts.ResolveAsync(request, request.TestKey, cancellationToken, email);
            if (!cart.Quote.Ok)
            {
                return new ShopOrderStartModel(cart.Quote.ProblemCode == ShopQuoteProblems.Closed ? ShopOrderOutcomes.Unavailable : ShopOrderOutcomes.Problem,
                    Message: cart.Quote.Problem, Quote: cart.Quote);
            }
            if (cart.Timed && cart.Window == null)
            {
                return new ShopOrderStartModel(ShopOrderOutcomes.Problem, Message: ShopCarts.ChooseTime,
                    Quote: cart.Quote with { Ok = false, ProblemCode = ShopQuoteProblems.Window, Problem = ShopCarts.ChooseTime });
            }
            // A service done at the customer's own address needs the address, and a number to ring on the way
            if (cart.Service?.At == ShopServicePlaces.Customer)
            {
                var missing = new List<ValidationFailure>();
                if (SiteTestimonials.CleanLine(request.AddressLine1) is not { Length: <= 120 }) { missing.Add(new(nameof(request.AddressLine1), "Please give the street address.")); }
                if ((SiteTestimonials.CleanLine(request.AddressLine2)?.Length ?? 0) > 120) { missing.Add(new(nameof(request.AddressLine2), "That line of the address is too long.")); }
                if (SiteTestimonials.CleanLine(request.City) is not { Length: <= 80 }) { missing.Add(new(nameof(request.City), "Please give the town or city.")); }
                if (ShopOrdering.CleanZip(request.PostalCode) == null) { missing.Add(new(nameof(request.PostalCode), "Please give a five-digit ZIP code.")); }
                if (!BusinessLocations.IsPhone(request.Phone)) { missing.Add(new(nameof(request.Phone), "Please give a phone number, in case we need to reach you on the way.")); }
                if (missing.Count > 0)
                {
                    throw new CustomValidationException(missing);
                }
            }
            // Nobody is charged a total they weren't shown
            if (cart.Sums!.TotalCents != request.ExpectedTotalCents)
            {
                return new ShopOrderStartModel(ShopOrderOutcomes.Changed,
                    Message: cart.Quote.DiscountProblem == ShopDiscounts.AlreadyHad ? ShopDiscounts.AlreadyHad : ShopOrders.TotalChanged, Quote: cart.Quote);
            }
            // Nor waits longer than they were told. Sooner is a different day too, and they may want another time for it.
            if (cart.Quote.ReadyFrom != request.ExpectedReadyFrom)
            {
                return new ShopOrderStartModel(ShopOrderOutcomes.Changed, Message: ShopOrders.DayChanged, Quote: cart.Quote);
            }

            var account = await payments.AccountAsync(cart.Test, cancellationToken);
            if (account == null)
            {
                return new ShopOrderStartModel(ShopOrderOutcomes.Unavailable, Message: ShopCarts.NotOpen, Quote: cart.Quote);
            }

            var now = timeProvider.GetUtcNow();
            var (location, sums, method) = (cart.Location!, cart.Sums, cart.Quote.Method!);
            var away = method is ShopMethods.Delivery or ShopMethods.Shipping || cart.Service?.At == ShopServicePlaces.Customer;
            var deposit = cart.Service?.DepositCents;
            var order = new ShopOrder
            {
                ShopOrderId = Guid.NewGuid(),
                BusinessLocationId = location.BusinessLocationId,
                LocationName = location.Name,
                TimeZone = location.TimeZone,
                Status = ShopOrderStatuses.Pending,
                Method = method,
                CustomerName = SiteTestimonials.CleanLine(request.Name)!,
                CustomerEmail = email,
                CustomerPhone = SiteTestimonials.CleanLine(request.Phone),
                WindowStart = cart.Window?.Start,
                WindowEnd = cart.Window?.End,
                ReadyFrom = cart.Quote.ReadyFrom,
                AddressLine1 = away ? SiteTestimonials.CleanLine(request.AddressLine1) : null,
                AddressLine2 = away ? SiteTestimonials.CleanLine(request.AddressLine2) : null,
                City = away ? SiteTestimonials.CleanLine(request.City) : null,
                Region = !away ? null : method == ShopMethods.Shipping ? ShopStates.Code(request.Region) : ShopStates.Code(request.Region) ?? ShopStates.Code(location.Region) ?? location.Region,
                PostalCode = away ? ShopOrdering.CleanZip(request.PostalCode) : null,
                Country = away ? "US" : null,
                RecipientName = SiteTestimonials.CleanLine(request.RecipientName),
                RecipientPhone = SiteTestimonials.CleanLine(request.RecipientPhone),
                CardMessage = StayProperties.CleanText(request.CardMessage),
                HidePrices = request.HidePrices,
                Instructions = StayProperties.CleanText(request.Instructions),
                QuoteJson = ShopCarts.QuoteJson(cart.Quote),
                SubtotalCents = sums.SubtotalCents,
                DiscountCents = sums.DiscountCents,
                DiscountCode = cart.Discount?.Code,
                OffersJson = ShopOffers.Write(cart.OfferLines),
                FeeCents = sums.FeeCents,
                TaxCents = sums.TaxCents,
                TaxRate = cart.TaxRate,
                FeeTaxed = cart.FeeTaxed,
                TipCents = sums.TipCents,
                TotalCents = sums.TotalCents,
                DepositCents = deposit,
                ServiceAt = cart.Service?.At,
                // The platform's share is of what passes through the platform: of a deposit, the deposit's part of it
                PlatformFeeCents = deposit is { } part && sums.TotalCents > 0 ? sums.PlatformFeeCents * part / sums.TotalCents : sums.PlatformFeeCents,
                Currency = ShopMoney.Currency,
                ClientRequestId = request.ClientRequestId,
                HoldEndsAt = now.AddMinutes(ShopPayments.HoldMinutes),
                IsTest = cart.Test,
                Lines = [.. cart.Lines.Select((l, i) => new ShopOrderLine
                {
                    ShopOrderLineId = Guid.NewGuid(),
                    ShopItemId = l.Item.ShopItemId,
                    ShopVariantId = l.Variant.ShopVariantId,
                    Name = l.Item.Name,
                    Options = l.Options,
                    AddOnsJson = l.AddOns.Count == 0 ? null : ShopEmails.AddOnsJson(l.AddOns),
                    UnitCents = l.UnitCents,
                    Quantity = l.Quantity,
                    Note = l.Note,
                    NoteLabel = l.Note == null ? null : l.Item.NoteLabel,
                    TotalCents = l.UnitCents * l.Quantity,
                    DiscountCents = cart.LineDiscounts[i],
                    // As it is now: what it costs next month says nothing about what this sale made
                    UnitCostCents = l.Variant.CostCents,
                    Taxable = l.Item.Taxable,
                    StockHeld = l.Counted,
                    ReadyFrom = l.Promise?.ReadyFrom,
                    Preorder = l.Promise?.Preorder == true,
                    SortOrder = i,
                })],
            };

            // The key the customer's browser keeps while they are away paying. Saved with the order or not at all.
            var token = BookingLinkTokens.New();
            var made = new ShopOrderEvent
            {
                ShopOrderEventId = Guid.NewGuid(), ShopOrderId = order.ShopOrderId, At = now, Kind = ShopOrderEventKinds.Made,
                Detail = cart.Service == null ? "Order placed on the site." : "Booked on the site.",
                By = ShopActors.Customer,
            };
            try
            {
                await holds.TakeAsync(order, cart, [ShopOrders.NewLink(order, token, timeProvider), made], cancellationToken);
            }
            catch (ShopTakenException taken)
            {
                // Someone else got the last one, or the last place at that time: show the cart as it now is
                var fresh = await carts.ResolveAsync(request, request.TestKey, cancellationToken, email);
                return new ShopOrderStartModel(ShopOrderOutcomes.Problem, Message: taken.Message,
                    Quote: fresh.Quote.Ok ? fresh.Quote with { Ok = false, ProblemCode = taken.Code, Problem = taken.Message } : fresh.Quote);
            }
            catch (DbUpdateException)
            {
                // The same press arriving twice at once: the other request made the order
                if (await FindAsync(request.ClientRequestId!, cancellationToken) is { } other)
                {
                    return await AgainAsync(other, cancellationToken);
                }
                throw;
            }

            var url = await payments.StartAsync(order, account, site, cancellationToken);
            if (url == null)
            {
                // Nothing to pay on: what it held goes back at once, and the customer's cart is still theirs
                await payments.ReleaseAsync(order, cancelled: false, null, cancellationToken);
                return new ShopOrderStartModel(ShopOrderOutcomes.Problem, Message: ShopOrders.PaymentNotStarted, Quote: cart.Quote);
            }
            return new ShopOrderStartModel(ShopOrderOutcomes.Pay, url, token);
        }

        private Task<ShopOrder?> FindAsync(string requestId, CancellationToken cancellationToken) =>
            context.ShopOrders.Include(o => o.Lines).FirstOrDefaultAsync(o => o.ClientRequestId == requestId, cancellationToken);

        /// <summary>The answer the first request would have given, as the order now stands</summary>
        private async Task<ShopOrderStartModel> AgainAsync(ShopOrder order, CancellationToken cancellationToken)
        {
            string? url = null;
            if (order.Status == ShopOrderStatuses.Pending)
            {
                try
                {
                    url = await payments.SettleAsync(order, cancellationToken);
                }
                catch (PaymentGatewayException ex)
                {
                    logger.LogWarning(ex, "Stripe couldn't be asked about order {Number}", order.Number);
                    return new ShopOrderStartModel(ShopOrderOutcomes.Problem, Message: ShopOrders.PaymentNotStarted);
                }
            }
            if (order.Status == ShopOrderStatuses.Pending && url == null)
            {
                // Held, with no page yet: the first request is still making it
                return new ShopOrderStartModel(ShopOrderOutcomes.Problem, Message: ShopOrders.PaymentNotStarted);
            }
            if (order.Status is ShopOrderStatuses.Expired or ShopOrderStatuses.Cancelled)
            {
                return new ShopOrderStartModel(ShopOrderOutcomes.Problem, Message: ShopOrders.RanOut);
            }

            var token = context.NewShopLink(order, timeProvider);
            await context.SaveChangesAsync(cancellationToken);
            return new ShopOrderStartModel(url == null ? ShopOrderOutcomes.Paid : ShopOrderOutcomes.Pay, url, token);
        }
    }

    /// <summary>
    /// A customer's own order, by the key their browser or their email holds. While it is waiting to be paid
    /// for, Stripe is asked where its page stands, so coming back from paying shows it as paid whether or not
    /// Stripe's own message has arrived.
    /// </summary>
    public record GetShopOrderQuery(string? Token) : IRequest<ShopCustomerOrderModel>
    {
        public override string ToString() => nameof(GetShopOrderQuery);
    }

    public class GetShopOrderQueryHandler(ElysianContext context, ShopPayments payments, ILogger<GetShopOrderQueryHandler> logger, TimeProvider? timeProvider = null)
        : IRequestHandler<GetShopOrderQuery, ShopCustomerOrderModel>
    {
        public async Task<ShopCustomerOrderModel> Handle(GetShopOrderQuery request, CancellationToken cancellationToken)
        {
            var order = await context.ShopOrderByTokenAsync(request.Token, cancellationToken);
            string? url = null;
            if (order.Status == ShopOrderStatuses.Pending)
            {
                try
                {
                    url = await payments.SettleAsync(order, cancellationToken);
                }
                catch (PaymentGatewayException ex)
                {
                    // Shown as it stands; the sweep or Stripe's own message settles it
                    logger.LogWarning(ex, "Stripe couldn't be asked about order {Number}", order.Number);
                }
            }
            string? changeUrl = null;
            if (order.Status != ShopOrderStatuses.Pending && await payments.WaitingChangeAsync(order.ShopOrderId, cancellationToken) is { } change)
            {
                try
                {
                    changeUrl = await payments.SettleChangeAsync(order, change, cancellationToken);
                }
                catch (Exception ex) when (ex is PaymentGatewayException or ConflictException)
                {
                    logger.LogWarning(ex, "Stripe couldn't be asked about a change to order {Number}", order.Number);
                }
            }
            return await context.ToCustomerModelAsync(order, url, cancellationToken, timeProvider, changeUrl);
        }
    }

    /// <summary>
    /// A customer calls their own order off, by its key. One not yet paid for (they came back from Stripe's
    /// page without paying) lets go of what it held at once. One that is paid can be cancelled only until the
    /// shop starts on it, and is refunded in full.
    /// </summary>
    public record CancelShopOrderCommand(string? Token) : IRequest<ShopCustomerOrderModel>
    {
        public override string ToString() => nameof(CancelShopOrderCommand);
    }

    public class CancelShopOrderCommandHandler(ElysianContext context, ShopPayments payments, ShopOrderActions actions)
        : IRequestHandler<CancelShopOrderCommand, ShopCustomerOrderModel>
    {
        public async Task<ShopCustomerOrderModel> Handle(CancelShopOrderCommand request, CancellationToken cancellationToken)
        {
            var order = await context.ShopOrderByTokenAsync(request.Token, cancellationToken);
            if (order.Status == ShopOrderStatuses.Pending)
            {
                // Paid in the moment they pressed: the order is real, and they are shown it
                if (!await payments.ClosePendingAsync(order, cancellationToken))
                {
                    await payments.ReleaseAsync(order, cancelled: true, ShopActors.Customer, cancellationToken);
                }
            }
            else if (order.Status == ShopOrderStatuses.New)
            {
                if (!ShopOrders.CustomerMayCancel(order, await context.ShopSettingAsync(cancellationToken), actions.Clock.GetUtcNow()))
                {
                    throw new ConflictException(order.InvoiceId != null ? ShopOrders.FromInvoice : ShopOrders.TooClose);
                }
                await actions.CancelAsync(order, ShopActors.Customer, null, null, refund: true, restock: true, cancellationToken);
            }
            else if (ShopOrderStatuses.Open.Contains(order.Status))
            {
                throw new ConflictException(ShopOrders.Started);
            }
            return await context.ToCustomerModelAsync(order, null, cancellationToken, actions.Clock);
        }
    }
}
