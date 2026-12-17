using Elysian.Application.Features.Investments.Models;
using Elysian.Application.Interfaces;

namespace Elysian.Application.Features.Investments
{
    /// <summary>
    /// The economy panel's figures from FRED's series. No arithmetic: each number shown is one FRED gave (the change
    /// from a year before is FRED's own pc1), only picked out: the newest real value (FRED's "." is skipped), the
    /// day the Fed's range last changed, and the 10-year a year earlier.
    /// </summary>
    public static class EconomyFigures
    {
        public const int Cpi = 10, Jobs = 50, Gdp = 53, Pce = 54;

        /// <summary>FRED's reports come out at 8:30 AM ET</summary>
        public static readonly TimeOnly ReportTime = new(8, 30);

        public static EconomyModel Build(EconomyData data, DateTimeOffset now)
        {
            List<FredObservation> Values(string key) =>
                [.. (data.Series.GetValueOrDefault(key)?.Observations ?? []).Where(o => o.Value != null).OrderByDescending(o => o.Date)];

            var upper = Values("DFEDTARU");
            var lower = Values("DFEDTARL");
            FedRateModel? fed = null;
            if (upper.Count > 0 && lower.Count > 0)
            {
                var current = upper[0].Value;
                var changedAt = upper.FindIndex(o => o.Value != current);
                fed = changedAt > 0
                    ? new FedRateModel(lower[0].Value!.Value, current!.Value, upper[changedAt - 1].Date, null, upper[0].Date)
                    : new FedRateModel(lower[0].Value!.Value, current!.Value, null, upper[^1].Date, upper[0].Date);
            }

            var tenYear = Values("DGS10");
            TreasuryModel? treasury = null;
            if (tenYear.Count > 0)
            {
                var newest = tenYear[0];
                var yearBefore = tenYear.FirstOrDefault(o => o.Date <= newest.Date.AddYears(-1));
                treasury = new TreasuryModel(newest.Value!.Value, newest.Date, yearBefore?.Value);
            }

            var prices = Values("CPIAUCSL:pc1");
            var core = Values("CPILFESL:pc1");
            InflationModel? inflation = prices.Count == 0 ? null
                : new InflationModel(prices[0].Value!.Value, prices[0].Date, LastOut(data.Calendar, Cpi, now),
                    core.FirstOrDefault(o => o.Date == prices[0].Date)?.Value);

            var jobless = Values("UNRATE");
            UnemploymentModel? unemployment = jobless.Count == 0 ? null
                : new UnemploymentModel(jobless[0].Value!.Value, jobless[0].Date, LastOut(data.Calendar, Jobs, now));

            var shown = data.Series.Values.ToList();
            return new EconomyModel
            {
                FedRate = fed,
                Treasury10 = treasury,
                Inflation = inflation,
                Unemployment = unemployment,
                Coming = Coming(data.Calendar, now),
                SavedAt = shown.Count == 0 ? null : shown.Min(s => s.FetchedAt),
                Stale = data.Stale && shown.Count > 0,
                ProviderDown = shown.Count == 0,
                RetryAfterSeconds = data.RetryAfter is TimeSpan retry && retry > TimeSpan.Zero ? (int)Math.Ceiling(retry.TotalSeconds) : null,
            };
        }

        /// <summary>The five reports, soonest first, then those with no date posted yet in a fixed order</summary>
        public static List<EconomyReportModel> Coming(ReleaseCalendar? calendar, DateTimeOffset now)
        {
            List<EconomyReportModel> reports =
            [
                new(EconomyReports.Cpi, "Inflation (CPI)", NextOut(calendar, Cpi, now)),
                new(EconomyReports.Jobs, "Jobs report", NextOut(calendar, Jobs, now)),
                new(EconomyReports.Pce, "Spending and PCE inflation", NextOut(calendar, Pce, now)),
                new(EconomyReports.Gdp, "GDP", NextOut(calendar, Gdp, now)),
                new(EconomyReports.Fed, "Fed decision", FomcCalendar.Next(now)),
            ];
            return [.. reports.Select((r, i) => (r, i)).OrderBy(x => x.r.Date == null).ThenBy(x => x.r.Date).ThenBy(x => x.i).Select(x => x.r)];
        }

        private static bool IsOut(DateOnly day, DateTimeOffset now)
        {
            var newYork = MarketTime.ToNewYork(now);
            var today = DateOnly.FromDateTime(newYork);
            return day < today || (day == today && TimeOnly.FromDateTime(newYork) >= ReportTime);
        }

        public static DateOnly? LastOut(ReleaseCalendar? calendar, int release, DateTimeOffset now) =>
            calendar?.Dates.GetValueOrDefault(release)?.Where(d => IsOut(d, now)).Cast<DateOnly?>().Max();

        public static DateOnly? NextOut(ReleaseCalendar? calendar, int release, DateTimeOffset now) =>
            calendar?.Dates.GetValueOrDefault(release)?.Where(d => !IsOut(d, now)).Cast<DateOnly?>().Min();
    }
}
