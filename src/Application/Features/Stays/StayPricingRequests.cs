using Elysian.Application.Exceptions;
using Elysian.Application.Features.Testimonials;
using Elysian.Domain.Data;
using Elysian.Domain.Security;
using Elysian.Infrastructure.Context;
using FluentValidation;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace Elysian.Application.Features.Stays
{
    public sealed record StaySeasonModel(Guid Id, string Name, DateOnly FirstNight, DateOnly LastNight, long NightlyCents, long? WeekendCents, int? MinNights);

    /// <summary>What a property costs and when it can be booked, as its owner set it</summary>
    /// <param name="FromCents">The least a night costs from today on, or null while nothing can be booked</param>
    /// <param name="OnSite">False when a change is saved and the live site doesn't show it yet</param>
    public sealed record StayPricingModel(Guid PropertyId, string PropertyName, long? NightlyCents, long? WeekendCents, IReadOnlyList<int> WeekendNights,
        long CleaningCents, IReadOnlyList<StayTax> Taxes, int MinNights, int MaxNights, int MinNoticeDays, int MaxAdvanceDays, IReadOnlyList<int> CheckInDays,
        IReadOnlyList<StaySeasonModel> Seasons, long? FromCents, string Currency, bool OnSite, long SecurityDepositCents = 0, IReadOnlyList<int>? CheckOutDays = null,
        StayDiscounts? Discounts = null, int? ExtraGuestAfter = null, long ExtraGuestCents = 0, long PetFeeCents = 0, string PetFeePer = StayPer.Stay,
        string? BookBy = null, int GapNights = 0);

    public static class StayPricingRules
    {
        /// <summary>$1 to $100,000 a night: outside that it is a slip of the finger</summary>
        public const long MinRateCents = 100;
        public const long MaxRateCents = 10_000_000;
        public const long MaxFeeCents = 1_000_000;

        /// <summary>A security deposit is none at all, or an amount a card can be charged and given back: $1 to $10,000</summary>
        public const long MinDepositCents = 100;
        public const string DepositRange = "A security deposit must be between $1 and $10,000, or left empty for none.";
        public const int MaxTaxes = 5;
        public const decimal MaxTaxPercent = 50m;
        public const int MaxNoticeDays = 365;
        public const int MaxAdvanceDays = 730;
        public const int MaxSeasonNights = 731;

        public const string RateRange = "A nightly rate must be between $1 and $100,000.";
        public const string TooManySeasons = "A property can have up to 50 seasonal rates. Delete one before adding another.";
        public const string SeasonNotFound = "That seasonal rate isn't here any more.";

        public static void Tax(InlineValidator<StayTax> tax)
        {
            tax.RuleFor(t => t.Name)
                .Must(n => SiteTestimonials.CleanLine(n) is { Length: <= 60 }).WithMessage("Give each tax a name of 60 characters or fewer.")
                .Must(n => !(n ?? string.Empty).Any(char.IsControl)).WithMessage("A tax's name must be a single line.");
            tax.RuleFor(t => t.Percent)
                .Must(p => p > 0 && p <= MaxTaxPercent).WithMessage($"A tax must be more than 0% and no more than {MaxTaxPercent:0}%.")
                .Must(p => decimal.Round(p, 3) == p).WithMessage("A tax can have up to three decimal places.");
        }

        public static bool IsRate(long? cents) => cents is >= MinRateCents and <= MaxRateCents;

        public static bool AreDays(IReadOnlyList<int>? days) => days == null || (days.All(d => d is >= 0 and <= 6) && days.Distinct().Count() == days.Count);

        public static async Task<StayPricingModel> PricingModelAsync(this ElysianContext context, StayProperty property, StayPropertyReader reader, bool? onSite,
            TimeProvider timeProvider, CancellationToken cancellationToken)
        {
            var rates = await context.StayRates.AsNoTracking().Where(r => r.StayPropertyId == property.StayPropertyId)
                .OrderBy(r => r.FirstNight).ThenBy(r => r.LastNight).ThenBy(r => r.Name)
                .ToListAsync(cancellationToken);
            var pricing = property.Pricing() with
            {
                NightPrices = await context.StayNightPrices.AsNoTracking().Where(n => n.StayPropertyId == property.StayPropertyId).ToDictionaryAsync(n => n.Night, n => n.Cents, cancellationToken),
            };
            return new StayPricingModel(property.StayPropertyId, property.Name, pricing.NightlyCents, pricing.WeekendCents, [.. pricing.WeekendNights.Order()],
                pricing.CleaningCents, pricing.Taxes, pricing.MinNights, pricing.MaxNights, pricing.MinNoticeDays, pricing.MaxAdvanceDays, [.. pricing.CheckInDays.Order()],
                [.. rates.Select(r => new StaySeasonModel(r.StayRateId, r.Name, r.FirstNight, r.LastNight, r.NightlyRateCents, r.WeekendRateCents, r.MinNights))],
                StayQuoteCalculator.FromCents(pricing, [.. rates.Select(r => r.ToSeason())], property.Today(timeProvider)), StayQuoteCalculator.Currency,
                onSite ?? await reader.IsCurrentAsync(cancellationToken), property.SecurityDepositCents, [.. pricing.CheckOutDays.Order()],
                pricing.Discounts, pricing.ExtraGuestAfter, pricing.ExtraGuestCents, pricing.PetFeeCents, pricing.PetFeePer,
                property.BookBy is { } by ? PublishedStayProperties.Clock(by) : null, property.GapNights);
        }
    }

    /// <summary>A property's rates, fees, taxes and rules for when it can be booked</summary>
    [Authorize(Policy = PolicyNames.ProductRead)]
    public record GetStayPricingQuery(Guid PropertyId) : IRequest<StayPricingModel>;

    public class GetStayPricingQueryHandler(ElysianContext context, StayPropertyReader reader, TimeProvider timeProvider) : IRequestHandler<GetStayPricingQuery, StayPricingModel>
    {
        public async Task<StayPricingModel> Handle(GetStayPricingQuery request, CancellationToken cancellationToken) =>
            await context.PricingModelAsync(await context.StayPropertyAsync(request.PropertyId, cancellationToken), reader, null, timeProvider, cancellationToken);
    }

    /// <summary>
    /// Saves what a property costs and when it can be booked. Leaving the nightly rate empty closes it to
    /// booking without taking it off the site. The price a visitor sees first ("from $180 a night") is on the
    /// site as soon as this returns; stays already made keep the price they were made at.
    /// </summary>
    /// <param name="NightlyCents">In cents; null for no price yet</param>
    /// <param name="WeekendNights">Days of the week (0 is Sunday); left out, Friday and Saturday</param>
    /// <param name="CheckInDays">Days of the week a stay may start on; empty or left out for any</param>
    /// <param name="SecurityDepositCents">Taken with a stay's last payment and given back after it; 0 for none; left out, kept as it is</param>
    [Authorize(Policy = PolicyNames.ProductWrite)]
    public record SaveStayPricingCommand(Guid PropertyId, long? NightlyCents, long? WeekendCents, IReadOnlyList<int>? WeekendNights, long CleaningCents,
        IReadOnlyList<StayTax>? Taxes, int MinNights, int MaxNights, int MinNoticeDays, int MaxAdvanceDays, IReadOnlyList<int>? CheckInDays,
        long? SecurityDepositCents = null) : IRequest<StayPricingModel>;

    public class SaveStayPricingCommandValidator : AbstractValidator<SaveStayPricingCommand>
    {
        public SaveStayPricingCommandValidator()
        {
            RuleFor(v => v.NightlyCents).Must(c => c == null || StayPricingRules.IsRate(c)).WithMessage(StayPricingRules.RateRange);
            RuleFor(v => v.WeekendCents).Must(c => c == null || StayPricingRules.IsRate(c)).WithMessage("A weekend rate must be between $1 and $100,000.")
                .Must((v, c) => c == null || v.NightlyCents != null).WithMessage("Set the nightly rate before a weekend rate.");
            RuleFor(v => v.WeekendNights).Must(StayPricingRules.AreDays).WithMessage("Choose the weekend nights from the days of the week.");
            RuleFor(v => v.CleaningCents).InclusiveBetween(0, StayPricingRules.MaxFeeCents).WithMessage("A cleaning fee must be between $0 and $10,000.");
            RuleFor(v => v.SecurityDepositCents).Must(c => c is null or 0 or (>= StayPricingRules.MinDepositCents and <= StayPricingRules.MaxFeeCents))
                .WithMessage(StayPricingRules.DepositRange);
            RuleFor(v => v.Taxes).Must(t => (t?.Count ?? 0) <= StayPricingRules.MaxTaxes).WithMessage($"A property can have up to {StayPricingRules.MaxTaxes} taxes.");
            RuleForEach(v => v.Taxes).ChildRules(StayPricingRules.Tax);
            RuleFor(v => v.MinNights).InclusiveBetween(1, StayBooking.MaxNights).WithMessage($"The shortest stay must be between 1 and {StayBooking.MaxNights} nights.");
            RuleFor(v => v.MaxNights).InclusiveBetween(1, StayBooking.MaxNights).WithMessage($"The longest stay must be between 1 and {StayBooking.MaxNights} nights.")
                .Must((v, max) => max >= v.MinNights).WithMessage("The longest stay can't be shorter than the shortest.");
            RuleFor(v => v.MinNoticeDays).InclusiveBetween(0, StayPricingRules.MaxNoticeDays).WithMessage($"Notice must be between 0 and {StayPricingRules.MaxNoticeDays} days. Use 0 to let a guest arrive today.");
            RuleFor(v => v.MaxAdvanceDays).InclusiveBetween(1, StayPricingRules.MaxAdvanceDays).WithMessage($"How far ahead must be between 1 and {StayPricingRules.MaxAdvanceDays} days.")
                .Must((v, days) => days > v.MinNoticeDays).WithMessage("The calendar has to open further ahead than the notice you ask for.");
            RuleFor(v => v.CheckInDays).Must(StayPricingRules.AreDays).WithMessage("Choose the days a stay can start from the days of the week.");
        }
    }

    public class SaveStayPricingCommandHandler(ElysianContext context, StayPropertyReader reader, TimeProvider timeProvider) : IRequestHandler<SaveStayPricingCommand, StayPricingModel>
    {
        public async Task<StayPricingModel> Handle(SaveStayPricingCommand request, CancellationToken cancellationToken)
        {
            var property = await context.StayPropertyAsync(request.PropertyId, cancellationToken);

            property.NightlyRateCents = request.NightlyCents;
            property.WeekendRateCents = request.WeekendCents;
            property.WeekendNights = [.. (request.WeekendNights ?? [5, 6]).Order()];
            property.CleaningFeeCents = request.CleaningCents;
            property.SecurityDepositCents = request.SecurityDepositCents ?? property.SecurityDepositCents;
            property.TaxesJson = StayPricingRead.TaxesJson([.. (request.Taxes ?? []).Select(t => t with { Name = SiteTestimonials.CleanLine(t.Name)! })]);
            property.MinNights = request.MinNights;
            property.MaxNights = request.MaxNights;
            property.MinNoticeDays = request.MinNoticeDays;
            property.MaxAdvanceDays = request.MaxAdvanceDays;
            property.CheckInDays = [.. (request.CheckInDays ?? []).Order()];
            await context.SaveChangesAsync(cancellationToken);

            var onSite = await reader.PublishAsync(property.Status == StayPropertyStatuses.Listed, cancellationToken);
            return await context.PricingModelAsync(property, reader, onSite, timeProvider, cancellationToken);
        }
    }

    /// <summary>Adds a seasonal rate to a property, or changes one</summary>
    /// <param name="Id">The one to change; left out, a new one</param>
    /// <param name="LastNight">The last night it covers</param>
    [Authorize(Policy = PolicyNames.ProductWrite)]
    public record SaveStaySeasonCommand(Guid PropertyId, Guid? Id, string? Name, DateOnly FirstNight, DateOnly LastNight, long NightlyCents, long? WeekendCents,
        int? MinNights) : IRequest<StayPricingModel>;

    public class SaveStaySeasonCommandValidator : AbstractValidator<SaveStaySeasonCommand>
    {
        public SaveStaySeasonCommandValidator()
        {
            RuleFor(v => v.Name)
                .Must(n => SiteTestimonials.CleanLine(n) != null).WithMessage("Give the rate a name, such as Summer.")
                .Must(n => (SiteTestimonials.CleanLine(n)?.Length ?? 0) <= StayRate.MaxNameLength).WithMessage($"A name must be {StayRate.MaxNameLength} characters or fewer.")
                .Must(n => !(n ?? string.Empty).Any(char.IsControl)).WithMessage("A name must be a single line.");
            RuleFor(v => v.LastNight)
                .Must((v, last) => last >= v.FirstNight).WithMessage("The last night can't be before the first.")
                .Must((v, last) => last.DayNumber - v.FirstNight.DayNumber < StayPricingRules.MaxSeasonNights).WithMessage("A seasonal rate can cover up to two years.");
            RuleFor(v => v.NightlyCents).Must(c => StayPricingRules.IsRate(c)).WithMessage(StayPricingRules.RateRange);
            RuleFor(v => v.WeekendCents).Must(c => c == null || StayPricingRules.IsRate(c)).WithMessage("A weekend rate must be between $1 and $100,000.");
            RuleFor(v => v.MinNights).Must(n => n == null || n is >= 1 and <= StayBooking.MaxNights).WithMessage($"The shortest stay must be between 1 and {StayBooking.MaxNights} nights.");
        }
    }

    public class SaveStaySeasonCommandHandler(ElysianContext context, StayPropertyReader reader, TimeProvider timeProvider) : IRequestHandler<SaveStaySeasonCommand, StayPricingModel>
    {
        public async Task<StayPricingModel> Handle(SaveStaySeasonCommand request, CancellationToken cancellationToken)
        {
            var property = await context.StayPropertyAsync(request.PropertyId, cancellationToken);

            StayRate rate;
            if (request.Id is { } id)
            {
                rate = await context.StayRates.FirstOrDefaultAsync(r => r.StayRateId == id && r.StayPropertyId == property.StayPropertyId, cancellationToken)
                    ?? throw new NotFoundException(StayPricingRules.SeasonNotFound);
            }
            else
            {
                if (await context.StayRates.CountAsync(r => r.StayPropertyId == property.StayPropertyId, cancellationToken) >= StayRate.MaxPerProperty)
                {
                    throw new ConflictException(StayPricingRules.TooManySeasons);
                }
                rate = new StayRate { StayRateId = Guid.NewGuid(), StayPropertyId = property.StayPropertyId };
                context.StayRates.Add(rate);
            }

            rate.Name = SiteTestimonials.CleanLine(request.Name)!;
            rate.FirstNight = request.FirstNight;
            rate.LastNight = request.LastNight;
            rate.NightlyRateCents = request.NightlyCents;
            rate.WeekendRateCents = request.WeekendCents;
            rate.MinNights = request.MinNights;
            await context.SaveChangesAsync(cancellationToken);

            var onSite = await reader.PublishAsync(property.Status == StayPropertyStatuses.Listed, cancellationToken);
            return await context.PricingModelAsync(property, reader, onSite, timeProvider, cancellationToken);
        }
    }

    [Authorize(Policy = PolicyNames.ProductWrite)]
    public record DeleteStaySeasonCommand(Guid PropertyId, Guid Id) : IRequest<StayPricingModel>;

    public class DeleteStaySeasonCommandHandler(ElysianContext context, StayPropertyReader reader, TimeProvider timeProvider) : IRequestHandler<DeleteStaySeasonCommand, StayPricingModel>
    {
        public async Task<StayPricingModel> Handle(DeleteStaySeasonCommand request, CancellationToken cancellationToken)
        {
            var property = await context.StayPropertyAsync(request.PropertyId, cancellationToken);
            var rate = await context.StayRates.FirstOrDefaultAsync(r => r.StayRateId == request.Id && r.StayPropertyId == property.StayPropertyId, cancellationToken)
                ?? throw new NotFoundException(StayPricingRules.SeasonNotFound);

            context.StayRates.Remove(rate);
            await context.SaveChangesAsync(cancellationToken);

            var onSite = await reader.PublishAsync(property.Status == StayPropertyStatuses.Listed, cancellationToken);
            return await context.PricingModelAsync(property, reader, onSite, timeProvider, cancellationToken);
        }
    }
}
