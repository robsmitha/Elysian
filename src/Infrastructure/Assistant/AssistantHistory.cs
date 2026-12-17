using System.Text.Json;
using Elysian.Application.Exceptions;
using Elysian.Application.Features.Assistant.Models;
using Elysian.Application.Interfaces;
using Elysian.Domain.Data;
using Elysian.Infrastructure.Context;
using Microsoft.EntityFrameworkCore;

namespace Elysian.Infrastructure.Assistant
{
    /// <summary>
    /// Kept conversations (docs/agent-first-plan.md §12). A question and its answer are saved only when the person has
    /// "Keep my history" on. This is the one place their text is stored: logs and usage rows never hold it.
    /// </summary>
    public class AssistantHistory(ElysianContext context, TimeProvider clock) : IAssistantHistoryService
    {
        public const int MaxConversations = 200;
        public const int MaxMessages = 200;

        private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

        public async Task<bool> KeepsAsync(string userId, CancellationToken ct) =>
            await context.AssistantUserSettings.AnyAsync(s => s.UserId == userId && s.KeepHistory, ct);

        /// <summary>Saves one exchange when history is on. Returns the conversation it went to, or null when it's off.</summary>
        /// <param name="briefingId">The briefing the question was asked from: the conversation is listed on its page</param>
        public async Task<Guid?> SaveAsync(string userId, string surface, Guid? conversationId, string question, string answer, object reply, CancellationToken ct,
            int? briefingId = null)
        {
            try
            {
                if (!await KeepsAsync(userId, ct)) return null;
                var now = clock.GetUtcNow();
                var conversation = conversationId is Guid id
                    ? await context.AssistantConversations.FirstOrDefaultAsync(c => c.AssistantConversationId == id && c.UserId == userId, ct)
                    : null;
                if (conversation == null)
                {
                    var title = question.Trim();
                    conversation = context.AssistantConversations.Add(new AssistantConversation
                    {
                        AssistantConversationId = Guid.NewGuid(),
                        UserId = userId,
                        Surface = surface,
                        Title = title.Length > 120 ? title[..117] + "…" : title,
                        StartedAt = now,
                    }).Entity;
                }
                conversation.LastAt = now;
                conversation.BriefingId ??= briefingId;
                context.AssistantMessages.Add(new AssistantMessage { AssistantConversationId = conversation.AssistantConversationId, Role = "user", Text = question.Trim(), CreatedAt = now });
                context.AssistantMessages.Add(new AssistantMessage
                {
                    AssistantConversationId = conversation.AssistantConversationId,
                    Role = "assistant",
                    Text = answer,
                    ReplyJson = JsonSerializer.Serialize(reply, reply.GetType(), Json),
                    CreatedAt = now,
                });
                await context.SaveChangesAsync(ct);
                return conversation.AssistantConversationId;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // The answer still reaches the person; it just isn't kept
                context.ChangeTracker.Clear();
                return null;
            }
        }

        public async Task<List<AssistantConversationSummary>> ListAsync(string userId, CancellationToken cancellationToken = default) =>
            await context.AssistantConversations.Where(c => c.UserId == userId)
                .OrderByDescending(c => c.LastAt).Take(MaxConversations)
                .Select(c => new AssistantConversationSummary(c.AssistantConversationId, c.Surface, c.Title, c.StartedAt, c.LastAt, c.Messages.Count(m => m.Role == "user")))
                .ToListAsync(cancellationToken);

        public async Task<AssistantConversationModel> GetAsync(string userId, Guid conversationId, CancellationToken cancellationToken = default)
        {
            var c = await context.AssistantConversations.AsNoTracking().FirstOrDefaultAsync(x => x.AssistantConversationId == conversationId && x.UserId == userId, cancellationToken)
                ?? throw new NotFoundException("Conversation", conversationId);
            var messages = await context.AssistantMessages.AsNoTracking().Where(m => m.AssistantConversationId == conversationId)
                .OrderBy(m => m.AssistantMessageId).Take(MaxMessages).ToListAsync(cancellationToken);
            return new AssistantConversationModel(c.AssistantConversationId, c.Surface, c.Title, c.StartedAt, c.LastAt,
                messages.Select(m => new AssistantMessageModel(m.Role, m.Text, m.ReplyJson != null ? JsonDocument.Parse(m.ReplyJson).RootElement.Clone() : null, m.CreatedAt)).ToList());
        }

        public async Task DeleteAsync(string userId, Guid conversationId, CancellationToken cancellationToken = default)
        {
            var c = await context.AssistantConversations.Include(x => x.Messages)
                .FirstOrDefaultAsync(x => x.AssistantConversationId == conversationId && x.UserId == userId, cancellationToken)
                ?? throw new NotFoundException("Conversation", conversationId);
            context.AssistantMessages.RemoveRange(c.Messages);
            context.AssistantConversations.Remove(c);
            await context.SaveChangesAsync(cancellationToken);
        }

        public async Task<int> DeleteAllAsync(string userId, CancellationToken cancellationToken = default)
        {
            var all = await context.AssistantConversations.Include(x => x.Messages).Where(x => x.UserId == userId).ToListAsync(cancellationToken);
            context.AssistantMessages.RemoveRange(all.SelectMany(c => c.Messages));
            context.AssistantConversations.RemoveRange(all);
            await context.SaveChangesAsync(cancellationToken);
            return all.Count;
        }

        public async Task SetKeepAsync(string userId, bool keep, CancellationToken cancellationToken = default)
        {
            var row = await context.AssistantUserSettings.FirstOrDefaultAsync(s => s.UserId == userId, cancellationToken)
                ?? context.AssistantUserSettings.Add(new AssistantUserSetting { UserId = userId }).Entity;
            row.KeepHistory = keep;
            await context.SaveChangesAsync(cancellationToken);
        }

        public async Task<int> CleanupAsync(int months, CancellationToken cancellationToken = default)
        {
            var cutoff = clock.GetUtcNow().AddMonths(-Math.Max(1, months));
            var old = await context.AssistantConversations.Include(x => x.Messages).Where(c => c.LastAt < cutoff).ToListAsync(cancellationToken);
            context.AssistantMessages.RemoveRange(old.SelectMany(c => c.Messages));
            context.AssistantConversations.RemoveRange(old);
            await context.SaveChangesAsync(cancellationToken);
            return old.Count;
        }
    }
}
