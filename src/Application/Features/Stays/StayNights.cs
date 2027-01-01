using Elysian.Application.Exceptions;
using Elysian.Domain.Data;
using Elysian.Infrastructure.Context;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace Elysian.Application.Features.Stays
{
    /// <summary>
    /// Taking nights and giving them back. A stay from check-in to check-out has the nights from check-in up
    /// to, not including, check-out, so the day one guest leaves is a day another can arrive.
    ///
    /// The check here is a courtesy: it gives the usual case a clear answer. What makes a double booking
    /// impossible is the unique index on property and night, which the database enforces whatever two
    /// requests do at the same moment; <see cref="SaveNightsAsync"/> turns its refusal into the same answer.
    /// </summary>
    public static class StayNights
    {
        public const string Taken = "Those dates were just taken. Please choose others.";
        public const string NotFree = "Some of those nights are already taken.";

        public static IEnumerable<DateOnly> Between(DateOnly checkIn, DateOnly checkOut)
        {
            for (var night = checkIn; night < checkOut; night = night.AddDays(1))
            {
                yield return night;
            }
        }

        /// <summary>
        /// Whether a guest can't have these nights: one of them is taken or kept free, or somebody arrives
        /// before the nights the property keeps free after each stay would be over
        /// </summary>
        /// <param name="gapNights">The nights the property keeps free after a stay</param>
        public static async Task<bool> AnyTakenAsync(this ElysianContext context, Guid propertyId, DateOnly checkIn, DateOnly checkOut, CancellationToken cancellationToken, int gapNights = 0)
        {
            var until = checkOut.AddDays(gapNights);
            return await context.StayNights.AnyAsync(n => n.StayPropertyId == propertyId && n.Night >= checkIn && n.Night < checkOut, cancellationToken)
                || (gapNights > 0 && await context.SomebodySleeps(propertyId).AnyAsync(n => n.Night >= checkOut && n.Night < until, cancellationToken));
        }

        /// <summary>The nights a guest is there, whichever site they booked on: not the ones kept free, and not ones the owner closed</summary>
        public static IQueryable<StayNight> SomebodySleeps(this ElysianContext context, Guid propertyId) =>
            context.StayNights.Where(n => n.StayPropertyId == propertyId && !n.IsGap
                && (n.StayBookingId != null || context.StayBlocks.Any(b => b.StayBlockId == n.StayBlockId && b.StayFeedId != null)));

        /// <summary>Tracks a row for each night, for a stay or for a block. Nothing is saved: save with <see cref="SaveNightsAsync"/>.</summary>
        /// <param name="message">What to say when a night is already taken</param>
        /// <param name="gapNights">
        /// Nights to keep free after it. A guest's stay is refused where somebody arrives in them; an owner's
        /// keeps whichever of them are free.
        /// </param>
        /// <param name="overGaps">The owner's own choice, which can take a night that was only being kept free</param>
        /// <param name="changeId">Held for a change of the stay that isn't paid for yet</param>
        public static async Task TakeNightsAsync(this ElysianContext context, Guid propertyId, DateOnly checkIn, DateOnly checkOut, Guid? bookingId, Guid? blockId,
            CancellationToken cancellationToken, string message = Taken, int gapNights = 0, bool overGaps = false, Guid? changeId = null)
        {
            var until = checkOut.AddDays(gapNights);
            var there = await context.StayNights.Where(n => n.StayPropertyId == propertyId && n.Night >= checkIn && n.Night < until).ToListAsync(cancellationToken);
            // Ones this very request is already giving up are free
            there.RemoveAll(n => context.Entry(n).State == EntityState.Deleted);
            var inTheWay = there.Where(n => n.Night < checkOut).ToList();
            if (inTheWay.Any(n => !overGaps || !n.IsGap)
                || (!overGaps && gapNights > 0 && await context.AnyArrivesAsync(propertyId, checkOut, until, there, cancellationToken)))
            {
                throw new ConflictException(message);
            }

            // Removed and added, never changed in place: the database then lets only one of two requests have the night
            context.StayNights.RemoveRange(inTheWay);
            var taken = there.Where(n => n.Night >= checkOut).Select(n => n.Night).ToHashSet();
            context.StayNights.AddRange(Between(checkIn, until).Where(night => !taken.Contains(night)).Select(night => new StayNight
            {
                StayPropertyId = propertyId, Night = night, StayBookingId = bookingId, StayBlockId = blockId, StayChangeId = changeId, IsGap = night >= checkOut,
            }));
        }

        private static async Task<bool> AnyArrivesAsync(this ElysianContext context, Guid propertyId, DateOnly from, DateOnly until, List<StayNight> there, CancellationToken cancellationToken)
        {
            var kept = there.Select(n => n.Night).ToHashSet();
            return (await context.SomebodySleeps(propertyId).Where(n => n.Night >= from && n.Night < until).Select(n => n.Night).ToListAsync(cancellationToken)).Any(kept.Contains);
        }

        /// <summary>
        /// Brings the nights a property keeps free level with its setting and with who is staying: added after
        /// each stay and each reservation from another site where the nights are free, and taken away where they
        /// are no longer wanted. Only from today on. Saved here; when something else writes the same nights in
        /// this moment nothing is changed, and the next run sees to it.
        /// </summary>
        public static async Task LayGapsAsync(this ElysianContext context, StayProperty property, TimeProvider timeProvider, CancellationToken cancellationToken)
        {
            var today = property.Today(timeProvider);
            var gap = Math.Clamp(property.GapNights, 0, StayDetails.MostGapNights);
            var nights = await context.StayNights.Where(n => n.StayPropertyId == property.StayPropertyId && n.Night >= today).ToListAsync(cancellationToken);
            if (gap == 0 && !nights.Any(n => n.IsGap))
            {
                return;
            }

            var changing = nights.Where(n => n.StayChangeId != null).Select(n => n.StayBookingId).ToHashSet();
            var wanted = new Dictionary<DateOnly, (Guid? Booking, Guid? Block)>();
            if (gap > 0)
            {
                var from = today.AddDays(-gap);
                var stays = await context.StayBookings.AsNoTracking()
                    .Where(b => b.StayPropertyId == property.StayPropertyId && StayBookingStatuses.HasNights.Contains(b.Status) && b.CheckOut > from)
                    .Select(b => new { Id = b.StayBookingId, b.CheckIn, b.CheckOut }).ToListAsync(cancellationToken);
                var blocks = (await context.StayBlocks.AsNoTracking().Where(b => b.StayPropertyId == property.StayPropertyId && b.StayFeedId != null && b.End > from).ToListAsync(cancellationToken))
                    .Where(b => b.IsSomebodyStaying() && stays.All(s => s.CheckOut != b.End && s.CheckOut != b.Start)).ToList();
                foreach (var (booking, block, end) in stays.Where(s => !changing.Contains(s.Id)).Select(s => ((Guid?)s.Id, (Guid?)null, s.CheckOut))
                    .Concat(blocks.Select(b => ((Guid?)null, (Guid?)b.StayBlockId, b.End))))
                {
                    foreach (var night in Between(end < today ? today : end, end.AddDays(gap)))
                    {
                        wanted.TryAdd(night, (booking, block));
                    }
                }
            }

            context.StayNights.RemoveRange(nights.Where(n => n.IsGap && n.StayChangeId == null && !changing.Contains(n.StayBookingId)
                && (!wanted.TryGetValue(n.Night, out var whose) || whose != (n.StayBookingId, n.StayBlockId))));
            var taken = nights.Where(n => context.Entry(n).State != EntityState.Deleted).Select(n => n.Night).ToHashSet();
            context.StayNights.AddRange(wanted.Where(w => !taken.Contains(w.Key)).Select(w => new StayNight
            {
                StayPropertyId = property.StayPropertyId, Night = w.Key, StayBookingId = w.Value.Booking, StayBlockId = w.Value.Block, IsGap = true,
            }));
            try
            {
                await context.SaveChangesAsync(cancellationToken);
            }
            catch (Exception ex) when (ex is DbUpdateException || IsDeadlock(ex))
            {
                foreach (var entry in context.ChangeTracker.Entries<StayNight>().Where(e => e.State != EntityState.Unchanged).ToList())
                {
                    entry.State = EntityState.Detached;
                }
            }
        }

        /// <summary>
        /// Whether what another site's calendar holds is a guest, going by what that site calls it. Airbnb and
        /// Vrbo also send dates their owner closed; Booking.com calls every reservation "CLOSED - Not available".
        /// </summary>
        public static bool IsSomebodyStaying(this StayBlock block)
        {
            if (block.StayFeedId == null)
            {
                return false;
            }
            var note = block.Note ?? string.Empty;
            return note.StartsWith("CLOSED", StringComparison.OrdinalIgnoreCase)
                || !(note.Contains("not available", StringComparison.OrdinalIgnoreCase) || note.Contains("unavailable", StringComparison.OrdinalIgnoreCase)
                    || note.Contains("blocked", StringComparison.OrdinalIgnoreCase));
        }

        /// <summary>
        /// Saves a stay or a block with its nights, all or nothing. When another request took one of the nights
        /// in the same moment, the database refuses the whole save and the answer is the same as if the check had caught it.
        /// </summary>
        public static async Task SaveNightsAsync(this ElysianContext context, CancellationToken cancellationToken, string message = Taken)
        {
            try
            {
                await context.SaveChangesAsync(cancellationToken);
            }
            catch (Exception ex) when (IsNightTaken(ex) || IsDeadlock(ex))
            {
                // A deadlock here is two requests writing the same property's nights in the same moment, and
                // this one was the one stopped: nothing of it was saved, and the nights are the other's
                throw new ConflictException(message);
            }
        }

        /// <summary>Whether a save failed because a night already had a row: SQL Server's duplicate-key errors, on this index</summary>
        public static bool IsNightTaken(Exception ex) =>
            Sql(ex) is { Number: 2601 or 2627 } sql && sql.Message.Contains(StayNight.Configuration.UniqueIndex, StringComparison.OrdinalIgnoreCase);

        /// <summary>Whether a save was the one SQL Server stopped so that another, writing the same rows, could finish</summary>
        public static bool IsDeadlock(Exception ex) => Sql(ex) is { Number: 1205 };

        /// <summary>The database's own error, however it was wrapped on the way up</summary>
        private static SqlException? Sql(Exception? ex)
        {
            for (var depth = 0; ex != null && depth < 5; ex = ex.InnerException, depth++)
            {
                if (ex is SqlException sql)
                {
                    return sql;
                }
            }
            return null;
        }

        /// <summary>Gives a stay's nights back. Tracked, not saved.</summary>
        public static async Task FreeBookingNightsAsync(this ElysianContext context, Guid bookingId, CancellationToken cancellationToken) =>
            context.StayNights.RemoveRange(await context.StayNights.Where(n => n.StayBookingId == bookingId).ToListAsync(cancellationToken));

        /// <summary>Gives a block's nights back. Tracked, not saved.</summary>
        public static async Task FreeBlockNightsAsync(this ElysianContext context, Guid blockId, CancellationToken cancellationToken) =>
            context.StayNights.RemoveRange(await context.StayNights.Where(n => n.StayBlockId == blockId).ToListAsync(cancellationToken));
    }
}
