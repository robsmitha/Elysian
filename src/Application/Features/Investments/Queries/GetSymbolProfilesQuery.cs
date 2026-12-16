using Elysian.Application.Features.Investments.Models;
using Elysian.Application.Interfaces;
using Elysian.Domain.Security;
using FluentValidation;
using MediatR;

namespace Elysian.Application.Features.Investments.Queries
{
    /// <summary>
    /// Each symbol's name and industry from Finnhub's profile (kept 30 days), for the assistant's portfolio by industry.
    /// A profile with no name is a fund's: Finnhub's free plan has no fund profiles.
    /// </summary>
    [Authorize(Policy = PolicyNames.BudgetRead)]
    public record GetSymbolProfilesQuery(List<string> Symbols) : IRequest<SymbolProfilesModel>;

    public class GetSymbolProfilesQueryValidator : AbstractValidator<GetSymbolProfilesQuery>
    {
        public const int MaxSymbols = 40;

        public GetSymbolProfilesQueryValidator()
        {
            RuleFor(q => q.Symbols).NotNull().Must(s => s.Count <= MaxSymbols).WithMessage($"At most {MaxSymbols} symbols at a time.");
            RuleForEach(q => q.Symbols).Must(s => s != null && InvestmentMath.IsSymbol(InvestmentMath.Normalize(s)))
                .WithMessage("That isn't a symbol: use letters, numbers, a dot or a dash, up to 12.");
        }
    }

    public class GetSymbolProfilesQueryHandler(IMarketData market) : IRequestHandler<GetSymbolProfilesQuery, SymbolProfilesModel>
    {
        public async Task<SymbolProfilesModel> Handle(GetSymbolProfilesQuery request, CancellationToken cancellationToken)
        {
            var symbols = request.Symbols.Select(InvestmentMath.Normalize).Distinct().ToList();
            if (symbols.Count == 0) return new SymbolProfilesModel([], []);
            var batch = await market.GetProfilesAsync(symbols, MarketCaller.Page, cancellationToken);
            var profiles = new List<SymbolProfileModel>();
            foreach (var symbol in symbols)
            {
                if (!batch.Values.TryGetValue(symbol, out var p)) continue;
                profiles.Add(new SymbolProfileModel(symbol, p.Name, p.Name == null ? null : p.Industry, p.Name == null));
            }
            return new SymbolProfilesModel(profiles, [.. symbols.Where(s => !batch.Values.ContainsKey(s))]);
        }
    }
}
