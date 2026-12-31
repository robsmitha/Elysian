using Elysian.Domain.Data;
using Elysian.Infrastructure.Context;
using Microsoft.EntityFrameworkCore;

namespace Elysian.Application.Features.Shop
{
    /// <summary>Something an order needed was taken by another order in the same moment. The message is for the customer.</summary>
    public sealed class ShopTakenException(string code, string message) : Exception(message)
    {
        /// <summary>One of <see cref="ShopQuoteProblems"/></summary>
        public string Code { get; } = code;
    }

    /// <summary>How many of one combination go back on the shelf</summary>
    public sealed record ShopReturn(Guid VariantId, int Quantity);

    /// <summary>
    /// What an order takes while it lives: its stock, its place in a time, a use of its discount code and its
    /// number. Every one of them is taken by an update that checks there is something left to take, inside
    /// the transaction that writes the order, so the last cake and the last place at two o'clock are each
    /// sold once whatever two customers do at the same moment. And each is given back in the transaction
    /// that says the order is over, so it is given back once.
    ///
    /// The database tests run on (in memory) can run neither a transaction nor a set-based update, and
    /// nothing is concurrent there: the same rules are applied to tracked rows instead. The real thing is
    /// proven against SQL Server (ShopOrderSqlTests).
    /// </summary>
    public class ShopHolds(ElysianContext context, TimeProvider timeProvider)
    {
        public const string SoldOut = "Someone just bought the last of something in your cart. Please look at your cart again.";
        public const string CodeUsedUp = "That code has just been used as many times as it can be.";
        public const string OfferUsedUp = "An offer in your cart has just been used as many times as it can be.";
        public const string OfferHad = "An offer in your cart can be used once by each customer, and you've used it already.";

        /// <summary>
        /// Writes a new order with everything it holds, or nothing at all. Throws <see cref="ShopTakenException"/>
        /// when another order got there first; the caller prices the cart again and shows what changed.
        /// </summary>
        /// <param name="order">Not yet added to the context; its lines are on it</param>
        /// <param name="extras">What is saved with it: its link, its first history line</param>
        public async Task TakeAsync(ShopOrder order, ShopCart cart, IReadOnlyList<object> extras, CancellationToken cancellationToken)
        {
            var location = order.BusinessLocationId;
            // Least: how many a location must have for these to be taken. Beyond what is there only when the customer was shown the day it is ready from.
            var counted = cart.Lines.Where(l => l.Counted).GroupBy(l => l.Variant.ShopVariantId)
                .Select(g => (VariantId: g.Key, Quantity: g.Sum(l => l.Quantity), Least: ShopPromises.LeastToTake(g.Sum(l => l.Quantity), g.First().Promise, g.First().Item.MostPastZero)))
                .OrderBy(r => r.VariantId).ToList();
            var limit = cart.Rules?.PerSlot ?? 0;

            // The rows the guarded updates work on have to be there first, and making one is never part of
            // the order's own transaction: two orders making the same row at once must not undo each other
            // A service's time is taken a different way: quarter hour by quarter hour on one lane (ShopAppointments)
            var service = cart.Window == null ? null : cart.Service;
            var slot = cart.Window == null || service != null ? null : await EnsureSlotAsync(location, order.Method, cart.Window.Start, cancellationToken);
            await EnsureSequenceAsync(cancellationToken);
            order.ShopSlotId = slot?.ShopSlotId;
            order.ShopDiscountId = cart.Discount?.ShopDiscountId;
            // In one order always, so two carts with the same two offers never wait for each other
            var offers = cart.Offers.OrderBy(o => o.ShopDiscountId).ToList();
            string UsedUp(ShopDiscount offer) => offer.Code != null ? CodeUsedUp : OfferUsedUp;

            var now = timeProvider.GetUtcNow();
            void Add()
            {
                context.ShopOrders.Add(order);
                context.AddRange(extras);
                context.ShopOfferUses.AddRange(offers.Where(o => o.OncePerCustomer).Select(o => new ShopOfferUse
                {
                    ShopOfferUseId = Guid.NewGuid(), ShopDiscountId = o.ShopDiscountId, ShopOrderId = order.ShopOrderId, Email = order.CustomerEmail, At = now,
                }));
                context.ShopStockMoves.AddRange(counted.Select(c => new ShopStockMove
                {
                    ShopStockMoveId = Guid.NewGuid(), ShopVariantId = c.VariantId, BusinessLocationId = location, Quantity = -c.Quantity,
                    Reason = ShopStockReasons.Held, ShopOrderId = order.ShopOrderId, At = now,
                }));
            }

            if (!context.Database.IsRelational())
            {
                var ids = counted.Select(c => c.VariantId).ToList();
                var stock = await context.ShopStock.Where(s => s.BusinessLocationId == location && ids.Contains(s.ShopVariantId)).ToListAsync(cancellationToken);
                var offerIds = offers.Select(o => o.ShopDiscountId).ToList();
                var discounts = await context.ShopDiscounts.Where(d => offerIds.Contains(d.ShopDiscountId)).ToListAsync(cancellationToken);
                var sequence = await context.ShopSequences.FirstAsync(s => s.Name == ShopSequence.Orders, cancellationToken);
                // Everything is checked before anything is changed
                if (counted.Any(c => stock.FirstOrDefault(s => s.ShopVariantId == c.VariantId) is { Available: { } left } && left < c.Least))
                {
                    throw new ShopTakenException(ShopQuoteProblems.Lines, SoldOut);
                }
                if (slot != null && limit > 0 && slot.Taken >= limit)
                {
                    throw new ShopTakenException(ShopQuoteProblems.Window, ShopCarts.TimeGone);
                }
                foreach (var offer in offers)
                {
                    if (discounts.FirstOrDefault(d => d.ShopDiscountId == offer.ShopDiscountId) is not { IsActive: true } row || (row.MaxUses is { } most && row.Uses >= most))
                    {
                        throw new ShopTakenException(ShopQuoteProblems.Amount, UsedUp(offer));
                    }
                    if (offer.OncePerCustomer && await context.ShopOfferUses.AnyAsync(u => u.ShopDiscountId == offer.ShopDiscountId && u.Email == order.CustomerEmail, cancellationToken))
                    {
                        throw new ShopTakenException(ShopQuoteProblems.Amount, OfferHad);
                    }
                }

                foreach (var take in counted)
                {
                    if (stock.FirstOrDefault(s => s.ShopVariantId == take.VariantId) is { Available: not null } row)
                    {
                        row.Available -= take.Quantity;
                    }
                }
                var lane = service == null ? null : await FreeLaneAsync(location, cart.Window!.Start, service, cancellationToken);
                if (service != null && lane == null)
                {
                    throw new ShopTakenException(ShopQuoteProblems.Window, ShopCarts.TimeGone);
                }

                if (slot != null) { slot.Taken++; }
                discounts.ForEach(d => d.Uses++);
                order.Number = sequence.Next++;
                Add();
                if (service != null)
                {
                    context.ShopAppointmentSlots.AddRange(Marks(order, cart.Window!.Start, service, lane!.Value));
                }
                await context.SaveChangesAsync(cancellationToken);
                return;
            }

            Add();
            var marks = new List<ShopAppointmentSlot>();
            void DropMarks()
            {
                foreach (var mark in marks)
                {
                    context.Entry(mark).State = EntityState.Detached;
                }
                marks.Clear();
            }

            // One go at taking everything, in a transaction of its own: all of it is saved, or none of it
            async Task TakeOnceAsync()
            {
                DropMarks();
                await using var transaction = await context.Database.BeginTransactionAsync(cancellationToken);
                foreach (var take in counted)
                {
                    var (variant, quantity, least) = take;
                    var took = await context.ShopStock
                        .Where(s => s.BusinessLocationId == location && s.ShopVariantId == variant && s.Available != null && s.Available >= least)
                        .ExecuteUpdateAsync(set => set.SetProperty(s => s.Available, s => s.Available - quantity), cancellationToken);
                    // Nothing changed: there weren't enough, unless the owner stopped counting it a moment ago
                    if (took == 0 && await context.ShopStock.AnyAsync(s => s.BusinessLocationId == location && s.ShopVariantId == variant && s.Available != null, cancellationToken))
                    {
                        throw new ShopTakenException(ShopQuoteProblems.Lines, SoldOut);
                    }
                }

                if (slot != null)
                {
                    var slotId = slot.ShopSlotId;
                    if (await context.ShopSlots.Where(s => s.ShopSlotId == slotId && (limit <= 0 || s.Taken < limit))
                            .ExecuteUpdateAsync(set => set.SetProperty(s => s.Taken, s => s.Taken + 1), cancellationToken) == 0)
                    {
                        throw new ShopTakenException(ShopQuoteProblems.Window, ShopCarts.TimeGone);
                    }
                }

                foreach (var offer in offers)
                {
                    var discountId = offer.ShopDiscountId;
                    if (await context.ShopDiscounts.Where(d => d.ShopDiscountId == discountId && d.IsActive && (d.MaxUses == null || d.Uses < d.MaxUses))
                            .ExecuteUpdateAsync(set => set.SetProperty(d => d.Uses, d => d.Uses + 1), cancellationToken) == 0)
                    {
                        throw new ShopTakenException(ShopQuoteProblems.Amount, UsedUp(offer));
                    }
                }

                // The update holds the row until this transaction ends, so the number read after it is this order's alone
                await context.ShopSequences.Where(s => s.Name == ShopSequence.Orders)
                    .ExecuteUpdateAsync(set => set.SetProperty(s => s.Next, s => s.Next + 1), cancellationToken);
                order.Number = await context.ShopSequences.Where(s => s.Name == ShopSequence.Orders).Select(s => s.Next).SingleAsync(cancellationToken) - 1;

                if (service != null)
                {
                    var lane = await FreeLaneAsync(location, cart.Window!.Start, service, cancellationToken)
                        ?? throw new ShopTakenException(ShopQuoteProblems.Window, ShopCarts.TimeGone);
                    marks.AddRange(Marks(order, cart.Window.Start, service, lane));
                    context.ShopAppointmentSlots.AddRange(marks);
                }

                await context.SaveChangesAsync(cancellationToken);
                await transaction.CommitAsync(cancellationToken);
            }

            try
            {
                // Two customers choosing the same time read the same free lane. The index lets one of them have it;
                // the other looks again, and takes the next lane if the location has one or is told the time has gone.
                for (var attempt = 0; ; attempt++)
                {
                    try
                    {
                        await context.Database.CreateExecutionStrategy().ExecuteAsync(TakeOnceAsync);
                        break;
                    }
                    catch (Exception ex) when (service != null && attempt < service.Capacity && (IsTimeTaken(ex) || Stays.StayNights.IsDeadlock(ex)))
                    {
                        // Nothing of this attempt was saved: the transaction it was in is gone with it
                    }
                }
            }
            catch (Exception ex)
            {
                Forget();
                if (ex is DbUpdateException { InnerException: Microsoft.Data.SqlClient.SqlException { Number: 2601 or 2627 } twice } && twice.Message.Contains(ShopOfferUse.OnceIndex, StringComparison.Ordinal))
                {
                    throw new ShopTakenException(ShopQuoteProblems.Amount, OfferHad);
                }
                if (service != null && (IsTimeTaken(ex) || Stays.StayNights.IsDeadlock(ex)))
                {
                    throw new ShopTakenException(ShopQuoteProblems.Window, ShopCarts.TimeGone);
                }
                throw;
            }
        }

        public const string AnotherChange = "Another change to this order is waiting for the customer to pay. Call it off first, or wait until it is paid.";

        /// <summary>
        /// Writes a change to an order down and takes what it adds, or neither. False when the same press was dealt with already.
        /// Throws <see cref="ShopTakenException"/> when what it adds has just gone, and <see cref="Exceptions.ConflictException"/>
        /// when another change is waiting.
        /// </summary>
        /// <param name="takes">Least: how many the location must have for these to be taken</param>
        public async Task<bool> TakeForChangeAsync(Guid location, ShopOrderChange change, IReadOnlyList<(Guid VariantId, int Quantity, int Least)> takes, string? by, CancellationToken cancellationToken)
        {
            var now = timeProvider.GetUtcNow();
            var ordered = takes.OrderBy(t => t.VariantId).ToList();
            if (!context.Database.IsRelational())
            {
                if (await context.ShopOrderChanges.AnyAsync(c => c.RequestKey == change.RequestKey, cancellationToken))
                {
                    return false;
                }
                if (await context.ShopOrderChanges.AnyAsync(c => c.ShopOrderId == change.ShopOrderId && c.Status == ShopOrderChangeStatuses.Waiting, cancellationToken))
                {
                    throw new Exceptions.ConflictException(AnotherChange);
                }
                var ids = ordered.Select(t => t.VariantId).ToList();
                var rows = await context.ShopStock.Where(s => s.BusinessLocationId == location && ids.Contains(s.ShopVariantId)).ToListAsync(cancellationToken);
                if (ordered.Any(t => rows.FirstOrDefault(s => s.ShopVariantId == t.VariantId) is { Available: { } left } && left < t.Least))
                {
                    throw new ShopTakenException(ShopQuoteProblems.Lines, SoldOut);
                }
                ordered.ForEach(t => rows.First(s => s.ShopVariantId == t.VariantId).Available -= t.Quantity);
            }

            context.ShopOrderChanges.Add(change);
            context.ShopStockMoves.AddRange(ordered.Select(t => new ShopStockMove
            {
                ShopStockMoveId = Guid.NewGuid(), ShopVariantId = t.VariantId, BusinessLocationId = location, Quantity = -t.Quantity, Reason = ShopStockReasons.Held,
                ShopOrderId = change.ShopOrderId, By = by, At = now,
            }));
            if (!context.Database.IsRelational())
            {
                await context.SaveChangesAsync(cancellationToken);
                return true;
            }

            try
            {
                await context.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
                {
                    await using var transaction = await context.Database.BeginTransactionAsync(cancellationToken);
                    foreach (var (variant, quantity, least) in ordered)
                    {
                        if (await context.ShopStock.Where(s => s.BusinessLocationId == location && s.ShopVariantId == variant && s.Available != null && s.Available >= least)
                                .ExecuteUpdateAsync(set => set.SetProperty(s => s.Available, s => s.Available - quantity), cancellationToken) == 0)
                        {
                            throw new ShopTakenException(ShopQuoteProblems.Lines, SoldOut);
                        }
                    }
                    await context.SaveChangesAsync(cancellationToken);
                    await transaction.CommitAsync(cancellationToken);
                });
                return true;
            }
            catch (Exception ex)
            {
                Forget();
                if (ex is DbUpdateException { InnerException: Microsoft.Data.SqlClient.SqlException { Number: 2601 or 2627 } sql })
                {
                    return sql.Message.Contains(ShopOrderChange.RequestIndex, StringComparison.Ordinal) ? false : throw new Exceptions.ConflictException(AnotherChange);
                }
                throw;
            }
        }

        /// <summary>
        /// Gives an order another time: its new place is taken and its old one freed together, or neither. Throws
        /// <see cref="ShopTakenException"/> when the time is full. False when something else changed the order first.
        /// </summary>
        public async Task<bool> MoveTimeAsync(ShopOrder order, ShopWindow window, int limit, string? by, CancellationToken cancellationToken)
        {
            var slot = await EnsureSlotAsync(order.BusinessLocationId, order.Method, window.Start, cancellationToken);
            var (old, slotId) = (order.ShopSlotId, slot.ShopSlotId);
            if (old == slotId)
            {
                return true;
            }
            (order.ShopSlotId, order.WindowStart, order.WindowEnd) = (slotId, window.Start, window.End);
            if (!context.Database.IsRelational())
            {
                if (limit > 0 && slot.Taken >= limit)
                {
                    await context.Entry(order).ReloadAsync(cancellationToken);
                    throw new ShopTakenException(ShopQuoteProblems.Window, ShopCarts.TimeGone);
                }
                slot.Taken++;
                return await SaveGivingBackAsync(order, [], ShopStockReasons.Released, old, null, by, cancellationToken);
            }

            try
            {
                await context.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
                {
                    await using var transaction = await context.Database.BeginTransactionAsync(cancellationToken);
                    // The order first: two people moving it at once are told apart by what it was when each looked
                    var was = context.Entry(order).Property(o => o.ShopSlotId).OriginalValue;
                    if (await context.ShopOrders.Where(o => o.ShopOrderId == order.ShopOrderId && o.ShopSlotId == was).ExecuteUpdateAsync(set => set.SetProperty(o => o.ShopSlotId, o => o.ShopSlotId), cancellationToken) == 0)
                    {
                        throw new DbUpdateConcurrencyException();
                    }
                    if (await context.ShopSlots.Where(s => s.ShopSlotId == slotId && (limit <= 0 || s.Taken < limit))
                            .ExecuteUpdateAsync(set => set.SetProperty(s => s.Taken, s => s.Taken + 1), cancellationToken) == 0)
                    {
                        throw new ShopTakenException(ShopQuoteProblems.Window, ShopCarts.TimeGone);
                    }
                    await context.ShopSlots.Where(s => s.ShopSlotId == old && s.Taken > 0).ExecuteUpdateAsync(set => set.SetProperty(s => s.Taken, s => s.Taken - 1), cancellationToken);
                    await context.SaveChangesAsync(cancellationToken);
                    await transaction.CommitAsync(cancellationToken);
                });
                return true;
            }
            catch (DbUpdateConcurrencyException)
            {
                await LevelAsync(cancellationToken);
                return false;
            }
            catch (ShopTakenException)
            {
                await LevelAsync(cancellationToken);
                throw;
            }
        }

        /// <summary>
        /// Writes an order that holds nothing, with the next number: one from an invoice. False when that
        /// invoice's order was made in the same moment by something else, and nothing is written.
        /// </summary>
        public Task<bool> TakeNumberAsync(ShopOrder order, IReadOnlyList<object> extras, CancellationToken cancellationToken) =>
            TakeNumberAsync(ShopSequence.Orders, ShopSequence.FirstOrderNumber, n => order.Number = n, [order, .. extras], ShopOrder.InvoiceIndex, cancellationToken);

        /// <summary>Writes new rows with the next number of a kind. False when the index says the same thing was made in the same moment.</summary>
        /// <param name="number">Puts the number where it goes</param>
        public async Task<bool> TakeNumberAsync(string name, int first, Action<int> number, IReadOnlyList<object> rows, string index, CancellationToken cancellationToken)
        {
            await EnsureSequenceAsync(cancellationToken, name, first);
            if (!context.Database.IsRelational())
            {
                number((await context.ShopSequences.FirstAsync(s => s.Name == name, cancellationToken)).Next++);
                context.AddRange(rows);
                await context.SaveChangesAsync(cancellationToken);
                return true;
            }

            context.AddRange(rows);
            try
            {
                await context.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
                {
                    await using var transaction = await context.Database.BeginTransactionAsync(cancellationToken);
                    await context.ShopSequences.Where(s => s.Name == name)
                        .ExecuteUpdateAsync(set => set.SetProperty(s => s.Next, s => s.Next + 1), cancellationToken);
                    number(await context.ShopSequences.Where(s => s.Name == name).Select(s => s.Next).SingleAsync(cancellationToken) - 1);
                    await context.SaveChangesAsync(cancellationToken);
                    await transaction.CommitAsync(cancellationToken);
                });
                return true;
            }
            catch (Exception ex)
            {
                Forget();
                if (ex is DbUpdateException { InnerException: Microsoft.Data.SqlClient.SqlException { Number: 2601 or 2627 } sql } && sql.Message.Contains(index, StringComparison.Ordinal))
                {
                    return false;
                }
                throw;
            }
        }

        /// <summary>The first lane free for the whole of an appointment, as the database has it now</summary>
        private async Task<int?> FreeLaneAsync(Guid location, DateTimeOffset start, ShopServiceTake service, CancellationToken cancellationToken)
        {
            var wanted = ShopAppointments.MarksOf(start, service.DurationMinutes).ToList();
            var (first, last) = (wanted[0], wanted[^1]);
            var taken = (await context.ShopAppointmentSlots.AsNoTracking()
                    .Where(s => s.BusinessLocationId == location && s.Start >= first && s.Start <= last).Select(s => new { s.Start, s.Lane }).ToListAsync(cancellationToken))
                .Select(s => (s.Start.ToUniversalTime(), s.Lane)).ToHashSet();
            return ShopAppointments.FreeLane(start, service.DurationMinutes, service.Capacity, taken);
        }

        private static IEnumerable<ShopAppointmentSlot> Marks(ShopOrder order, DateTimeOffset start, ShopServiceTake service, int lane) =>
            ShopAppointments.MarksOf(start, service.DurationMinutes).Select(mark => new ShopAppointmentSlot
            {
                ShopAppointmentSlotId = Guid.NewGuid(), BusinessLocationId = order.BusinessLocationId, Start = mark, Lane = lane, ShopOrderId = order.ShopOrderId,
            });

        /// <summary>Whether a save failed because a quarter hour of a lane already had a row: SQL Server's duplicate-key errors, on that index</summary>
        public static bool IsTimeTaken(Exception? ex)
        {
            for (var depth = 0; ex != null && depth < 5; ex = ex.InnerException, depth++)
            {
                if (ex is Microsoft.Data.SqlClient.SqlException { Number: 2601 or 2627 } sql
                    && sql.Message.Contains(ShopAppointmentSlot.UniqueIndex, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
            return false;
        }

        /// <summary>
        /// Saves what is tracked (an order ending, a refund made) and, with it or not at all, gives back what
        /// is named. False when something else changed the order in the same moment: nothing was given back
        /// then, and what is tracked has been brought level with what was saved.
        /// </summary>
        /// <param name="returns">What goes back on the shelf at the order's location</param>
        /// <param name="slotId">The time to free, when there is one to free</param>
        /// <param name="offers">The offers whose use is given back, when the order never happened</param>
        /// <param name="appointment">The order is over, and was for a service: its time on its lane is free again</param>
        public async Task<bool> SaveGivingBackAsync(ShopOrder order, IReadOnlyList<ShopReturn> returns, string reason, Guid? slotId, IReadOnlyList<Guid>? offers, string? by,
            CancellationToken cancellationToken, bool appointment = false)
        {
            var orderId = order.ShopOrderId;
            var location = order.BusinessLocationId;
            var now = timeProvider.GetUtcNow();
            context.ShopStockMoves.AddRange(returns.Select(r => new ShopStockMove
            {
                ShopStockMoveId = Guid.NewGuid(), ShopVariantId = r.VariantId, BusinessLocationId = location, Quantity = r.Quantity, Reason = reason,
                ShopOrderId = order.ShopOrderId, By = by, At = now,
            }));

            try
            {
                if (!context.Database.IsRelational())
                {
                    var ids = returns.Select(r => r.VariantId).ToList();
                    foreach (var row in await context.ShopStock.Where(s => s.BusinessLocationId == location && ids.Contains(s.ShopVariantId) && s.Available != null).ToListAsync(cancellationToken))
                    {
                        row.Available += returns.Where(r => r.VariantId == row.ShopVariantId).Sum(r => r.Quantity);
                    }
                    if (slotId != null && await context.ShopSlots.FirstOrDefaultAsync(s => s.ShopSlotId == slotId && s.Taken > 0, cancellationToken) is { } slot)
                    {
                        slot.Taken--;
                    }
                    if (offers != null)
                    {
                        (await context.ShopDiscounts.Where(d => offers.Contains(d.ShopDiscountId) && d.Uses > 0).ToListAsync(cancellationToken)).ForEach(d => d.Uses--);
                        context.ShopOfferUses.RemoveRange(await context.ShopOfferUses.Where(u => u.ShopOrderId == orderId).ToListAsync(cancellationToken));
                    }
                    if (appointment)
                    {
                        context.ShopAppointmentSlots.RemoveRange(await context.ShopAppointmentSlots.Where(s => s.ShopOrderId == orderId).ToListAsync(cancellationToken));
                    }
                    await context.SaveChangesAsync(cancellationToken);
                    return true;
                }

                var strategy = context.Database.CreateExecutionStrategy();
                await strategy.ExecuteAsync(async () =>
                {
                    await using var transaction = await context.Database.BeginTransactionAsync(cancellationToken);
                    // The order's status is checked as this saves: if something else ended it first, this throws and nothing below runs
                    await context.SaveChangesAsync(cancellationToken);
                    foreach (var back in returns.GroupBy(r => r.VariantId).Select(g => new ShopReturn(g.Key, g.Sum(r => r.Quantity))))
                    {
                        var (variant, quantity) = (back.VariantId, back.Quantity);
                        // A count the owner stopped keeping stays not kept
                        await context.ShopStock.Where(s => s.BusinessLocationId == location && s.ShopVariantId == variant && s.Available != null)
                            .ExecuteUpdateAsync(set => set.SetProperty(s => s.Available, s => s.Available + quantity), cancellationToken);
                    }
                    if (slotId is { } freed)
                    {
                        await context.ShopSlots.Where(s => s.ShopSlotId == freed && s.Taken > 0)
                            .ExecuteUpdateAsync(set => set.SetProperty(s => s.Taken, s => s.Taken - 1), cancellationToken);
                    }
                    if (offers != null)
                    {
                        foreach (var unused in offers.Order())
                        {
                            await context.ShopDiscounts.Where(d => d.ShopDiscountId == unused && d.Uses > 0)
                                .ExecuteUpdateAsync(set => set.SetProperty(d => d.Uses, d => d.Uses - 1), cancellationToken);
                        }
                        await context.ShopOfferUses.Where(u => u.ShopOrderId == orderId).ExecuteDeleteAsync(cancellationToken);
                    }
                    if (appointment)
                    {
                        await context.ShopAppointmentSlots.Where(s => s.ShopOrderId == orderId).ExecuteDeleteAsync(cancellationToken);
                    }
                    await transaction.CommitAsync(cancellationToken);
                });
                return true;
            }
            catch (DbUpdateConcurrencyException)
            {
                await LevelAsync(cancellationToken);
                return false;
            }
        }

        /// <summary>
        /// Saves what is tracked and takes more from the shelf for the same order, or neither: another one for a thing that
        /// came back. Throws <see cref="ShopTakenException"/> when there aren't enough; what is tracked is as it was then.
        /// </summary>
        public async Task<bool> SaveTakingAsync(ShopOrder order, IReadOnlyList<(Guid VariantId, int Quantity)> takes, string? by, CancellationToken cancellationToken)
        {
            var (location, now) = (order.BusinessLocationId, timeProvider.GetUtcNow());
            var ordered = takes.OrderBy(t => t.VariantId).ToList();
            context.ShopStockMoves.AddRange(ordered.Select(t => new ShopStockMove
            {
                ShopStockMoveId = Guid.NewGuid(), ShopVariantId = t.VariantId, BusinessLocationId = location, Quantity = -t.Quantity, Reason = ShopStockReasons.Held,
                ShopOrderId = order.ShopOrderId, By = by, At = now,
            }));
            try
            {
                if (!context.Database.IsRelational())
                {
                    foreach (var (variant, quantity) in ordered)
                    {
                        if (await context.ShopStock.FirstOrDefaultAsync(s => s.BusinessLocationId == location && s.ShopVariantId == variant && s.Available != null, cancellationToken) is { } row)
                        {
                            row.Available = row.Available >= quantity ? row.Available - quantity : throw new ShopTakenException(ShopQuoteProblems.Lines, SoldOut);
                        }
                    }
                    await context.SaveChangesAsync(cancellationToken);
                    return true;
                }

                await context.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
                {
                    await using var transaction = await context.Database.BeginTransactionAsync(cancellationToken);
                    foreach (var (variant, quantity) in ordered)
                    {
                        if (await context.ShopStock.Where(s => s.BusinessLocationId == location && s.ShopVariantId == variant && s.Available >= quantity)
                                .ExecuteUpdateAsync(set => set.SetProperty(s => s.Available, s => s.Available - quantity), cancellationToken) == 0
                            && await context.ShopStock.AnyAsync(s => s.BusinessLocationId == location && s.ShopVariantId == variant && s.Available != null, cancellationToken))
                        {
                            throw new ShopTakenException(ShopQuoteProblems.Lines, SoldOut);
                        }
                    }
                    await context.SaveChangesAsync(cancellationToken);
                    await transaction.CommitAsync(cancellationToken);
                });
                return true;
            }
            catch (DbUpdateConcurrencyException)
            {
                await LevelAsync(cancellationToken);
                return false;
            }
            catch (ShopTakenException)
            {
                // Everything read before is stale: what was saved in the transaction went with it
                context.ChangeTracker.Clear();
                throw;
            }
        }

        /// <summary>Saves, and says whether this request's changes were the ones kept (an order's status is checked as it is saved)</summary>
        public async Task<bool> SaveAsync(CancellationToken cancellationToken)
        {
            try
            {
                await context.SaveChangesAsync(cancellationToken);
                return true;
            }
            catch (DbUpdateConcurrencyException)
            {
                await LevelAsync(cancellationToken);
                return false;
            }
        }

        /// <summary>Drops what this request added and reads again what it changed, so it sees what was really saved</summary>
        private async Task LevelAsync(CancellationToken cancellationToken)
        {
            foreach (var entry in context.ChangeTracker.Entries().Where(e => e.State != EntityState.Unchanged).ToList())
            {
                if (entry.State == EntityState.Added)
                {
                    entry.State = EntityState.Detached;
                }
                else
                {
                    await entry.ReloadAsync(cancellationToken);
                }
            }
        }

        /// <summary>Lets go of everything that was to be saved and wasn't, so a later save in the same request doesn't write it after all</summary>
        public void Forget()
        {
            foreach (var entry in context.ChangeTracker.Entries().Where(e => e.State == EntityState.Added).ToList())
            {
                entry.State = EntityState.Detached;
            }
        }

        private async Task<ShopSlot> EnsureSlotAsync(Guid location, string method, DateTimeOffset start, CancellationToken cancellationToken)
        {
            Task<ShopSlot?> FindAsync() => context.ShopSlots.FirstOrDefaultAsync(s => s.BusinessLocationId == location && s.Method == method && s.Start == start, cancellationToken);

            if (await FindAsync() is { } found)
            {
                return found;
            }
            var slot = new ShopSlot { ShopSlotId = Guid.NewGuid(), BusinessLocationId = location, Method = method, Start = start };
            context.ShopSlots.Add(slot);
            try
            {
                await context.SaveChangesAsync(cancellationToken);
                return slot;
            }
            catch (DbUpdateException)
            {
                // Another order made it in the same moment: theirs is the row
                context.Entry(slot).State = EntityState.Detached;
                return await FindAsync() ?? throw new ShopTakenException(ShopQuoteProblems.Window, ShopCarts.TimeGone);
            }
        }

        private async Task EnsureSequenceAsync(CancellationToken cancellationToken, string name = ShopSequence.Orders, int first = ShopSequence.FirstOrderNumber)
        {
            if (await context.ShopSequences.AnyAsync(s => s.Name == name, cancellationToken))
            {
                return;
            }
            var sequence = new ShopSequence { ShopSequenceId = Guid.NewGuid(), Name = name, Next = first };
            context.ShopSequences.Add(sequence);
            try
            {
                await context.SaveChangesAsync(cancellationToken);
            }
            catch (DbUpdateException)
            {
                // The site's first two orders at once: the other one made it
                context.Entry(sequence).State = EntityState.Detached;
            }
        }
    }
}
