using System.Globalization;
using System.Text;
using Elysian.Application.Exceptions;
using Elysian.Application.Features.Booking;
using Elysian.Application.Features.Business;
using Elysian.Application.Features.Stays;
using Elysian.Application.Features.Testimonials;
using Elysian.Application.Interfaces;
using Elysian.Domain.Data;
using Elysian.Domain.Security;
using Elysian.Infrastructure.Settings;
using Elysian.Infrastructure.Context;
using FluentValidation;
using FluentValidation.Results;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace Elysian.Application.Features.Shop
{
    /// <param name="Ordered">How many things are on it, and how many of those have come</param>
    /// <param name="TotalCents">What it comes to; null for one with a cost nobody typed, and for anyone who isn't shown costs</param>
    public sealed record ShopPurchaseSummary(Guid Id, int Number, Guid SupplierId, string SupplierName, Guid LocationId, string LocationName, string Status,
        DateTimeOffset MadeAt, DateTimeOffset? SentAt, DateOnly? ExpectedOn, int Ordered, int Arrived, long? TotalCents, bool EmailFailed);

    /// <param name="Arrived">How many have come, the damaged ones among them</param>
    /// <param name="Counted">Its stock is counted, so receiving it changes a number</param>
    /// <param name="PriceCents">What it sells for today, for its label; null for something deleted since</param>
    public sealed record ShopPurchaseLineModel(Guid Id, Guid ItemId, Guid VariantId, string Name, string? Options, string? Code, int Quantity, long? CostCents, int Arrived,
        int Damaged, bool Counted, long? PriceCents, string? Sku, string? Barcode);

    public sealed record ShopReceiptModel(Guid Id, DateTimeOffset At, string? By, int Arrived, int Damaged);

    /// <param name="SeesCosts">Costs are in what was sent. False for someone who only works the desk.</param>
    /// <param name="MinimumCents">The least the supplier delivers for</param>
    public sealed record ShopPurchaseModel(ShopPurchaseSummary Summary, string? Note, string? SupplierEmail, string? EmailedTo, string? TheirInvoice,
        IReadOnlyList<ShopPurchaseLineModel> Lines, IReadOnlyList<ShopReceiptModel> Receipts, bool SeesCosts, long? MinimumCents);

    public sealed record ShopPurchaseList(IReadOnlyList<ShopPurchaseSummary> Purchases, int Total, int Page, bool SeesCosts);

    /// <summary>What suppliers still owe one location of one combination, and when the first of it is expected</summary>
    public sealed record ShopOwed(int Quantity, DateOnly? On);

    public static class ShopPurchases
    {
        public const string NotFound = "That order to a supplier isn't here.";
        public const string NotADraft = "This order has been sent, so it can't be changed. Cancel it and make another.";
        public const string NotComing = "This order isn't one that is on its way. Reload the page.";
        public const string SomeCame = "Some of this has come. Choose \"Finish anyway\" if the rest isn't coming.";
        public const string NoEmail = "This supplier has no email address. Add one, or mark the order as sent another way.";
        public const string TooManyEmails = "You've emailed 20 orders to suppliers in the last day, which is the most. Send this one another way, or tomorrow.";
        public const string More = "That is more than you ordered. Is it right?";
        public const string Nothing = "Say how many of something came.";
        public const int EmailsADay = 20;
        public const int PageSize = 50;

        public static async Task<ShopPurchase> ShopPurchaseAsync(this ElysianContext context, Guid id, CancellationToken cancellationToken) =>
            await context.ShopPurchases.Include(p => p.Lines).FirstOrDefaultAsync(p => p.ShopPurchaseId == id, cancellationToken) ?? throw new NotFoundException(NotFound);

        /// <summary>What suppliers still owe, by location and combination. An order nobody has sent owes nothing.</summary>
        public static async Task<Dictionary<ShopStockAt, ShopOwed>> OwedAsync(this ElysianContext context, Guid? locationId, CancellationToken cancellationToken)
        {
            var rows = await context.ShopPurchases.AsNoTracking()
                .Where(p => (p.Status == ShopPurchaseStatuses.Ordered || p.Status == ShopPurchaseStatuses.Partly) && (locationId == null || p.BusinessLocationId == locationId))
                .SelectMany(p => p.Lines.Where(l => l.Quantity > l.Arrived), (p, l) => new { p.BusinessLocationId, p.ExpectedOn, l.ShopVariantId, Left = l.Quantity - l.Arrived })
                .ToListAsync(cancellationToken);
            return rows.GroupBy(r => new ShopStockAt(r.BusinessLocationId, r.ShopVariantId)).ToDictionary(g => g.Key, g => new ShopOwed(g.Sum(r => r.Left), g.Min(r => r.ExpectedOn)));
        }

        public static ShopPurchaseSummary ToSummary(this ShopPurchase p, string location, bool costs) => new(p.ShopPurchaseId, p.Number, p.ShopSupplierId, p.SupplierName,
            p.BusinessLocationId, location, p.Status, p.CreatedAt, p.SentAt, p.ExpectedOn, p.Lines.Sum(l => l.Quantity), p.Lines.Sum(l => l.Arrived),
            costs && p.Lines.All(l => l.CostCents != null) ? p.Lines.Sum(l => l.CostCents!.Value * l.Quantity) : null, p.EmailFailed);

        public static async Task<ShopPurchaseModel> ToModelAsync(this ElysianContext context, ShopPurchase p, bool costs, CancellationToken cancellationToken)
        {
            var location = await context.BusinessLocations.AsNoTracking().Where(l => l.BusinessLocationId == p.BusinessLocationId).Select(l => l.Name).FirstOrDefaultAsync(cancellationToken);
            var supplier = await context.ShopSuppliers.AsNoTracking().FirstOrDefaultAsync(s => s.ShopSupplierId == p.ShopSupplierId, cancellationToken);
            var ids = p.Lines.Select(l => l.ShopVariantId).ToList();
            var variants = await context.ShopVariants.AsNoTracking().Include(v => v.Item).Where(v => ids.Contains(v.ShopVariantId)).ToDictionaryAsync(v => v.ShopVariantId, cancellationToken);
            var receipts = await context.ShopReceipts.AsNoTracking().Include(r => r.Lines).Where(r => r.ShopPurchaseId == p.ShopPurchaseId).OrderBy(r => r.At).ToListAsync(cancellationToken);
            return new ShopPurchaseModel(p.ToSummary(location ?? "A location that was removed", costs), p.Note, costs ? supplier?.Email : null, costs ? p.EmailedTo : null, p.TheirInvoice,
                [.. p.Lines.OrderBy(l => l.SortOrder).Select(l =>
                {
                    var variant = variants.GetValueOrDefault(l.ShopVariantId);
                    return new ShopPurchaseLineModel(l.ShopPurchaseLineId, l.ShopItemId, l.ShopVariantId, l.Name, l.Options, l.Code, l.Quantity, costs ? l.CostCents : null, l.Arrived,
                        l.Damaged, variant?.Item.TracksStock == true, variant?.PriceNow(variant.Item), variant?.Sku, variant?.Barcode);
                })],
                [.. receipts.Select(r => new ShopReceiptModel(r.ShopReceiptId, r.At, r.By, r.Lines.Sum(l => l.Arrived), r.Lines.Sum(l => l.Damaged)))], costs, costs ? supplier?.MinimumCents : null);
        }

        /// <summary>
        /// The email to a supplier. It is made of the order's own lines and the shop's note, encoded, and goes only to
        /// the address saved for that supplier.
        /// </summary>
        public static OutgoingEmail Email(ShopPurchase p, string siteName, string to, string? place, string? replyTo, BookingSettings settings)
        {
            const string style = "font-family: Arial, sans-serif; font-size: 14px;";
            static string E(string? text) => System.Net.WebUtility.HtmlEncode(text ?? string.Empty);
            static string Name(ShopPurchaseLine l) => l.Options == null ? l.Name : $"{l.Name} ({l.Options})";
            var lines = p.Lines.OrderBy(l => l.SortOrder).ToList();
            var by = p.ExpectedOn is { } day ? $"We'd like it by {day.ToString("MMMM d, yyyy", CultureInfo.GetCultureInfo("en-US"))}." : null;
            var text = $"Order {p.Number} from {siteName}\n\n"
                + string.Join("\n", lines.Select(l => $"{l.Quantity} x {Name(l)}{(l.Code == null ? "" : $", your code {l.Code}")}"))
                + (place == null ? "" : $"\n\nDeliver to: {place}") + (by == null ? "" : $"\n{by}") + (p.Note == null ? "" : $"\n\n{p.Note}") + $"\n\nReply to this email with any questions.\n{siteName}";
            var html = $"<h2 style=\"font-family: Georgia, serif; font-weight: normal;\">Order {p.Number} from {E(siteName)}</h2><table cellpadding=\"6\" style=\"{style}\">"
                + "<tr><th align=\"right\">How many</th><th align=\"left\">What</th><th align=\"left\">Your code</th></tr>"
                + string.Concat(lines.Select(l => $"<tr><td align=\"right\">{l.Quantity}</td><td>{E(Name(l))}</td><td>{E(l.Code)}</td></tr>")) + "</table>"
                + (place == null ? "" : $"<p style=\"{style}\">Deliver to: {E(place)}</p>") + (by == null ? "" : $"<p style=\"{style}\">{by}</p>")
                + (p.Note == null ? "" : $"<p style=\"{style} white-space: pre-wrap;\">{E(p.Note)}</p>") + $"<p style=\"{style}\">Reply to this email with any questions.</p><p style=\"{style}\">{E(siteName)}</p>";
            return new(to, $"Order {p.Number} from {siteName}", html, text, ReplyTo: replyTo, From: BookingEmails.FromAddress(settings));
        }
    }

    public static class ShopPurchaseViews
    {
        public const string Open = "open";
        public const string Done = "done";
    }

    /// <summary>The shop's orders to its suppliers: drafts and what is on its way, or what is finished, newest first</summary>
    [Authorize(Policy = PolicyNames.OrderRead)]
    public record GetShopPurchasesQuery(string? View = null, int Page = 1) : IRequest<ShopPurchaseList>;

    public class GetShopPurchasesQueryHandler(ElysianContext context, IClaimsPrincipalAccessor user, IIdentityService identity) : IRequestHandler<GetShopPurchasesQuery, ShopPurchaseList>
    {
        public async Task<ShopPurchaseList> Handle(GetShopPurchasesQuery request, CancellationToken cancellationToken)
        {
            var costs = await identity.MayAsync(user, PolicyNames.ProductWrite);
            var done = request.View == ShopPurchaseViews.Done;
            var purchases = context.ShopPurchases.AsNoTracking().Include(p => p.Lines)
                .Where(p => (p.Status == ShopPurchaseStatuses.Done || p.Status == ShopPurchaseStatuses.Cancelled) == done);
            var page = Math.Clamp(request.Page, 1, 1000);
            var rows = await purchases.OrderByDescending(p => p.Number).Skip((page - 1) * ShopPurchases.PageSize).Take(ShopPurchases.PageSize).ToListAsync(cancellationToken);
            var places = await context.BusinessLocations.AsNoTracking().ToDictionaryAsync(l => l.BusinessLocationId, l => l.Name, cancellationToken);
            return new([.. rows.Select(p => p.ToSummary(places.GetValueOrDefault(p.BusinessLocationId) ?? "A location that was removed", costs))],
                await purchases.CountAsync(cancellationToken), page, costs);
        }
    }

    [Authorize(Policy = PolicyNames.OrderRead)]
    public record GetShopPurchaseQuery(Guid Id) : IRequest<ShopPurchaseModel>;

    public class GetShopPurchaseQueryHandler(ElysianContext context, IClaimsPrincipalAccessor user, IIdentityService identity) : IRequestHandler<GetShopPurchaseQuery, ShopPurchaseModel>
    {
        public async Task<ShopPurchaseModel> Handle(GetShopPurchaseQuery request, CancellationToken cancellationToken) =>
            await context.ToModelAsync(await context.ShopPurchaseAsync(request.Id, cancellationToken), await identity.MayAsync(user, PolicyNames.ProductWrite), cancellationToken);
    }

    public sealed record ShopPurchaseLineInput(Guid VariantId, int Quantity, long? CostCents = null, string? Code = null);

    /// <summary>Makes a draft of an order to a supplier, or changes one that hasn't been sent</summary>
    /// <param name="ClientRequestId">Made by the page for one press of the button: the same new order twice is one order</param>
    [Authorize(Policy = PolicyNames.ProductWrite)]
    public record SaveShopPurchaseCommand(Guid? Id, Guid SupplierId, Guid LocationId, string? Note, DateOnly? ExpectedOn, IReadOnlyList<ShopPurchaseLineInput>? Lines,
        string? ClientRequestId) : IRequest<ShopPurchaseModel>;

    public class SaveShopPurchaseCommandValidator : AbstractValidator<SaveShopPurchaseCommand>
    {
        public SaveShopPurchaseCommandValidator()
        {
            RuleFor(v => v.Lines).NotEmpty().WithMessage("Put something on the order.")
                .Must(l => (l?.Count ?? 0) <= ShopPurchase.MaxLines).WithMessage($"An order can have {ShopPurchase.MaxLines} different things at most.")
                .Must(l => (l ?? []).Select(x => x.VariantId).Distinct().Count() == (l?.Count ?? 0)).WithMessage("Something is on the order twice.")
                .Must(l => (l ?? []).All(x => x.Quantity is >= 1 and <= ShopStock.MaxCount)).WithMessage("Say how many of each, from 1.")
                .Must(l => (l ?? []).All(x => x.CostCents is null or (>= 0 and <= ShopItem.MaxPriceCents))).WithMessage("One of the costs isn't an amount.")
                .Must(l => (l ?? []).All(x => (SiteTestimonials.CleanLine(x.Code)?.Length ?? 0) <= ShopSupplier.MaxCodeLength)).WithMessage($"A supplier's code is {ShopSupplier.MaxCodeLength} characters at most.");
            ShopCatalogRules.Lines(RuleFor(v => v.Note), "A note", ShopSupplier.MaxNoteLength);
            RuleFor(v => v.ClientRequestId).Must(id => id != null && StayGuests.RequestId().IsMatch(id)).When(v => v.Id == null)
                .WithMessage("Something went wrong. Reload the page and try again.");
        }
    }

    public class SaveShopPurchaseCommandHandler(ElysianContext context, ShopHolds holds) : IRequestHandler<SaveShopPurchaseCommand, ShopPurchaseModel>
    {
        public async Task<ShopPurchaseModel> Handle(SaveShopPurchaseCommand request, CancellationToken cancellationToken)
        {
            if (request.Id == null && await AlreadyAsync(request, cancellationToken) is { } before)
            {
                return await context.ToModelAsync(before, true, cancellationToken);
            }
            var supplier = await context.ShopSuppliers.AsNoTracking().FirstOrDefaultAsync(s => s.ShopSupplierId == request.SupplierId, cancellationToken)
                ?? throw ShopStockBook.Refused("Choose who it is from.", nameof(request.SupplierId));
            var location = await context.BusinessLocationAsync(request.LocationId, cancellationToken);
            var ids = request.Lines!.Select(l => l.VariantId).ToList();
            var variants = await context.ShopVariants.AsNoTracking().Include(v => v.Item).Where(v => ids.Contains(v.ShopVariantId) && v.Item.Kind == ShopItemKinds.Good)
                .ToDictionaryAsync(v => v.ShopVariantId, cancellationToken);
            if (variants.Count != ids.Count)
            {
                throw ShopStockBook.Refused(ShopStocks.NoSuchVariant, nameof(request.Lines));
            }

            var purchase = request.Id is { } id ? await context.ShopPurchaseAsync(id, cancellationToken) : new ShopPurchase { ShopPurchaseId = Guid.NewGuid(), ClientRequestId = request.ClientRequestId };
            if (purchase.Status != ShopPurchaseStatuses.Draft)
            {
                throw new ConflictException(ShopPurchases.NotADraft);
            }
            (purchase.ShopSupplierId, purchase.SupplierName, purchase.BusinessLocationId) = (supplier.ShopSupplierId, supplier.Name, location.BusinessLocationId);
            (purchase.Note, purchase.ExpectedOn) = (StayProperties.CleanText(request.Note), request.ExpectedOn);
            var had = purchase.Lines.ToDictionary(l => l.ShopVariantId);
            foreach (var gone in had.Values.Where(l => !ids.Contains(l.ShopVariantId)))
            {
                context.ShopPurchaseLines.Remove(gone);
            }
            foreach (var (input, place) in request.Lines!.Select((l, i) => (l, i)))
            {
                var variant = variants[input.VariantId];
                if (!had.TryGetValue(input.VariantId, out var line))
                {
                    line = new ShopPurchaseLine { ShopPurchaseLineId = Guid.NewGuid(), ShopPurchaseId = purchase.ShopPurchaseId, ShopVariantId = variant.ShopVariantId, ShopItemId = variant.ShopItemId };
                    if (request.Id == null) { purchase.Lines.Add(line); } else { context.ShopPurchaseLines.Add(line); }
                }
                var label = ShopOptions.Label(ShopOptions.Read(variant.Item.OptionsJson), variant.Key);
                (line.Name, line.Options, line.Code) = (variant.Item.Name, label.Length == 0 ? null : label, SiteTestimonials.CleanLine(input.Code) ?? variant.SupplierCode);
                (line.Quantity, line.CostCents, line.SortOrder) = (input.Quantity, input.CostCents, place);
            }

            if (request.Id != null)
            {
                if (!await holds.SaveAsync(cancellationToken))
                {
                    throw new ConflictException(ShopPurchases.NotADraft);
                }
            }
            else if (!await holds.TakeNumberAsync(ShopPurchase.Sequence, ShopPurchase.FirstNumber, n => purchase.Number = n, [purchase], ShopPurchase.RequestIndex, cancellationToken))
            {
                purchase = (await AlreadyAsync(request, cancellationToken))!;
            }
            return await context.ToModelAsync(await context.ShopPurchaseAsync(purchase.ShopPurchaseId, cancellationToken), true, cancellationToken);
        }

        private Task<ShopPurchase?> AlreadyAsync(SaveShopPurchaseCommand request, CancellationToken cancellationToken) =>
            context.ShopPurchases.Include(p => p.Lines).FirstOrDefaultAsync(p => p.ClientRequestId == request.ClientRequestId, cancellationToken);
    }

    /// <summary>
    /// Says a draft has been ordered: emailed to the supplier from here, or ordered some other way. What it is for is then
    /// on the way. When the email can't be sent the order is still on its way and says so, and this sends it again.
    /// </summary>
    [Authorize(Policy = PolicyNames.ProductWrite)]
    public record SendShopPurchaseCommand(Guid Id, bool Email) : IRequest<ShopPurchaseModel>;

    public class SendShopPurchaseCommandHandler(ElysianContext context, ShopHolds holds, BookingMailer mailer, ShopPayments payments, IClaimsPrincipalAccessor user, TimeProvider clock)
        : IRequestHandler<SendShopPurchaseCommand, ShopPurchaseModel>
    {
        public async Task<ShopPurchaseModel> Handle(SendShopPurchaseCommand request, CancellationToken cancellationToken)
        {
            var purchase = await context.ShopPurchaseAsync(request.Id, cancellationToken);
            var again = purchase.EmailFailed && ShopPurchaseStatuses.Coming.Contains(purchase.Status);
            if (purchase.Status != ShopPurchaseStatuses.Draft && !(again && request.Email))
            {
                throw new ConflictException(ShopPurchases.NotADraft);
            }
            var now = clock.GetUtcNow();
            var supplier = await context.ShopSuppliers.AsNoTracking().FirstOrDefaultAsync(s => s.ShopSupplierId == purchase.ShopSupplierId, cancellationToken);
            if (request.Email)
            {
                if (supplier?.Email == null)
                {
                    throw new ConflictException(ShopPurchases.NoEmail);
                }
                var since = now.AddDays(-1);
                if (await context.ShopPurchases.CountAsync(p => p.EmailedTo != null && p.SentAt > since, cancellationToken) >= ShopPurchases.EmailsADay)
                {
                    throw new ConflictException(ShopPurchases.TooManyEmails);
                }
            }

            var location = await context.BusinessLocationAsync(purchase.BusinessLocationId, cancellationToken);
            if (purchase.Status == ShopPurchaseStatuses.Draft)
            {
                purchase.Status = ShopPurchaseStatuses.Ordered;
                purchase.SentBy = SiteTestimonials.CleanLine(user.UserName);
                purchase.ExpectedOn ??= supplier?.LeadDays is { } days ? location.Today(clock).AddDays(days) : null;
            }
            (purchase.SentAt, purchase.EmailedTo, purchase.EmailFailed) = (now, request.Email ? supplier!.Email : null, false);
            if (!await holds.SaveAsync(cancellationToken))
            {
                throw new ConflictException(ShopPurchases.NotADraft);
            }

            if (request.Email)
            {
                var place = string.Join(", ", new[] { location.Name, location.AddressLine1, location.AddressLine2, location.City, $"{location.Region} {location.PostalCode}".Trim() }
                    .Where(s => !string.IsNullOrWhiteSpace(s)));
                // Asked for the shop's own address, so the supplier's reply reaches a person
                string? reply = null;
                await mailer.TellOwnerAsync(to =>
                {
                    reply = to;
                    return ShopPurchases.Email(purchase, payments.SiteName, to, place, null, mailer.Settings) with { Subject = $"Copy: order {purchase.Number} to {purchase.SupplierName}" };
                }, cancellationToken);
                var sent = await mailer.TellClientAsync($"supplier-order-{purchase.Number}", now, () => ShopPurchases.Email(purchase, payments.SiteName, supplier!.Email!, place, reply, mailer.Settings) with
                {
                    IdempotencyKey = $"shop-purchase-{purchase.ShopPurchaseId:N}-{now:yyyyMMddHHmmss}",
                }, cancellationToken);
                if (!sent)
                {
                    purchase.EmailFailed = true;
                    await context.SaveChangesAsync(cancellationToken);
                }
            }
            return await context.ToModelAsync(purchase, true, cancellationToken);
        }
    }

    /// <summary>
    /// Ends an order to a supplier before all of it came: calls off one that nothing has come of, or finishes one
    /// whose rest isn't coming. What was still on the way isn't any more.
    /// </summary>
    /// <param name="Finish">Some of it came, and the rest won't</param>
    [Authorize(Policy = PolicyNames.ProductWrite)]
    public record EndShopPurchaseCommand(Guid Id, bool Finish) : IRequest<ShopPurchaseModel>;

    public class EndShopPurchaseCommandHandler(ElysianContext context, ShopHolds holds, TimeProvider clock) : IRequestHandler<EndShopPurchaseCommand, ShopPurchaseModel>
    {
        public async Task<ShopPurchaseModel> Handle(EndShopPurchaseCommand request, CancellationToken cancellationToken)
        {
            var purchase = await context.ShopPurchaseAsync(request.Id, cancellationToken);
            if (!ShopPurchaseStatuses.Open.Contains(purchase.Status) || (request.Finish && purchase.Status == ShopPurchaseStatuses.Draft))
            {
                throw new ConflictException(ShopPurchases.NotComing);
            }
            if (!request.Finish && purchase.Status == ShopPurchaseStatuses.Partly)
            {
                throw new ConflictException(ShopPurchases.SomeCame);
            }
            (purchase.Status, purchase.ClosedAt) = (request.Finish ? ShopPurchaseStatuses.Done : ShopPurchaseStatuses.Cancelled, clock.GetUtcNow());
            if (!await holds.SaveAsync(cancellationToken))
            {
                throw new ConflictException(ShopPurchases.NotComing);
            }
            return await context.ToModelAsync(purchase, true, cancellationToken);
        }
    }

    /// <param name="Arrived">How many came, the damaged ones among them</param>
    /// <param name="CostCents">What each really cost. Ignored from someone who isn't shown costs.</param>
    public sealed record ShopArrival(Guid LineId, int Arrived, int Damaged = 0, long? CostCents = null);

    /// <summary>
    /// Puts a delivery in stock: the good ones can be sold, the damaged ones are set aside, and what didn't come stays on
    /// its way. An order can be received any number of times, and one delivery sent twice is received once.
    /// </summary>
    /// <param name="Key">Made by the page for one press of the button</param>
    /// <param name="KeepCosts">What was typed becomes what the items cost from now on</param>
    /// <param name="MoreIsRight">Someone was asked about more than was ordered, and said it is right</param>
    [Authorize(Policy = PolicyNames.OrderWrite)]
    public record ReceiveShopPurchaseCommand(Guid Id, string? Key, IReadOnlyList<ShopArrival>? Lines, bool KeepCosts = true, bool MoreIsRight = false, string? TheirInvoice = null)
        : IRequest<ShopPurchaseModel>;

    public class ReceiveShopPurchaseCommandValidator : AbstractValidator<ReceiveShopPurchaseCommand>
    {
        public ReceiveShopPurchaseCommandValidator()
        {
            RuleFor(v => v.Key).Must(k => k != null && StayGuests.RequestId().IsMatch(k)).WithMessage("Something went wrong. Reload the page and try again.");
            RuleFor(v => v.Lines).Must(l => (l ?? []).Any(x => x.Arrived > 0)).WithMessage(ShopPurchases.Nothing)
                .Must(l => (l ?? []).All(x => x.Arrived is >= 0 and <= ShopStock.MaxCount && x.Damaged >= 0 && x.Damaged <= x.Arrived)).WithMessage("No more can be damaged than came.")
                .Must(l => (l ?? []).Select(x => x.LineId).Distinct().Count() == (l?.Count ?? 0)).WithMessage("Something is in the list twice.")
                .Must(l => (l ?? []).All(x => x.CostCents is null or (>= 0 and <= ShopItem.MaxPriceCents))).WithMessage("One of the costs isn't an amount.");
            ShopCatalogRules.Line(RuleFor(v => v.TheirInvoice), "Their invoice number", ShopPurchase.MaxInvoiceLength);
        }
    }

    public class ReceiveShopPurchaseCommandHandler(ElysianContext context, IClaimsPrincipalAccessor user, IIdentityService identity, TimeProvider clock)
        : IRequestHandler<ReceiveShopPurchaseCommand, ShopPurchaseModel>
    {
        public async Task<ShopPurchaseModel> Handle(ReceiveShopPurchaseCommand request, CancellationToken cancellationToken)
        {
            var costs = await identity.MayAsync(user, PolicyNames.ProductWrite);
            var by = SiteTestimonials.CleanLine(user.UserName);
            var came = request.Lines!.Where(l => l.Arrived > 0).ToList();
            var look = await context.ShopPurchases.AsNoTracking().Include(p => p.Lines).FirstOrDefaultAsync(p => p.ShopPurchaseId == request.Id, cancellationToken)
                ?? throw new NotFoundException(ShopPurchases.NotFound);
            var (location, orderedVariants) = (look.BusinessLocationId, look.Lines.Select(l => l.ShopVariantId).ToList());
            // Something whose stock isn't counted is received all the same, and changes no number
            var counted = (await context.ShopVariants.AsNoTracking().Where(v => orderedVariants.Contains(v.ShopVariantId) && v.Item.TracksStock).Select(v => v.ShopVariantId)
                .ToListAsync(cancellationToken)).ToHashSet();
            var places = look.Lines.Where(l => came.Any(c => c.LineId == l.ShopPurchaseLineId) && counted.Contains(l.ShopVariantId)).Select(l => new ShopStockAt(location, l.ShopVariantId)).ToList();

            await new ShopStockBook(context, clock).OnceAsync(places, () => context.ShopReceipts.AnyAsync(r => r.RequestKey == request.Key, cancellationToken), async sheet =>
            {
                var purchase = await context.ShopPurchaseAsync(request.Id, cancellationToken);
                if (!ShopPurchaseStatuses.Coming.Contains(purchase.Status))
                {
                    throw new ConflictException(ShopPurchases.NotComing);
                }
                var receipt = new ShopReceipt { ShopReceiptId = Guid.NewGuid(), ShopPurchaseId = purchase.ShopPurchaseId, At = sheet.Now, By = by, RequestKey = request.Key! };
                var ids = purchase.Lines.Select(l => l.ShopVariantId).ToList();
                var variants = await context.ShopVariants.Where(v => ids.Contains(v.ShopVariantId)).ToDictionaryAsync(v => v.ShopVariantId, cancellationToken);
                foreach (var arrival in came)
                {
                    var line = purchase.Lines.FirstOrDefault(l => l.ShopPurchaseLineId == arrival.LineId) ?? throw ShopStockBook.Refused(ShopPurchases.NotComing, nameof(request.Lines));
                    if (line.Arrived + arrival.Arrived > line.Quantity && !request.MoreIsRight)
                    {
                        throw ShopStockBook.Refused(ShopPurchases.More, nameof(request.MoreIsRight));
                    }
                    line.Arrived += arrival.Arrived;
                    line.Damaged += arrival.Damaged;
                    if (costs && arrival.CostCents != null)
                    {
                        line.CostCents = arrival.CostCents;
                    }
                    receipt.Lines.Add(new ShopReceiptLine
                    {
                        ShopReceiptLineId = Guid.NewGuid(), ShopPurchaseLineId = line.ShopPurchaseLineId, Arrived = arrival.Arrived, Damaged = arrival.Damaged, CostCents = line.CostCents,
                    });
                    if (counted.Contains(line.ShopVariantId))
                    {
                        // Orders taken past nothing are filled by this without anything more being done: what can be sold simply rises
                        if (arrival.Arrived > arrival.Damaged)
                        {
                            sheet.Sell(location, line.ShopVariantId, arrival.Arrived - arrival.Damaged, ShopStockReasons.Received, purchase.ShopPurchaseId);
                        }
                        if (arrival.Damaged > 0)
                        {
                            sheet.Aside(location, line.ShopVariantId, arrival.Damaged, ShopStockReasons.Damaged, purchase.ShopPurchaseId);
                        }
                    }
                    if (request.KeepCosts && line.CostCents is { } cost && variants.TryGetValue(line.ShopVariantId, out var variant))
                    {
                        variant.CostCents = cost;
                    }
                }
                context.ShopReceipts.Add(receipt);
                purchase.TheirInvoice = SiteTestimonials.CleanLine(request.TheirInvoice) ?? purchase.TheirInvoice;
                var all = purchase.Lines.All(l => l.Arrived >= l.Quantity);
                (purchase.Status, purchase.ClosedAt) = (all ? ShopPurchaseStatuses.Done : ShopPurchaseStatuses.Partly, all ? sheet.Now : null);
            }, request.Key, by, null, cancellationToken, ShopReceipt.RequestIndex,
                // Two deliveries of one order at the same moment are written one after the other, so neither loses the other's
                () => context.ShopPurchases.Where(p => p.ShopPurchaseId == request.Id).ExecuteUpdateAsync(set => set.SetProperty(p => p.EmailFailed, p => p.EmailFailed), cancellationToken));
            return await context.ToModelAsync(await context.ShopPurchaseAsync(request.Id, cancellationToken), costs, cancellationToken);
        }
    }

    /// <summary>An order to a supplier as a file for a spreadsheet, for one that takes orders that way</summary>
    [Authorize(Policy = PolicyNames.ProductRead)]
    public record DownloadShopPurchaseQuery(Guid Id) : IRequest<ShopItemsFile>;

    public class DownloadShopPurchaseQueryHandler(ElysianContext context) : IRequestHandler<DownloadShopPurchaseQuery, ShopItemsFile>
    {
        public async Task<ShopItemsFile> Handle(DownloadShopPurchaseQuery request, CancellationToken cancellationToken)
        {
            var purchase = await context.ShopPurchaseAsync(request.Id, cancellationToken);
            static string Money(long cents) => (cents / 100m).ToString("0.00", CultureInfo.InvariantCulture);
            var text = new StringBuilder(ShopItemFiles.Row(["Item", "Choice", "Your code", "How many", "Cost each", "Total"]));
            foreach (var line in purchase.Lines.OrderBy(l => l.SortOrder))
            {
                text.Append(ShopItemFiles.Row([line.Name, line.Options, line.Code, line.Quantity.ToString(CultureInfo.InvariantCulture),
                    line.CostCents is { } c ? Money(c) : null, line.CostCents is { } each ? Money(each * line.Quantity) : null]));
            }
            return new($"order-{purchase.Number}.csv", text.ToString());
        }
    }
}
