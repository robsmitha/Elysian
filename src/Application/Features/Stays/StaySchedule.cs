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
    /// <param name="Cents">What the night costs a guest before discounts; null while the property has no price</param>
    /// <param name="Own">It has a price of its own, in place of the usual one</param>
    /// <param name="Kept">Kept free after a stay: a guest can't have it, and the owner can</param>
    public sealed record StayFreeNight(DateOnly Night, long? Cents, bool Own, bool Kept);

    public sealed record StayScheduleRow(Guid PropertyId, string PropertyName, string Status, DateOnly Today, IReadOnlyList<StayBookingModel> Bookings, IReadOnlyList<StayBlockModel> Blocks,
        IReadOnlyList<StayFreeNight> Free);

    /// <param name="To">The day after the last night shown</param>
    public sealed record StayScheduleModel(DateOnly From, DateOnly To, IReadOnlyList<StayScheduleRow> Properties);

    /// <summary>Every property's nights side by side, with what each free one costs</summary>
    /// <param name="PropertyId">One property alone</param>
    [Authorize(Policy = PolicyNames.ProductRead)]
    public record GetStayScheduleQuery(DateOnly? From = null, int Days = 14, Guid? PropertyId = null) : IRequest<StayScheduleModel>;

    public class GetStayScheduleQueryHandler(ElysianContext context, TimeProvider timeProvider) : IRequestHandler<GetStayScheduleQuery, StayScheduleModel>
    {
        public const int MostDays = 366;

        public async Task<StayScheduleModel> Handle(GetStayScheduleQuery request, CancellationToken cancellationToken)
        {
            var from = request.From ?? DateOnly.FromDateTime(timeProvider.GetUtcNow().UtcDateTime);
            var to = from.AddDays(Math.Clamp(request.Days, 1, MostDays));
            var properties = await context.StayProperties.AsNoTracking().Where(p => !p.GalleryOnly && (request.PropertyId == null || p.StayPropertyId == request.PropertyId))
                .OrderBy(p => p.SortOrder).ThenBy(p => p.Name).ToListAsync(cancellationToken);
            var ids = properties.Select(p => p.StayPropertyId).ToList();
            var bookings = await context.StayBookings.AsNoTracking().Where(b => ids.Contains(b.StayPropertyId) && StayBookingStatuses.HasNights.Contains(b.Status) && b.CheckIn < to && b.CheckOut > from)
                .OrderBy(b => b.CheckIn).ToListAsync(cancellationToken);
            var models = (await context.WithOpenWorkAsync(await context.WithConflictsAsync([.. bookings.Select(b => b.ToModel())], cancellationToken), cancellationToken)).ToLookup(b => b.PropertyId);
            var feeds = await context.StayFeeds.AsNoTracking().Where(f => ids.Contains(f.StayPropertyId)).ToDictionaryAsync(f => f.StayFeedId, f => f.Name, cancellationToken);
            var blocks = (await context.StayBlocks.AsNoTracking().Where(b => ids.Contains(b.StayPropertyId) && b.Start < to && b.End > from).OrderBy(b => b.Start).ToListAsync(cancellationToken))
                .ToLookup(b => b.StayPropertyId, b => b.ToModel(b.StayFeedId is { } feed && feeds.TryGetValue(feed, out var name) ? name : null));
            var nights = (await context.StayNights.AsNoTracking().Where(n => ids.Contains(n.StayPropertyId) && n.Night >= from && n.Night < to).ToListAsync(cancellationToken)).ToLookup(n => n.StayPropertyId);
            var seasons = (await context.StayRates.AsNoTracking().Where(r => ids.Contains(r.StayPropertyId)).ToListAsync(cancellationToken)).ToLookup(r => r.StayPropertyId, r => r.ToSeason());
            var prices = (await context.StayNightPrices.AsNoTracking().Where(n => ids.Contains(n.StayPropertyId) && n.Night >= from && n.Night < to).ToListAsync(cancellationToken))
                .ToLookup(n => n.StayPropertyId);

            return new StayScheduleModel(from, to, [.. properties.Select(p =>
            {
                var id = p.StayPropertyId;
                var taken = nights[id].Where(n => !n.IsGap).Select(n => n.Night).ToHashSet();
                var kept = nights[id].Where(n => n.IsGap).Select(n => n.Night).ToHashSet();
                var own = prices[id].ToDictionary(n => n.Night, n => n.Cents);
                var pricing = p.Pricing() with { NightPrices = own };
                IReadOnlyList<StaySeason> rates = [.. seasons[id]];
                return new StayScheduleRow(id, p.Name, p.Status, p.Today(timeProvider), [.. models[id]], [.. blocks[id]],
                    [.. StayNights.Between(from, to).Where(night => !taken.Contains(night))
                        .Select(night => new StayFreeNight(night, pricing.Bookable ? StayQuoteCalculator.NightOf(pricing, rates, night).Cents : null, own.ContainsKey(night), kept.Contains(night)))]);
            })]);
        }
    }

    public static class StayNightActions
    {
        /// <summary>Give the nights a price of their own</summary>
        public const string Price = "price";

        /// <summary>Back to the property's usual price</summary>
        public const string Usual = "usual";
        public const string Close = "close";
        public const string Open = "open";

        public const string NoneFree = "None of those nights are free, so there was nothing to close.";
        public const string NoneClosed = "None of those nights are ones you closed. Dates from another site's calendar are opened there.";
    }

    /// <summary>Changes some nights at one property or several: what they cost, or whether they can be booked. Nights already booked are left alone.</summary>
    /// <param name="To">The day after the last night</param>
    /// <param name="Action">One of <see cref="StayNightActions"/></param>
    /// <param name="Days">Only these days of the week (0 is Sunday); left out, every night</param>
    /// <returns>How many nights it changed</returns>
    [Authorize(Policy = PolicyNames.ProductWrite)]
    public record SetStayNightsCommand(IReadOnlyList<Guid>? PropertyIds, DateOnly From, DateOnly To, string? Action, long? Cents = null, string? Note = null, IReadOnlyList<int>? Days = null) : IRequest<int>;

    public class SetStayNightsCommandValidator : AbstractValidator<SetStayNightsCommand>
    {
        public SetStayNightsCommandValidator()
        {
            RuleFor(v => v.PropertyIds).Must(p => p is { Count: >= 1 and <= StayProperty.MaxPerSite }).WithMessage("Choose at least one property.");
            RuleFor(v => v.To).Must((v, to) => to > v.From).WithMessage("Choose a last day that is after the first.")
                .Must((v, to) => to.DayNumber - v.From.DayNumber <= GetStayScheduleQueryHandler.MostDays).WithMessage("Choose a year or less at a time.");
            RuleFor(v => v.Action).Must(a => a is StayNightActions.Price or StayNightActions.Usual or StayNightActions.Close or StayNightActions.Open).WithMessage("Choose what to do with those nights.");
            RuleFor(v => v.Cents).Must(StayPricingRules.IsRate).When(v => v.Action == StayNightActions.Price).WithMessage(StayPricingRules.RateRange);
            RuleFor(v => v.Days).Must(StayPricingRules.AreDays).WithMessage("Choose days from the days of the week.");
            RuleFor(v => v.Note).Must(n => (SiteTestimonials.CleanLine(n)?.Length ?? 0) <= StayBlock.MaxNoteLength).WithMessage($"A note must be {StayBlock.MaxNoteLength} characters or fewer.");
        }
    }

    public class SetStayNightsCommandHandler(ElysianContext context, StayPropertyReader reader) : IRequestHandler<SetStayNightsCommand, int>
    {
        public async Task<int> Handle(SetStayNightsCommand request, CancellationToken cancellationToken)
        {
            var ids = request.PropertyIds!.Distinct().ToList();
            var properties = await context.StayProperties.AsNoTracking().Where(p => ids.Contains(p.StayPropertyId)).ToListAsync(cancellationToken);
            if (properties.Count != ids.Count)
            {
                throw new NotFoundException(StayProperties.NotFound);
            }
            var nights = StayNights.Between(request.From, request.To).Where(n => request.Days is not { Count: > 0 } days || days.Contains((int)n.DayOfWeek)).ToHashSet();
            var changed = request.Action is StayNightActions.Price or StayNightActions.Usual ? await PriceAsync(ids, nights, request, cancellationToken)
                : request.Action == StayNightActions.Close ? await CloseAsync(ids, nights, request, cancellationToken) : await OpenAsync(ids, nights, request, cancellationToken);
            if (request.Action is StayNightActions.Price or StayNightActions.Usual)
            {
                // "From $180 a night" is on the site's pages
                await reader.PublishAsync(properties.Any(p => p.Status == StayPropertyStatuses.Listed), cancellationToken);
            }
            return changed;
        }

        private async Task<int> PriceAsync(List<Guid> ids, HashSet<DateOnly> nights, SetStayNightsCommand request, CancellationToken cancellationToken)
        {
            var there = (await context.StayNightPrices.Where(n => ids.Contains(n.StayPropertyId) && n.Night >= request.From && n.Night < request.To).ToListAsync(cancellationToken))
                .Where(n => nights.Contains(n.Night)).ToList();
            if (request.Action == StayNightActions.Usual)
            {
                context.StayNightPrices.RemoveRange(there);
                await context.SaveChangesAsync(cancellationToken);
                return there.Count;
            }
            there.ForEach(n => n.Cents = request.Cents!.Value);
            var have = there.Select(n => (n.StayPropertyId, n.Night)).ToHashSet();
            context.StayNightPrices.AddRange(ids.SelectMany(id => nights.Where(n => !have.Contains((id, n))).Select(n => new StayNightPrice { StayNightPriceId = Guid.NewGuid(), StayPropertyId = id, Night = n, Cents = request.Cents!.Value })));
            try
            {
                await context.SaveChangesAsync(cancellationToken);
            }
            catch (DbUpdateException)
            {
                throw new ConflictException("Those prices were changed a moment ago. Reload the page and try again.");
            }
            return ids.Count * nights.Count;
        }

        private async Task<int> CloseAsync(List<Guid> ids, HashSet<DateOnly> nights, SetStayNightsCommand request, CancellationToken cancellationToken)
        {
            var closed = 0;
            foreach (var id in ids)
            {
                var taken = (await context.StayNights.Where(n => n.StayPropertyId == id && !n.IsGap && n.Night >= request.From && n.Night < request.To).Select(n => n.Night).ToListAsync(cancellationToken)).ToHashSet();
                foreach (var (start, end) in Runs(nights.Where(n => !taken.Contains(n))))
                {
                    var block = new StayBlock { StayBlockId = Guid.NewGuid(), StayPropertyId = id, Start = start, End = end, Note = SiteTestimonials.CleanLine(request.Note), Source = StayBlockSources.Owner };
                    context.StayBlocks.Add(block);
                    await context.TakeNightsAsync(id, start, end, null, block.StayBlockId, cancellationToken, StayNights.NotFree, overGaps: true);
                    closed += end.DayNumber - start.DayNumber;
                }
            }
            if (closed == 0)
            {
                throw new ConflictException(StayNightActions.NoneFree);
            }
            await context.SaveNightsAsync(cancellationToken, StayNights.NotFree);
            return closed;
        }

        /// <summary>Opens some of the nights an owner closed. What is left of each set of closed dates stays closed, as one set or two.</summary>
        private async Task<int> OpenAsync(List<Guid> ids, HashSet<DateOnly> nights, SetStayNightsCommand request, CancellationToken cancellationToken)
        {
            var opened = 0;
            foreach (var block in await context.StayBlocks.Where(b => ids.Contains(b.StayPropertyId) && b.StayFeedId == null && b.Start < request.To && b.End > request.From).ToListAsync(cancellationToken))
            {
                var rows = await context.StayNights.Where(n => n.StayBlockId == block.StayBlockId).ToListAsync(cancellationToken);
                var free = rows.Where(r => nights.Contains(r.Night)).ToList();
                if (free.Count == 0)
                {
                    continue;
                }
                opened += free.Count;
                context.StayNights.RemoveRange(free);
                var left = Runs(StayNights.Between(block.Start, block.End).Where(n => !nights.Contains(n))).ToList();
                if (left.Count == 0)
                {
                    block.IsDeleted = true;
                    continue;
                }
                (block.Start, block.End) = left[0];
                foreach (var (start, end) in left.Skip(1))
                {
                    var rest = new StayBlock { StayBlockId = Guid.NewGuid(), StayPropertyId = block.StayPropertyId, Start = start, End = end, Note = block.Note, Source = StayBlockSources.Owner };
                    context.StayBlocks.Add(rest);
                    rows.Where(r => r.Night >= start && r.Night < end).ToList().ForEach(r => r.StayBlockId = rest.StayBlockId);
                }
            }
            if (opened == 0)
            {
                throw new ConflictException(StayNightActions.NoneClosed);
            }
            await context.SaveNightsAsync(cancellationToken, StayNights.NotFree);
            return opened;
        }

        /// <summary>Nights in a row, each as its first night and the day after its last</summary>
        public static IEnumerable<(DateOnly Start, DateOnly End)> Runs(IEnumerable<DateOnly> nights)
        {
            DateOnly? start = null, end = null;
            foreach (var night in nights.Order())
            {
                if (start != null && night != end)
                {
                    yield return (start.Value, end!.Value);
                    start = null;
                }
                start ??= night;
                end = night.AddDays(1);
            }
            if (start != null)
            {
                yield return (start.Value, end!.Value);
            }
        }
    }
}
