using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Elysian.Application.Exceptions;
using Elysian.Application.Features.Testimonials;
using Elysian.Domain.Data;
using Elysian.Domain.Security;
using Elysian.Infrastructure.Context;
using FluentValidation;
using FluentValidation.Results;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace Elysian.Application.Features.Shop
{
    /// <summary>An offer, for the shop. One with no code works by itself.</summary>
    /// <param name="Gives">One of <see cref="ShopOfferGives"/></param>
    /// <param name="Running">For one that works by itself: customers have it right now</param>
    public sealed record ShopDiscountModel(Guid Id, string? Code, string Kind, long Value, long MinimumCents, DateOnly? StartsOn, DateOnly? EndsOn, int? MaxUses,
        int Uses, bool Active, string? Name, string Gives, IReadOnlyList<Guid> CategoryIds, IReadOnlyList<Guid> ItemIds, int BuyQuantity, int GetQuantity, int? MaxTimes, bool SkipsSales,
        bool Combines, bool OncePerCustomer, bool Running)
    {
        /// <summary>Whether what was just saved is on the live site; left out when the site shows nothing of it</summary>
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public bool? OnSite { get; init; }
    }

    public static partial class ShopDiscounts
    {
        public const string NotFound = "That offer isn't here any more.";
        public const string CodeTaken = "Another offer already has that code.";
        public const string TooMany = "Your shop has 100 offers, which is the most it can hold. Delete one before adding another.";
        public const string AlreadyHad = "That code can be used once by each customer, and you've used it already.";
        public const string TakesNothing = "That code doesn't take anything off what's in your cart.";

        [GeneratedRegex("^[A-Z0-9][A-Z0-9-]{1,23}$")]
        public static partial Regex Code();

        /// <summary>A code as it is kept and compared: capitals, with nothing around it</summary>
        public static string? Clean(string? typed)
        {
            var code = (typed ?? string.Empty).Trim().ToUpperInvariant();
            return Code().IsMatch(code) ? code : null;
        }

        public static ShopDiscountModel ToModel(this ShopDiscount d) => new(d.ShopDiscountId, d.Code, d.Kind, d.Value, d.MinimumCents, d.StartsOn, d.EndsOn, d.MaxUses, d.Uses, d.IsActive, d.Name,
            d.Gives, ShopOffers.Ids(d.CategoryIdsJson), ShopOffers.Ids(d.ItemIdsJson), d.BuyQuantity, d.GetQuantity, d.MaxTimes, d.SkipsSales, d.Combines, d.OncePerCustomer, d.IsRunning && d.IsActive);

        public static async Task<IReadOnlyList<ShopDiscountModel>> ShopDiscountsAsync(this ElysianContext context, CancellationToken cancellationToken) =>
            [.. (await context.ShopDiscounts.AsNoTracking().OrderByDescending(d => d.IsActive).ThenBy(d => d.Name ?? d.Code).ToListAsync(cancellationToken)).Select(d => d.ToModel())];

        /// <summary>
        /// Why a code can't be used on an order, in words for the customer; null when it can. Checked when a
        /// cart is priced and again as the order is made.
        /// </summary>
        /// <param name="today">Today's date where the order's location is</param>
        public static string? Problem(ShopDiscount? discount, long subtotalCents, DateOnly today)
        {
            if (discount is not { IsActive: true } || (discount.StartsOn is { } starts && today < starts))
            {
                return "That code isn't one we know.";
            }
            if (discount.EndsOn is { } ends && today > ends)
            {
                return "That code has ended.";
            }
            if (discount.MaxUses is { } most && discount.Uses >= most)
            {
                return "That code has been used as many times as it can be.";
            }
            if (subtotalCents < discount.MinimumCents)
            {
                return $"That code is for orders of {ShopMoney.Format(discount.MinimumCents)} or more.";
            }
            return null;
        }
    }

    [Authorize(Policy = PolicyNames.ProductRead)]
    public record GetShopDiscountsQuery : IRequest<IReadOnlyList<ShopDiscountModel>>;

    public class GetShopDiscountsQueryHandler(ElysianContext context) : IRequestHandler<GetShopDiscountsQuery, IReadOnlyList<ShopDiscountModel>>
    {
        public Task<IReadOnlyList<ShopDiscountModel>> Handle(GetShopDiscountsQuery request, CancellationToken cancellationToken) => context.ShopDiscountsAsync(cancellationToken);
    }

    /// <summary>Makes an offer, or changes one. An order already made with it keeps what it was given.</summary>
    /// <param name="Code">Left out, it works by itself and needs a name</param>
    /// <param name="Value">A whole percentage (1 to 100), or cents off</param>
    [Authorize(Policy = PolicyNames.ProductWrite)]
    public record SaveShopDiscountCommand(Guid? Id, string? Code, string? Kind, long Value, long MinimumCents, DateOnly? StartsOn, DateOnly? EndsOn, int? MaxUses,
        bool Active = true) : IRequest<IReadOnlyList<ShopDiscountModel>>
    {
        public string? Name { get; init; }

        /// <summary>One of <see cref="ShopOfferGives"/></summary>
        public string Gives { get; init; } = ShopOfferGives.Order;
        public IReadOnlyList<Guid>? CategoryIds { get; init; }
        public IReadOnlyList<Guid>? ItemIds { get; init; }
        public int BuyQuantity { get; init; }
        public int GetQuantity { get; init; }
        public int? MaxTimes { get; init; }
        public bool SkipsSales { get; init; }
        public bool Combines { get; init; }
        public bool OncePerCustomer { get; init; }

        /// <summary>It is the price of the things it is on, so it can't depend on the rest of a cart or on who is asking</summary>
        public bool IsPrice => string.IsNullOrWhiteSpace(Code) && Gives == ShopOfferGives.Items;
        public bool OnThings => Gives is ShopOfferGives.Items or ShopOfferGives.Some;
    }

    public class SaveShopDiscountCommandValidator : AbstractValidator<SaveShopDiscountCommand>
    {
        public const int MaxThings = 200;
        public const string PriceForAll = "An offer that changes prices by itself is for everyone. Give it a code to use this limit.";

        public SaveShopDiscountCommandValidator()
        {
            RuleFor(v => v.Code).Must(c => string.IsNullOrWhiteSpace(c) || ShopDiscounts.Clean(c) != null)
                .WithMessage($"A code is 2 to {ShopDiscount.MaxCodeLength} letters, numbers and hyphens, starting with a letter or a number.");
            RuleFor(v => v.Name).Must(n => SiteTestimonials.CleanLine(n) != null).When(v => string.IsNullOrWhiteSpace(v.Code)).WithMessage("Give it a name. Customers see it in their cart.");
            RuleFor(v => v.Name).Must(n => (SiteTestimonials.CleanLine(n)?.Length ?? 0) <= ShopDiscount.MaxNameLength).WithMessage($"A name must be {ShopDiscount.MaxNameLength} characters or fewer.");
            RuleFor(v => v.Gives).Must(g => ShopOfferGives.All.Contains(g)).WithMessage("Choose what customers get.");
            RuleFor(v => v.Kind).Must(k => ShopDiscountKinds.All.Contains(k)).WithMessage("Choose a percentage or an amount.");
            When(v => v.Gives != ShopOfferGives.Delivery, () =>
            {
                RuleFor(v => v.Value).InclusiveBetween(1, 100).When(v => v.Kind == ShopDiscountKinds.Percent).WithMessage("A percentage must be between 1 and 100.");
                RuleFor(v => v.Value).InclusiveBetween(1, ShopItem.MaxPriceCents).When(v => v.Kind == ShopDiscountKinds.Amount).WithMessage("Say how much comes off.");
            });
            When(v => v.OnThings, () =>
            {
                RuleFor(v => v.ItemIds).Must((v, ids) => (ids?.Count ?? 0) + (v.CategoryIds?.Count ?? 0) > 0).WithMessage("Choose at least one category or item.")
                    .Must((v, ids) => (ids?.Count ?? 0) <= MaxThings && (v.CategoryIds?.Count ?? 0) <= MaxThings).WithMessage($"Choose up to {MaxThings}. For more, use a category.");
            });
            When(v => v.Gives == ShopOfferGives.Some, () =>
            {
                RuleFor(v => v.BuyQuantity).InclusiveBetween(1, ShopDiscount.MaxEach).WithMessage($"Say how many they buy, from 1 to {ShopDiscount.MaxEach}.");
                RuleFor(v => v.GetQuantity).InclusiveBetween(1, ShopDiscount.MaxEach).WithMessage($"Say how many they get, from 1 to {ShopDiscount.MaxEach}.");
                RuleFor(v => v.MaxTimes).Must(m => m is null or (>= 1 and <= 100)).WithMessage("Say how many times in one order, from 1 to 100, or leave it empty for no limit.");
            });
            When(v => v.IsPrice, () =>
            {
                RuleFor(v => v.Value).LessThan(100).When(v => v.Kind == ShopDiscountKinds.Percent).WithMessage("A percentage must be below 100 for an offer that changes prices by itself.");
                RuleFor(v => v.MinimumCents).Equal(0).WithMessage(PriceForAll);
                RuleFor(v => v.MaxUses).Null().WithMessage(PriceForAll);
                RuleFor(v => v.OncePerCustomer).Equal(false).WithMessage(PriceForAll);
            });
            RuleFor(v => v.MinimumCents).InclusiveBetween(0, ShopItem.MaxPriceCents).WithMessage("The smallest order isn't an amount.");
            RuleFor(v => v.EndsOn).Must((v, ends) => ends == null || v.StartsOn == null || ends >= v.StartsOn).WithMessage("The last day must be on or after the first.");
            RuleFor(v => v.MaxUses).Must(m => m is null or (>= 1 and <= 1_000_000)).WithMessage("Say how many orders can use it, or leave it empty for no limit.");
        }
    }

    public class SaveShopDiscountCommandHandler(ElysianContext context, ShopCatalogReader? reader = null, TimeProvider? clock = null)
        : IRequestHandler<SaveShopDiscountCommand, IReadOnlyList<ShopDiscountModel>>
    {
        public const string GoneThing = "Something this was on has been deleted. Choose again.";

        public async Task<IReadOnlyList<ShopDiscountModel>> Handle(SaveShopDiscountCommand request, CancellationToken cancellationToken)
        {
            var code = string.IsNullOrWhiteSpace(request.Code) ? null : ShopDiscounts.Clean(request.Code)!;
            if (code != null && await context.ShopDiscounts.AnyAsync(d => d.Code == code && d.ShopDiscountId != request.Id, cancellationToken))
            {
                throw new CustomValidationException([new ValidationFailure(nameof(request.Code), ShopDiscounts.CodeTaken)]);
            }

            ShopDiscount discount;
            if (request.Id is { } id)
            {
                discount = await context.ShopDiscounts.FirstOrDefaultAsync(d => d.ShopDiscountId == id, cancellationToken) ?? throw new NotFoundException(ShopDiscounts.NotFound);
            }
            else
            {
                if (await context.ShopDiscounts.CountAsync(cancellationToken) >= ShopDiscount.MaxPerSite)
                {
                    throw new ConflictException(ShopDiscounts.TooMany);
                }
                discount = new ShopDiscount { ShopDiscountId = Guid.NewGuid() };
                context.ShopDiscounts.Add(discount);
            }

            var (categories, items) = request.OnThings ? (request.CategoryIds ?? [], request.ItemIds ?? []) : ([], []);
            if (await context.ShopCategories.CountAsync(c => categories.Contains(c.ShopCategoryId), cancellationToken) != categories.Distinct().Count()
                || await context.ShopItems.CountAsync(i => items.Contains(i.ShopItemId), cancellationToken) != items.Distinct().Count())
            {
                throw new CustomValidationException([new ValidationFailure(nameof(request.ItemIds), GoneThing)]);
            }

            var some = request.Gives == ShopOfferGives.Some;
            var shown = discount.IsShown() && discount.IsRunning;
            (discount.Code, discount.Name, discount.Gives) = (code, SiteTestimonials.CleanLine(request.Name), request.Gives);
            (discount.Kind, discount.Value) = request.Gives == ShopOfferGives.Delivery ? (ShopDiscountKinds.Percent, 100) : (request.Kind!, request.Value);
            (discount.CategoryIdsJson, discount.ItemIdsJson) = (ShopOffers.IdsJson([.. categories]), ShopOffers.IdsJson([.. items]));
            (discount.BuyQuantity, discount.GetQuantity, discount.MaxTimes) = some ? (request.BuyQuantity, request.GetQuantity, request.MaxTimes) : (0, 0, null);
            (discount.SkipsSales, discount.Combines, discount.OncePerCustomer) = (request.SkipsSales && request.Gives != ShopOfferGives.Delivery, request.Combines, request.OncePerCustomer);
            (discount.StartsOn, discount.EndsOn, discount.MaxUses, discount.IsActive) = (request.StartsOn, request.EndsOn, request.MaxUses, request.Active);
            discount.MinimumCents = request.MinimumCents;
            discount.IsRunning = discount.Runs(await context.ShopTodayAsync(clock ?? TimeProvider.System, cancellationToken));
            shown |= discount.IsShown() && discount.IsRunning;
            try
            {
                await context.SaveChangesAsync(cancellationToken);
            }
            catch (DbUpdateException)
            {
                throw new CustomValidationException([new ValidationFailure(nameof(request.Code), ShopDiscounts.CodeTaken)]);
            }
            var onSite = reader == null ? null : await reader.PublishAsync(shown, cancellationToken);
            return [.. (await context.ShopDiscountsAsync(cancellationToken)).Select(d => d.Id == discount.ShopDiscountId ? d with { OnSite = onSite } : d)];
        }
    }

    [Authorize(Policy = PolicyNames.ProductWrite)]
    public record DeleteShopDiscountCommand(Guid Id) : IRequest<IReadOnlyList<ShopDiscountModel>>;

    public class DeleteShopDiscountCommandHandler(ElysianContext context, ShopCatalogReader? reader = null) : IRequestHandler<DeleteShopDiscountCommand, IReadOnlyList<ShopDiscountModel>>
    {
        public async Task<IReadOnlyList<ShopDiscountModel>> Handle(DeleteShopDiscountCommand request, CancellationToken cancellationToken)
        {
            var discount = await context.ShopDiscounts.FirstOrDefaultAsync(d => d.ShopDiscountId == request.Id, cancellationToken) ?? throw new NotFoundException(ShopDiscounts.NotFound);
            var shown = discount.IsShown() && discount.IsRunning;
            context.ShopDiscounts.Remove(discount);
            await context.SaveChangesAsync(cancellationToken);
            if (reader != null)
            {
                await reader.PublishAsync(shown, cancellationToken);
            }
            return await context.ShopDiscountsAsync(cancellationToken);
        }
    }
}
