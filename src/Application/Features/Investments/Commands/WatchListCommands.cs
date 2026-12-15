using Elysian.Application.Exceptions;
using Elysian.Application.Features.Investments.Models;
using Elysian.Application.Features.Investments.Queries;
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
    /// Adds a US stock or fund to the signed-in person's watch list. It must be one the market data provider
    /// knows, the list holds at most 20, and a symbol is on it once. Owning it is no reason to refuse.
    /// </summary>
    [Authorize(Policy = PolicyNames.BudgetWrite)]
    public record AddWatchListItemCommand(string Symbol) : IRequest<WatchRowModel>;

    public class AddWatchListItemCommandValidator : AbstractValidator<AddWatchListItemCommand>
    {
        public AddWatchListItemCommandValidator()
        {
            RuleFor(c => c.Symbol).Must(s => InvestmentMath.IsSymbol(s?.Trim().ToUpperInvariant()))
                .WithMessage("A symbol is 1 to 12 letters, numbers, dots or dashes, such as AAPL or BRK.B.");
        }
    }

    public class AddWatchListItemCommandHandler(ElysianContext context, IMarketData market, IClaimsPrincipalAccessor principal,
        TimeProvider clock) : IRequestHandler<AddWatchListItemCommand, WatchRowModel>
    {
        public async Task<WatchRowModel> Handle(AddWatchListItemCommand request, CancellationToken cancellationToken)
        {
            var userId = principal.UserId!;
            var symbol = InvestmentMath.Normalize(request.Symbol);
            var list = await context.WatchListItems.Where(w => w.UserId == userId).Select(w => w.Symbol).ToListAsync(cancellationToken);
            if (list.Contains(symbol)) throw new ConflictException($"{symbol} is already on your watch list.");
            if (list.Count >= WatchListItem.MaxPerPerson)
            {
                throw new ConflictException($"Your watch list holds {WatchListItem.MaxPerPerson}. Remove one to add another.");
            }

            // Usually answered from the search the page just made, so it costs no call
            var search = await market.SearchAsync(symbol, cancellationToken);
            if (search.RetryAfter is TimeSpan wait)
            {
                throw new TooManyRequestsException("Finnhub's limit is reached for the moment. Try again in a few seconds.", clock.GetUtcNow() + wait);
            }
            if (search.ProviderFailed) throw new ConflictException("Finnhub isn't answering right now. Try again in a minute.");
            var match = search.Matches.FirstOrDefault(m => m.Symbol == symbol)
                ?? throw new ConflictException($"Finnhub doesn't have {symbol} as a US stock or fund.");

            context.WatchListItems.Add(new WatchListItem
            {
                UserId = userId,
                Symbol = symbol,
                Name = match.Name.Length > 200 ? match.Name[..200] : match.Name,
                Kind = match.Kind,
                AddedAt = clock.GetUtcNow(),
            });
            try
            {
                await context.SaveChangesAsync(cancellationToken);
            }
            catch (DbUpdateException)
            {
                // Added twice at once from two taps or two tabs: the unique index kept one
                throw new ConflictException($"{symbol} is already on your watch list.");
            }

            var state = await market.GetMarketStateAsync(MarketCaller.Page, cancellationToken);
            var quotes = await market.GetQuotesAsync([symbol], state, MarketCaller.Page, cancellationToken);
            var metrics = await market.GetMetricsAsync([symbol], MarketCaller.Page, cancellationToken);
            var lots = await HoldingLots.ForUserAsync(context, userId, cancellationToken);
            var model = InvestmentMath.Build(lots, quotes, state,
                new MarketExtras([new WatchItem(symbol, match.Name, match.Kind)], metrics, null, new HashSet<string>()));
            return model.Watch[0];
        }
    }

    /// <summary>Takes a symbol off the signed-in person's watch list. Taking off one that isn't there is fine.</summary>
    [Authorize(Policy = PolicyNames.BudgetWrite)]
    public record RemoveWatchListItemCommand(string Symbol) : IRequest;

    public class RemoveWatchListItemCommandHandler(ElysianContext context, IClaimsPrincipalAccessor principal)
        : IRequestHandler<RemoveWatchListItemCommand>
    {
        public async Task Handle(RemoveWatchListItemCommand request, CancellationToken cancellationToken)
        {
            var userId = principal.UserId!;
            var symbol = InvestmentMath.Normalize(request.Symbol ?? "");
            var item = await context.WatchListItems.FirstOrDefaultAsync(w => w.UserId == userId && w.Symbol == symbol, cancellationToken);
            if (item == null) return;
            context.WatchListItems.Remove(item);
            await context.SaveChangesAsync(cancellationToken);
        }
    }
}
