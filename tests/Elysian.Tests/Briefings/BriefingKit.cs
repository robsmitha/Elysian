using Elysian.Application.Features.Briefings;
using Elysian.Application.Features.Briefings.Models;
using Elysian.Application.Features.CongressTrades.Models;
using Elysian.Application.Features.Investments.Models;
using Elysian.Application.Interfaces;
using Elysian.Domain.Data;
using MediatR;

namespace Elysian.Tests.Briefings
{
    /// <summary>
    /// Made-up stocks, people and trades for the briefing tests. Nothing here is anyone's real holdings or a real
    /// filing: the companies are invented ("Acme Tools", "Birch Foods") and the tickers aren't listed ones.
    /// </summary>
    public static class BriefingKit
    {
        /// <summary>Tuesday, January 12, 2027: the digest's day. Monday the 11th was the last session.</summary>
        public static readonly DateOnly Tuesday = new(2027, 1, 12);
        public static readonly DateOnly Monday = new(2027, 1, 11);
        public static readonly DateOnly Friday = new(2027, 1, 8);

        /// <summary>7:30 AM in New York on the Tuesday (EST, UTC-5)</summary>
        public static readonly DateTimeOffset TuesdayDue = new(2027, 1, 12, 12, 30, 0, TimeSpan.Zero);

        public static MarketStateModel Closed(DateOnly session) => new(false, "pre-market", null, session, true);
        public static MarketStateModel Open(DateOnly session) => new(true, "regular", null, session, true);

        public static HoldingRowModel Held(string symbol, string name, decimal shares, decimal price, decimal weight, decimal? dayChange = null,
            RangeModel? range = null, string kind = HoldingKinds.Stock) => new()
        {
            Symbol = symbol,
            Name = name,
            Kind = kind,
            Shares = shares,
            Price = price,
            Worth = shares * price,
            WeightPercent = weight,
            DayChangePercent = dayChange,
            Range52 = range,
        };

        public static WatchRowModel Watched(string symbol, string name, decimal price, decimal? dayChange = null) => new()
        {
            Symbol = symbol,
            Name = name,
            Kind = HoldingKinds.Stock,
            Price = price,
            DayChangePercent = dayChange,
        };

        /// <summary>Two holdings and one watched stock, the market closed after Monday's session</summary>
        public static InvestmentsModel Portfolio(MarketStateModel? market = null, List<AlertModel>? alerts = null) => new()
        {
            Market = market ?? Closed(Monday),
            PricesAsOf = new DateTimeOffset(2027, 1, 11, 21, 0, 0, TimeSpan.Zero),
            Holdings =
            [
                Held("ACMT", "Acme Tools Inc.", 100, 50m, 30m, -4.2m),
                Held("BRCH", "Birch Foods Co.", 200, 20m, 20m, 0.5m),
            ],
            Watch = [Watched("CDRW", "Cedarwood Labs", 12m, 6.1m)],
            Alerts = alerts ?? [],
        };

        public static BriefingFacts Facts(InvestmentsModel? investments = null, DateOnly? today = null) => new()
        {
            Today = today ?? Tuesday,
            GatheredAt = TuesdayDue.AddMinutes(-30),
            Investments = investments ?? Portfolio(),
            Filings = new FilingListModel(),
            Earnings = new EarningsModel(),
            Economy = new EconomyModel(),
        };

        public static BriefingRules Rules(params string[] sections) =>
            new(sections.Length == 0 ? BriefingSections.Default : sections, 3m, 5m, 100_000m, 10m, 25m);

        public static readonly IReadOnlyDictionary<string, ToldEvent> NothingTold = new Dictionary<string, ToldEvent>();

        public static Dictionary<string, ToldEvent> Told(params (string Key, string Hash, DateOnly On)[] events) =>
            events.ToDictionary(e => e.Key, e => new ToldEvent(e.Key, e.Hash, 1, 1, e.On));

        public static FilingListItemModel Filing(string symbol, DateOnly filed, string code, string text, bool amended = false, string accession = "000123456727000012") =>
            new([symbol], true, new FilingModel(filed, amended ? "8-K/A" : "8-K", amended, [new FilingItemModel(code, text)],
                $"https://www.sec.gov/Archives/edgar/data/1234567/{accession}/example-8k.htm"));

        public static InsiderTrade Purchase(string name, DateOnly on, decimal shares, decimal price, decimal? after = null, DateOnly? filed = null) =>
            new(name, shares, on, "P", price, false, after, filed ?? on.AddDays(2));

        public static CorporateDividend Dividend(string id, string symbol, DateOnly exDate, decimal amount, DateOnly? declared, string type = "recurring",
            DateOnly? pay = null) =>
            new(id, symbol, exDate, pay ?? exDate.AddDays(14), exDate, declared, amount, "USD", 4, type);

        public static TradeModel Trade(int id, string ticker, DateOnly disclosed, int count = 1) =>
            new(id, ticker, ticker + " common stock", "purchase", "$1,001 - $15,000", disclosed.AddDays(-20), disclosed, 20, count, true, false,
                new RelatedModel("none", null, []));

        /// <summary>The lines' texts, for asserts</summary>
        public static List<string> Texts(IEnumerable<EventLine> lines) => [.. lines.Select(l => l.Line.Text)];
    }

    /// <summary>A clock the test moves</summary>
    public sealed class BriefingClock(DateTimeOffset start) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = start;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    /// <summary>Records each email; can be told to fail</summary>
    public sealed class BriefingEmails : IEmailService
    {
        public List<OutgoingEmail> Sent { get; } = [];
        public int Failures { get; set; }

        public Task<string?> SendAsync(OutgoingEmail email, CancellationToken cancellationToken = default)
        {
            if (Failures > 0)
            {
                Failures--;
                throw new HttpRequestException("The provider didn't answer.");
            }
            Sent.Add(email);
            return Task.FromResult<string?>(Guid.NewGuid().ToString("D"));
        }
    }

    /// <summary>
    /// The person scope with the test's sender in place of the pipeline: the subject it was asked to run as is kept, and
    /// the work gets the sender, which checks policies and the module as the pipeline would
    /// </summary>
    public sealed class FakePersonScope(ISender sender) : IPersonScope
    {
        public List<string> Subjects { get; } = [];

        public Task<T> RunAsync<T>(string subject, Func<ISender, CancellationToken, Task<T>> work, CancellationToken cancellationToken)
        {
            Subjects.Add(subject);
            return work(sender, cancellationToken);
        }
    }
}
