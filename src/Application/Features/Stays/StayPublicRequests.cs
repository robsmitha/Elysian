using Elysian.Application.Exceptions;
using Elysian.Domain.Data;
using Elysian.Application.Interfaces;
using Elysian.Infrastructure.Context;
using Elysian.Infrastructure.Settings;
using FluentValidation;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace Elysian.Application.Features.Stays
{
    /// <summary>What a property's page needs to draw its calendar. Nothing in it says who has a night, or why.</summary>
    /// <param name="Bookable">False while the owner has set no price: the page offers a way to ask instead</param>
    /// <param name="CanBook">True when a guest can book on the site right now: the property has a price</param>
    /// <param name="Mode">
    /// "instant" when booking means paying now and the stay is theirs; "request" when the guest asks and the
    /// owner answers, which is also what a site that can't take a card payment right now falls back to
    /// </param>
    /// <param name="Today">Today's date where the property is</param>
    /// <param name="FirstCheckIn">The first day a guest booking now could arrive</param>
    /// <param name="LastCheckOut">The last day a stay booked now could end</param>
    /// <param name="CheckInDays">Days of the week (0 is Sunday) a stay may start on; empty for any</param>
    /// <param name="Taken">The nights that can't be booked, between today and the last check-out</param>
    /// <param name="IsTest">The visitor holds the site's test link: a booking made now is a test booking, and the page says so</param>
    public sealed record StayAvailabilityModel(string Slug, bool Bookable, DateOnly Today, DateOnly FirstCheckIn, DateOnly LastCheckOut, int MinNights, int MaxNights,
        int MaxGuests, IReadOnlyList<int> CheckInDays, IReadOnlyList<DateOnly> Taken, long? FromCents, string Currency, bool CanBook = false,
        string Mode = StayConfirmModes.Request, bool IsTest = false);

    /// <param name="Problem">One of <see cref="StayQuoteProblems"/> when there is no quote</param>
    /// <param name="Payment">
    /// When the stay would be paid for: everything at once, or a part now and the rest later. Its amounts are what the
    /// card is charged, so they include the security deposit, which rides on the last payment. With a quote only.
    /// </param>
    /// <param name="SecurityDepositCents">On top of the quote's total, and given back <paramref name="DepositReturnDays"/> days after check-out. 0 for none.</param>
    /// <param name="CancelTerms">What a guest gets back if they cancel, in sentences, as a stay booked now would have it</param>
    /// <param name="PayOnline">
    /// False when the site can't take a card payment right now. The guest asks, the host answers and arranges
    /// payment themselves, and a security deposit with it: there is then no <paramref name="Payment"/>, and
    /// nothing is taken or given back by the site.
    /// </param>
    /// <param name="IsTest">The visitor holds the site's test link: booking now makes a test booking, paid with a test card. The page says so.</param>
    public sealed record StayQuoteModel(bool Ok, StayQuote? Quote, string? Problem, string? Message, StayPayPlan? Payment = null, long SecurityDepositCents = 0,
        int DepositReturnDays = 0, IReadOnlyList<string>? CancelTerms = null, bool PayOnline = true, bool IsTest = false);

    public static class StayPublic
    {
        /// <summary>A place a visitor can ask to stay at: one that is on the site, and not there only for its photos</summary>
        public static async Task<StayProperty> ListedStayAsync(this ElysianContext context, string? slug, CancellationToken cancellationToken) =>
            await context.StayProperties.AsNoTracking().FirstOrDefaultAsync(p => p.Slug == slug && p.Status == StayPropertyStatuses.Listed && !p.GalleryOnly, cancellationToken)
                ?? throw new NotFoundException();

        public static async Task<List<StaySeason>> SeasonsAsync(this ElysianContext context, Guid propertyId, CancellationToken cancellationToken) =>
            [.. (await context.StayRates.AsNoTracking().Where(r => r.StayPropertyId == propertyId).ToListAsync(cancellationToken)).Select(r => r.ToSeason())];
    }

    /// <summary>
    /// Public, anonymous: which nights of a listed property are taken, and the rules a stay has to follow.
    /// Read from the database alone, so it answers whether or not any calendar elsewhere can be reached.
    /// </summary>
    /// <param name="TestKey">The key of the site's test link, when the visitor's browser holds one. Set by the host from a header.</param>
    public record GetStayAvailabilityQuery(string Slug, string? TestKey = null) : IRequest<StayAvailabilityModel>
    {
        // Keeps the key out of logging
        public override string ToString() => $"{nameof(GetStayAvailabilityQuery)} {{ Slug = {Slug} }}";
    }

    /// <param name="payments">Left out on a host that takes no payments: every booking is then a request</param>
    public class GetStayAvailabilityQueryHandler(ElysianContext context, TimeProvider timeProvider, StayPayments? payments = null, ITenantSettings<StaySettings>? settings = null)
        : IRequestHandler<GetStayAvailabilityQuery, StayAvailabilityModel>
    {
        public async Task<StayAvailabilityModel> Handle(GetStayAvailabilityQuery request, CancellationToken cancellationToken)
        {
            var property = await context.ListedStayAsync(request.Slug, cancellationToken);
            var pricing = property.Pricing();
            var today = property.Today(timeProvider);
            var last = pricing.LastCheckOut(today);

            var test = payments != null && payments.Tests(request.TestKey);
            var taken = await context.StayNights.AsNoTracking()
                .Where(n => n.StayPropertyId == property.StayPropertyId && n.Night >= today && n.Night < last)
                .OrderBy(n => n.Night)
                .Select(n => n.Night)
                .ToListAsync(cancellationToken);

            return new StayAvailabilityModel(property.Slug, pricing.Bookable, today, pricing.FirstCheckIn(today), last, pricing.MinNights, pricing.MaxNights,
                pricing.MaxGuests, [.. pricing.CheckInDays.Order()], taken,
                StayQuoteCalculator.FromCents(pricing, await context.SeasonsAsync(property.StayPropertyId, cancellationToken), today), StayQuoteCalculator.Currency,
                pricing.Bookable,
                pricing.Bookable && payments != null && StayConfirmModes.Normalize(settings?.Value.ConfirmMode) == StayConfirmModes.Instant
                    && await payments.CanBookAsync(test, cancellationToken) ? StayConfirmModes.Instant : StayConfirmModes.Request,
                test);
        }
    }

    /// <summary>
    /// Public, anonymous: what a stay would cost, or why those dates can't be booked. The answer is worked out
    /// here from the property's own rates; nothing a browser sends but the dates and the number of guests is used.
    /// </summary>
    /// <param name="TestKey">As on <see cref="GetStayAvailabilityQuery"/></param>
    public record GetStayQuoteQuery(string Slug, DateOnly CheckIn, DateOnly CheckOut, int Guests, string? TestKey = null) : IRequest<StayQuoteModel>
    {
        // Keeps the key out of logging
        public override string ToString() => $"{nameof(GetStayQuoteQuery)} {{ Slug = {Slug}, CheckIn = {CheckIn:O}, CheckOut = {CheckOut:O} }}";
    }

    public class GetStayQuoteQueryValidator : AbstractValidator<GetStayQuoteQuery>
    {
        public GetStayQuoteQueryValidator()
        {
            RuleFor(v => v.CheckIn).Must(d => d.Year is >= 2000 and <= 2200).WithMessage("Please choose your dates again.");
            RuleFor(v => v.CheckOut).Must(d => d.Year is >= 2000 and <= 2200).WithMessage("Please choose your dates again.");
        }
    }

    /// <param name="payments">Left out on a host that takes no payments: the host of every stay arranges payment themselves</param>
    public class GetStayQuoteQueryHandler(ElysianContext context, TimeProvider timeProvider, StayPayments? payments = null, ITenantSettings<StaySettings>? settings = null)
        : IRequestHandler<GetStayQuoteQuery, StayQuoteModel>
    {
        public const string NotAvailable = "Those dates aren't available. Please choose others.";

        public async Task<StayQuoteModel> Handle(GetStayQuoteQuery request, CancellationToken cancellationToken)
        {
            var property = await context.ListedStayAsync(request.Slug, cancellationToken);
            var today = property.Today(timeProvider);
            var result = StayQuoteCalculator.Quote(property.Pricing(), await context.SeasonsAsync(property.StayPropertyId, cancellationToken),
                request.CheckIn, request.CheckOut, request.Guests, today);
            if (!result.Ok)
            {
                return new StayQuoteModel(false, null, result.Problem, result.Message);
            }
            if (await context.AnyTakenAsync(property.StayPropertyId, request.CheckIn, request.CheckOut, cancellationToken))
            {
                return new StayQuoteModel(false, null, StayQuoteProblems.Taken, NotAvailable);
            }
            var site = settings?.Value ?? new StaySettings();
            // What a card would be charged is only said where a card can be: the page must not promise an amount "to confirm" that nobody will take
            var test = payments != null && payments.Tests(request.TestKey);
            var online = payments != null && await payments.CanBookAsync(test, cancellationToken);
            return new StayQuoteModel(true, result.Quote, null, null,
                online ? StayPayPlan.For(site, result.Quote!.TotalCents, request.CheckIn, today, property.SecurityDepositCents) : null, property.SecurityDepositCents,
                Math.Clamp(site.DepositReturnDays, StaySettings.MinDepositReturnDays, StaySettings.MaxDepositReturnDays),
                StayCancelTerms.Describe(StayCancelTerms.For(site.CancelPolicy)), online, test);
        }
    }
}
