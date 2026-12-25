using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Elysian.Application.Features.Stays
{
    /// <summary>One reservation in another site's calendar</summary>
    /// <param name="Uid">That site's name for it, the same every time the calendar is read</param>
    /// <param name="Start">The first night</param>
    /// <param name="End">The day the guest leaves: not a night of theirs</param>
    /// <param name="Summary">What that site calls it. Somebody else's words.</param>
    public sealed record StayFeedEvent(string Uid, DateOnly Start, DateOnly End, string? Summary);

    /// <param name="IsCalendar">The text was a calendar file at all. One that isn't says nothing about what is reserved, and nothing is changed on its word.</param>
    /// <param name="Skipped">Entries left out: cancelled, repeating, without a date we can read, or longer than a block can be</param>
    public sealed record StayFeedRead(bool IsCalendar, IReadOnlyList<StayFeedEvent> Events, int Skipped);

    /// <summary>
    /// Reads the calendar files Airbnb, Vrbo and the like publish, which are lists of all-day entries, one per
    /// reservation. This is deliberately not a whole iCalendar reader: it reads what a list of reserved dates
    /// needs (when each starts and ends, its id, its title) and leaves out what it doesn't understand rather
    /// than guess. An entry that repeats is left out; no channel publishes reservations that way.
    /// </summary>
    public static class StayCalendarReader
    {
        public const int MaxEvents = 1000;

        /// <param name="zone">Where the property is: an entry given as a moment in time is a date there</param>
        public static StayFeedRead Read(string? text, TimeZoneInfo zone)
        {
            if (string.IsNullOrWhiteSpace(text))
            {
                return new StayFeedRead(false, [], 0);
            }

            var lines = Unfold(text);
            if (!lines.Any(l => l.Equals("BEGIN:VCALENDAR", StringComparison.OrdinalIgnoreCase)) || !lines.Any(l => l.Equals("END:VCALENDAR", StringComparison.OrdinalIgnoreCase)))
            {
                return new StayFeedRead(false, [], 0);
            }

            var events = new List<StayFeedEvent>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var skipped = 0;
            Dictionary<string, (string Parameters, string Value)>? entry = null;
            foreach (var line in lines)
            {
                if (line.Equals("BEGIN:VEVENT", StringComparison.OrdinalIgnoreCase))
                {
                    entry = new(StringComparer.OrdinalIgnoreCase);
                    continue;
                }
                if (entry == null)
                {
                    continue;
                }
                if (!line.Equals("END:VEVENT", StringComparison.OrdinalIgnoreCase))
                {
                    var colon = IndexOfValue(line);
                    if (colon > 0)
                    {
                        var head = line[..colon];
                        var semi = head.IndexOf(';');
                        // The first of a name is the one kept
                        entry.TryAdd(semi < 0 ? head : head[..semi], (semi < 0 ? "" : head[(semi + 1)..], line[(colon + 1)..]));
                    }
                    continue;
                }

                var read = ToEvent(entry, zone);
                entry = null;
                if (read == null || !seen.Add(read.Uid))
                {
                    skipped++;
                }
                else if (events.Count < MaxEvents)
                {
                    events.Add(read);
                }
                else
                {
                    skipped++;
                }
            }
            return new StayFeedRead(true, events, skipped);
        }

        private static StayFeedEvent? ToEvent(Dictionary<string, (string Parameters, string Value)> entry, TimeZoneInfo zone)
        {
            if (entry.ContainsKey("RRULE") || entry.ContainsKey("RDATE") || entry.ContainsKey("RECURRENCE-ID")
                || (entry.TryGetValue("STATUS", out var status) && status.Value.Trim().Equals("CANCELLED", StringComparison.OrdinalIgnoreCase)))
            {
                return null;
            }
            if (!entry.TryGetValue("DTSTART", out var from) || Day(from.Value, zone) is not { } start)
            {
                return null;
            }

            DateOnly end;
            if (entry.TryGetValue("DTEND", out var to) && Day(to.Value, zone) is { } last)
            {
                end = last;
            }
            else if (entry.TryGetValue("DURATION", out var duration) && Days(duration.Value) is { } days)
            {
                end = start.AddDays(days);
            }
            else
            {
                end = start.AddDays(1);
            }
            // An entry that ends the day it starts still has that night
            if (end <= start)
            {
                end = start.AddDays(1);
            }
            if (end.DayNumber - start.DayNumber > Domain.Data.StayBlock.MaxNights)
            {
                return null;
            }

            var summary = entry.TryGetValue("SUMMARY", out var title) ? Unescape(title.Value) : null;
            var uid = entry.TryGetValue("UID", out var id) && !string.IsNullOrWhiteSpace(id.Value) ? id.Value.Trim() : $"{start:yyyyMMdd}-{end:yyyyMMdd}";
            // A name too long to keep is replaced by one made from it, the same every time
            if (uid.Length > Domain.Data.StayBlock.MaxUidLength)
            {
                uid = "sha256:" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(uid))).ToLowerInvariant();
            }
            return new StayFeedEvent(uid, start, end, summary);
        }

        /// <summary>20270104, 20270104T150000, or 20270104T150000Z, which is a moment and so a date where the property is</summary>
        private static DateOnly? Day(string value, TimeZoneInfo zone)
        {
            var text = value.Trim();
            if (text.Length >= 16 && text.EndsWith('Z') && DateTime.TryParseExact(text, "yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var moment))
            {
                return DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(moment, zone));
            }
            return text.Length >= 8 && DateOnly.TryParseExact(text[..8], "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day) ? day : null;
        }

        /// <summary>P3D, P1W, P2DT12H: whole days, a part of a day counting as one more</summary>
        private static int? Days(string value)
        {
            var text = value.Trim().ToUpperInvariant();
            if (!text.StartsWith('P'))
            {
                return null;
            }
            var (days, number, time, any) = (0, 0, false, false);
            foreach (var c in text[1..])
            {
                if (char.IsAsciiDigit(c))
                {
                    number = Math.Min(100_000, number * 10 + (c - '0'));
                    continue;
                }
                switch (c)
                {
                    case 'W' when !time: days += number * 7; any = true; break;
                    case 'D' when !time: days += number; any = true; break;
                    case 'T': time = true; break;
                    case 'H' or 'M' or 'S' when time: if (number > 0) { days += 1; time = false; any = true; } break;
                    default: return null;
                }
                number = 0;
            }
            return any && days > 0 ? days : null;
        }

        /// <summary>A long line is split over several, each continuation starting with a space or a tab</summary>
        private static List<string> Unfold(string text)
        {
            var lines = new List<string>();
            foreach (var raw in text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n'))
            {
                if (raw.Length > 0 && (raw[0] == ' ' || raw[0] == '\t') && lines.Count > 0)
                {
                    lines[^1] += raw[1..];
                }
                else if (raw.Length > 0)
                {
                    lines.Add(raw.TrimEnd());
                }
            }
            return lines;
        }

        /// <summary>The colon that ends a line's name and parameters: one inside a quoted parameter doesn't</summary>
        private static int IndexOfValue(string line)
        {
            var quoted = false;
            for (var i = 0; i < line.Length; i++)
            {
                if (line[i] == '"')
                {
                    quoted = !quoted;
                }
                else if (line[i] == ':' && !quoted)
                {
                    return i;
                }
            }
            return -1;
        }

        private static string? Unescape(string value)
        {
            var text = value.Replace("\\n", " ", StringComparison.OrdinalIgnoreCase).Replace("\\,", ",").Replace("\\;", ";").Replace("\\\\", "\\");
            return Testimonials.SiteTestimonials.CleanLine(new string([.. text.Where(c => !char.IsControl(c))]));
        }
    }

    /// <summary>
    /// Writes a property's taken dates as a calendar file other sites can read. It says when the place is
    /// taken and nothing else: no guest, no price, no reason.
    /// </summary>
    public static class StayCalendarWriter
    {
        public const string ContentType = "text/calendar; charset=utf-8";

        /// <param name="entries">Each taken range: its id, first night, the day it frees up, and a title that is ours</param>
        public static string Write(string name, string host, IEnumerable<(string Id, DateOnly Start, DateOnly End, string Title)> entries, DateTimeOffset now)
        {
            var text = new StringBuilder();
            void Line(string line)
            {
                // No line longer than 75 bytes: the rest goes on lines that start with a space
                var bytes = Encoding.UTF8.GetBytes(line);
                var (at, room) = (0, 75);
                while (bytes.Length - at > room)
                {
                    var take = room;
                    // Never in the middle of a character
                    while (take > 0 && (bytes[at + take] & 0xC0) == 0x80)
                    {
                        take--;
                    }
                    text.Append(Encoding.UTF8.GetString(bytes, at, take)).Append("\r\n ");
                    at += take;
                    room = 74;
                }
                text.Append(Encoding.UTF8.GetString(bytes, at, bytes.Length - at)).Append("\r\n");
            }

            var stamp = now.UtcDateTime.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture);
            Line("BEGIN:VCALENDAR");
            Line("VERSION:2.0");
            Line("PRODID:-//Elysian//Stays//EN");
            Line("CALSCALE:GREGORIAN");
            Line("METHOD:PUBLISH");
            Line("X-WR-CALNAME:" + Escape(name));
            foreach (var entry in entries)
            {
                Line("BEGIN:VEVENT");
                Line($"UID:{entry.Id}@{host}");
                Line("DTSTAMP:" + stamp);
                Line("DTSTART;VALUE=DATE:" + entry.Start.ToString("yyyyMMdd", CultureInfo.InvariantCulture));
                Line("DTEND;VALUE=DATE:" + entry.End.ToString("yyyyMMdd", CultureInfo.InvariantCulture));
                Line("SUMMARY:" + Escape(entry.Title));
                Line("TRANSP:OPAQUE");
                Line("END:VEVENT");
            }
            Line("END:VCALENDAR");
            return text.ToString();
        }

        private static string Escape(string value) =>
            new string([.. value.Where(c => !char.IsControl(c))]).Replace("\\", "\\\\").Replace(";", "\\;").Replace(",", "\\,");
    }
}
