using Elysian.Application.Exceptions;
using Elysian.Application.Features.Stays;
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
    /// <param name="LeadDays">How many days they usually take; null when nobody has said</param>
    /// <param name="MinimumCents">The least they deliver for</param>
    /// <param name="Items">How many of the shop's items come from them</param>
    public sealed record ShopSupplierModel(Guid Id, string Name, string? Email, string? Phone, int? LeadDays, long? MinimumCents, string? Note, int Items);

    public static class ShopSuppliers
    {
        public const string NotFound = "That supplier isn't here any more.";
        public const string NameTaken = "You already have a supplier with that name.";
        public const string TooMany = "Your shop has 200 suppliers, which is the most it can hold.";

        public static async Task<IReadOnlyList<ShopSupplierModel>> ShopSuppliersAsync(this ElysianContext context, CancellationToken cancellationToken)
        {
            var items = await context.ShopItems.AsNoTracking().Where(i => i.ShopSupplierId != null).GroupBy(i => i.ShopSupplierId!.Value)
                .Select(g => new { g.Key, Count = g.Count() }).ToDictionaryAsync(g => g.Key, g => g.Count, cancellationToken);
            return [.. (await context.ShopSuppliers.AsNoTracking().OrderBy(s => s.Name).ToListAsync(cancellationToken))
                .Select(s => new ShopSupplierModel(s.ShopSupplierId, s.Name, s.Email, s.Phone, s.LeadDays, s.MinimumCents, s.Note, items.GetValueOrDefault(s.ShopSupplierId)))];
        }
    }

    [Authorize(Policy = PolicyNames.ProductRead)]
    public record GetShopSuppliersQuery : IRequest<IReadOnlyList<ShopSupplierModel>>;

    public class GetShopSuppliersQueryHandler(ElysianContext context) : IRequestHandler<GetShopSuppliersQuery, IReadOnlyList<ShopSupplierModel>>
    {
        public Task<IReadOnlyList<ShopSupplierModel>> Handle(GetShopSuppliersQuery request, CancellationToken cancellationToken) => context.ShopSuppliersAsync(cancellationToken);
    }

    /// <summary>Adds a supplier, or changes one. Orders already made to them keep the name they had.</summary>
    [Authorize(Policy = PolicyNames.ProductWrite)]
    public record SaveShopSupplierCommand(Guid? Id, string? Name, string? Email, string? Phone, int? LeadDays, long? MinimumCents, string? Note)
        : IRequest<IReadOnlyList<ShopSupplierModel>>;

    public class SaveShopSupplierCommandValidator : AbstractValidator<SaveShopSupplierCommand>
    {
        public SaveShopSupplierCommandValidator()
        {
            ShopCatalogRules.Name(RuleFor(v => v.Name), "supplier", ShopSupplier.MaxNameLength);
            RuleFor(v => v.Email).EmailAddress().When(v => !string.IsNullOrWhiteSpace(v.Email)).WithMessage("That email address doesn't look right.").MaximumLength(254);
            ShopCatalogRules.Line(RuleFor(v => v.Phone), "A phone number", 40);
            RuleFor(v => v.LeadDays).Must(d => d is null or (>= 0 and <= ShopSupplier.MaxLeadDays)).WithMessage($"Days are from 0 to {ShopSupplier.MaxLeadDays}. Leave it empty if you don't know.");
            RuleFor(v => v.MinimumCents).Must(c => c is null or (>= 0 and <= ShopItem.MaxPriceCents)).WithMessage("The least they deliver for isn't an amount.");
            ShopCatalogRules.Lines(RuleFor(v => v.Note), "A note", ShopSupplier.MaxNoteLength);
        }
    }

    public class SaveShopSupplierCommandHandler(ElysianContext context) : IRequestHandler<SaveShopSupplierCommand, IReadOnlyList<ShopSupplierModel>>
    {
        public async Task<IReadOnlyList<ShopSupplierModel>> Handle(SaveShopSupplierCommand request, CancellationToken cancellationToken)
        {
            var name = SiteTestimonials.CleanLine(request.Name)!;
            var taken = new CustomValidationException([new ValidationFailure(nameof(request.Name), ShopSuppliers.NameTaken)]);
            if (await context.ShopSuppliers.AnyAsync(s => s.Name == name && s.ShopSupplierId != request.Id, cancellationToken))
            {
                throw taken;
            }
            ShopSupplier supplier;
            if (request.Id is { } id)
            {
                supplier = await context.ShopSuppliers.FirstOrDefaultAsync(s => s.ShopSupplierId == id, cancellationToken) ?? throw new NotFoundException(ShopSuppliers.NotFound);
            }
            else
            {
                if (await context.ShopSuppliers.CountAsync(cancellationToken) >= ShopSupplier.MaxPerSite)
                {
                    throw new ConflictException(ShopSuppliers.TooMany);
                }
                supplier = new ShopSupplier { ShopSupplierId = Guid.NewGuid() };
                context.ShopSuppliers.Add(supplier);
            }
            (supplier.Name, supplier.Email, supplier.Phone) = (name, string.IsNullOrWhiteSpace(request.Email) ? null : request.Email.Trim().ToLowerInvariant(), SiteTestimonials.CleanLine(request.Phone));
            (supplier.LeadDays, supplier.MinimumCents, supplier.Note) = (request.LeadDays, request.MinimumCents > 0 ? request.MinimumCents : null, StayProperties.CleanText(request.Note));
            try
            {
                await context.SaveChangesAsync(cancellationToken);
            }
            catch (DbUpdateException)
            {
                throw taken;
            }
            return await context.ShopSuppliersAsync(cancellationToken);
        }
    }

    /// <summary>Takes a supplier off the list. Items that came from them come from nobody; orders already made to them stay.</summary>
    [Authorize(Policy = PolicyNames.ProductWrite)]
    public record DeleteShopSupplierCommand(Guid Id) : IRequest<IReadOnlyList<ShopSupplierModel>>;

    public class DeleteShopSupplierCommandHandler(ElysianContext context) : IRequestHandler<DeleteShopSupplierCommand, IReadOnlyList<ShopSupplierModel>>
    {
        public async Task<IReadOnlyList<ShopSupplierModel>> Handle(DeleteShopSupplierCommand request, CancellationToken cancellationToken)
        {
            var supplier = await context.ShopSuppliers.FirstOrDefaultAsync(s => s.ShopSupplierId == request.Id, cancellationToken) ?? throw new NotFoundException(ShopSuppliers.NotFound);
            foreach (var item in await context.ShopItems.Where(i => i.ShopSupplierId == supplier.ShopSupplierId).ToListAsync(cancellationToken))
            {
                item.ShopSupplierId = null;
            }
            context.ShopSuppliers.Remove(supplier);
            await context.SaveChangesAsync(cancellationToken);
            return await context.ShopSuppliersAsync(cancellationToken);
        }
    }

    public sealed record ShopSupplierCode(Guid VariantId, string? Code);

    /// <summary>Says who an item is bought from, and what they call each combination of it</summary>
    [Authorize(Policy = PolicyNames.ProductWrite)]
    public record SaveShopItemSupplierCommand(Guid Id, Guid? SupplierId, IReadOnlyList<ShopSupplierCode>? Codes) : IRequest<ShopItemModel>;

    public class SaveShopItemSupplierCommandValidator : AbstractValidator<SaveShopItemSupplierCommand>
    {
        public SaveShopItemSupplierCommandValidator() => RuleFor(v => v.Codes)
            .Must(c => (c ?? []).All(x => (SiteTestimonials.CleanLine(x.Code)?.Length ?? 0) <= ShopSupplier.MaxCodeLength)).WithMessage($"A supplier's code is {ShopSupplier.MaxCodeLength} characters at most.");
    }

    public class SaveShopItemSupplierCommandHandler(ElysianContext context, ShopCatalogReader reader) : IRequestHandler<SaveShopItemSupplierCommand, ShopItemModel>
    {
        public async Task<ShopItemModel> Handle(SaveShopItemSupplierCommand request, CancellationToken cancellationToken)
        {
            var item = await context.ShopItemAsync(request.Id, cancellationToken);
            if (request.SupplierId is { } supplier && !await context.ShopSuppliers.AnyAsync(s => s.ShopSupplierId == supplier, cancellationToken))
            {
                throw new CustomValidationException([new ValidationFailure(nameof(request.SupplierId), ShopSuppliers.NotFound)]);
            }
            item.ShopSupplierId = request.SupplierId;
            foreach (var code in request.Codes ?? [])
            {
                if (item.Variants.FirstOrDefault(v => v.ShopVariantId == code.VariantId) is { } variant)
                {
                    variant.SupplierCode = SiteTestimonials.CleanLine(code.Code);
                }
            }
            // Nothing the site draws changes, so nothing is published
            await context.SaveChangesAsync(cancellationToken);
            return await reader.ModelAsync(item, null, cancellationToken);
        }
    }
}
