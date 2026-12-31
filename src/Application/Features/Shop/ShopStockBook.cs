using Elysian.Application.Exceptions;
using Elysian.Application.Interfaces;
using Elysian.Domain.Data;
using Elysian.Infrastructure.Context;
using FluentValidation.Results;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace Elysian.Application.Features.Shop
{
    /// <summary>One combination at one location: what a count is of</summary>
    public readonly record struct ShopStockAt(Guid LocationId, Guid VariantId);

    /// <summary>
    /// The rows one change may touch, held while it is made. Each number is changed here and nowhere else in the
    /// change, always with its line in the history.
    /// </summary>
    public sealed class ShopStockSheet(ElysianContext context, IReadOnlyDictionary<ShopStockAt, ShopStock> rows, DateTimeOffset now)
    {
        public string? Key { get; init; }
        public string? By { get; init; }
        public string? Note { get; init; }
        public DateTimeOffset Now => now;

        public ShopStock Row(Guid location, Guid variant) => rows[new(location, variant)];

        /// <summary>Changes what can be sold. A location that wasn't counting it starts to.</summary>
        public void Sell(Guid location, Guid variant, int difference, string reason, Guid? source = null, Guid? other = null, Guid? order = null)
        {
            var row = Row(location, variant);
            row.Available = (row.Available ?? 0) + difference;
            if (row.Available > ShopStock.MaxCount)
            {
                throw ShopStockBook.Refused(ShopStocks.TooMany);
            }
            Write(location, variant, ShopStockBuckets.Sell, difference, row.Available, reason, source, other, order);
        }

        /// <summary>Changes what is there and not for sale</summary>
        public void Aside(Guid location, Guid variant, int difference, string reason, Guid? source = null, Guid? order = null)
        {
            var row = Row(location, variant);
            row.SetAside = Math.Max(0, row.SetAside + difference);
            Write(location, variant, ShopStockBuckets.Aside, difference, row.SetAside, reason, source, null, order);
        }

        private void Write(Guid location, Guid variant, string bucket, int quantity, int? after, string reason, Guid? source, Guid? other, Guid? order) =>
            context.ShopStockMoves.Add(new ShopStockMove
            {
                ShopStockMoveId = Guid.NewGuid(), ShopVariantId = variant, BusinessLocationId = location, Bucket = bucket, Quantity = quantity, After = after, Reason = reason,
                Note = Note, By = By, At = now, RequestKey = Key, SourceId = source, OtherLocationId = other, ShopOrderId = order,
            });
    }

    /// <summary>
    /// How every change to a count is made, but an order taking and giving back its own: the rows are held first, so
    /// what is read next is the truth and an order wanting one of them waits; the change is made once however often
    /// it was sent; and all of it is saved with its history, or none of it.
    /// </summary>
    public class ShopStockBook(ElysianContext context, TimeProvider clock)
    {
        public static CustomValidationException Refused(string message, string field = "Changes") => new([new ValidationFailure(field, message)]);

        /// <param name="places">Every row the change may touch. Made first when a location has never had one.</param>
        /// <param name="made">Whether this same press has been dealt with already</param>
        /// <param name="change">Reads what it needs and changes it. Nothing read before this began may be used in it: it can run twice.</param>
        /// <param name="index">Another unique index that says another copy of this press got there first</param>
        /// <param name="hold">Holds something else the change reads and writes, before the counts: an update that changes nothing</param>
        /// <returns>False when it had been made already, or something got there first: nothing was changed then</returns>
        public async Task<bool> OnceAsync(IReadOnlyCollection<ShopStockAt> places, Func<Task<bool>> made, Func<ShopStockSheet, Task> change, string? key, string? by, string? note,
            CancellationToken cancellationToken, string? index = null, Func<Task>? hold = null)
        {
            var wanted = places.Distinct().OrderBy(p => p.LocationId).ThenBy(p => p.VariantId).ToList();
            var byLocation = wanted.GroupBy(p => p.LocationId).Select(g => (Location: g.Key, Variants: g.Select(p => p.VariantId).ToList())).ToList();
            await EnsureRowsAsync(byLocation, cancellationToken);

            async Task ApplyAsync()
            {
                var rows = new Dictionary<ShopStockAt, ShopStock>();
                foreach (var (location, variants) in byLocation)
                {
                    foreach (var row in await context.ShopStock.Where(s => s.BusinessLocationId == location && variants.Contains(s.ShopVariantId)).ToListAsync(cancellationToken))
                    {
                        rows[new(location, row.ShopVariantId)] = row;
                    }
                }
                await change(new ShopStockSheet(context, rows, clock.GetUtcNow()) { Key = key, By = by, Note = note });
                await context.SaveChangesAsync(cancellationToken);
            }

            if (!context.Database.IsRelational())
            {
                if (await made())
                {
                    return false;
                }
                await ApplyAsync();
                return true;
            }

            var changed = false;
            try
            {
                await context.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
                {
                    changed = false;
                    // Nothing read before the rows were held is good enough to change from
                    context.ChangeTracker.Clear();
                    await using var transaction = await context.Database.BeginTransactionAsync(cancellationToken);
                    if (hold != null)
                    {
                        await hold();
                    }
                    foreach (var (location, variants) in byLocation)
                    {
                        await context.ShopStock.Where(s => s.BusinessLocationId == location && variants.Contains(s.ShopVariantId))
                            .ExecuteUpdateAsync(set => set.SetProperty(s => s.SetAside, s => s.SetAside), cancellationToken);
                    }
                    if (await made())
                    {
                        return;
                    }
                    await ApplyAsync();
                    await transaction.CommitAsync(cancellationToken);
                    changed = true;
                });
            }
            catch (DbUpdateConcurrencyException)
            {
                context.ChangeTracker.Clear();
                throw new ConflictException(ShopOrders.ChangedMeanwhile);
            }
            catch (DbUpdateException ex) when (ex.InnerException is SqlException { Number: 2601 or 2627 } sql
                && (sql.Message.Contains(ShopStockMove.RequestIndex, StringComparison.Ordinal) || (index != null && sql.Message.Contains(index, StringComparison.Ordinal))))
            {
                // The same press, twice at once: the other one made the change
                context.ChangeTracker.Clear();
                return false;
            }
            catch
            {
                context.ChangeTracker.Clear();
                throw;
            }
            return changed;
        }

        /// <summary>The rows a change holds have to be there first; another request may make one in the same moment</summary>
        private async Task EnsureRowsAsync(List<(Guid Location, List<Guid> Variants)> places, CancellationToken cancellationToken)
        {
            foreach (var (location, variants) in places)
            {
                for (var attempt = 0; attempt < 2; attempt++)
                {
                    var have = await context.ShopStock.AsNoTracking().Where(s => s.BusinessLocationId == location && variants.Contains(s.ShopVariantId))
                        .Select(s => s.ShopVariantId).ToListAsync(cancellationToken);
                    if (have.Count == variants.Count)
                    {
                        break;
                    }
                    var rows = variants.Except(have).Select(id => new ShopStock { ShopStockId = Guid.NewGuid(), ShopVariantId = id, BusinessLocationId = location }).ToList();
                    context.ShopStock.AddRange(rows);
                    try
                    {
                        await context.SaveChangesAsync(cancellationToken);
                        break;
                    }
                    catch (DbUpdateException) when (attempt == 0)
                    {
                        rows.ForEach(r => context.Entry(r).State = EntityState.Detached);
                    }
                }
            }
        }
    }

    public static class ShopEyes
    {
        /// <summary>
        /// Whether whoever is asking may do more than the request itself needs: see what things cost, for one.
        /// A person behind the counter is never sent a cost, whatever page they are on.
        /// </summary>
        public static async Task<bool> MayAsync(this IIdentityService identity, IClaimsPrincipalAccessor user, string policy) =>
            user.Principal is { } principal && await identity.AuthorizeAsync(await identity.GetOrCreateAsync(principal), policy);
    }
}
