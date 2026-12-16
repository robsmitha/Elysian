using Elysian.Application.Features.CongressTrades.Models;
using Elysian.Domain.Data;
using Elysian.Domain.Security;
using Elysian.Infrastructure.Context;
using Elysian.Infrastructure.Settings;
using Finbuckle.MultiTenant.Abstractions;
using FluentValidation;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Elysian.Application.Features.CongressTrades.Queries
{
    /// <summary>
    /// The members of Congress a name could mean, current members first, for the assistant's "what has Rep. Example
    /// traded?" (robsmitha.com docs/markets-assistant-review.md, Phase 2). Every word given must be in the member's
    /// name. Behind budget.read and the investments module, like the member page it leads to.
    /// </summary>
    [Authorize(Policy = PolicyNames.BudgetRead)]
    public record FindCongressMembersQuery(string Name) : IRequest<List<FoundMemberModel>>;

    public class FindCongressMembersQueryValidator : AbstractValidator<FindCongressMembersQuery>
    {
        public FindCongressMembersQueryValidator()
        {
            RuleFor(q => q.Name).NotEmpty().MaximumLength(100);
            RuleFor(q => q.Name).Must(n => CongressReader.NameWords(n).Count > 0).WithMessage("Give a member's name.");
        }
    }

    public class FindCongressMembersQueryHandler(ElysianContext context, IOptions<CongressTradesSettings> settings,
        IMultiTenantContextAccessor<ElysianTenantInfo> tenants) : IRequestHandler<FindCongressMembersQuery, List<FoundMemberModel>>
    {
        public const int MaxFound = 5;

        public async Task<List<FoundMemberModel>> Handle(FindCongressMembersQuery request, CancellationToken cancellationToken)
        {
            if (!GetCongressTradesPageQueryHandler.Licensed(settings.Value, tenants)) return [];

            var words = CongressReader.NameWords(request.Name);
            var members = (await context.CongressMembers.AsNoTracking()
                    .Select(m => new { m.Bioguide, m.FirstName, m.LastName, m.Nickname, m.Suffix, m.OfficialName, m.Current })
                    .ToListAsync(cancellationToken))
                .Where(m => words.All(w => $"{m.FirstName} {m.Nickname} {m.LastName} {m.OfficialName}".Contains(w, StringComparison.OrdinalIgnoreCase)))
                .OrderByDescending(m => m.Current).ThenBy(m => m.LastName, StringComparer.OrdinalIgnoreCase).ThenBy(m => m.FirstName, StringComparer.OrdinalIgnoreCase)
                .Take(MaxFound)
                .ToList();
            if (members.Count == 0) return [];

            var terms = await CongressReader.TermsAsync(context, members.Select(m => m.Bioguide), cancellationToken);
            return [.. members.Select(m =>
            {
                var term = terms.Where(t => t.Bioguide == m.Bioguide).OrderByDescending(t => t.Start).FirstOrDefault();
                var name = $"{m.Nickname ?? m.FirstName} {m.LastName}{(m.Suffix is { Length: > 0 } s ? " " + s : "")}";
                return new FoundMemberModel(m.Bioguide, name, m.Current, term?.Chamber, term?.State, term?.District, term?.Party);
            })];
        }
    }
}
