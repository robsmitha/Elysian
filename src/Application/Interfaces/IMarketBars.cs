using Elysian.Application.Features.Investments;

namespace Elysian.Application.Interfaces
{
    /// <param name="Bars">Oldest first, as the market reported them (not adjusted for splits)</param>
    public record BarHistory(IReadOnlyList<PriceBar> Bars, IReadOnlyList<SplitFound> Splits);

    /// <param name="Cash">A share, in the share units of the ex-dividend date</param>
    public record DividendPaid(string Symbol, DateOnly ExDate, decimal Cash);

    /// <summary>How many of the market's stocks and funds rose and fell on a day: a rough measure, every symbol in the day's file counted alike</summary>
    public record BreadthDay(DateOnly Day, DateOnly ComparedWith, int Advancers, int Decliners, int Unchanged);

    /// <summary>
    /// The whole daily bars the history job saves from Massive's end-of-day file, for anything that reads more than a
    /// close. Reads only: nothing here calls a provider.
    /// </summary>
    public interface IMarketBars
    {
        /// <summary>Each symbol's saved bars from <paramref name="from"/> to <paramref name="through"/> inclusive, and its splits. A symbol with none saved isn't in the answer.</summary>
        Task<IReadOnlyDictionary<string, BarHistory>> GetAsync(IReadOnlyCollection<string> symbols, DateOnly from, DateOnly through, CancellationToken cancellationToken);

        /// <summary>The trading days from <paramref name="from"/> whose end-of-day file was saved with bars, oldest first: a holiday isn't one</summary>
        Task<IReadOnlyList<DateOnly>> GetSavedDaysAsync(DateOnly from, CancellationToken cancellationToken);

        /// <summary>Cash dividends in US dollars that went ex from <paramref name="from"/> on</summary>
        Task<IReadOnlyList<DividendPaid>> GetDividendsAsync(IReadOnlyCollection<string> symbols, DateOnly from, CancellationToken cancellationToken);

        Task<BreadthDay?> GetBreadthAsync(DateOnly day, CancellationToken cancellationToken);

        /// <summary>How many daily bars are saved for each symbol from <paramref name="from"/> on. A symbol with none isn't in the answer.</summary>
        Task<IReadOnlyDictionary<string, int>> CountAsync(IReadOnlyCollection<string> symbols, DateOnly from, CancellationToken cancellationToken);
    }
}
