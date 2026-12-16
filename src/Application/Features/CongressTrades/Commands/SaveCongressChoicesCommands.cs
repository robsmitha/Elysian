using Elysian.Application.Exceptions;
using Elysian.Application.Features.CongressTrades.Queries;
using Elysian.Domain.Data;
using Elysian.Domain.Security;
using Elysian.Infrastructure.Context;
using FluentValidation;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace Elysian.Application.Features.CongressTrades.Commands
{
    /// <summary>
    /// The person says which member a name in the trades is, or that it's no member. Their choice is never
    /// overwritten by the matching job. The trades' links are worked out again on the next hourly run.
    /// </summary>
    /// <param name="Bioguide">The member, or null for "not a member of Congress"</param>
    [Authorize(Policy = PolicyNames.BudgetWrite)]
    public record SaveCongressMemberMatchCommand(string Slug, string? Bioguide) : IRequest<Unit>;

    public class SaveCongressMemberMatchCommandValidator : AbstractValidator<SaveCongressMemberMatchCommand>
    {
        public SaveCongressMemberMatchCommandValidator()
        {
            RuleFor(c => c.Slug).NotEmpty().MaximumLength(100);
            RuleFor(c => c.Bioguide).Must(b => b == null || GetCongressMemberQueryValidator.BioguidePattern().IsMatch(b))
                .WithMessage("That isn't a member's id.");
        }
    }

    public class SaveCongressMemberMatchCommandHandler(ElysianContext context, TimeProvider clock) : IRequestHandler<SaveCongressMemberMatchCommand, Unit>
    {
        public async Task<Unit> Handle(SaveCongressMemberMatchCommand request, CancellationToken cancellationToken)
        {
            var match = await context.CongressMemberMatches.FirstOrDefaultAsync(m => m.MemberSlug == request.Slug, cancellationToken)
                ?? throw new NotFoundException("Name", request.Slug);
            if (request.Bioguide != null && !await context.CongressMembers.AnyAsync(m => m.Bioguide == request.Bioguide, cancellationToken))
            {
                throw new NotFoundException("Member", request.Bioguide);
            }

            match.Bioguide = request.Bioguide;
            match.Source = CongressMemberMatch.User;
            match.Status = request.Bioguide == null ? CongressMemberMatch.NotAMember : CongressMemberMatch.Matched;
            match.UpdatedAt = clock.GetUtcNow();

            foreach (var trade in await context.CongressTrades.Where(t => t.MemberSlug == request.Slug).ToListAsync(cancellationToken))
            {
                trade.Bioguide = request.Bioguide;
                trade.RelatedAt = null;
            }
            await context.SaveChangesAsync(cancellationToken);
            return Unit.Value;
        }
    }

    /// <summary>
    /// The person approves or rejects a lobbying client for a company. Only approved clients' reports are read
    /// and linked. The company's trades are linked again on the next hourly run.
    /// </summary>
    [Authorize(Policy = PolicyNames.BudgetWrite)]
    public record SaveLobbyingClientMatchCommand(string Ticker, string ClientName, bool Approve) : IRequest<Unit>;

    public class SaveLobbyingClientMatchCommandValidator : AbstractValidator<SaveLobbyingClientMatchCommand>
    {
        public SaveLobbyingClientMatchCommandValidator()
        {
            RuleFor(c => c.Ticker).NotEmpty().MaximumLength(16);
            RuleFor(c => c.ClientName).NotEmpty().MaximumLength(300);
        }
    }

    public class SaveLobbyingClientMatchCommandHandler(ElysianContext context, TimeProvider clock) : IRequestHandler<SaveLobbyingClientMatchCommand, Unit>
    {
        public async Task<Unit> Handle(SaveLobbyingClientMatchCommand request, CancellationToken cancellationToken)
        {
            var ticker = request.Ticker.Trim().ToUpperInvariant();
            var key = LobbyingNames.Key(request.ClientName);
            var match = await context.LobbyingClientMatches.FirstOrDefaultAsync(m => m.Ticker == ticker && m.ClientKey == key && key != "", cancellationToken)
                ?? throw new NotFoundException("Lobbying client", request.ClientName);

            var now = clock.GetUtcNow();
            match.Status = request.Approve ? LobbyingClientMatch.Approved : LobbyingClientMatch.Rejected;
            match.DecidedAt = now;
            match.UpdatedAt = now;
            foreach (var trade in await context.CongressTrades.Where(t => t.Ticker == ticker).ToListAsync(cancellationToken)) trade.RelatedAt = null;
            await context.SaveChangesAsync(cancellationToken);
            return Unit.Value;
        }
    }
}
