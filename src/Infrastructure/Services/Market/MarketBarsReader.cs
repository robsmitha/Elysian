using Elysian.Application.Features.Investments;
using Elysian.Application.Interfaces;
using Elysian.Infrastructure.Context;
using Microsoft.EntityFrameworkCore;

namespace Elysian.Infrastructure.Services.Market
{
    public class MarketBarsReader(PlatformContext context) : IMarketBars
    {
        public async Task<IReadOnlyDictionary<string, BarHistory>> GetAsync(IReadOnlyCollection<string> symbols, DateOnly from, DateOnly through,
            CancellationToken cancellationToken)
        {
            var wanted = symbols.Select(InvestmentMath.Normalize).Distinct().ToList();
            var bars = await context.MarketBars.AsNoTracking()
                .Where(b => wanted.Contains(b.Symbol) && b.TradingDate >= from && b.TradingDate <= through)
                .OrderBy(b => b.TradingDate)
                .Select(b => new { b.Symbol, b.TradingDate, b.Open, b.High, b.Low, b.Close, b.Volume })
                .ToListAsync(cancellationToken);
            var splits = await context.MarketSplits.AsNoTracking().Where(s => wanted.Contains(s.Symbol) && s.EffectiveDate >= from)
                .Select(s => new { s.Symbol, s.EffectiveDate, s.Factor }).ToListAsync(cancellationToken);
            var bySymbol = splits.ToLookup(s => s.Symbol, s => new SplitFound(s.EffectiveDate, s.Factor), StringComparer.Ordinal);
            return bars.GroupBy(b => b.Symbol, StringComparer.Ordinal).ToDictionary(g => g.Key,
                g => new BarHistory([.. g.Select(b => new PriceBar(b.TradingDate, b.Open, b.High, b.Low, b.Close, b.Volume))], [.. bySymbol[g.Key]]),
                StringComparer.Ordinal);
        }

        public async Task<IReadOnlyList<DividendPaid>> GetDividendsAsync(IReadOnlyCollection<string> symbols, DateOnly from, CancellationToken cancellationToken)
        {
            var wanted = symbols.Select(InvestmentMath.Normalize).Distinct().ToList();
            if (wanted.Count == 0) return [];
            return await context.MarketDividends.AsNoTracking()
                .Where(d => wanted.Contains(d.Symbol) && d.ExDividendDate >= from && d.Currency == "USD" && d.CashAmount > 0)
                .OrderBy(d => d.ExDividendDate)
                .Select(d => new DividendPaid(d.Symbol, d.ExDividendDate, d.CashAmount))
                .ToListAsync(cancellationToken);
        }

        public async Task<BreadthDay?> GetBreadthAsync(DateOnly day, CancellationToken cancellationToken) =>
            await context.MarketBreadthDays.AsNoTracking().Where(b => b.TradingDate == day)
                .Select(b => new BreadthDay(b.TradingDate, b.ComparedWith, b.Advancers, b.Decliners, b.Unchanged))
                .FirstOrDefaultAsync(cancellationToken);

        public async Task<IReadOnlyDictionary<string, int>> CountAsync(IReadOnlyCollection<string> symbols, DateOnly from, CancellationToken cancellationToken)
        {
            var wanted = symbols.Select(InvestmentMath.Normalize).Distinct().ToList();
            if (wanted.Count == 0) return new Dictionary<string, int>();
            var counts = await context.MarketBars.AsNoTracking().Where(b => wanted.Contains(b.Symbol) && b.TradingDate >= from)
                .GroupBy(b => b.Symbol).Select(g => new { Symbol = g.Key, Bars = g.Count() }).ToListAsync(cancellationToken);
            return counts.ToDictionary(c => c.Symbol, c => c.Bars, StringComparer.Ordinal);
        }

        public async Task<IReadOnlyList<DateOnly>> GetSavedDaysAsync(DateOnly from, CancellationToken cancellationToken) =>
            await context.MarketHistoryDays.AsNoTracking().Where(d => d.TradingDate >= from && d.Bars > 0)
                .OrderBy(d => d.TradingDate).Select(d => d.TradingDate).ToListAsync(cancellationToken);
    }
}
