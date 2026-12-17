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
        public const int Cpi = 10, Jobs = 50, Gdp = 53, Pce = 54, Claims = 180;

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

            var payrolls = Values("PAYEMS:chg");
            var pce = Values("PCEPI:pc1");
            var corePce = Values("PCEPILFE:pc1");
            var gdp = Values("A191RL1Q225SBEA");
            var gdpNow = Values("GDPNOW");
            var twoYear = Values("DGS2");

            var shown = data.Series.Values.ToList();
            return new EconomyModel
            {
                FedRate = fed,
                Treasury10 = treasury,
                Inflation = inflation,
                Unemployment = unemployment,
                Payrolls = payrolls.Count == 0 ? null : new PayrollsModel(payrolls[0].Value!.Value, payrolls[0].Date, LastOut(data.Calendar, Jobs, now)),
                Pce = pce.Count == 0 ? null : new InflationModel(pce[0].Value!.Value, pce[0].Date, LastOut(data.Calendar, Pce, now),
                    corePce.FirstOrDefault(o => o.Date == pce[0].Date)?.Value),
                Gdp = gdp.Count == 0 ? null : new GdpModel(gdp[0].Value!.Value, gdp[0].Date, LastOut(data.Calendar, Gdp, now)),
                GdpNow = gdpNow.Count == 0 ? null : new GdpNowModel(gdpNow[0].Value!.Value, gdpNow[0].Date, data.Series["GDPNOW"].FetchedAt),
                Treasury2 = twoYear.Count == 0 ? null
                    : new TreasuryModel(twoYear[0].Value!.Value, twoYear[0].Date, twoYear.FirstOrDefault(o => o.Date <= twoYear[0].Date.AddYears(-1))?.Value),
                JoblessClaims = Figure(Values("ICSA")),
                Mortgage30 = Figure(Values("MORTGAGE30US")),
                Oil = Figure(Values("DCOILWTICO")),
                Gasoline = Figure(Values("GASREGW")),
                Coming = Coming(data.Calendar, now),
                SavedAt = shown.Count == 0 ? null : shown.Min(s => s.FetchedAt),
                Stale = data.Stale && shown.Count > 0,
                ProviderDown = shown.Count == 0,
                RetryAfterSeconds = data.RetryAfter is TimeSpan retry && retry > TimeSpan.Zero ? (int)Math.Ceiling(retry.TotalSeconds) : null,
            };
        }

        /// <summary>The newest value, the one before it, and the value a year before (or the nearest before that), as FRED gave them</summary>
        private static EconomyFigureModel? Figure(List<FredObservation> values) => values.Count == 0 ? null
            : new EconomyFigureModel(values[0].Value!.Value, values[0].Date, values.ElementAtOrDefault(1)?.Value, values.ElementAtOrDefault(1)?.Date,
                values.FirstOrDefault(o => o.Date <= values[0].Date.AddYears(-1))?.Value);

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
