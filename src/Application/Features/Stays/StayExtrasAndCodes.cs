using System.Text.RegularExpressions;
using Elysian.Application.Exceptions;
using Elysian.Application.Features.Testimonials;
using Elysian.Domain.Data;
using Elysian.Domain.Security;
using Elysian.Infrastructure.Context;
using FluentValidation;
using MediatR;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace Elysian.Application.Features.Stays
{
    /// <param name="PropertyId">The one property it is for; null for every one</param>
    /// <param name="Per">One of <see cref="StayPer"/>: "stay", "night" or "guest"</param>
    public sealed record StayExtraModel(Guid Id, Guid? PropertyId, string Name, string? Note, long Cents, string Per, bool IsOff);

    /// <param name="Used">How many stays have been booked with it</param>
    public sealed record StayCodeModel(Guid Id, string Code, int? Percent, long? Cents, Guid? PropertyId, DateOnly? FirstDay, DateOnly? LastDay, int? MinNights, int? MostUses,
        bool IsOff, int Used);

    public sealed record StayOffersModel(IReadOnlyList<StayExtraModel> Extras, IReadOnlyList<StayCodeModel> Codes, int MostExtras = StayExtra.MaxPerSite, int MostCodes = StayCode.MaxPerSite);

    public static partial class StayOffers
    {
        public const string NoCode = "That code isn't one we know. Check it and try again.";
        public const string CodeOver = "That code can't be used any more.";
        public const string CodeNotYet = "That code can't be used yet.";
        public const string CodeElsewhere = "That code is for another place.";
        public const string ExtraNotFound = "That extra isn't here any more.";
        public const string CodeNotFound = "That code isn't here any more.";
        public const string CodeTaken = "You already have that code.";
        public const string TooManyExtras = "You have 30 extras, which is the most a site can hold. Delete one before adding another.";
        public const string TooManyCodes = "You have 100 codes, which is the most a site can hold. Delete one before adding another.";

        [GeneratedRegex("^[A-Z0-9][A-Z0-9-]{1,39}$")]
        private static partial Regex CodePattern();

        public static string? CleanCode(string? code) => string.IsNullOrWhiteSpace(code) ? null : code.Trim().ToUpperInvariant();

        public static bool IsCode(string? code) => CleanCode(code) is { } clean && CodePattern().IsMatch(clean);

        public static StayCodeTerms ToTerms(this StayCode code) => new(code.Code, code.Percent, code.Cents);

        /// <summary>What a guest at a property can add, in the owner's order</summary>
        public static Task<List<StayExtra>> ExtrasForAsync(this ElysianContext context, Guid propertyId, CancellationToken cancellationToken) =>
            context.StayExtras.AsNoTracking().Where(e => !e.IsOff && (e.StayPropertyId == null || e.StayPropertyId == propertyId))
                .OrderBy(e => e.SortOrder).ThenBy(e => e.Name).ToListAsync(cancellationToken);

        /// <summary>The extras a guest chose, at the owner's prices. One that isn't offered here is left out.</summary>
        public static async Task<IReadOnlyList<StayQuoteExtra>?> PickExtrasAsync(this ElysianContext context, Guid propertyId, IReadOnlyList<Guid>? ids, CancellationToken cancellationToken) =>
            ids is not { Count: > 0 } ? null
                : [.. (await context.ExtrasForAsync(propertyId, cancellationToken)).Where(e => ids.Contains(e.StayExtraId)).Select(e => new StayQuoteExtra(e.StayExtraId, e.Name, e.Per, e.Cents, 0))];

        /// <summary>The code a guest typed, when it can be used for these dates; otherwise why it can't, in words for them</summary>
        public static async Task<(StayCode? Code, string? Problem)> CodeForAsync(this ElysianContext context, string? typed, Guid propertyId, DateOnly checkIn, DateOnly checkOut,
            DateOnly today, CancellationToken cancellationToken)
        {
            if (CleanCode(typed) is not { } clean)
            {
                return (null, null);
            }
            var code = clean.Length > StayCode.MaxCodeLength ? null : await context.StayCodes.AsNoTracking().FirstOrDefaultAsync(c => c.Code == clean, cancellationToken);
            if (code == null || code.IsOff)
            {
                return (null, NoCode);
            }
            if (code.FirstDay > today)
            {
                return (null, CodeNotYet);
            }
            if (code.LastDay < today || (code.MostUses is { } most && await context.UsesOfAsync(code.StayCodeId, cancellationToken) >= most))
            {
                return (null, CodeOver);
            }
            if (code.StayPropertyId is { } only && only != propertyId)
            {
                return (null, CodeElsewhere);
            }
            return code.MinNights > checkOut.DayNumber - checkIn.DayNumber ? (null, $"That code is for stays of {code.MinNights} nights or more.") : (code, null);
        }

        /// <summary>
        /// Takes one of a code's uses, in the caller's transaction: it is theirs alone until that ends, so of
        /// two guests at once the last use goes to one. False when there are none left.
        /// </summary>
        public static async Task<bool> TakeUseAsync(this ElysianContext context, StayCode code, CancellationToken cancellationToken)
        {
            await context.StayCodes.Where(c => c.StayCodeId == code.StayCodeId).ExecuteUpdateAsync(set => set.SetProperty(c => c.MostUses, c => c.MostUses), cancellationToken);
            return code.MostUses is not { } most || await context.UsesOfAsync(code.StayCodeId, cancellationToken) < most;
        }

        /// <summary>Stays that have it now, or had and weren't called off. A test never counts.</summary>
        private static Task<int> UsesOfAsync(this ElysianContext context, Guid codeId, CancellationToken cancellationToken) =>
            context.StayBookings.CountAsync(b => b.StayCodeId == codeId && !b.IsTest && StayBookingStatuses.HasNights.Contains(b.Status), cancellationToken);

        public static async Task<StayOffersModel> StayOffersAsync(this ElysianContext context, CancellationToken cancellationToken)
        {
            var extras = await context.StayExtras.AsNoTracking().OrderBy(e => e.SortOrder).ThenBy(e => e.Name).ToListAsync(cancellationToken);
            var codes = await context.StayCodes.AsNoTracking().OrderBy(c => c.IsOff).ThenBy(c => c.Code).ToListAsync(cancellationToken);
            var used = (await context.StayBookings.AsNoTracking().Where(b => b.StayCodeId != null && !b.IsTest && StayBookingStatuses.HasNights.Contains(b.Status))
                .GroupBy(b => b.StayCodeId!.Value).Select(g => new { g.Key, Count = g.Count() }).ToListAsync(cancellationToken)).ToDictionary(g => g.Key, g => g.Count);
            return new StayOffersModel([.. extras.Select(e => new StayExtraModel(e.StayExtraId, e.StayPropertyId, e.Name, e.Note, e.Cents, e.Per, e.IsOff))],
                [.. codes.Select(c => new StayCodeModel(c.StayCodeId, c.Code, c.Percent, c.Cents, c.StayPropertyId, c.FirstDay, c.LastDay, c.MinNights, c.MostUses, c.IsOff,
                    used.GetValueOrDefault(c.StayCodeId)))]);
        }
    }

    [Authorize(Policy = PolicyNames.ProductRead)]
    public record GetStayOffersQuery : IRequest<StayOffersModel>;

    public class GetStayOffersQueryHandler(ElysianContext context) : IRequestHandler<GetStayOffersQuery, StayOffersModel>
    {
        public Task<StayOffersModel> Handle(GetStayOffersQuery request, CancellationToken cancellationToken) => context.StayOffersAsync(cancellationToken);
    }

    /// <param name="Id">The one to change; left out, a new one</param>
    [Authorize(Policy = PolicyNames.ProductWrite)]
    public record SaveStayExtraCommand(Guid? Id, Guid? PropertyId, string? Name, string? Note, long Cents, string? Per, bool IsOff = false) : IRequest<StayOffersModel>;

    public class SaveStayExtraCommandValidator : AbstractValidator<SaveStayExtraCommand>
    {
        public SaveStayExtraCommandValidator()
        {
            RuleFor(v => v.Name)
                .Must(n => SiteTestimonials.CleanLine(n) != null).WithMessage("Give it a name, such as Firewood.")
                .Must(n => (SiteTestimonials.CleanLine(n)?.Length ?? 0) <= StayExtra.MaxNameLength).WithMessage($"A name must be {StayExtra.MaxNameLength} characters or fewer.");
            StayPropertyRules.Line(RuleFor(v => v.Note), StayExtra.MaxNoteLength, "The note");
            RuleFor(v => v.Cents).InclusiveBetween(100, StayPricingRules.MaxFeeCents).WithMessage("A price must be between $1 and $10,000.");
            RuleFor(v => v.Per).Must(p => p is StayPer.Stay or StayPer.Night or StayPer.Guest).WithMessage("Choose what it is charged by.");
        }
    }

    public class SaveStayExtraCommandHandler(ElysianContext context) : IRequestHandler<SaveStayExtraCommand, StayOffersModel>
    {
        public async Task<StayOffersModel> Handle(SaveStayExtraCommand request, CancellationToken cancellationToken)
        {
            if (request.PropertyId is { } propertyId)
            {
                await context.StayPropertyAsync(propertyId, cancellationToken);
            }
            StayExtra extra;
            if (request.Id is { } id)
            {
                extra = await context.StayExtras.FirstOrDefaultAsync(e => e.StayExtraId == id, cancellationToken) ?? throw new NotFoundException(StayOffers.ExtraNotFound);
            }
            else
            {
                var others = await context.StayExtras.Select(e => e.SortOrder).ToListAsync(cancellationToken);
                if (others.Count >= StayExtra.MaxPerSite)
                {
                    throw new ConflictException(StayOffers.TooManyExtras);
                }
                extra = new StayExtra { StayExtraId = Guid.NewGuid(), SortOrder = others.Count == 0 ? 0 : others.Max() + 1 };
                context.StayExtras.Add(extra);
            }
            (extra.StayPropertyId, extra.Name, extra.Note, extra.Cents, extra.Per, extra.IsOff) = (request.PropertyId, SiteTestimonials.CleanLine(request.Name)!,
                SiteTestimonials.CleanLine(request.Note), request.Cents, request.Per!, request.IsOff);
            await context.SaveChangesAsync(cancellationToken);
            return await context.StayOffersAsync(cancellationToken);
        }
    }

    /// <summary>Stops offering an extra for good. A stay that has it keeps it.</summary>
    [Authorize(Policy = PolicyNames.ProductWrite)]
    public record DeleteStayExtraCommand(Guid Id) : IRequest<StayOffersModel>;

    public class DeleteStayExtraCommandHandler(ElysianContext context) : IRequestHandler<DeleteStayExtraCommand, StayOffersModel>
    {
        public async Task<StayOffersModel> Handle(DeleteStayExtraCommand request, CancellationToken cancellationToken)
        {
            var extra = await context.StayExtras.FirstOrDefaultAsync(e => e.StayExtraId == request.Id, cancellationToken) ?? throw new NotFoundException(StayOffers.ExtraNotFound);
            context.StayExtras.Remove(extra);
            await context.SaveChangesAsync(cancellationToken);
            return await context.StayOffersAsync(cancellationToken);
        }
    }

    /// <param name="Id">The one to change; left out, a new one</param>
    /// <param name="Percent">Or <paramref name="Cents"/>: one of the two</param>
    [Authorize(Policy = PolicyNames.ProductWrite)]
    public record SaveStayCodeCommand(Guid? Id, string? Code, int? Percent, long? Cents, Guid? PropertyId, DateOnly? FirstDay, DateOnly? LastDay, int? MinNights, int? MostUses,
        bool IsOff = false) : IRequest<StayOffersModel>;

    public class SaveStayCodeCommandValidator : AbstractValidator<SaveStayCodeCommand>
    {
        public SaveStayCodeCommandValidator()
        {
            RuleFor(v => v.Code).Must(StayOffers.IsCode).WithMessage("A code is 2 to 40 letters, numbers and hyphens, such as FALL10.");
            RuleFor(v => v.Percent).Must((v, p) => p == null ? v.Cents != null : v.Cents == null && p is >= 1 and <= 100).WithMessage("Say how much it takes off: 1% to 100%, or an amount.");
            RuleFor(v => v.Cents).Must(c => c is null or (>= 100 and <= StayPricingRules.MaxFeeCents)).WithMessage("An amount off must be between $1 and $10,000.");
            RuleFor(v => v.LastDay).Must((v, last) => last == null || v.FirstDay == null || last >= v.FirstDay).WithMessage("The last day can't be before the first.");
            RuleFor(v => v.MinNights).Must(n => n is null or (>= 1 and <= StayBooking.MaxNights)).WithMessage($"The shortest stay must be between 1 and {StayBooking.MaxNights} nights.");
            RuleFor(v => v.MostUses).Must(n => n is null or (>= 1 and <= 100_000)).WithMessage("How many times it can be used must be 1 or more.");
        }
    }

    public class SaveStayCodeCommandHandler(ElysianContext context) : IRequestHandler<SaveStayCodeCommand, StayOffersModel>
    {
        public async Task<StayOffersModel> Handle(SaveStayCodeCommand request, CancellationToken cancellationToken)
        {
            if (request.PropertyId is { } propertyId)
            {
                await context.StayPropertyAsync(propertyId, cancellationToken);
            }
            var clean = StayOffers.CleanCode(request.Code)!;
            if (await context.StayCodes.AnyAsync(c => c.Code == clean && c.StayCodeId != request.Id, cancellationToken))
            {
                throw new ConflictException(StayOffers.CodeTaken);
            }
            StayCode code;
            if (request.Id is { } id)
            {
                code = await context.StayCodes.FirstOrDefaultAsync(c => c.StayCodeId == id, cancellationToken) ?? throw new NotFoundException(StayOffers.CodeNotFound);
            }
            else
            {
                if (await context.StayCodes.CountAsync(cancellationToken) >= StayCode.MaxPerSite)
                {
                    throw new ConflictException(StayOffers.TooManyCodes);
                }
                code = new StayCode { StayCodeId = Guid.NewGuid() };
                context.StayCodes.Add(code);
            }
            (code.Code, code.Percent, code.Cents, code.StayPropertyId, code.FirstDay, code.LastDay, code.MinNights, code.MostUses, code.IsOff) =
                (clean, request.Percent, request.Cents, request.PropertyId, request.FirstDay, request.LastDay, request.MinNights, request.MostUses, request.IsOff);
            try
            {
                await context.SaveChangesAsync(cancellationToken);
            }
            catch (DbUpdateException ex) when (ex.InnerException is SqlException { Number: 2601 or 2627 })
            {
                throw new ConflictException(StayOffers.CodeTaken);
            }
            return await context.StayOffersAsync(cancellationToken);
        }
    }

    /// <summary>A code nobody can type any more. A stay booked with it keeps its price.</summary>
    [Authorize(Policy = PolicyNames.ProductWrite)]
    public record DeleteStayCodeCommand(Guid Id) : IRequest<StayOffersModel>;

    public class DeleteStayCodeCommandHandler(ElysianContext context) : IRequestHandler<DeleteStayCodeCommand, StayOffersModel>
    {
        public async Task<StayOffersModel> Handle(DeleteStayCodeCommand request, CancellationToken cancellationToken)
        {
            var code = await context.StayCodes.FirstOrDefaultAsync(c => c.StayCodeId == request.Id, cancellationToken) ?? throw new NotFoundException(StayOffers.CodeNotFound);
            code.IsDeleted = true;
            await context.SaveChangesAsync(cancellationToken);
            return await context.StayOffersAsync(cancellationToken);
        }
    }
}
