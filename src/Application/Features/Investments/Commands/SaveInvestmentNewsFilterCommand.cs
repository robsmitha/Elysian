using Elysian.Application.Features.Investments.Models;
using Elysian.Application.Interfaces;
using Elysian.Domain.Data;
using Elysian.Domain.Security;
using Elysian.Infrastructure.Context;
using FluentValidation;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace Elysian.Application.Features.Investments.Commands
{
    /// <summary>
    /// Saves which headlines someone hides and whether to show them anyway. Phrases replace the defaults; null
    /// brings the defaults back, and an empty list hides nothing.
    /// </summary>
    [Authorize(Policy = PolicyNames.BudgetWrite)]
    public record SaveInvestmentNewsFilterCommand(List<string?>? Phrases, bool ShowHidden) : IRequest<NewsFilterModel>;

    public class SaveInvestmentNewsFilterCommandValidator : AbstractValidator<SaveInvestmentNewsFilterCommand>
    {
        public SaveInvestmentNewsFilterCommandValidator()
        {
            RuleFor(c => c.Phrases).Must(p => p == null || NewsFilter.Clean(p).Count <= NewsFilter.MaxPhrases)
                .WithMessage($"Hide up to {NewsFilter.MaxPhrases} phrases.");
            RuleForEach(c => c.Phrases).Must(p => (p?.Trim().Length ?? 0) <= NewsFilter.MaxPhraseLength)
                .WithMessage($"Keep each phrase to {NewsFilter.MaxPhraseLength} characters.");
        }
    }

    public class SaveInvestmentNewsFilterCommandHandler(ElysianContext context, IClaimsPrincipalAccessor principal, TimeProvider clock)
        : IRequestHandler<SaveInvestmentNewsFilterCommand, NewsFilterModel>
    {
        public async Task<NewsFilterModel> Handle(SaveInvestmentNewsFilterCommand request, CancellationToken cancellationToken)
        {
            var userId = principal.UserId!;
            var phrases = request.Phrases == null ? null : NewsFilter.Clean(request.Phrases);
            try
            {
                await SaveAsync(userId, phrases, request.ShowHidden, cancellationToken);
            }
            catch (DbUpdateException)
            {
                // Saved for the first time from two tabs at once: the unique index kept one, so update that
                foreach (var entry in context.ChangeTracker.Entries<InvestmentSettings>().ToList()) entry.State = EntityState.Detached;
                await SaveAsync(userId, phrases, request.ShowHidden, cancellationToken);
            }
            return new NewsFilterModel(phrases ?? [.. NewsFilter.Defaults], phrases == null, request.ShowHidden);
        }

        private async Task SaveAsync(string userId, List<string>? phrases, bool showHidden, CancellationToken cancellationToken)
        {
            var settings = await context.InvestmentSettings.FirstOrDefaultAsync(s => s.UserId == userId, cancellationToken);
            if (settings == null)
            {
                settings = new InvestmentSettings { UserId = userId };
                context.InvestmentSettings.Add(settings);
            }
            settings.HiddenHeadlinePhrases = NewsFilter.Write(phrases);
            settings.ShowHiddenHeadlines = showHidden;
            settings.UpdatedAt = clock.GetUtcNow();
            await context.SaveChangesAsync(cancellationToken);
        }
    }
}
