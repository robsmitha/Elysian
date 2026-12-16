using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Serialization;
using Elysian.Application.Interfaces;
using Microsoft.Extensions.Logging;

namespace Elysian.Infrastructure.Services.CongressTrades
{
    /// <summary>
    /// The congress-legislators data (public domain) from https://unitedstates.github.io/congress-legislators/. No
    /// key. Each file is asked for with its last ETag, so an unchanged file costs nothing to read again. Logs the
    /// file, the status and a count.
    /// </summary>
    public class LegislatorsClient(IHttpClientFactory httpClientFactory, ILogger<LegislatorsClient> logger) : ILegislatorsSource
    {
        public const string HttpClientName = "Legislators";
        public const string BaseUrl = "https://unitedstates.github.io/congress-legislators/";

        private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = false };

        public async Task<CongressSourceResult<IReadOnlyList<Legislator>>> GetCurrentAsync(string? etag, CancellationToken cancellationToken)
        {
            var (outcome, body, tag) = await GetAsync<List<LegislatorJson>>("legislators-current.json", etag, cancellationToken);
            return outcome == CongressSourceOutcome.Ok
                ? CongressSourceResult<IReadOnlyList<Legislator>>.Ok(Map(body!, null), tag)
                : CongressSourceResult<IReadOnlyList<Legislator>>.Not(outcome);
        }

        public async Task<CongressSourceResult<IReadOnlyList<Legislator>>> GetHistoricalAsync(DateOnly endedSince, string? etag, CancellationToken cancellationToken)
        {
            var (outcome, body, tag) = await GetAsync<List<LegislatorJson>>("legislators-historical.json", etag, cancellationToken);
            return outcome == CongressSourceOutcome.Ok
                ? CongressSourceResult<IReadOnlyList<Legislator>>.Ok(Map(body!, endedSince), tag)
                : CongressSourceResult<IReadOnlyList<Legislator>>.Not(outcome);
        }

        public async Task<CongressSourceResult<IReadOnlyList<CommitteeInfo>>> GetCommitteesAsync(string? etag, CancellationToken cancellationToken)
        {
            var (outcome, body, tag) = await GetAsync<List<CommitteeJson>>("committees-current.json", etag, cancellationToken);
            if (outcome != CongressSourceOutcome.Ok) return CongressSourceResult<IReadOnlyList<CommitteeInfo>>.Not(outcome);

            var committees = new List<CommitteeInfo>();
            foreach (var c in body!)
            {
                if (string.IsNullOrWhiteSpace(c.ThomasId) || string.IsNullOrWhiteSpace(c.Name)) continue;
                var chamber = c.Type?.ToLowerInvariant() ?? "";
                committees.Add(new CommitteeInfo(c.ThomasId.Trim(), c.Name.Trim(), chamber, null, c.Url));
                foreach (var sub in c.Subcommittees ?? [])
                {
                    if (string.IsNullOrWhiteSpace(sub.ThomasId) || string.IsNullOrWhiteSpace(sub.Name)) continue;
                    committees.Add(new CommitteeInfo(c.ThomasId.Trim() + sub.ThomasId.Trim(), sub.Name.Trim(), chamber, c.ThomasId.Trim(), null));
                }
            }
            return CongressSourceResult<IReadOnlyList<CommitteeInfo>>.Ok(committees, tag);
        }

        public async Task<CongressSourceResult<IReadOnlyList<CommitteeSeatInfo>>> GetCommitteeMembershipAsync(string? etag, CancellationToken cancellationToken)
        {
            var (outcome, body, tag) = await GetAsync<Dictionary<string, List<SeatJson>>>("committee-membership-current.json", etag, cancellationToken);
            if (outcome != CongressSourceOutcome.Ok) return CongressSourceResult<IReadOnlyList<CommitteeSeatInfo>>.Not(outcome);

            var seats = body!.SelectMany(c => (c.Value ?? []).Where(s => !string.IsNullOrWhiteSpace(s.Bioguide))
                    .Select(s => new CommitteeSeatInfo(c.Key.Trim(), s.Bioguide!.Trim(), string.IsNullOrWhiteSpace(s.Title) ? null : s.Title.Trim(), s.Rank)))
                .ToList();
            return CongressSourceResult<IReadOnlyList<CommitteeSeatInfo>>.Ok(seats, tag);
        }

        public static IReadOnlyList<Legislator> Map(IEnumerable<LegislatorJson> people, DateOnly? endedSince)
        {
            var legislators = new List<Legislator>();
            foreach (var person in people)
            {
                var bioguide = person.Id?.Bioguide?.Trim();
                if (string.IsNullOrEmpty(bioguide) || person.Name?.Last is not { Length: > 0 } last) continue;

                var terms = new List<LegislatorTerm>();
                foreach (var term in person.Terms ?? [])
                {
                    var chamber = term.Type switch { "rep" => "house", "sen" => "senate", _ => null };
                    if (chamber == null || term.State is not { Length: 2 } state || Date(term.Start) is not DateOnly start || Date(term.End) is not DateOnly end) continue;
                    terms.Add(new LegislatorTerm(chamber, state.ToUpperInvariant(), chamber == "house" ? term.District ?? 0 : null, term.Party, start, end));
                }
                if (terms.Count == 0) continue;
                if (endedSince is DateOnly since && terms.Max(t => t.End) < since) continue;

                var first = person.Name.First?.Trim() ?? "";
                legislators.Add(new Legislator(bioguide, string.IsNullOrWhiteSpace(person.Id!.Lis) ? null : person.Id.Lis.Trim(), first, last.Trim(),
                    string.IsNullOrWhiteSpace(person.Name.Nickname) ? null : person.Name.Nickname.Trim(),
                    string.IsNullOrWhiteSpace(person.Name.Suffix) ? null : person.Name.Suffix.Trim(),
                    string.IsNullOrWhiteSpace(person.Name.OfficialFull) ? $"{first} {last}".Trim() : person.Name.OfficialFull.Trim(),
                    terms));
            }
            return legislators;
        }

        private static DateOnly? Date(string? value) =>
            DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day) ? day : null;

        private async Task<(CongressSourceOutcome Outcome, T? Body, string? ETag)> GetAsync<T>(string file, string? etag, CancellationToken cancellationToken) where T : class
        {
            var started = Stopwatch.GetTimestamp();
            try
            {
                using var message = new HttpRequestMessage(HttpMethod.Get, file);
                if (!string.IsNullOrWhiteSpace(etag) && EntityTagHeaderValue.TryParse(etag, out var tag))
                {
                    message.Headers.IfNoneMatch.Add(tag);
                }
                using var response = await httpClientFactory.CreateClient(HttpClientName).SendAsync(message, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
                var milliseconds = (int)Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                if (response.StatusCode == HttpStatusCode.NotModified)
                {
                    logger.LogInformation("Legislators {File} unchanged ({Milliseconds} ms)", file, milliseconds);
                    return (CongressSourceOutcome.NotModified, null, etag);
                }
                if (!response.IsSuccessStatusCode)
                {
                    logger.LogWarning("Legislators {File} answered {Status} in {Milliseconds} ms", file, (int)response.StatusCode, milliseconds);
                    return (CongressSourceOutcome.Failed, null, null);
                }

                await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
                var body = await JsonSerializer.DeserializeAsync<T>(stream, Json, cancellationToken);
                logger.LogInformation("Legislators {File} answered 200 in {Milliseconds} ms", file, (int)Stopwatch.GetElapsedTime(started).TotalMilliseconds);
                return body == null ? (CongressSourceOutcome.Failed, null, null) : (CongressSourceOutcome.Ok, body, response.Headers.ETag?.ToString());
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                logger.LogWarning("Legislators {File} timed out", file);
                return (CongressSourceOutcome.Failed, null, null);
            }
            catch (Exception ex) when (ex is HttpRequestException or JsonException or NotSupportedException or InvalidOperationException)
            {
                logger.LogWarning("Legislators {File} failed: {Error}", file, ex.GetType().Name);
                return (CongressSourceOutcome.Failed, null, null);
            }
        }
    }

    public class LegislatorJson
    {
        [JsonPropertyName("id")] public LegislatorIdJson? Id { get; set; }
        [JsonPropertyName("name")] public LegislatorNameJson? Name { get; set; }
        [JsonPropertyName("terms")] public List<LegislatorTermJson>? Terms { get; set; }
    }

    public class LegislatorIdJson
    {
        [JsonPropertyName("bioguide")] public string? Bioguide { get; set; }
        [JsonPropertyName("lis")] public string? Lis { get; set; }
    }

    public class LegislatorNameJson
    {
        [JsonPropertyName("first")] public string? First { get; set; }
        [JsonPropertyName("last")] public string? Last { get; set; }
        [JsonPropertyName("nickname")] public string? Nickname { get; set; }
        [JsonPropertyName("suffix")] public string? Suffix { get; set; }
        [JsonPropertyName("official_full")] public string? OfficialFull { get; set; }
    }

    public class LegislatorTermJson
    {
        [JsonPropertyName("type")] public string? Type { get; set; }
        [JsonPropertyName("start")] public string? Start { get; set; }
        [JsonPropertyName("end")] public string? End { get; set; }
        [JsonPropertyName("state")] public string? State { get; set; }
        [JsonPropertyName("district")] public int? District { get; set; }
        [JsonPropertyName("party")] public string? Party { get; set; }
    }

    public class CommitteeJson
    {
        [JsonPropertyName("type")] public string? Type { get; set; }
        [JsonPropertyName("name")] public string? Name { get; set; }
        [JsonPropertyName("thomas_id")] public string? ThomasId { get; set; }
        [JsonPropertyName("url")] public string? Url { get; set; }
        [JsonPropertyName("subcommittees")] public List<CommitteeJson>? Subcommittees { get; set; }
    }

    public class SeatJson
    {
        [JsonPropertyName("bioguide")] public string? Bioguide { get; set; }
        [JsonPropertyName("title")] public string? Title { get; set; }
        [JsonPropertyName("rank")] public int? Rank { get; set; }
    }
}
