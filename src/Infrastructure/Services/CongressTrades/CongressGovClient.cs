using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
using Elysian.Application.Features.CongressTrades;
using Elysian.Application.Interfaces;
using Microsoft.Extensions.Logging;

namespace Elysian.Infrastructure.Services.CongressTrades
{
    /// <summary>
    /// Congress.gov's API v3: House roll call votes (/house-vote, which lists votes on legislation only) and bills.
    /// The key goes in the X-Api-Key header (<see cref="CongressGovKeyHandler"/>). Each call logs what it asked for
    /// in general terms and the status, never a URL.
    /// </summary>
    public class CongressGovClient(IHttpClientFactory httpClientFactory, ILogger<CongressGovClient> logger) : ICongressGov
    {
        public const string HttpClientName = "CongressGov";
        public const int PageSize = 250;

        private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = false };

        public async Task<CongressSourceResult<IReadOnlyList<HouseVoteSummary>>> GetHouseVotesAsync(int congress, int session, CancellationToken cancellationToken)
        {
            var votes = new List<HouseVoteSummary>();
            for (var offset = 0; offset < 20_000; offset += PageSize)
            {
                var (outcome, body) = await GetAsync<HouseVoteList>("house votes",
                    $"house-vote/{congress}/{session}?limit={PageSize}&offset={offset}&format=json", cancellationToken);
                if (outcome != CongressSourceOutcome.Ok) return CongressSourceResult<IReadOnlyList<HouseVoteSummary>>.Not(outcome);

                foreach (var v in body!.Votes ?? [])
                {
                    if (v.RollCallNumber is not int number || Day(v.StartDate) is not DateOnly date) continue;
                    var type = BillNumbers.Type(v.LegislationType);
                    var billNumber = type != null && int.TryParse(v.LegislationNumber, NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : (int?)null;
                    votes.Add(new HouseVoteSummary(v.Congress ?? congress, v.SessionNumber ?? session, number, date, v.Result,
                        billNumber == null ? null : type, billNumber, SafeLink(v.SourceDataUrl)));
                }
                if ((body.Votes?.Count ?? 0) < PageSize || string.IsNullOrEmpty(body.Pagination?.Next)) break;
            }
            return CongressSourceResult<IReadOnlyList<HouseVoteSummary>>.Ok(votes);
        }

        public async Task<CongressSourceResult<HouseVoteMembers>> GetHouseVoteMembersAsync(int congress, int session, int number, CancellationToken cancellationToken)
        {
            var casts = new Dictionary<string, string>(StringComparer.Ordinal);
            string? question = null, result = null;
            for (var offset = 0; offset < 2_000; offset += 500)
            {
                var (outcome, body) = await GetAsync<HouseVoteMemberAnswer>("house vote members",
                    $"house-vote/{congress}/{session}/{number}/members?limit=500&offset={offset}&format=json", cancellationToken);
                if (outcome != CongressSourceOutcome.Ok) return CongressSourceResult<HouseVoteMembers>.Not(outcome);

                var vote = body!.Vote;
                question ??= vote?.VoteQuestion;
                result ??= vote?.Result;
                foreach (var member in vote?.Results ?? [])
                {
                    if (string.IsNullOrWhiteSpace(member.BioguideId) || Cast(member.VoteCast) is not string cast) continue;
                    casts[member.BioguideId.Trim()] = cast;
                }
                if ((vote?.Results?.Count ?? 0) < 500 || string.IsNullOrEmpty(body.Pagination?.Next)) break;
            }
            return CongressSourceResult<HouseVoteMembers>.Ok(new HouseVoteMembers(question, result, casts));
        }

        public async Task<CongressSourceResult<BillInfo>> GetBillAsync(int congress, string type, int number, CancellationToken cancellationToken)
        {
            var (outcome, body) = await GetAsync<BillAnswer>("bill", $"bill/{congress}/{type}/{number}?format=json", cancellationToken, notFoundIsOk: true);
            if (outcome != CongressSourceOutcome.Ok) return CongressSourceResult<BillInfo>.Not(outcome);
            if (body?.Bill is not { Title.Length: > 0 } bill) return CongressSourceResult<BillInfo>.Ok(new BillInfo(false, "", null, null));
            return CongressSourceResult<BillInfo>.Ok(new BillInfo(true, bill.Title.Trim(),
                bill.Sponsors?.Select(s => s.BioguideId).FirstOrDefault(id => !string.IsNullOrWhiteSpace(id)),
                DateOnly.TryParseExact(bill.IntroducedDate, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day) ? day : null));
        }

        /// <summary>The House says Aye or Yea, No or Nay; anything else (a name, in a Speaker election) isn't a yes or no</summary>
        public static string? Cast(string? value) => value?.Trim().ToLowerInvariant() switch
        {
            "aye" or "yea" or "yes" => Domain.Data.CongressVoteCast.Yes,
            "no" or "nay" => Domain.Data.CongressVoteCast.No,
            "present" => Domain.Data.CongressVoteCast.Present,
            "not voting" => Domain.Data.CongressVoteCast.NotVoting,
            _ => null,
        };

        /// <summary>The vote's day where it happened: "2026-12-11T10:53:00-05:00" is December 11</summary>
        private static DateOnly? Day(string? value) =>
            DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.None, out var at) ? DateOnly.FromDateTime(at.DateTime) : null;

        private static string? SafeLink(string? url) =>
            Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps ? uri.AbsoluteUri : null;

        private async Task<(CongressSourceOutcome Outcome, T? Body)> GetAsync<T>(string what, string path, CancellationToken cancellationToken,
            bool notFoundIsOk = false) where T : class
        {
            var started = Stopwatch.GetTimestamp();
            try
            {
                using var response = await httpClientFactory.CreateClient(HttpClientName).GetAsync(path, cancellationToken);
                logger.LogInformation("Congress.gov {What} answered {Status} in {Milliseconds} ms", what, (int)response.StatusCode,
                    (int)Stopwatch.GetElapsedTime(started).TotalMilliseconds);
                if (response.StatusCode == HttpStatusCode.NotFound && notFoundIsOk) return (CongressSourceOutcome.Ok, null);
                if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden) return (CongressSourceOutcome.Refused, null);
                if (!response.IsSuccessStatusCode) return (CongressSourceOutcome.Failed, null);

                await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
                var body = await JsonSerializer.DeserializeAsync<T>(stream, Json, cancellationToken);
                return body == null ? (CongressSourceOutcome.Failed, null) : (CongressSourceOutcome.Ok, body);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                logger.LogWarning("Congress.gov {What} timed out", what);
                return (CongressSourceOutcome.Failed, null);
            }
            catch (SourceKeyException ex)
            {
                logger.LogError("Congress.gov {What} wasn't asked for: {Reason}", what, ex.Message);
                return (CongressSourceOutcome.Refused, null);
            }
            catch (Exception ex) when (ex is HttpRequestException or JsonException or NotSupportedException or InvalidOperationException)
            {
                logger.LogWarning("Congress.gov {What} failed: {Error}", what, ex.GetType().Name);
                return (CongressSourceOutcome.Failed, null);
            }
        }

        public class HouseVoteList
        {
            [JsonPropertyName("houseRollCallVotes")] public List<HouseVoteJson>? Votes { get; set; }
            [JsonPropertyName("pagination")] public PaginationJson? Pagination { get; set; }
        }

        public class PaginationJson
        {
            [JsonPropertyName("next")] public string? Next { get; set; }
        }

        public class HouseVoteJson
        {
            [JsonPropertyName("congress")] public int? Congress { get; set; }
            [JsonPropertyName("sessionNumber")] public int? SessionNumber { get; set; }
            [JsonPropertyName("rollCallNumber")] public int? RollCallNumber { get; set; }
            [JsonPropertyName("startDate")] public string? StartDate { get; set; }
            [JsonPropertyName("result")] public string? Result { get; set; }
            [JsonPropertyName("legislationType")] public string? LegislationType { get; set; }
            [JsonPropertyName("legislationNumber")] public string? LegislationNumber { get; set; }
            [JsonPropertyName("sourceDataURL")] public string? SourceDataUrl { get; set; }
            [JsonPropertyName("voteQuestion")] public string? VoteQuestion { get; set; }
            [JsonPropertyName("results")] public List<HouseMemberVoteJson>? Results { get; set; }
        }

        public class HouseMemberVoteJson
        {
            // Congress.gov writes this one bioguideID, with a capital D
            [JsonPropertyName("bioguideID")] public string? BioguideId { get; set; }
            [JsonPropertyName("voteCast")] public string? VoteCast { get; set; }
        }

        public class HouseVoteMemberAnswer
        {
            [JsonPropertyName("houseRollCallVoteMemberVotes")] public HouseVoteJson? Vote { get; set; }
            [JsonPropertyName("pagination")] public PaginationJson? Pagination { get; set; }
        }

        public class BillAnswer
        {
            [JsonPropertyName("bill")] public BillJson? Bill { get; set; }
        }

        public class BillJson
        {
            [JsonPropertyName("title")] public string? Title { get; set; }
            [JsonPropertyName("introducedDate")] public string? IntroducedDate { get; set; }
            [JsonPropertyName("sponsors")] public List<SponsorJson>? Sponsors { get; set; }
        }

        public class SponsorJson
        {
            [JsonPropertyName("bioguideId")] public string? BioguideId { get; set; }
        }
    }
}
