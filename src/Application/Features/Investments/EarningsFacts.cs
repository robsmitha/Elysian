using Elysian.Application.Features.Investments.Models;
using Elysian.Application.Interfaces;
using Elysian.Domain.Data;

namespace Elysian.Application.Features.Investments
{
    /// <summary>When in the day results came out: which day's trading answers them</summary>
    public static class ResultTimes
    {
        public const string BeforeOpen = EarningsHours.BeforeOpen;
        public const string During = "during";
        public const string AfterClose = EarningsHours.AfterClose;

        public static readonly TimeOnly Open = new(9, 30);
        public static readonly TimeOnly Close = new(16, 0);

        /// <summary>From when the SEC accepted the filing. A day the market is closed counts as after the close: the next day's trading answers it.</summary>
        public static (DateOnly Day, string When) Of(DateTimeOffset acceptedAt)
        {
            var newYork = MarketTime.ToNewYork(acceptedAt);
            var (day, time) = (DateOnly.FromDateTime(newYork), TimeOnly.FromDateTime(newYork));
            if (!MarketCalendar.IsMarketDay(day)) return (day, AfterClose);
            return (day, time < Open ? BeforeOpen : time < (MarketCalendar.ClosesEarlyOn(day) ?? Close) ? During : AfterClose);
        }

        /// <summary>The first day of trading on the results; null when the time isn't known</summary>
        public static DateOnly? ReactionDay(DateOnly reportedOn, string? when) => when switch
        {
            AfterClose => MarketCalendar.NextMarketDay(reportedOn),
            BeforeOpen or During => MarketCalendar.IsMarketDay(reportedOn) ? reportedOn : MarketCalendar.NextMarketDay(reportedOn),
            _ => null,
        };
    }

    /// <summary>An 8-K that announced results (item 2.02), as one stock's result</summary>
    public sealed record ReleaseFiling(DateOnly Day, string? When, DateTimeOffset? AcceptedAt, string Accession)
    {
        public const string ResultsItem = "2.02";

        /// <returns>Null for any other filing. An amendment isn't the release: the 8-K before it was.</returns>
        public static ReleaseFiling? From(string form, DateOnly filedOn, IReadOnlyList<string> items, DateTimeOffset? acceptedAt, string accession)
        {
            var digits = accession.Replace("-", "");
            if (form != "8-K" || !items.Contains(ResultsItem) || digits.Length != 18 || !digits.All(char.IsAsciiDigit)) return null;
            if (acceptedAt is not DateTimeOffset at) return new ReleaseFiling(filedOn, null, null, digits);
            var (day, when) = ResultTimes.Of(at);
            return new ReleaseFiling(day, when, at, digits);
        }
    }

    /// <summary>
    /// The rules for keeping what was expected before a report and when results came out (robsmitha.com
    /// docs/market-daily-plan.md, Release 1). Pure: rows in, the rows to add and take away out.
    /// </summary>
    public static class EarningsFacts
    {
        /// <summary>Two dates this close are one report whose date moved: reports are about 91 days apart</summary>
        public const int SameReportDays = 45;

        public static bool SameReport(DateOnly a, DateOnly b) => Math.Abs(a.DayNumber - b.DayNumber) <= SameReportDays;

        /// <summary>The SEC's day and Finnhub's are one result when at most a market day apart</summary>
        public static bool SameResult(DateOnly a, DateOnly b)
        {
            var (first, last) = a <= b ? (a, b) : (b, a);
            return last.DayNumber - first.DayNumber <= 7 && MarketCalendar.MarketDaysBetween(first, last) <= 1;
        }

        /// <summary>The newest row about the report on or near <paramref name="date"/>: what is expected now, wherever its date has moved to</summary>
        public static MarketEarningsEstimate? Current(IEnumerable<MarketEarningsEstimate> rows, DateOnly date) =>
            rows.Where(r => SameReport(r.ReportDate, date)).OrderByDescending(r => r.SeenOn).ThenByDescending(r => r.SavedAt).FirstOrDefault();

        /// <summary>Rows to add for one stock's calendar: a coming report whose date, time or estimates aren't as last seen</summary>
        /// <param name="rows">Its saved rows about reports from <see cref="SameReportDays"/> days ago on. A row already saved today is changed in place.</param>
        public static List<MarketEarningsEstimate> NewEstimates(string symbol, IReadOnlyList<EarningsDate> calendar, List<MarketEarningsEstimate> rows,
            DateOnly today, DateTimeOffset now)
        {
            var added = new List<MarketEarningsEstimate>();
            DateOnly? before = null;
            foreach (var due in calendar.Where(e => e.Date >= today && e.EpsActual == null && e.RevenueActual == null).OrderBy(e => e.Date))
            {
                // Two dates for one report in a single answer would each look like a move, every evening: the sooner is kept
                if (before is DateOnly sooner && SameReport(sooner, due.Date)) continue;
                before = due.Date;
                var (eps, revenue) = (Round(due.EpsEstimate, 4), Round(due.RevenueEstimate, 2));
                var newest = Current(rows, due.Date);
                if (newest != null && newest.ReportDate == due.Date && newest.Hour == due.Hour && newest.EpsEstimate == eps && newest.RevenueEstimate == revenue) continue;
                var row = rows.FirstOrDefault(r => r.ReportDate == due.Date && r.SeenOn == today);
                if (row == null)
                {
                    row = new MarketEarningsEstimate { Symbol = symbol, ReportDate = due.Date, SeenOn = today };
                    rows.Add(row);
                    added.Add(row);
                }
                (row.Hour, row.EpsEstimate, row.RevenueEstimate, row.SavedAt) = (due.Hour, eps, revenue, now);
            }
            return added;
        }

        /// <summary>
        /// Puts an 8-K among one stock's results. The SEC's day and time win over Finnhub's: a row known only from
        /// Finnhub, a market day away at most, is replaced by one on the SEC's day that keeps its figures.
        /// </summary>
        /// <returns>The row to add and the row to take away; both null when nothing is new (or a saved row was filled in)</returns>
        public static (MarketEarningsResult? Add, MarketEarningsResult? Remove) Place(string symbol, ReleaseFiling filing, List<MarketEarningsResult> rows,
            DateOnly today, DateTimeOffset now)
        {
            if (rows.Any(r => r.Accession == filing.Accession)) return (null, null);
            var sameDay = rows.FirstOrDefault(r => r.ReportedOn == filing.Day);
            if (sameDay != null)
            {
                // Two on one day: the first one accepted is the release
                if (sameDay.Accession == null || (filing.AcceptedAt is DateTimeOffset at && (sameDay.AcceptedAt == null || at < sameDay.AcceptedAt)))
                {
                    (sameDay.When, sameDay.AcceptedAt, sameDay.Accession, sameDay.SavedAt) = (filing.When ?? sameDay.When, filing.AcceptedAt, filing.Accession, now);
                }
                return (null, null);
            }
            var finnhubs = rows.FirstOrDefault(r => r.Accession == null && SameResult(r.ReportedOn, filing.Day));
            var row = new MarketEarningsResult
            {
                Symbol = symbol, ReportedOn = filing.Day, When = filing.When, AcceptedAt = filing.AcceptedAt, Accession = filing.Accession,
                EpsActual = finnhubs?.EpsActual, EpsEstimate = finnhubs?.EpsEstimate, RevenueActual = finnhubs?.RevenueActual,
                RevenueEstimate = finnhubs?.RevenueEstimate, FirstSeenOn = finnhubs?.FirstSeenOn ?? today, SavedAt = now,
            };
            rows.Add(row);
            if (finnhubs != null) rows.Remove(finnhubs);
            return (row, finnhubs);
        }

        /// <summary>Puts Finnhub's figures for a report that is out on the result they belong to, or on a new one</summary>
        /// <returns>The row to add; null when a saved row took them</returns>
        public static MarketEarningsResult? Place(string symbol, EarningsDate report, List<MarketEarningsResult> rows, DateOnly today, DateTimeOffset now)
        {
            if (report.Date > today || (report.EpsActual == null && report.RevenueActual == null)) return null;
            var row = rows.Where(r => SameResult(r.ReportedOn, report.Date))
                .OrderBy(r => Math.Abs(r.ReportedOn.DayNumber - report.Date.DayNumber)).ThenBy(r => r.ReportedOn).FirstOrDefault();
            MarketEarningsResult? added = null;
            if (row == null)
            {
                row = added = new MarketEarningsResult { Symbol = symbol, ReportedOn = report.Date, FirstSeenOn = today };
                rows.Add(row);
            }
            var before = (row.When, row.EpsActual, row.EpsEstimate, row.RevenueActual, row.RevenueEstimate);
            if (row.Accession == null) row.When = report.Hour ?? row.When;
            row.EpsActual = Round(report.EpsActual, 4) ?? row.EpsActual;
            row.EpsEstimate = Round(report.EpsEstimate, 4) ?? row.EpsEstimate;
            row.RevenueActual = Round(report.RevenueActual, 2) ?? row.RevenueActual;
            row.RevenueEstimate = Round(report.RevenueEstimate, 2) ?? row.RevenueEstimate;
            if (added != null || before != (row.When, row.EpsActual, row.EpsEstimate, row.RevenueActual, row.RevenueEstimate)) row.SavedAt = now;
            return added;
        }

        private static decimal? Round(decimal? value, int places) => value is decimal v ? Math.Round(v, places, MidpointRounding.AwayFromZero) : null;
    }

    /// <summary>When a short interest report could be known. Its date is the day the positions were counted; brokers report them after that, and they are published later still.</summary>
    public static class ShortInterestRules
    {
        /// <summary>Counted as public this many market days after settlement, on the safe side of FINRA's schedule</summary>
        public const int PublishedAfterMarketDays = 10;

        /// <summary>The calendar's holidays start in 2026; before that, two more days leave room for the ones it doesn't list</summary>
        private const int UnlistedHolidays = 2;
        private static readonly DateOnly HolidaysFrom = new(2026, 1, 1);

        public static DateOnly PublishedBy(DateOnly settlement)
        {
            var day = settlement;
            for (var i = 0; i < PublishedAfterMarketDays + (settlement < HolidaysFrom ? UnlistedHolidays : 0); i++) day = MarketCalendar.NextMarketDay(day);
            return day;
        }

        /// <summary>The day it was seen, or the day it must have been published by, whichever is sooner</summary>
        public static DateOnly KnownOn(MarketShortInterest report)
        {
            var published = PublishedBy(report.SettlementDate);
            return report.FirstSeenOn < published ? report.FirstSeenOn : published;
        }
    }
}
