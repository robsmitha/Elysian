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
    /// overwritten by the matching job. The trades' links are worked out again on the next hourly run. Reopen takes a
    /// choice back: the name waits again, and the matching job may match it by itself if the data now allows.
    /// </summary>
    /// <param name="Bioguide">The member, or null for "not a member of Congress"</param>
    /// <param name="Reopen">Take back the choice made for this name (Bioguide is then null)</param>
    [Authorize(Policy = PolicyNames.BudgetWrite)]
    public record SaveCongressMemberMatchCommand(string Slug, string? Bioguide, bool Reopen = false) : IRequest<Unit>;

    public class SaveCongressMemberMatchCommandValidator : AbstractValidator<SaveCongressMemberMatchCommand>
    {
        public SaveCongressMemberMatchCommandValidator()
        {
            RuleFor(c => c.Slug).NotEmpty().MaximumLength(100);
            RuleFor(c => c.Bioguide).Must(b => b == null || GetCongressMemberQueryValidator.BioguidePattern().IsMatch(b))
                .WithMessage("That isn't a member's id.");
            RuleFor(c => c.Bioguide).Null().When(c => c.Reopen).WithMessage("Taking a choice back doesn't name a member.");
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
            match.Source = request.Reopen ? CongressMemberMatch.Auto : CongressMemberMatch.User;
            match.Status = request.Reopen ? CongressMemberMatch.NeedsReview
                : request.Bioguide == null ? CongressMemberMatch.NotAMember : CongressMemberMatch.Matched;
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
    /// and linked. The company's trades are linked again on the next hourly run. Reopen takes the choice back: the
    /// name waits again, and its reports, if any were read, aren't used until it's approved.
    /// </summary>
    [Authorize(Policy = PolicyNames.BudgetWrite)]
    public record SaveLobbyingClientMatchCommand(string Ticker, string ClientName, bool Approve, bool Reopen = false) : IRequest<Unit>;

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

            Decide(match, request.Reopen ? null : request.Approve, clock.GetUtcNow());
            await RelinkAsync(context, [ticker], cancellationToken);
            await context.SaveChangesAsync(cancellationToken);
            return Unit.Value;
        }

        /// <summary>Approved, rejected, or (null) waiting again</summary>
        public static void Decide(LobbyingClientMatch match, bool? approve, DateTimeOffset now)
        {
            match.Status = approve switch
            {
                true => LobbyingClientMatch.Approved,
                false => LobbyingClientMatch.Rejected,
                null => LobbyingClientMatch.Suggested,
            };
            match.DecidedAt = approve == null ? null : now;
            match.UpdatedAt = now;
        }

        /// <summary>The companies' trades are linked again on the next hourly run</summary>
        public static async Task RelinkAsync(ElysianContext context, IReadOnlyCollection<string> tickers, CancellationToken cancellationToken)
        {
            var list = tickers.ToList();
            foreach (var trade in await context.CongressTrades.Where(t => list.Contains(t.Ticker)).ToListAsync(cancellationToken)) trade.RelatedAt = null;
        }
    }

    /// <summary>One lobbying client name, the company it's for, and whether it's the company</summary>
    public record LobbyingClientChoice(string Ticker, string ClientName, bool Approve);

    /// <summary>
    /// Several lobbying clients decided at once: the page's "Mark all as the company", sending exactly the names the
    /// person saw and confirmed. All are saved or none: one that can't be found stops the lot.
    /// </summary>
    [Authorize(Policy = PolicyNames.BudgetWrite)]
    public record SaveLobbyingClientMatchesCommand(List<LobbyingClientChoice> Choices) : IRequest<Unit>;

    public class SaveLobbyingClientMatchesCommandValidator : AbstractValidator<SaveLobbyingClientMatchesCommand>
    {
        public const int MaxChoices = 100;

        public SaveLobbyingClientMatchesCommandValidator()
        {
            RuleFor(c => c.Choices).NotEmpty().Must(c => c == null || c.Count <= MaxChoices).WithMessage($"At most {MaxChoices} at once.");
            RuleForEach(c => c.Choices).ChildRules(choice =>
            {
                choice.RuleFor(c => c.Ticker).NotEmpty().MaximumLength(16);
                choice.RuleFor(c => c.ClientName).NotEmpty().MaximumLength(300);
            });
        }
    }

    public class SaveLobbyingClientMatchesCommandHandler(ElysianContext context, TimeProvider clock) : IRequestHandler<SaveLobbyingClientMatchesCommand, Unit>
    {
        public async Task<Unit> Handle(SaveLobbyingClientMatchesCommand request, CancellationToken cancellationToken)
        {
            var wanted = request.Choices.Select(c => (Ticker: c.Ticker.Trim().ToUpperInvariant(), Key: LobbyingNames.Key(c.ClientName), c.ClientName, c.Approve)).ToList();
            var tickers = wanted.Select(w => w.Ticker).Distinct().ToList();
            var matches = await context.LobbyingClientMatches.Where(m => tickers.Contains(m.Ticker) && m.ClientKey != "").ToListAsync(cancellationToken);

            var now = clock.GetUtcNow();
            foreach (var choice in wanted)
            {
                var match = matches.FirstOrDefault(m => m.Ticker == choice.Ticker && m.ClientKey == choice.Key && choice.Key != "")
                    ?? throw new NotFoundException("Lobbying client", choice.ClientName);
                SaveLobbyingClientMatchCommandHandler.Decide(match, choice.Approve, now);
            }
            await SaveLobbyingClientMatchCommandHandler.RelinkAsync(context, tickers, cancellationToken);
            await context.SaveChangesAsync(cancellationToken);
            return Unit.Value;
        }
    }
}
