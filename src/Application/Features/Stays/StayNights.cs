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

        public static Task<bool> AnyTakenAsync(this ElysianContext context, Guid propertyId, DateOnly checkIn, DateOnly checkOut, CancellationToken cancellationToken) =>
            context.StayNights.AnyAsync(n => n.StayPropertyId == propertyId && n.Night >= checkIn && n.Night < checkOut, cancellationToken);

        /// <summary>Tracks a row for each night, for a stay or for a block. Nothing is saved: save with <see cref="SaveNightsAsync"/>.</summary>
        /// <param name="message">What to say when a night is already taken</param>
        public static async Task TakeNightsAsync(this ElysianContext context, Guid propertyId, DateOnly checkIn, DateOnly checkOut, Guid? bookingId, Guid? blockId,
            CancellationToken cancellationToken, string message = Taken)
        {
            if (await context.AnyTakenAsync(propertyId, checkIn, checkOut, cancellationToken))
            {
                throw new ConflictException(message);
            }
            context.StayNights.AddRange(Between(checkIn, checkOut).Select(night => new StayNight
            {
                StayPropertyId = propertyId, Night = night, StayBookingId = bookingId, StayBlockId = blockId,
            }));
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
