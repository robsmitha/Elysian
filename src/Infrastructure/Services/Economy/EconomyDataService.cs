using System.Text.Json;
using Elysian.Application.Features.Investments;
using Elysian.Application.Interfaces;
using Elysian.Domain.Data;
using Elysian.Infrastructure.Context;
using Elysian.Infrastructure.Services.Market;
using Microsoft.EntityFrameworkCore;

namespace Elysian.Infrastructure.Services.Economy
{
    /// <summary>
    /// The economy panel's series and report dates from FRED, saved in MarketDataCache and shared by every instance.
    /// A series is asked for again after 6 hours, or as soon as its report comes out (8:30 AM ET on the day), so a new
    /// figure and its "out" date change together. What can't be refreshed is still returned, marked stale.
    /// </summary>
    public class EconomyDataService(PlatformContext context, IFredClient fred, MarketApiLimiter limiter, TimeProvider clock) : IEconomyData
    {
        public const string SeriesEndpoint = "fred-series";
        public const string CalendarEndpoint = "fred-calendar";
        public static readonly TimeSpan SeriesFresh = TimeSpan.FromHours(6);
        public static readonly TimeSpan CalendarFresh = TimeSpan.FromHours(24);

        /// <summary>
        /// The release ids "Coming up" lists from FRED: CPI, the jobs report, GDP, and personal income and outlays (PCE);
        /// and the weekly jobless claims, kept only so that series is asked for again when its report is out
        /// </summary>
        public static readonly int[] Releases = [EconomyFigures.Cpi, EconomyFigures.Jobs, EconomyFigures.Gdp, EconomyFigures.Pce, EconomyFigures.Claims];

        /// <summary>
        /// The series, how many observations each needs, and the report that brings its new value. The Fed's upper
        /// bound reads back 400 days to find when the range last changed; the 10-year 300 business days to reach the
        /// same day a year before.
        /// </summary>
        public static readonly IReadOnlyList<(string Id, string? Units, int Limit, int? Release)> PanelSeries =
        [
            ("DFEDTARU", null, 400, null),
            ("DFEDTARL", null, 5, null),
            ("DGS10", null, 300, null),
            ("CPIAUCSL", "pc1", 15, EconomyFigures.Cpi),
            ("CPILFESL", "pc1", 15, EconomyFigures.Cpi),
            ("UNRATE", null, 15, EconomyFigures.Jobs),
        ];

        /// <summary>
        /// For the market briefings' digest and topics (robsmitha.com docs/market-briefings-review.md, Phase 6): payrolls'
        /// change in the month (FRED's chg), PCE and core PCE against a year before, real GDP's annual rate (BEA's own),
        /// the Atlanta Fed's GDPNow, the 2-year, weekly jobless claims, the 30-year mortgage rate, oil and gasoline. Fetched
        /// as the panel's are, but one missing never marks the panel missing or stale.
        /// </summary>
        public static readonly IReadOnlyList<(string Id, string? Units, int Limit, int? Release)> ExtraSeries =
        [
            ("PAYEMS", "chg", 15, EconomyFigures.Jobs),
            ("PCEPI", "pc1", 15, EconomyFigures.Pce),
            ("PCEPILFE", "pc1", 15, EconomyFigures.Pce),
            ("A191RL1Q225SBEA", null, 8, EconomyFigures.Gdp),
            ("GDPNOW", null, 4, null),
            ("DGS2", null, 300, null),
            ("ICSA", null, 60, EconomyFigures.Claims),
            ("MORTGAGE30US", null, 60, null),
            ("DCOILWTICO", null, 300, null),
            ("GASREGW", null, 60, null),
        ];

        public static readonly IReadOnlyList<(string Id, string? Units, int Limit, int? Release)> AllSeries = [.. PanelSeries, .. ExtraSeries];

        public static string Key(string id, string? units) => units == null ? id : $"{id}:{units}";

        /// <summary>Past dates far enough back to find each monthly report's last one, and future dates a quarter ahead</summary>
        public const int CalendarDaysBack = 35;
        public const int CalendarDaysAhead = 90;
        public const int MaxPages = 3;

        /// <summary>FRED's reports come out at 8:30 AM ET; a few minutes later it has them</summary>
        public static readonly TimeOnly ReportsOut = new(8, 35);

        private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

        private record Saved(DateOnly D, decimal? V);

        public async Task<EconomyData> GetAsync(MarketCaller caller, CancellationToken cancellationToken, bool extras = false)
        {
            var asked = extras ? AllSeries : PanelSeries;
            var now = clock.GetUtcNow();
            var entries = await context.MarketData.Where(e => e.Endpoint == SeriesEndpoint || e.Endpoint == CalendarEndpoint)
                .ToListAsync(cancellationToken);
            var savedCalendar = entries.FirstOrDefault(e => e.Endpoint == CalendarEndpoint && e.Key == "US");
            var calendar = ReadCalendar(savedCalendar);

            var staleSeries = asked.Where(s => entries.FirstOrDefault(e => e.Endpoint == SeriesEndpoint && e.Key == Key(s.Id, s.Units)) is not { } e
                || e.FreshUntil <= now).ToList();
            var calendarStale = savedCalendar == null || savedCalendar.FreshUntil <= now;

            var wanted = staleSeries.Count + (calendarStale ? 2 : 0);
            var granted = await limiter.TakeAsync(MarketProvider.Fred, wanted, caller, cancellationToken);
            var failed = false;
            var refused = false;

            // The report dates get the first two calls: a series' freshness depends on when its next report is out.
            // They and the series are asked for at the same time; each answer is small.
            var askCalendar = calendarStale && granted >= 2;
            var asking = staleSeries.Take(granted - (askCalendar ? 2 : 0)).ToList();
            var today = MarketTime.NewYorkDate(now);
            var calendarTask = askCalendar ? CalendarAsync(today, caller, cancellationToken) : Task.FromResult<List<FredReleaseDate>?>(null);
            var answers = await Task.WhenAll(asking.Select(s => fred.GetObservationsAsync(s.Id, s.Units, s.Limit, cancellationToken)));
            var dates = await calendarTask;

            if (dates != null)
            {
                calendar = new ReleaseCalendar(dates.Where(d => Releases.Contains(d.ReleaseId))
                    .GroupBy(d => d.ReleaseId)
                    .ToDictionary(g => g.Key, g => (IReadOnlyList<DateOnly>)[.. g.Select(d => d.Date).Distinct().Order()]), now);
                if (savedCalendar == null)
                {
                    savedCalendar = new MarketDataEntry { Endpoint = CalendarEndpoint, Key = "US" };
                    context.MarketData.Add(savedCalendar);
                }
                savedCalendar.Json = JsonSerializer.Serialize(calendar.Dates, Json);
                savedCalendar.FetchedAt = now;
                savedCalendar.FreshUntil = Earliest(now + CalendarFresh, Releases.Select(r => NextReport(calendar, r, now)).Min());
            }
            else if (askCalendar)
            {
                failed = true;
            }

            for (var i = 0; i < asking.Count; i++)
            {
                var result = answers[i];
                if (result.Outcome != FredOutcome.Ok)
                {
                    failed = true;
                    refused |= result.Outcome is FredOutcome.RateLimited or FredOutcome.Refused;
                    continue;
                }
                var key = Key(asking[i].Id, asking[i].Units);
                var entry = entries.FirstOrDefault(e => e.Endpoint == SeriesEndpoint && e.Key == key);
                if (entry == null)
                {
                    entry = new MarketDataEntry { Endpoint = SeriesEndpoint, Key = key };
                    context.MarketData.Add(entry);
                    entries.Add(entry);
                }
                entry.Json = JsonSerializer.Serialize(result.Value!.Select(o => new Saved(o.Date, o.Value)), Json);
                entry.FetchedAt = now;
                entry.FreshUntil = Earliest(now + SeriesFresh, asking[i].Release is int release ? NextReport(calendar, release, now) : null);
            }

            try
            {
                await context.SaveChangesAsync(cancellationToken);
            }
            catch (DbUpdateException)
            {
                // Another request saved the same answers first: what this one fetched is still returned
                context.ChangeTracker.Clear();
            }

            // What's saved of every series is returned, the extras too when another caller fetched them
            var series = new Dictionary<string, EconomySeries>();
            foreach (var s in AllSeries)
            {
                var key = Key(s.Id, s.Units);
                if (entries.FirstOrDefault(e => e.Endpoint == SeriesEndpoint && e.Key == key) is { Json.Length: > 0 } entry
                    && Read<List<Saved>>(entry.Json) is { } saved)
                {
                    series[key] = new EconomySeries(key, [.. saved.Select(o => new FredObservation(o.D, o.V))], entry.FetchedAt);
                }
            }
            // The panel's own series decide whether it's stale or missing; the briefings' extra ones are best effort
            var stale = PanelSeries.Any(s => series.TryGetValue(Key(s.Id, s.Units), out var found) && found.FetchedAt < now && staleSeries.Contains(s))
                || (calendarStale && calendar != null && calendar.FetchedAt < now);
            var missing = PanelSeries.Any(s => !series.ContainsKey(Key(s.Id, s.Units)));
            TimeSpan? retry = granted < wanted || refused ? await limiter.TimeUntilRoomAsync(MarketProvider.Fred, caller, cancellationToken) : null;
            if (failed && retry == null && missing) retry = TimeSpan.FromMinutes(1);
            return new EconomyData(series, calendar, stale, missing, retry);
        }

        /// <summary>Past dates (reports out, with data) and dates to come (none yet); null if either couldn't be had</summary>
        private async Task<List<FredReleaseDate>?> CalendarAsync(DateOnly today, MarketCaller caller, CancellationToken cancellationToken)
        {
            var past = await DatesAsync(today.AddDays(-CalendarDaysBack), today, withNoData: false, caller, cancellationToken);
            if (past == null) return null;
            var ahead = await DatesAsync(today, today.AddDays(CalendarDaysAhead), withNoData: true, caller, cancellationToken);
            return ahead == null ? null : [.. past, .. ahead];
        }

        /// <summary>
        /// One window of every release's dates, page by page (the 35 days back held 1,156 on Dec 15, 2026, so two
        /// pages); null if a page couldn't be had. FRED can't filter this call by release, so the four are kept after.
        /// </summary>
        private async Task<List<FredReleaseDate>?> DatesAsync(DateOnly from, DateOnly to, bool withNoData, MarketCaller caller, CancellationToken cancellationToken)
        {
            var dates = new List<FredReleaseDate>();
            var offset = 0;
            for (var page = 0; page < MaxPages; page++)
            {
                // The first page's call was taken with the series; more pages take their own
                if (page > 0 && await limiter.TakeAsync(MarketProvider.Fred, 1, caller, cancellationToken) == 0) return null;
                var result = await fred.GetReleaseDatesAsync(from, to, withNoData, offset, cancellationToken);
                if (result.Outcome != FredOutcome.Ok) return null;
                dates.AddRange(result.Value!.Items);
                if (result.Value.Next is not { } next) return dates;
                offset = int.Parse(next, System.Globalization.CultureInfo.InvariantCulture);
            }
            return dates;
        }

        /// <summary>When the next of this release's reports comes out (8:35 AM ET on its day), if one is dated</summary>
        private static DateTimeOffset? NextReport(ReleaseCalendar? calendar, int release, DateTimeOffset now)
        {
            if (calendar?.Dates.GetValueOrDefault(release) is not { } dates) return null;
            foreach (var day in dates)
            {
                var at = new DateTimeOffset(day.ToDateTime(ReportsOut), MarketTime.NewYork.GetUtcOffset(day.ToDateTime(ReportsOut)));
                if (at > now) return at;
            }
            return null;
        }

        private static DateTimeOffset Earliest(DateTimeOffset a, DateTimeOffset? b) => b is DateTimeOffset other && other < a ? other : a;

        private static ReleaseCalendar? ReadCalendar(MarketDataEntry? entry) =>
            entry == null || Read<Dictionary<int, List<DateOnly>>>(entry.Json) is not { } dates ? null
                : new ReleaseCalendar(dates.ToDictionary(d => d.Key, d => (IReadOnlyList<DateOnly>)d.Value), entry.FetchedAt);

        private static T? Read<T>(string json) where T : class
        {
            try
            {
                return JsonSerializer.Deserialize<T>(json, Json);
            }
            catch (JsonException)
            {
                return null;
            }
        }
    }
}
