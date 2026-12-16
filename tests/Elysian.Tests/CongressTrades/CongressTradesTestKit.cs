using Elysian.Application.Interfaces;

namespace Elysian.Tests.CongressTrades
{
    /// <summary>
    /// Made-up members and trades for the Congress trades tests. These repos are public and the trade provider's data
    /// is licensed to one person, so no real record is ever used here: the people, states and tickers are invented
    /// ("ZZ" is no state).
    /// </summary>
    public static class CongressTradesTestKit
    {
        public static CongressTradeRow Trade(string slug = "ada-example", string ticker = "EXMP", string type = "purchase",
            string traded = "2026-11-02", string disclosed = "2026-11-20", long low = 1001, long high = 15000,
            string chamber = "house", string state = "ZZ", int? district = 1, string? name = null, string asset = "Example Corp Common Stock") =>
            new(name ?? Name(slug), slug, chamber, state, chamber == "senate" ? null : district, ticker, asset, type, low, high,
                $"${low:N0} - ${high:N0}", DateOnly.Parse(traded), DateOnly.Parse(disclosed));

        private static string Name(string slug) =>
            string.Join(' ', slug.Split('-').Select(part => char.ToUpperInvariant(part[0]) + part[1..]));
    }

    public sealed class Clock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    /// <summary>A trade source answering from a function of the week and page asked for, recording each call</summary>
    public sealed class FakeTradeSource : ICongressTradeSource
    {
        public int PageSize { get; set; } = 250;
        public int MaxPage => 3;

        public List<(DateOnly From, DateOnly To, int Page)> Calls { get; } = [];

        /// <summary>Rows for a week and page; empty when not set</summary>
        public Func<DateOnly, DateOnly, int, TradeSourceResult>? Answer { get; set; }

        /// <summary>Rows and calls the provider says are left after each call, counting down from these</summary>
        public int? Requests { get; set; }
        public int? Rows { get; set; }

        public Task<TradeSourceResult> GetTradesAsync(DateOnly from, DateOnly to, int page, CancellationToken cancellationToken)
        {
            Calls.Add((from, to, page));
            var result = Answer?.Invoke(from, to, page) ?? new TradeSourceResult(TradeSourceOutcome.Ok, []);
            if (result.Outcome != TradeSourceOutcome.Ok) return Task.FromResult(result);
            if (Requests != null) Requests--;
            if (Rows != null) Rows = Math.Max(0, Rows.Value - result.Rows.Count);
            return Task.FromResult(result with { RequestsLeft = result.RequestsLeft ?? Requests, RowsLeft = result.RowsLeft ?? Rows });
        }

        public static TradeSourceResult Ok(params CongressTradeRow[] rows) => new(TradeSourceOutcome.Ok, rows);
    }
}
