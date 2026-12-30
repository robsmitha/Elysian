using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Elysian.Application.Features.Business
{
    /// <summary>One stretch a place is open on one day of an ordinary week</summary>
    /// <param name="Day">0 is Sunday, 6 is Saturday</param>
    /// <param name="Open">On the place's own clock, as "09:00"</param>
    /// <param name="Close">As "17:30"; "24:00" for open until midnight</param>
    public sealed record HoursWindow(int Day, string Open, string Close);

    /// <summary>One stretch a place is open on a date that has hours of its own</summary>
    public sealed record DayWindow(string Open, string Close);

    /// <summary>A date that differs from the ordinary week: shut all day, or open at other times</summary>
    /// <param name="Date">As "2027-12-25"</param>
    /// <param name="Closed">Shut all day. When false, <paramref name="Windows"/> says when it is open.</param>
    /// <param name="Note">What to call it: "Christmas Day". Optional.</param>
    public sealed record SpecialDay(string Date, bool Closed, IReadOnlyList<DayWindow>? Windows = null, string? Note = null);

    /// <summary>A stretch of one day, in minutes from midnight on the place's own clock. End is at most 1440.</summary>
    public readonly record struct OpenSpan(int Start, int End);

    /// <summary>
    /// When a place is open: an ordinary week, and the dates that differ from it. Everything is wall-clock
    /// time in the place's own zone. A stretch never runs past midnight; a place open until 1 AM ends one day
    /// at midnight and starts the next at midnight. Nothing here reads a database, so the same answers can be
    /// checked with plain values.
    /// </summary>
    public static class BusinessHours
    {
        public const int MinutesInDay = 24 * 60;
        public const int MaxNoteLength = 80;

        private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

        /// <summary>"09:00" as minutes from midnight, or null when it isn't a time. "24:00" is the end of the day.</summary>
        public static int? Minutes(string? clock)
        {
            var text = clock?.Trim();
            if (text == "24:00")
            {
                return MinutesInDay;
            }
            return TimeOnly.TryParseExact(text, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var time) ? time.Hour * 60 + time.Minute : null;
        }

        public static string Clock(int minutes) =>
            minutes >= MinutesInDay ? "24:00" : $"{minutes / 60:00}:{minutes % 60:00}";

        public static DateOnly? Date(string? value) =>
            DateOnly.TryParseExact(value?.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date) ? date : null;

        public static string Date(DateOnly date) => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

        public static IReadOnlyList<HoursWindow> ReadWeek(string? json) => Read<List<HoursWindow>>(json) ?? [];

        public static IReadOnlyList<SpecialDay> ReadSpecial(string? json) => Read<List<SpecialDay>>(json) ?? [];

        private static T? Read<T>(string? json) where T : class
        {
            if (string.IsNullOrWhiteSpace(json))
            {
                return null;
            }
            try
            {
                return JsonSerializer.Deserialize<T>(json, Json);
            }
            catch (JsonException)
            {
                // Hours that can't be read are no hours: the place shows none, and its owner sets them again
                return null;
            }
        }

        /// <summary>An ordinary week as it is kept: in order, or null when the place has none</summary>
        public static string? WeekJson(IReadOnlyList<HoursWindow> week) => week.Count == 0 ? null : JsonSerializer.Serialize(week, Json);

        public static string? SpecialJson(IReadOnlyList<SpecialDay> special) => special.Count == 0 ? null : JsonSerializer.Serialize(special, Json);

        /// <summary>What is wrong with an ordinary week, in words for its owner, or null when nothing is</summary>
        /// <param name="maxPerDay">The most stretches one day may have</param>
        public static string? Problem(IReadOnlyList<HoursWindow>? week, int maxPerDay)
        {
            foreach (var day in (week ?? []).GroupBy(w => w.Day))
            {
                if (day.Key is < 0 or > 6)
                {
                    return "Choose a day of the week for each set of hours.";
                }
                if (Problem([.. day.Select(w => new DayWindow(w.Open, w.Close))], maxPerDay, DayNames[day.Key]) is { } problem)
                {
                    return problem;
                }
            }
            return null;
        }

        /// <summary>What is wrong with one day's stretches, or null</summary>
        public static string? Problem(IReadOnlyList<DayWindow> windows, int maxPerDay, string day)
        {
            if (windows.Count > maxPerDay)
            {
                return $"{day} can have up to {maxPerDay} sets of hours.";
            }
            var spans = new List<OpenSpan>();
            foreach (var window in windows)
            {
                if (Minutes(window.Open) is not { } open || Minutes(window.Close) is not { } close || open >= MinutesInDay)
                {
                    return $"Give {day}'s hours as times, such as 9:00 AM to 5:00 PM.";
                }
                if (close <= open)
                {
                    return $"{day}: closing time must be after opening time. For hours past midnight, end this day at midnight and start the next at midnight.";
                }
                spans.Add(new OpenSpan(open, close));
            }
            spans.Sort((a, b) => a.Start.CompareTo(b.Start));
            for (var i = 1; i < spans.Count; i++)
            {
                if (spans[i].Start < spans[i - 1].End)
                {
                    return $"{day} has hours that overlap. Make them one set, or leave a gap between them.";
                }
            }
            return null;
        }

        /// <summary>What is wrong with the dates that differ, or null</summary>
        public static string? Problem(IReadOnlyList<SpecialDay>? special, int maxDays, int maxPerDay)
        {
            var days = special ?? [];
            if (days.Count > maxDays)
            {
                return $"A location can keep up to {maxDays} dates with their own hours. Remove ones that have passed.";
            }
            var seen = new HashSet<DateOnly>();
            foreach (var day in days)
            {
                if (Date(day.Date) is not { } date)
                {
                    return "Choose a date for each day with its own hours.";
                }
                if (!seen.Add(date))
                {
                    return $"{date:MMMM d, yyyy} is listed twice. Keep one.";
                }
                if ((day.Note?.Trim().Length ?? 0) > MaxNoteLength || (day.Note ?? string.Empty).Any(char.IsControl))
                {
                    return $"What a date is called must be one line of {MaxNoteLength} characters or fewer.";
                }
                if (!day.Closed)
                {
                    if (day.Windows is not { Count: > 0 })
                    {
                        return $"{date:MMMM d, yyyy}: say when it is open, or mark it closed.";
                    }
                    if (Problem(day.Windows, maxPerDay, date.ToString("MMMM d", CultureInfo.InvariantCulture)) is { } problem)
                    {
                        return problem;
                    }
                }
            }
            return null;
        }

        public static readonly IReadOnlyList<string> DayNames = ["Sunday", "Monday", "Tuesday", "Wednesday", "Thursday", "Friday", "Saturday"];

        /// <summary>An ordinary week as it is kept: by day, then by opening time, with the times written one way</summary>
        public static IReadOnlyList<HoursWindow> Clean(IReadOnlyList<HoursWindow>? week) =>
            [.. (week ?? []).Select(w => new HoursWindow(w.Day, Clock(Minutes(w.Open)!.Value), Clock(Minutes(w.Close)!.Value)))
                .OrderBy(w => w.Day).ThenBy(w => Minutes(w.Open))];

        /// <summary>The dates that differ as they are kept: in date order, a closed day with no hours, a note trimmed</summary>
        public static IReadOnlyList<SpecialDay> Clean(IReadOnlyList<SpecialDay>? special) =>
            [.. (special ?? []).Select(d => new SpecialDay(Date(Date(d.Date)!.Value), d.Closed,
                    d.Closed ? null : [.. d.Windows!.Select(w => new DayWindow(Clock(Minutes(w.Open)!.Value), Clock(Minutes(w.Close)!.Value))).OrderBy(w => Minutes(w.Open))],
                    string.IsNullOrWhiteSpace(d.Note) ? null : d.Note.Trim()))
                .OrderBy(d => d.Date, StringComparer.Ordinal)];

        /// <summary>
        /// When a place is open on one date, earliest first: the date's own hours when it has them, the ordinary
        /// week's otherwise. Empty when it is shut. Hours that can't be read count as none.
        /// </summary>
        public static IReadOnlyList<OpenSpan> SpansOn(IReadOnlyList<HoursWindow> week, IReadOnlyList<SpecialDay> special, DateOnly date)
        {
            var key = Date(date);
            var own = special.FirstOrDefault(d => d.Date == key);
            var windows = own != null
                ? own.Closed ? [] : (own.Windows ?? []).Select(w => (Minutes(w.Open), Minutes(w.Close)))
                : week.Where(w => w.Day == (int)date.DayOfWeek).Select(w => (Minutes(w.Open), Minutes(w.Close)));
            return [.. windows.Where(w => w.Item1 is { } open && w.Item2 is { } close && close > open)
                .Select(w => new OpenSpan(w.Item1!.Value, w.Item2!.Value)).OrderBy(s => s.Start)];
        }

        /// <summary>Whether a place is open at a moment on its own clock</summary>
        public static bool IsOpen(IReadOnlyList<HoursWindow> week, IReadOnlyList<SpecialDay> special, DateTime local)
        {
            var minute = local.Hour * 60 + local.Minute;
            return SpansOn(week, special, DateOnly.FromDateTime(local)).Any(s => minute >= s.Start && minute < s.End);
        }

        /// <summary>The dates that differ which haven't passed, as of a day on the place's own calendar</summary>
        public static IReadOnlyList<SpecialDay> Upcoming(IReadOnlyList<SpecialDay> special, DateOnly today) =>
            [.. special.Where(d => Date(d.Date) is { } date && date >= today)];
    }
}
