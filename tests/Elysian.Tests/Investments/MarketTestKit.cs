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

        // From the snapshot (Dec 14): AAPL's profile, last 4 quarters, analysts and two insider sales
        public static FinnhubProfile AaplProfile => new() { Name = "Apple Inc.", Exchange = "NASDAQ NMS - GLOBAL MARKET", Industry = "Technology", Ticker = "AAPL" };
        public static List<FinnhubEpsQuarter> AaplEps =>
        [
            new() { Period = "2026-09-30", Estimate = 2.0263m, Actual = 2.1m, SurprisePercent = 3.6372m },
            new() { Period = "2026-06-30", Estimate = 1.9271m, Actual = 1.91m, SurprisePercent = -0.8873m },
            new() { Period = "2026-03-31", Estimate = 1.9884m, Actual = 2.01m, SurprisePercent = 1.0863m },
            new() { Period = "2025-12-31", Estimate = 2.7257m, Actual = 2.84m, SurprisePercent = 4.1934m },
        ];
        public static List<FinnhubRecommendation> AaplRatings =>
        [
            new() { Period = "2026-12-01", StrongBuy = 12, Buy = 21, Hold = 13, Sell = 3, StrongSell = 2 },
            new() { Period = "2026-11-01", StrongBuy = 11, Buy = 19, Hold = 15, Sell = 3, StrongSell = 1 },
            new() { Period = "2026-10-01", StrongBuy = 11, Buy = 20, Hold = 14, Sell = 3, StrongSell = 1 },
            new() { Period = "2026-09-01", StrongBuy = 12, Buy = 22, Hold = 15, Sell = 3, StrongSell = 1 },
        ];
        public static List<FinnhubInsiderTrade> AaplInsiders =>
        [
            new() { Name = "Newstead Jennifer", Change = -2398, TransactionDate = "2026-12-08", TransactionCode = "S", TransactionPrice = 350.37m, IsDerivative = false },
            new() { Name = "Newstead Jennifer", Change = -2398, TransactionDate = "2026-12-01", TransactionCode = "S", TransactionPrice = 350.93m, IsDerivative = false },
        ];

        public static FinnhubNewsItem Headline(long id, string headline, string related, long at = Dec14Close, string url = "https://example.com/story") =>
            new() { Id = id, Datetime = at, Headline = headline, Source = "Yahoo", Url = url, Related = related };

        public static MarketMetric Metric(FinnhubMetric m) =>
            new(m.High52, m.Low52, m.High52Date == null ? null : DateOnly.Parse(m.High52Date), m.Low52Date == null ? null : DateOnly.Parse(m.Low52Date),
                m.Return52Weeks, m.ReturnYearToDate, m.Return5Days, m.Return13Weeks, m.Return26Weeks);

        public static FinnhubSearchMatch Match(string symbol, string name, string type = "Common Stock") =>
            new() { Symbol = symbol, DisplaySymbol = symbol, Description = name, Type = type };

        /// <summary>What Finnhub answers for a symbol it doesn't have</summary>
        public static FinnhubQuote Unknown => new() { Current = 0, PreviousClose = 0, Time = 0 };

        /// <summary>The kept facts over the test's shared tables, and a made-up SEC</summary>
        public static Infrastructure.Services.Market.MarketFactsService Facts(PlatformContext platform, TimeProvider clock, FakeEdgar? edgar = null)
        {
            edgar ??= new FakeEdgar();
            var limiter = new Infrastructure.Services.Market.MarketApiLimiter(platform, clock);
            return new Infrastructure.Services.Market.MarketFactsService(platform, edgar, new Infrastructure.Services.Edgar.EdgarFilingsService(platform, edgar, limiter, new NoWaitPacing(), clock), limiter, clock);
        }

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

        public Dictionary<string, FinnhubProfile> Profiles { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, List<FinnhubEpsQuarter>> Eps { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, List<FinnhubRecommendation>> Ratings { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, List<FinnhubInsiderTrade>> Insiders { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, List<FinnhubNewsItem>> News { get; } = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>Every call to the stock page's and the news endpoints, as "endpoint:SYMBOL"</summary>
        public List<string> Asked { get; } = [];

        private Task<FinnhubResult<T>> Answer<T>(string endpoint, string symbol, T value) where T : class
        {
            lock (Asked) Asked.Add($"{endpoint}:{symbol}");
            if (Outcome is FinnhubOutcome outcome && outcome != FinnhubOutcome.Ok) return Task.FromResult(new FinnhubResult<T>(outcome, RetryAfter: RetryAfter));
            return Task.FromResult(FinnhubResult<T>.Ok(value));
        }

        // Finnhub answers a symbol it has nothing for with {} or []
        public Task<FinnhubResult<FinnhubProfile>> GetProfileAsync(string symbol, CancellationToken cancellationToken) =>
            Answer("profile", symbol, Profiles.GetValueOrDefault(symbol) ?? new FinnhubProfile());

        public Task<FinnhubResult<List<FinnhubEpsQuarter>>> GetEpsAsync(string symbol, CancellationToken cancellationToken) =>
            Answer("eps", symbol, Eps.GetValueOrDefault(symbol) ?? []);

        public Task<FinnhubResult<List<FinnhubRecommendation>>> GetRecommendationsAsync(string symbol, CancellationToken cancellationToken) =>
            Answer("ratings", symbol, Ratings.GetValueOrDefault(symbol) ?? []);

        public Task<FinnhubResult<FinnhubInsiderTransactions>> GetInsiderTradesAsync(string symbol, DateOnly from, DateOnly to, CancellationToken cancellationToken) =>
            Answer("insiders", symbol, new FinnhubInsiderTransactions { Data = Insiders.GetValueOrDefault(symbol) ?? [] });

        public Task<FinnhubResult<List<FinnhubNewsItem>>> GetCompanyNewsAsync(string symbol, DateOnly from, DateOnly to, CancellationToken cancellationToken) =>
            Answer("news", symbol, News.GetValueOrDefault(symbol) ?? []);

        public Dictionary<string, List<string>> Peers { get; } = new(StringComparer.OrdinalIgnoreCase);

        public Task<FinnhubResult<List<string>>> GetPeersAsync(string symbol, CancellationToken cancellationToken) =>
            Answer("peers", symbol, Peers.GetValueOrDefault(symbol) ?? []);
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

    /// <summary>
    /// Massive, scripted: each symbol's daily bars from a table, a grouped day made from the same table, splits and
    /// dividends from lists. Records every call and the clock's time at it.
    /// </summary>
    public sealed class FakeMassive(Func<DateTimeOffset>? now = null) : IMassiveClient
    {
        public Dictionary<string, List<DailyBar>> Bars { get; } = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<DateOnly> NotOutYet { get; } = [];
        public List<CorporateSplit> Splits { get; } = [];
        public List<CorporateDividend> Dividends { get; } = [];

        public List<ShortInterestReport> ShortInterest { get; } = [];
        public List<DateOnly> ShortInterestFrom { get; } = [];

        /// <summary>When set, only short interest calls answer with it</summary>
        public MassiveOutcome? ShortInterestOutcome { get; set; }

        /// <summary>When set, short interest comes in pages of this many</summary>
        public int? ShortInterestPage { get; set; }

        public Task<MassiveResult<Page<ShortInterestReport>>> GetShortInterestAsync(IReadOnlyCollection<string> symbols, DateOnly from, string? next,
            CancellationToken cancellationToken)
        {
            Note($"short:{string.Join(',', symbols)}");
            ShortInterestFrom.Add(from);
            if ((ShortInterestOutcome ?? (OutcomeFor == null ? Outcome : null)) is MassiveOutcome outcome)
                return Task.FromResult(new MassiveResult<Page<ShortInterestReport>>(outcome));
            var all = ShortInterest.Where(s => symbols.Contains(s.Symbol, StringComparer.OrdinalIgnoreCase) && s.SettlementDate >= from).ToList();
            var skip = next == null ? 0 : int.Parse(next);
            var size = ShortInterestPage ?? int.MaxValue;
            return Task.FromResult(MassiveResult<Page<ShortInterestReport>>.Ok(new Page<ShortInterestReport>(
                [.. all.Skip(skip).Take(size)], size < all.Count - skip ? (skip + size).ToString() : null)));
        }

        /// <summary>When set, every call answers with this outcome instead</summary>
        public MassiveOutcome? Outcome { get; set; }

        /// <summary>When set, only range calls for these symbols answer with <see cref="Outcome"/></summary>
        public HashSet<string>? OutcomeFor { get; set; }

        /// <summary>"range:AAPL", "grouped:2026-12-15", "splits:AAPL,SPY", "dividends:AAPL,SPY"</summary>
        public List<string> Asked { get; } = [];
        public List<DateTimeOffset> AskedAt { get; } = [];
        public List<(string Symbol, DateOnly From, DateOnly To)> Ranges { get; } = [];
        public List<DateOnly> ActionsFrom { get; } = [];

        private void Note(string call)
        {
            Asked.Add(call);
            AskedAt.Add(now?.Invoke() ?? DateTimeOffset.UtcNow);
        }

        /// <summary>A close each weekday from <paramref name="from"/> to <paramref name="to"/>, rising a cent a day from <paramref name="start"/></summary>
        public void Daily(string symbol, DateOnly from, DateOnly to, decimal start)
        {
            var bars = new List<DailyBar>();
            var close = start;
            for (var day = from; day <= to; day = day.AddDays(1))
            {
                if (day.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday) continue;
                // A whole bar, made up: opens 5 cents under the close, a 20 cent range, volume rising 100 a day
                bars.Add(new DailyBar(day, close, close - 0.05m, close + 0.10m, close - 0.10m, 1_000_000 + bars.Count * 100, close, 5_000));
                close += 0.01m;
            }
            Bars[symbol] = bars;
        }

        public Task<MassiveResult<DailyBars>> GetDailyBarsAsync(string symbol, DateOnly from, DateOnly to, CancellationToken cancellationToken)
        {
            Note($"range:{symbol}");
            Ranges.Add((symbol, from, to));
            if (Outcome is MassiveOutcome outcome && (OutcomeFor == null || OutcomeFor.Contains(symbol))) return Task.FromResult(new MassiveResult<DailyBars>(outcome));
            var bars = Bars.GetValueOrDefault(symbol)?.Where(b => b.Date >= from && b.Date <= to).ToList() ?? [];
            return Task.FromResult(MassiveResult<DailyBars>.Ok(new DailyBars(bars, 0)));
        }

        public Task<MassiveResult<GroupedDay>> GetGroupedDayAsync(DateOnly date, IReadOnlySet<string> wanted, CancellationToken cancellationToken)
        {
            Note($"grouped:{date:yyyy-MM-dd}");
            if (Outcome is MassiveOutcome outcome && OutcomeFor == null) return Task.FromResult(new MassiveResult<GroupedDay>(outcome));
            if (NotOutYet.Contains(date)) return Task.FromResult(new MassiveResult<GroupedDay>(MassiveOutcome.NotYet));
            var all = Bars.Select(b => (b.Key, Bar: b.Value.FirstOrDefault(x => x.Date == date))).Where(b => b.Bar != null).ToList();
            var picked = all.Where(b => wanted.Contains(b.Key)).ToDictionary(b => b.Key.ToUpperInvariant(), b => b.Bar!);
            return Task.FromResult(MassiveResult<GroupedDay>.Ok(new GroupedDay(all.Count, picked,
                [.. all.Select(b => new MarketDayBar(b.Key.ToUpperInvariant(), b.Bar!))])));
        }

        public Task<MassiveResult<Page<CorporateSplit>>> GetSplitsAsync(IReadOnlyCollection<string> symbols, DateOnly from, string? next,
            CancellationToken cancellationToken)
        {
            Note($"splits:{string.Join(',', symbols)}");
            ActionsFrom.Add(from);
            if (Outcome is MassiveOutcome outcome && OutcomeFor == null) return Task.FromResult(new MassiveResult<Page<CorporateSplit>>(outcome));
            return Task.FromResult(MassiveResult<Page<CorporateSplit>>.Ok(new Page<CorporateSplit>(
                [.. Splits.Where(s => symbols.Contains(s.Symbol, StringComparer.OrdinalIgnoreCase) && s.Date >= from)], null)));
        }

        public Task<MassiveResult<Page<CorporateDividend>>> GetDividendsAsync(IReadOnlyCollection<string> symbols, DateOnly from, string? next,
            CancellationToken cancellationToken)
        {
            Note($"dividends:{string.Join(',', symbols)}");
            if (Outcome is MassiveOutcome outcome && OutcomeFor == null) return Task.FromResult(new MassiveResult<Page<CorporateDividend>>(outcome));
            return Task.FromResult(MassiveResult<Page<CorporateDividend>>.Ok(new Page<CorporateDividend>(
                [.. Dividends.Where(d => symbols.Contains(d.Symbol, StringComparer.OrdinalIgnoreCase) && d.ExDividendDate >= from)], null)));
        }
    }

    /// <summary>No filings for anything: for tests about other parts of the page</summary>
    public sealed class NoFilings : IFilingData
    {
        public Task<DataBatch<IReadOnlyList<CompanyFiling>>> GetAsync(IReadOnlyCollection<string> stocks, MarketCaller caller,
            CancellationToken cancellationToken, TimeSpan? refreshWithin = null) =>
            Task.FromResult(new DataBatch<IReadOnlyList<CompanyFiling>>(
                stocks.ToDictionary(s => s, _ => (IReadOnlyList<CompanyFiling>)[]), new HashSet<string>(), null, false));
    }

    /// <summary>SEC EDGAR, scripted: a ticker list and each company's 8-Ks. Records every call.</summary>
    public sealed class FakeEdgar : IEdgarClient
    {
        public List<EdgarCompany> Companies { get; } = [new(320193, "AAPL"), new(789019, "MSFT"), new(1652044, "GOOGL"), new(1652044, "GOOG"),
            new(1067983, "BRK-B"), new(884394, "SPY")];
        public Dictionary<long, List<EdgarFiling>> Filings { get; } = [];
        public EdgarOutcome? Outcome { get; set; }
        public List<string> Asked { get; } = [];

        public static EdgarFiling EightK(DateOnly filed, params string[] items) =>
            new("8-K", filed, null, items, $"0000320193-26-{filed.DayNumber % 1000000:D6}", $"doc-{filed:yyyyMMdd}.htm");

        public Task<EdgarResult<IReadOnlyList<EdgarCompany>>> GetTickersAsync(CancellationToken cancellationToken)
        {
            Asked.Add("tickers");
            return Task.FromResult(Outcome is EdgarOutcome outcome ? new EdgarResult<IReadOnlyList<EdgarCompany>>(outcome)
                : EdgarResult<IReadOnlyList<EdgarCompany>>.Ok([.. Companies]));
        }

        /// <summary>Reported figures by "{cik}:{taxonomy}:{tag}"; a tag not here is one the company doesn't report</summary>
        public Dictionary<string, EdgarConcept> Concepts { get; } = [];

        public Task<EdgarResult<EdgarConcept>> GetConceptAsync(long cik, string taxonomy, string tag, CancellationToken cancellationToken)
        {
            Asked.Add($"concept:{taxonomy}:{tag}");
            if (Outcome is EdgarOutcome outcome) return Task.FromResult(new EdgarResult<EdgarConcept>(outcome));
            return Task.FromResult(Concepts.TryGetValue($"{cik}:{taxonomy}:{tag}", out var concept)
                ? EdgarResult<EdgarConcept>.Ok(concept) : new EdgarResult<EdgarConcept>(EdgarOutcome.NotFound));
        }

        /// <summary>Company names, by id, for the filings list</summary>
        public Dictionary<long, string> Names { get; } = [];

        /// <summary>Each filing's folder, by accession number</summary>
        public Dictionary<string, List<string>> Indexes { get; } = [];

        /// <summary>Documents' HTML by "{accession}/{document}"; one not here is a 404</summary>
        public Dictionary<string, string> Documents { get; } = [];

        /// <summary>What a document call answers instead, when set</summary>
        public EdgarOutcome? DocumentOutcome { get; set; }

        /// <summary>Documents answered as cut off at the size read</summary>
        public HashSet<string> CutDocuments { get; } = [];

        public Task<EdgarResult<EdgarFilingList>> GetFilingsAsync(long cik, IReadOnlySet<string> forms, CancellationToken cancellationToken)
        {
            Asked.Add($"filings:{cik}");
            if (Outcome is EdgarOutcome outcome) return Task.FromResult(new EdgarResult<EdgarFilingList>(outcome));
            return Task.FromResult(EdgarResult<EdgarFilingList>.Ok(new EdgarFilingList(Names.GetValueOrDefault(cik),
                [.. (Filings.GetValueOrDefault(cik) ?? []).Where(f => forms.Contains(f.Form)).OrderByDescending(f => f.FiledOn)])));
        }

        public Task<EdgarResult<IReadOnlyList<string>>> GetFilingIndexAsync(long cik, string accession, CancellationToken cancellationToken)
        {
            Asked.Add($"index:{accession}");
            if (Outcome is EdgarOutcome outcome) return Task.FromResult(new EdgarResult<IReadOnlyList<string>>(outcome));
            return Task.FromResult(Indexes.TryGetValue(accession, out var names)
                ? EdgarResult<IReadOnlyList<string>>.Ok([.. names]) : new EdgarResult<IReadOnlyList<string>>(EdgarOutcome.NotFound));
        }

        public Task<EdgarResult<EdgarDocument>> GetDocumentAsync(long cik, string accession, string document, CancellationToken cancellationToken)
        {
            Asked.Add($"document:{document}");
            if ((DocumentOutcome ?? Outcome) is EdgarOutcome outcome) return Task.FromResult(new EdgarResult<EdgarDocument>(outcome));
            return Task.FromResult(Documents.TryGetValue($"{accession}/{document}", out var html)
                ? EdgarResult<EdgarDocument>.Ok(new EdgarDocument(html, CutDocuments.Contains(document))) : new EdgarResult<EdgarDocument>(EdgarOutcome.NotFound));
        }

        public Task<EdgarResult<IReadOnlyList<EdgarFiling>>> GetCurrentReportsAsync(long cik, CancellationToken cancellationToken)
        {
            Asked.Add($"cik:{cik}");
            if (Outcome is EdgarOutcome outcome) return Task.FromResult(new EdgarResult<IReadOnlyList<EdgarFiling>>(outcome));
            return Task.FromResult(Filings.TryGetValue(cik, out var list)
                ? EdgarResult<IReadOnlyList<EdgarFiling>>.Ok([.. list.Where(f => f.Form is "8-K" or "8-K/A").OrderByDescending(f => f.FiledOn)])
                : EdgarResult<IReadOnlyList<EdgarFiling>>.Ok([]));
        }
    }
}
