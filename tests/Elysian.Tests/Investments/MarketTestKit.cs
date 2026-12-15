using Elysian.Application.Interfaces;
using Elysian.Domain.Responses.Finnhub;
using Elysian.Infrastructure.Context;
using Microsoft.EntityFrameworkCore;

namespace Elysian.Tests.Investments
{
    /// <summary>
    /// Market data for tests. The quotes are Finnhub's real answers from the owner's snapshot of Monday,
    /// Dec 14, 2026, after the close (finnhub-snapshot.json), so a figure can be checked against the mockup.
    /// </summary>
    public static class MarketTestKit
    {
        /// <summary>Dec 14, 2026, 4:00 PM ET: the time on every quote taken after that day's close</summary>
        public const long Dec14Close = 1797282000;

        /// <summary>Dec 14, 2026, 4:30 PM ET (21:30 UTC)</summary>
        public static readonly DateTimeOffset AfterTheClose = new(2026, 12, 14, 21, 30, 0, TimeSpan.Zero);

        /// <summary>Dec 14, 2026, 11:00 AM ET (16:00 UTC)</summary>
        public static readonly DateTimeOffset MidSession = new(2026, 12, 14, 16, 0, 0, TimeSpan.Zero);

        public static FinnhubQuote Quote(decimal current, decimal previousClose, decimal? high = null, decimal? low = null, long time = Dec14Close) => new()
        {
            Current = current,
            Change = current - previousClose,
            ChangePercent = previousClose == 0 ? null : (current - previousClose) / previousClose * 100,
            High = high ?? current,
            Low = low ?? current,
            Open = previousClose,
            PreviousClose = previousClose,
            Time = time,
        };

        public static FinnhubQuote Aapl => Quote(332.67m, 338.65m, 340.46m, 331.28m);
        public static FinnhubQuote Msft => Quote(428.19m, 439.91m, 443.05m, 427.95m);
        public static FinnhubQuote Vti => Quote(344.55m, 348.38m, 351.45m, 344.5m);
        public static FinnhubQuote Spy => Quote(697.43m, 705.29m, 711.64m, 697.33m);

        // The snapshot's /stock/metric figures
        public static FinnhubMetric AaplMetric => new() { High52 = 360.83m, High52Date = "2026-11-13", Low52 = 243.42m, Low52Date = "2026-01-20", Return52Weeks = 21.8034m, ReturnYearToDate = 24.5678m };
        public static FinnhubMetric MsftMetric => new() { High52 = 559.15m, High52Date = "2026-11-04", Low52 = 349.2m, Low52Date = "2026-06-25", Return52Weeks = -9.0099m, ReturnYearToDate = -9.0381m };
        public static FinnhubMetric VtiMetric => new() { High52 = 385.1199m, High52Date = "2026-08-13", Low52 = 310.4m, Low52Date = "2026-03-30", Return52Weeks = 2.5039m, ReturnYearToDate = 3.9103m };

        // The snapshot's /calendar/earnings answers
        public static List<FinnhubEarningsDate> AaplCalendar => [new() { Symbol = "AAPL", Date = "2027-01-27", Hour = "", EpsEstimate = 2.9602m }];
        public static List<FinnhubEarningsDate> MsftCalendar => [new() { Symbol = "MSFT", Date = "2027-01-26", Hour = "amc", EpsEstimate = 4.9671m }];

        public static MarketMetric Metric(FinnhubMetric m) =>
            new(m.High52, m.Low52, m.High52Date == null ? null : DateOnly.Parse(m.High52Date), m.Low52Date == null ? null : DateOnly.Parse(m.Low52Date),
                m.Return52Weeks, m.ReturnYearToDate, m.Return5Days, m.Return13Weeks, m.Return26Weeks);

        public static FinnhubSearchMatch Match(string symbol, string name, string type = "Common Stock") =>
            new() { Symbol = symbol, DisplaySymbol = symbol, Description = name, Type = type };

        /// <summary>What Finnhub answers for a symbol it doesn't have</summary>
        public static FinnhubQuote Unknown => new() { Current = 0, PreviousClose = 0, Time = 0 };

        public static PlatformContext Platform() =>
            new(new DbContextOptionsBuilder<PlatformContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);

        public static MarketQuote Live(string symbol, FinnhubQuote quote, bool fresh = true) =>
            new(symbol, quote.Current!.Value, quote.PreviousClose!.Value, quote.High, quote.Low,
                DateTimeOffset.FromUnixTimeSeconds(quote.Time), AfterTheClose, fresh);

        public static MarketState Closed(DateOnly? day = null) => new(false, "post-market", null, day ?? new DateOnly(2026, 12, 14), true);
        public static MarketState Open(DateOnly? day = null) => new(true, "regular", null, day ?? new DateOnly(2026, 12, 14), true);
    }

    /// <summary>Finnhub, scripted: answers from a table, counts what was asked, and can fail on demand</summary>
    public sealed class FakeFinnhub : IFinnhubClient
    {
        public Dictionary<string, FinnhubQuote> Quotes { get; } = new(StringComparer.OrdinalIgnoreCase);
        public FinnhubMarketStatus Status { get; set; } = new() { Exchange = "US", IsOpen = false, Session = "post-market", Timezone = "America/New_York" };

        /// <summary>When set, every call answers with this outcome instead</summary>
        public FinnhubOutcome? Outcome { get; set; }
        public TimeSpan? RetryAfter { get; set; }

        public List<string> AskedQuotes { get; } = [];
        public int StatusCalls { get; private set; }

        public Task<FinnhubResult<FinnhubQuote>> GetQuoteAsync(string symbol, CancellationToken cancellationToken)
        {
            lock (AskedQuotes) AskedQuotes.Add(symbol);
            if (Outcome is FinnhubOutcome outcome && outcome != FinnhubOutcome.Ok)
            {
                return Task.FromResult(new FinnhubResult<FinnhubQuote>(outcome, RetryAfter: RetryAfter));
            }
            return Task.FromResult(Quotes.TryGetValue(symbol, out var quote)
                ? FinnhubResult<FinnhubQuote>.Ok(quote)
                : FinnhubResult<FinnhubQuote>.Ok(MarketTestKit.Unknown));
        }

        public Task<FinnhubResult<FinnhubMarketStatus>> GetMarketStatusAsync(CancellationToken cancellationToken)
        {
            StatusCalls++;
            if (Outcome is FinnhubOutcome outcome && outcome != FinnhubOutcome.Ok)
            {
                return Task.FromResult(new FinnhubResult<FinnhubMarketStatus>(outcome, RetryAfter: RetryAfter));
            }
            return Task.FromResult(FinnhubResult<FinnhubMarketStatus>.Ok(Status));
        }

        public Dictionary<string, FinnhubMetric> Metrics { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, List<FinnhubEarningsDate>> Calendars { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, List<FinnhubSearchMatch>> Searches { get; } = new(StringComparer.OrdinalIgnoreCase);

        public List<string> AskedMetrics { get; } = [];
        public List<string> AskedCalendars { get; } = [];
        public List<(DateOnly From, DateOnly To)> CalendarRanges { get; } = [];
        public List<string> AskedSearches { get; } = [];

        public Task<FinnhubResult<FinnhubMetricResponse>> GetMetricAsync(string symbol, CancellationToken cancellationToken)
        {
            lock (AskedMetrics) AskedMetrics.Add(symbol);
            if (Outcome is FinnhubOutcome outcome && outcome != FinnhubOutcome.Ok) return Task.FromResult(new FinnhubResult<FinnhubMetricResponse>(outcome, RetryAfter: RetryAfter));
            // Finnhub answers an unknown symbol with an empty metric
            return Task.FromResult(FinnhubResult<FinnhubMetricResponse>.Ok(new FinnhubMetricResponse { Metric = Metrics.GetValueOrDefault(symbol) ?? new FinnhubMetric() }));
        }

        public Task<FinnhubResult<FinnhubEarningsCalendar>> GetEarningsCalendarAsync(string symbol, DateOnly from, DateOnly to, CancellationToken cancellationToken)
        {
            lock (AskedCalendars)
            {
                AskedCalendars.Add(symbol);
                CalendarRanges.Add((from, to));
            }
            if (Outcome is FinnhubOutcome outcome && outcome != FinnhubOutcome.Ok) return Task.FromResult(new FinnhubResult<FinnhubEarningsCalendar>(outcome, RetryAfter: RetryAfter));
            return Task.FromResult(FinnhubResult<FinnhubEarningsCalendar>.Ok(new FinnhubEarningsCalendar { EarningsCalendar = Calendars.GetValueOrDefault(symbol) ?? [] }));
        }

        public Task<FinnhubResult<FinnhubSearch>> SearchAsync(string query, CancellationToken cancellationToken)
        {
            lock (AskedSearches) AskedSearches.Add(query);
            if (Outcome is FinnhubOutcome outcome && outcome != FinnhubOutcome.Ok) return Task.FromResult(new FinnhubResult<FinnhubSearch>(outcome, RetryAfter: RetryAfter));
            return Task.FromResult(FinnhubResult<FinnhubSearch>.Ok(new FinnhubSearch { Result = Searches.GetValueOrDefault(query) ?? [] }));
        }
    }

    /// <summary>A job's wait that doesn't wait, and counts</summary>
    public sealed class NoWaitPacing(Action<TimeSpan>? passTime = null) : MarketJobPacing
    {
        public List<TimeSpan> Waits { get; } = [];

        public override Task WaitAsync(TimeSpan wait, CancellationToken cancellationToken)
        {
            Waits.Add(wait);
            passTime?.Invoke(wait);
            return Task.CompletedTask;
        }
    }

    /// <summary>Seeds a brokerage link and what it holds, for one person</summary>
    public static class HoldingSeeds
    {
        public static void Brokerage(TestHost host, string userId, int userKey, string itemId,
            params (string? Ticker, decimal Shares, decimal Value, string Type)[] holdings)
        {
            var user = host.Context.Users.FirstOrDefault(u => u.ExternalUserId == userId);
            if (user == null)
            {
                user = TestHost.User(userKey, userId, $"{userId}@example.com");
                host.Context.Users.Add(user);
            }
            var item = new Domain.Data.InstitutionAccessItem
            {
                ItemId = itemId,
                InstitutionId = "ins_brokerage",
                InstitutionName = "E*TRADE",
                SyncsTransactions = false,
                SyncsHoldings = true,
                AccessUsers = [new Domain.Data.InstitutionAccessItemUser { UserId = user.UserId }],
            };
            var account = new Domain.Data.FinancialAccount
            {
                PlaidAccountId = $"{itemId}-acct",
                Name = "Individual Brokerage",
                Mask = "4321",
                Type = "investment",
                Subtype = "brokerage",
                InstitutionAccessItem = item,
                Holdings = [.. holdings.Select((h, i) => new Domain.Data.InvestmentHolding
                {
                    PlaidSecurityId = $"{itemId}-sec-{i}",
                    TickerSymbol = h.Ticker,
                    Name = h.Ticker ?? "U.S. Dollar",
                    SecurityType = h.Type,
                    IsCashEquivalent = h.Type == "cash",
                    Quantity = h.Shares,
                    InstitutionValue = h.Value,
                    IsoCurrencyCode = "USD",
                    SyncedAt = new DateTimeOffset(2026, 12, 14, 14, 0, 0, TimeSpan.Zero),
                })],
            };
            host.Context.InstitutionAccessItems.Add(item);
            host.Context.FinancialAccounts.Add(account);
            host.Context.SaveChanges();
        }
    }
}
