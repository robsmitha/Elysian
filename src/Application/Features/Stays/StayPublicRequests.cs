using Elysian.Application.Exceptions;
using Elysian.Domain.Data;
using Elysian.Infrastructure.Context;
using FluentValidation;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace Elysian.Application.Features.Stays
{
    /// <summary>What a property's page needs to draw its calendar. Nothing in it says who has a night, or why.</summary>
    /// <param name="Bookable">False while the owner has set no price: the page offers a way to ask instead</param>
    /// <param name="CanBook">True when a guest can book and pay on the site right now: it has a price and the site can take a card payment</param>
    /// <param name="Today">Today's date where the property is</param>
    /// <param name="FirstCheckIn">The first day a guest booking now could arrive</param>
    /// <param name="LastCheckOut">The last day a stay booked now could end</param>
    /// <param name="CheckInDays">Days of the week (0 is Sunday) a stay may start on; empty for any</param>
    /// <param name="Taken">The nights that can't be booked, between today and the last check-out</param>
    public sealed record StayAvailabilityModel(string Slug, bool Bookable, DateOnly Today, DateOnly FirstCheckIn, DateOnly LastCheckOut, int MinNights, int MaxNights,
        int MaxGuests, IReadOnlyList<int> CheckInDays, IReadOnlyList<DateOnly> Taken, long? FromCents, string Currency, bool CanBook = false);

    /// <param name="Problem">One of <see cref="StayQuoteProblems"/> when there is no quote</param>
    public sealed record StayQuoteModel(bool Ok, StayQuote? Quote, string? Problem, string? Message);

    public static class StayPublic
    {
        /// <summary>A property a visitor can see: one that is on the site</summary>
        public static async Task<StayProperty> ListedStayAsync(this ElysianContext context, string? slug, CancellationToken cancellationToken) =>
            await context.StayProperties.AsNoTracking().FirstOrDefaultAsync(p => p.Slug == slug && p.Status == StayPropertyStatuses.Listed, cancellationToken)
                ?? throw new NotFoundException();

        public static async Task<List<StaySeason>> SeasonsAsync(this ElysianContext context, Guid propertyId, CancellationToken cancellationToken) =>
            [.. (await context.StayRates.AsNoTracking().Where(r => r.StayPropertyId == propertyId).ToListAsync(cancellationToken)).Select(r => r.ToSeason())];
    }

    /// <summary>
    /// Public, anonymous: which nights of a listed property are taken, and the rules a stay has to follow.
    /// Read from the database alone, so it answers whether or not any calendar elsewhere can be reached.
    /// </summary>
    public record GetStayAvailabilityQuery(string Slug) : IRequest<StayAvailabilityModel>;

    /// <param name="payments">Left out on a host that takes no payments: nothing can then be booked online</param>
    public class GetStayAvailabilityQueryHandler(ElysianContext context, TimeProvider timeProvider, StayPayments? payments = null)
        : IRequestHandler<GetStayAvailabilityQuery, StayAvailabilityModel>
    {
        public async Task<StayAvailabilityModel> Handle(GetStayAvailabilityQuery request, CancellationToken cancellationToken)
        {
            var property = await context.ListedStayAsync(request.Slug, cancellationToken);
            var pricing = property.Pricing();
            var today = property.Today(timeProvider);
            var last = pricing.LastCheckOut(today);

            var taken = await context.StayNights.AsNoTracking()
                .Where(n => n.StayPropertyId == property.StayPropertyId && n.Night >= today && n.Night < last)
                .OrderBy(n => n.Night)
                .Select(n => n.Night)
                .ToListAsync(cancellationToken);

            return new StayAvailabilityModel(property.Slug, pricing.Bookable, today, pricing.FirstCheckIn(today), last, pricing.MinNights, pricing.MaxNights,
                pricing.MaxGuests, [.. pricing.CheckInDays.Order()], taken,
                StayQuoteCalculator.FromCents(pricing, await context.SeasonsAsync(property.StayPropertyId, cancellationToken), today), StayQuoteCalculator.Currency,
                pricing.Bookable && payments != null && await payments.CanBookAsync(cancellationToken));
        }
    }

    /// <summary>
    /// Public, anonymous: what a stay would cost, or why those dates can't be booked. The answer is worked out
    /// here from the property's own rates; nothing a browser sends but the dates and the number of guests is used.
    /// </summary>
    public record GetStayQuoteQuery(string Slug, DateOnly CheckIn, DateOnly CheckOut, int Guests) : IRequest<StayQuoteModel>;

    public class GetStayQuoteQueryValidator : AbstractValidator<GetStayQuoteQuery>
    {
        public GetStayQuoteQueryValidator()
        {
            RuleFor(v => v.CheckIn).Must(d => d.Year is >= 2000 and <= 2200).WithMessage("Please choose your dates again.");
            RuleFor(v => v.CheckOut).Must(d => d.Year is >= 2000 and <= 2200).WithMessage("Please choose your dates again.");
        }
    }

    public class GetStayQuoteQueryHandler(ElysianContext context, TimeProvider timeProvider) : IRequestHandler<GetStayQuoteQuery, StayQuoteModel>
    {
        public const string NotAvailable = "Those dates aren't available. Please choose others.";

        public async Task<StayQuoteModel> Handle(GetStayQuoteQuery request, CancellationToken cancellationToken)
        {
            var property = await context.ListedStayAsync(request.Slug, cancellationToken);
            var result = StayQuoteCalculator.Quote(property.Pricing(), await context.SeasonsAsync(property.StayPropertyId, cancellationToken),
                request.CheckIn, request.CheckOut, request.Guests, property.Today(timeProvider));
            if (!result.Ok)
            {
                return new StayQuoteModel(false, null, result.Problem, result.Message);
            }
            if (await context.AnyTakenAsync(property.StayPropertyId, request.CheckIn, request.CheckOut, cancellationToken))
            {
                return new StayQuoteModel(false, null, StayQuoteProblems.Taken, NotAvailable);
            }
            return new StayQuoteModel(true, result.Quote, null, null);
        }
    }
}
