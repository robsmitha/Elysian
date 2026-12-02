using System.Text.Json;
using Elysian.Application.Exceptions;
using Elysian.Application.Features.Assistant.Models;
using Elysian.Application.Interfaces;
using Elysian.Domain.Data;
using Elysian.Infrastructure.Context;
using Microsoft.EntityFrameworkCore;

namespace Elysian.Infrastructure.Assistant
{
    public class ViewService(ElysianContext context, AssistantTools tools, TimeProvider clock) : IViewService
    {
        public const int MaxViews = 30;

        private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull };

        private DateOnly Today(DateOnly? fromClient)
        {
            var utc = DateOnly.FromDateTime(clock.GetUtcNow().UtcDateTime);
            return fromClient is DateOnly d && Math.Abs(d.DayNumber - utc.DayNumber) <= 1 ? d : utc;
        }

        public async Task<List<SavedViewSummary>> ListAsync(string userId, CancellationToken cancellationToken = default) =>
            (await context.SavedViews.AsNoTracking().Where(v => v.UserId == userId).OrderByDescending(v => v.Pinned).ThenByDescending(v => v.UpdatedAt).ToListAsync(cancellationToken))
                .Select(Summary).ToList();

        public async Task<ViewModel> GetAsync(string userId, Guid viewId, DateOnly? today = null, CancellationToken cancellationToken = default)
        {
            var saved = await context.SavedViews.AsNoTracking().FirstOrDefaultAsync(v => v.SavedViewId == viewId && v.UserId == userId, cancellationToken)
                ?? throw new NotFoundException("View", viewId);
            var view = await tools.RenderViewAsync(userId, Spec(saved), Today(today), cancellationToken);
            return view with { Id = saved.SavedViewId, Pinned = saved.Pinned, UpdatedAt = saved.UpdatedAt };
        }

        public async Task<ViewModel> RenderAsync(string userId, ViewSpec spec, DateOnly? today = null, CancellationToken cancellationToken = default)
        {
            AssistantTools.CheckView(spec, Invalid);
            return await tools.RenderViewAsync(userId, spec, Today(today), cancellationToken);
        }

        public async Task<SavedViewSummary> SaveAsync(string userId, SaveViewModel model, CancellationToken cancellationToken = default)
        {
            AssistantTools.CheckView(model.Spec, Invalid);
            var now = clock.GetUtcNow();
            SavedView view;
            if (model.Id is Guid id)
            {
                view = await context.SavedViews.FirstOrDefaultAsync(v => v.SavedViewId == id && v.UserId == userId, cancellationToken)
                    ?? throw new NotFoundException("View", id);
            }
            else
            {
                if (await context.SavedViews.CountAsync(v => v.UserId == userId, cancellationToken) >= MaxViews)
                {
                    throw Invalid($"You can keep up to {MaxViews} views. Delete one first.");
                }
                view = context.SavedViews.Add(new SavedView { SavedViewId = Guid.NewGuid(), UserId = userId, CreatedAt = now }).Entity;
            }
            view.Title = model.Spec.Title.Trim();
            view.SpecJson = JsonSerializer.Serialize(model.Spec, Json);
            view.Pinned = model.Pinned;
            view.UpdatedAt = now;
            await context.SaveChangesAsync(cancellationToken);
            return Summary(view);
        }

        public async Task DeleteAsync(string userId, Guid viewId, CancellationToken cancellationToken = default)
        {
            var view = await context.SavedViews.FirstOrDefaultAsync(v => v.SavedViewId == viewId && v.UserId == userId, cancellationToken)
                ?? throw new NotFoundException("View", viewId);
            context.SavedViews.Remove(view);
            await context.SaveChangesAsync(cancellationToken);
        }

        private static ViewSpec Spec(SavedView view) => JsonSerializer.Deserialize<ViewSpec>(view.SpecJson, Json) ?? new ViewSpec { Title = view.Title };

        private static SavedViewSummary Summary(SavedView view) => new(view.SavedViewId, view.Title, view.Pinned, Spec(view).Blocks.Count, view.UpdatedAt);

        private static CustomValidationException Invalid(string message) => new([new FluentValidation.Results.ValidationFailure("View", message)]);
    }
}
