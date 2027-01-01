using System.Globalization;
using System.Text;
using Elysian.Application.Exceptions;
using Elysian.Application.Features.Shop;
using Elysian.Domain.Data;
using Elysian.Domain.Security;
using Elysian.Infrastructure.Context;
using FluentValidation;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace Elysian.Application.Features.Stays
{
    /// <summary>How a property did, or all of them. Money is whole cents.</summary>
    /// <param name="Nights">Slept there, whichever site they were booked on</param>
    /// <param name="Open">Nights that could have been: every one but those the owner closed</param>
    /// <param name="FullPercent">Of the open nights, how many were slept; null when none was open</param>
    /// <param name="Stays">Guests who arrived in the period</param>
    /// <param name="NightCents">The average a night brought in, of stays booked here, after discounts; null when there was none</param>
    /// <param name="RoomCents">What nights slept in the period brought in</param>
    /// <param name="FeesCents">Cleaning, pets, extras, and anything asked for or given back later, for stays that began in the period</param>
    /// <param name="KeptCents">Kept from stays called off, and out of security deposits</param>
    /// <param name="ElsewhereCents">What the owner typed in for stays booked on other sites</param>
    /// <param name="ElsewhereUnknown">Stays booked on other sites with no amount typed in: in the nights, and in no sum</param>
    /// <param name="EarnedCents">Nights, fees, what was kept and what was typed in. No taxes.</param>
    public sealed record StayReportRow(Guid? PropertyId, string Name, int Nights, int Open, decimal? FullPercent, int Stays, long? NightCents, long RoomCents, long FeesCents, long KeptCents,
        long ElsewhereCents, int ElsewhereNights, int ElsewhereUnknown, long EarnedCents, long TaxCents);

    public sealed record StayReportMonth(DateOnly Month, int Nights, long EarnedCents);

    /// <param name="Elsewhere">Stays booked on other sites that began in the period, for typing in what they earned</param>
    public sealed record StayReportModel(DateOnly From, DateOnly To, StayReportRow All, IReadOnlyList<StayReportRow> Properties, IReadOnlyList<StayReportMonth> Months,
        IReadOnlyList<StayElsewhereModel> Elsewhere);

    public sealed record StayElsewhereModel(Guid Id, Guid PropertyId, string PropertyName, string? Site, DateOnly Start, DateOnly End, long? EarnedCents);

    public static class StayReports
    {
        public const int MaxDays = 366;

        /// <summary>
        /// A stay's price in three parts that always add up to it: its nights after discounts, its taxes, and
        /// everything else (cleaning, pets, extras, and what was asked for or given back later)
        /// </summary>
        internal static (long Room, long Fees, long Tax) Parts(StayBooking booking)
        {
            if (StayPricingRead.Quote(booking.QuoteJson) is not { } quote)
            {
                return (booking.TotalCents, 0, 0);
            }
            var room = quote.NightsCents - (quote.Discount?.Cents ?? 0) - (quote.Code?.Cents ?? 0) + quote.ExtraGuestsCents;
            return (room, booking.TotalCents - room - quote.TaxCents, quote.TaxCents);
        }

        /// <summary>The share of an amount that belongs to some of a stay's nights. All its shares together are the amount, to the cent.</summary>
        internal static long Share(long cents, DateOnly checkIn, DateOnly checkOut, DateOnly from, DateOnly until)
        {
            var nights = checkOut.DayNumber - checkIn.DayNumber;
            long UpTo(DateOnly day) => cents * Math.Clamp(day.DayNumber - checkIn.DayNumber, 0, nights) / nights;
            return nights <= 0 ? 0 : UpTo(until) - UpTo(from);
        }

        private static int Overlap(DateOnly start, DateOnly end, DateOnly from, DateOnly until) =>
            Math.Max(0, Math.Min(end.DayNumber, until.DayNumber) - Math.Max(start.DayNumber, from.DayNumber));

        internal static async Task<StayReportModel> StayReportAsync(this ElysianContext context, DateOnly first, DateOnly last, Guid? propertyId, CancellationToken cancellationToken)
        {
            var until = last.AddDays(1);
            var properties = await context.StayProperties.AsNoTracking().Where(p => !p.GalleryOnly && (propertyId == null || p.StayPropertyId == propertyId)).OrderBy(p => p.SortOrder).ThenBy(p => p.Name)
                .Select(p => new { Id = p.StayPropertyId, p.Name }).ToListAsync(cancellationToken);
            var names = properties.ToDictionary(p => p.Id, p => p.Name);
            var stays = await context.StayBookings.AsNoTracking().Where(b => !b.IsTest && (propertyId == null || b.StayPropertyId == propertyId) && b.CheckIn < until && b.CheckOut > first
                && (b.Status == StayBookingStatuses.Confirmed || b.Status == StayBookingStatuses.Cancelled)).ToListAsync(cancellationToken);
            var feeds = await context.StayFeeds.AsNoTracking().ToDictionaryAsync(f => f.StayFeedId, f => f.Name, cancellationToken);
            var blocks = await context.StayBlocks.AsNoTracking().Where(b => (propertyId == null || b.StayPropertyId == propertyId) && b.Start < until && b.End > first).ToListAsync(cancellationToken);
            var confirmed = stays.Where(s => s.Status == StayBookingStatuses.Confirmed).ToList();
            // One that lies over a stay booked here is that stay, read back from the other site
            var elsewhere = blocks.Where(b => b.IsSomebodyStaying() && !confirmed.Any(s => s.StayPropertyId == b.StayPropertyId && s.CheckIn < b.End && b.Start < s.CheckOut))
                .DistinctBy(b => (b.StayPropertyId, b.Start, b.End)).ToList();

            StayReportRow Row(Guid? id, string name, DateOnly from, DateOnly to)
            {
                bool Here(Guid property) => id == null ? names.ContainsKey(property) : property == id;
                bool Begins(DateOnly day) => day >= from && day < to;
                var (nights, own, arrived, room, fees, tax, kept) = (0, 0, 0, 0L, 0L, 0L, 0L);
                foreach (var stay in stays.Where(s => Here(s.StayPropertyId)))
                {
                    if (stay.Status == StayBookingStatuses.Cancelled)
                    {
                        kept += Begins(stay.CheckIn) ? Math.Max(0, stay.PaidCents + stay.DepositPaidCents - (stay.RefundedCents ?? 0)) : 0;
                        continue;
                    }
                    var parts = Parts(stay);
                    own += Overlap(stay.CheckIn, stay.CheckOut, from, to);
                    room += Share(parts.Room, stay.CheckIn, stay.CheckOut, from, to);
                    if (Begins(stay.CheckIn))
                    {
                        (arrived, fees, tax, kept) = (arrived + 1, fees + parts.Fees, tax + parts.Tax, kept + stay.DepositKeptCents);
                    }
                }
                var others = elsewhere.Where(b => Here(b.StayPropertyId)).ToList();
                var otherNights = others.Sum(b => Overlap(b.Start, b.End, from, to));
                var otherCents = others.Sum(b => Share(b.EarnedCents ?? 0, b.Start, b.End, from, to));
                nights = own + otherNights;
                arrived += others.Count(b => Begins(b.Start));
                var closed = blocks.Where(b => Here(b.StayPropertyId) && (b.StayFeedId == null || !b.IsSomebodyStaying())).GroupBy(b => b.StayPropertyId)
                    .Sum(g => g.SelectMany(b => StayNights.Between(b.Start < from ? from : b.Start, b.End > to ? to : b.End)).Distinct()
                        .Count(n => !confirmed.Any(s => s.StayPropertyId == g.Key && s.CheckIn <= n && n < s.CheckOut) && !others.Any(o => o.StayPropertyId == g.Key && o.Start <= n && n < o.End)));
                var open = Math.Max(0, (to.DayNumber - from.DayNumber) * (id == null ? properties.Count : 1) - closed);
                return new StayReportRow(id, name, nights, open, open == 0 ? null : Math.Round(Math.Min(100m, nights * 100m / open), 1, MidpointRounding.AwayFromZero), arrived,
                    own == 0 ? null : (long)Math.Round(room / (decimal)own, 0, MidpointRounding.AwayFromZero), room, fees, kept, otherCents, otherNights,
                    others.Count(b => Begins(b.Start) && b.EarnedCents == null), room + fees + kept + otherCents, tax);
            }

            var months = new List<StayReportMonth>();
            for (var month = new DateOnly(first.Year, first.Month, 1); month < until; month = month.AddMonths(1))
            {
                var row = Row(null, string.Empty, month < first ? first : month, month.AddMonths(1) > until ? until : month.AddMonths(1));
                months.Add(new StayReportMonth(month, row.Nights, row.EarnedCents));
            }
            return new StayReportModel(first, last, Row(null, "All properties", first, until), [.. properties.Select(p => Row(p.Id, p.Name, first, until))], months,
                [.. elsewhere.Where(b => b.Start >= first && names.ContainsKey(b.StayPropertyId)).OrderBy(b => b.Start).Select(b => new StayElsewhereModel(b.StayBlockId, b.StayPropertyId,
                    names[b.StayPropertyId], b.StayFeedId is { } feed ? feeds.GetValueOrDefault(feed) : null, b.Start, b.End, b.EarnedCents))]);
        }
    }

    public class StayReportDays<T> : AbstractValidator<T>
    {
        protected StayReportDays(Func<T, DateOnly> from, Func<T, DateOnly> to)
        {
            RuleFor(v => v).Must(v => to(v) >= from(v)).OverridePropertyName("To").WithMessage("The last day must be on or after the first.")
                .Must(v => to(v).DayNumber - from(v).DayNumber < StayReports.MaxDays).OverridePropertyName("To").WithMessage("Choose a year or less at a time.")
                .Must(v => from(v).Year is >= 2020 and < 2200 && to(v).Year < 2200).OverridePropertyName("From").WithMessage("Choose the first day again.");
        }
    }

    [Authorize(Policy = PolicyNames.ProductRead)]
    public record GetStayReportQuery(DateOnly From, DateOnly To, Guid? PropertyId = null) : IRequest<StayReportModel>;

    public class GetStayReportQueryValidator() : StayReportDays<GetStayReportQuery>(v => v.From, v => v.To);

    public class GetStayReportQueryHandler(ElysianContext context) : IRequestHandler<GetStayReportQuery, StayReportModel>
    {
        public Task<StayReportModel> Handle(GetStayReportQuery request, CancellationToken cancellationToken) =>
            context.StayReportAsync(request.From, request.To, request.PropertyId, cancellationToken);
    }

    /// <summary>What a stay booked on another site earned, as its owner reads it there</summary>
    [Authorize(Policy = PolicyNames.ProductWrite)]
    public record SetStayBlockEarnedCommand(Guid Id, long? Cents) : IRequest;

    public class SetStayBlockEarnedCommandValidator : AbstractValidator<SetStayBlockEarnedCommand>
    {
        public SetStayBlockEarnedCommandValidator() => RuleFor(v => v.Cents).Must(c => c is null or (>= 0 and <= 100_000_000)).WithMessage("The amount must be between $0 and $1,000,000.");
    }

    public class SetStayBlockEarnedCommandHandler(ElysianContext context) : IRequestHandler<SetStayBlockEarnedCommand>
    {
        public async Task Handle(SetStayBlockEarnedCommand request, CancellationToken cancellationToken)
        {
            var block = await context.StayBlocks.FirstOrDefaultAsync(b => b.StayBlockId == request.Id && b.StayFeedId != null, cancellationToken) ?? throw new NotFoundException(StayBookings.BlockNotFound);
            block.EarnedCents = request.Cents;
            await context.SaveChangesAsync(cancellationToken);
        }
    }

    /// <summary>The report's stays, one a line, as a file for a spreadsheet</summary>
    [Authorize(Policy = PolicyNames.ProductRead)]
    public record DownloadStayReportQuery(DateOnly From, DateOnly To, Guid? PropertyId = null) : IRequest<ShopItemsFile>;

    public class DownloadStayReportQueryValidator() : StayReportDays<DownloadStayReportQuery>(v => v.From, v => v.To);

    public class DownloadStayReportQueryHandler(ElysianContext context) : IRequestHandler<DownloadStayReportQuery, ShopItemsFile>
    {
        public async Task<ShopItemsFile> Handle(DownloadStayReportQuery request, CancellationToken cancellationToken)
        {
            static string Day(DateOnly day) => day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            var report = await context.StayReportAsync(request.From, request.To, request.PropertyId, cancellationToken);
            var stays = await context.StayBookings.AsNoTracking().Where(b => !b.IsTest && (request.PropertyId == null || b.StayPropertyId == request.PropertyId) && b.CheckIn >= request.From && b.CheckIn <= request.To
                && (b.Status == StayBookingStatuses.Confirmed || (b.Status == StayBookingStatuses.Cancelled && b.PaidCents + b.DepositPaidCents > (b.RefundedCents ?? 0)))).OrderBy(b => b.CheckIn).ToListAsync(cancellationToken);
            var text = new StringBuilder(ShopItemFiles.Row(["Arrives", "Leaves", "Nights", "Property", "Booked on", "Booking", "Guest", "Nights cost", "Fees", "Kept", "Taxes", "Total"]));
            var rows = stays.Select(s =>
            {
                var (room, fees, tax) = s.Status == StayBookingStatuses.Confirmed ? StayReports.Parts(s) : (0, 0, 0);
                var kept = s.Status == StayBookingStatuses.Confirmed ? s.DepositKeptCents : s.PaidCents + s.DepositPaidCents - (s.RefundedCents ?? 0);
                return (s.CheckIn, Row: ShopItemFiles.Row([Day(s.CheckIn), Day(s.CheckOut), s.Status == StayBookingStatuses.Confirmed ? (s.CheckOut.DayNumber - s.CheckIn.DayNumber).ToString(CultureInfo.InvariantCulture) : "Cancelled",
                    s.PropertyName, "Your site", s.Reference, s.GuestName, ShopItemFiles.Money(room), ShopItemFiles.Money(fees), ShopItemFiles.Money(kept), ShopItemFiles.Money(tax),
                    ShopItemFiles.Money(room + fees + kept + tax)]));
            }).Concat(report.Elsewhere.Select(e => (e.Start, Row: ShopItemFiles.Row([Day(e.Start), Day(e.End), (e.End.DayNumber - e.Start.DayNumber).ToString(CultureInfo.InvariantCulture), e.PropertyName, e.Site, null, null,
                ShopItemFiles.Money(e.EarnedCents), null, null, null, ShopItemFiles.Money(e.EarnedCents)]))));
            foreach (var (_, row) in rows.OrderBy(r => r.Item1))
            {
                text.Append(row);
            }
            return new($"stays-{Day(request.From)}-to-{Day(request.To)}.csv", text.ToString());
        }
    }
}
