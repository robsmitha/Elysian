using Elysian.Application.Features.Briefings;
using Elysian.Domain.Data;
using Microsoft.EntityFrameworkCore;

namespace Elysian.Infrastructure.Assistant
{
    /// <summary>
    /// Confirming and undoing the market proposals (robsmitha.com docs/market-briefings-review.md, Part 4 §3): adding a
    /// stock to the watch list, and leaving a section out of the briefings for a stock. Only the card's buttons get here.
    /// </summary>
    public partial class AssistantActions
    {
        private async Task<(ActionApplied, string)> ApplyFollowAsync(string userId, ActionChange c, CancellationToken ct)
        {
            var symbol = c.Symbol!;
            var list = await context.WatchListItems.Where(w => w.UserId == userId).Select(w => new { w.WatchListItemId, w.Symbol }).ToListAsync(ct);
            if (list.Any(w => w.Symbol == symbol)) return (new ActionApplied(null, null), $"{symbol} was already on your watch list.");
            if (list.Count >= WatchListItem.MaxPerPerson) throw new InvalidOperationException("The watch list is full.");
            var item = context.WatchListItems.Add(new WatchListItem
            {
                UserId = userId,
                Symbol = symbol,
                Name = c.Name ?? symbol,
                Kind = c.HoldingKind ?? "stock",
                AddedAt = clock.GetUtcNow(),
            }).Entity;
            await context.SaveChangesAsync(ct);
            return (new ActionApplied(null, null, WatchListItemId: item.WatchListItemId), $"Added {symbol} to your watch list.");
        }

        private async Task<string> RevertFollowAsync(string userId, ActionChange c, ActionApplied applied, CancellationToken ct)
        {
            // Only the row this change added: one that was there before stays
            if (applied.WatchListItemId is not int id) return $"{c.Symbol} was already on your watch list, so it stays.";
            var item = await context.WatchListItems.FirstOrDefaultAsync(w => w.WatchListItemId == id && w.UserId == userId, ct);
            if (item == null) return $"{c.Symbol} was already taken off your watch list.";
            context.WatchListItems.Remove(item);
            return $"Undone: {c.Symbol} is off your watch list.";
        }

        private async Task<(ActionApplied, string)> ApplyMuteAsync(string userId, ActionChange c, CancellationToken ct)
        {
            var words = BriefingPages.MuteWords(c.Section!, c.Symbol!);
            if (await context.BriefingMutes.AnyAsync(m => m.UserId == userId && m.Section == c.Section && m.Symbol == c.Symbol, ct))
            {
                return (new ActionApplied(null, null), $"Your briefings already leave out {words}.");
            }
            var mute = context.BriefingMutes.Add(new BriefingMute { UserId = userId, Section = c.Section!, Symbol = c.Symbol!, CreatedAt = clock.GetUtcNow() }).Entity;
            await context.SaveChangesAsync(ct);
            return (new ActionApplied(null, null, MuteId: mute.BriefingMuteId), $"Your briefings will leave out {words}.");
        }

        private async Task<string> RevertMuteAsync(string userId, ActionChange c, ActionApplied applied, CancellationToken ct)
        {
            var words = BriefingPages.MuteWords(c.Section!, c.Symbol!);
            if (applied.MuteId is not int id) return $"Your briefings already left out {words}, so that stays.";
            var mute = await context.BriefingMutes.FirstOrDefaultAsync(m => m.BriefingMuteId == id && m.UserId == userId, ct);
            if (mute == null) return $"Your briefings already tell you about {words} again.";
            context.BriefingMutes.Remove(mute);
            return $"Undone: your briefings will tell you about {words} again.";
        }
    }
}
