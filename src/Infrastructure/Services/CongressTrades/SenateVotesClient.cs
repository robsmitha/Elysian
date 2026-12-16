using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Xml;
using System.Xml.Linq;
using Elysian.Application.Features.CongressTrades;
using Elysian.Application.Interfaces;
using Microsoft.Extensions.Logging;

namespace Elysian.Infrastructure.Services.CongressTrades
{
    /// <summary>
    /// The Senate's roll call votes from senate.gov's XML (no key). The session's list
    /// (roll_call_lists/vote_menu_{congress}_{session}.xml) has no member votes; each vote's own file
    /// (roll_call_votes/vote{congress}{session}/vote_{congress}_{session}_{00000}.xml) names senators by the Senate's
    /// lis id. Logs the status of each call, never a URL.
    /// </summary>
    public class SenateVotesClient(IHttpClientFactory httpClientFactory, ILogger<SenateVotesClient> logger) : ISenateVotes
    {
        public const string HttpClientName = "SenateVotes";
        public const string BaseUrl = "https://www.senate.gov/legislative/LIS/";

        public async Task<CongressSourceResult<IReadOnlyList<SenateVoteSummary>>> GetMenuAsync(int congress, int session, CancellationToken cancellationToken)
        {
            var (outcome, xml) = await GetAsync("vote list", $"roll_call_lists/vote_menu_{congress}_{session}.xml", cancellationToken);
            if (outcome != CongressSourceOutcome.Ok) return CongressSourceResult<IReadOnlyList<SenateVoteSummary>>.Not(outcome);

            var year = CongressCalendar.YearOf(congress, session);
            var votes = new List<SenateVoteSummary>();
            foreach (var vote in xml!.Root?.Element("votes")?.Elements("vote") ?? [])
            {
                if (!int.TryParse(Text(vote, "vote_number"), NumberStyles.None, CultureInfo.InvariantCulture, out var number)
                    || MenuDate(Text(vote, "vote_date"), year, session) is not DateOnly date) continue;
                var tally = vote.Element("vote_tally");
                votes.Add(new SenateVoteSummary(number, date, Text(vote, "issue"), Text(vote, "question"), Text(vote, "result"), Text(vote, "title"),
                    Number(tally, "yeas"), Number(tally, "nays")));
            }
            return CongressSourceResult<IReadOnlyList<SenateVoteSummary>>.Ok(votes);
        }

        public async Task<CongressSourceResult<SenateVoteDetail>> GetVoteAsync(int congress, int session, int number, CancellationToken cancellationToken)
        {
            var (outcome, xml) = await GetAsync("vote",
                $"roll_call_votes/vote{congress}{session}/vote_{congress}_{session}_{number:00000}.xml", cancellationToken);
            if (outcome != CongressSourceOutcome.Ok) return CongressSourceResult<SenateVoteDetail>.Not(outcome);

            var root = xml!.Root;
            if (root == null || LongDate(Text(root, "vote_date")) is not DateOnly date)
            {
                return CongressSourceResult<SenateVoteDetail>.Not(CongressSourceOutcome.Failed);
            }

            var document = root.Element("document");
            var type = BillNumbers.Type(Text(document, "document_type"));
            var billNumber = type != null && int.TryParse(Text(document, "document_number"), NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : (int?)null;

            var casts = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var member in root.Element("members")?.Elements("member") ?? [])
            {
                var lis = Text(member, "lis_member_id");
                if (string.IsNullOrEmpty(lis) || CongressGovClient.Cast(Text(member, "vote_cast")) is not string cast) continue;
                casts[lis] = cast;
            }
            var count = root.Element("count");
            return CongressSourceResult<SenateVoteDetail>.Ok(new SenateVoteDetail(number, date,
                Text(root, "vote_question_text") ?? Text(root, "question"), Text(root, "vote_result"), Text(root, "vote_title"),
                billNumber == null ? null : type, billNumber, Number(count, "yeas"), Number(count, "nays"), casts));
        }

        /// <summary>"15-Dec" in a session's year; a session can run into January 1 or 2 of the next year</summary>
        public static DateOnly? MenuDate(string? value, int year, int session)
        {
            if (!DateTime.TryParseExact(value?.Trim(), "d-MMM", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day)) return null;
            var date = new DateOnly(year, day.Month, day.Day);
            return session == 2 && day.Month == 1 && day.Day <= 2 ? date.AddYears(1) : date;
        }

        /// <summary>"December 14, 2026, 05:22 PM" → December 14, 2026</summary>
        public static DateOnly? LongDate(string? value)
        {
            var text = value?.Trim();
            if (string.IsNullOrEmpty(text)) return null;
            var comma = text.IndexOf(',', text.IndexOf(',') + 1);
            var datePart = comma > 0 ? text[..comma] : text;
            return DateTime.TryParseExact(datePart.Trim(), "MMMM d, yyyy", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day)
                ? DateOnly.FromDateTime(day) : null;
        }

        private static string? Text(XElement? parent, string name) =>
            parent?.Element(name)?.Value is { } value && value.Trim() is { Length: > 0 } trimmed ? trimmed : null;

        private static int Number(XElement? parent, string name) =>
            int.TryParse(Text(parent, name), NumberStyles.None, CultureInfo.InvariantCulture, out var number) ? number : 0;

        private async Task<(CongressSourceOutcome Outcome, XDocument? Xml)> GetAsync(string what, string path, CancellationToken cancellationToken)
        {
            var started = Stopwatch.GetTimestamp();
            try
            {
                using var response = await httpClientFactory.CreateClient(HttpClientName).GetAsync(path, cancellationToken);
                logger.LogInformation("Senate {What} answered {Status} in {Milliseconds} ms", what, (int)response.StatusCode,
                    (int)Stopwatch.GetElapsedTime(started).TotalMilliseconds);
                if (response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized) return (CongressSourceOutcome.Refused, null);
                if (!response.IsSuccessStatusCode) return (CongressSourceOutcome.Failed, null);

                await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
                // No DTDs, no external entities: the files are plain XML
                using var reader = XmlReader.Create(stream, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, Async = true });
                var xml = await XDocument.LoadAsync(reader, LoadOptions.None, cancellationToken);
                return (CongressSourceOutcome.Ok, xml);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                logger.LogWarning("Senate {What} timed out", what);
                return (CongressSourceOutcome.Failed, null);
            }
            catch (Exception ex) when (ex is HttpRequestException or XmlException or NotSupportedException or InvalidOperationException)
            {
                logger.LogWarning("Senate {What} failed: {Error}", what, ex.GetType().Name);
                return (CongressSourceOutcome.Failed, null);
            }
        }
    }
}
