using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Text.Json;
using Elysian.Application.Interfaces;
using Elysian.Domain.Responses.Fred;
using Microsoft.Extensions.Logging;

namespace Elysian.Infrastructure.Services.Economy
{
    /// <summary>
    /// FRED's version 1 API. Builds every URL without the key (<see cref="FredKeyHandler"/> adds it as the request
    /// leaves), follows no redirects, and keeps only the status of a failure: FRED's error_message is never read,
    /// logged or returned, and an exception's message is never logged, only its type. Each call logs the series or
    /// release asked for and the status, never a URL.
    /// </summary>
    public class FredClient(IHttpClientFactory httpClientFactory, ILogger<FredClient> logger) : IFredClient
    {
        public const string HttpClientName = "Fred";
        public const int PageSize = 1000;

        private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = false };

        public async Task<FredResult<IReadOnlyList<FredObservation>>> GetObservationsAsync(string seriesId, string? units, int limit,
            CancellationToken cancellationToken)
        {
            var path = $"series/observations?series_id={Uri.EscapeDataString(seriesId)}"
                + (units == null ? "" : $"&units={Uri.EscapeDataString(units)}")
                + $"&sort_order=desc&limit={limit}&file_type=json";
            var (outcome, body) = await GetAsync<FredObservations>(seriesId, path, cancellationToken);
            if (outcome != FredOutcome.Ok) return new(outcome);

            var observations = new List<FredObservation>();
            foreach (var o in body!.Observations ?? [])
            {
                if (Date(o.Date) is not DateOnly day) continue;
                observations.Add(new FredObservation(day,
                    decimal.TryParse(o.Value, NumberStyles.Number, CultureInfo.InvariantCulture, out var value) ? value : null));
            }
            return FredResult<IReadOnlyList<FredObservation>>.Ok([.. observations.OrderByDescending(o => o.Date)]);
        }

        public async Task<FredResult<Page<FredReleaseDate>>> GetReleaseDatesAsync(DateOnly from, DateOnly to, bool withNoData, int offset,
            CancellationToken cancellationToken)
        {
            var path = $"releases/dates?realtime_start={from:yyyy-MM-dd}&realtime_end={to:yyyy-MM-dd}"
                + $"&include_release_dates_with_no_data={(withNoData ? "true" : "false")}&order_by=release_date&sort_order=asc"
                + $"&limit={PageSize}&offset={offset}&file_type=json";
            var (outcome, body) = await GetAsync<FredReleaseDates>("release-dates", path, cancellationToken);
            if (outcome != FredOutcome.Ok) return new(outcome);

            var dates = (body!.ReleaseDates ?? []).Where(r => Date(r.Date) != null).Select(r => new FredReleaseDate(r.ReleaseId, Date(r.Date)!.Value)).ToList();
            var seen = offset + (body.ReleaseDates?.Count ?? 0);
            var next = body.ReleaseDates?.Count > 0 && seen < body.Count ? seen.ToString(CultureInfo.InvariantCulture) : null;
            return FredResult<Page<FredReleaseDate>>.Ok(new Page<FredReleaseDate>(dates, next));
        }

        private static DateOnly? Date(string? value) =>
            DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day) ? day : null;

        private async Task<(FredOutcome Outcome, T? Body)> GetAsync<T>(string what, string path, CancellationToken cancellationToken) where T : class
        {
            var started = Stopwatch.GetTimestamp();
            try
            {
                using var response = await httpClientFactory.CreateClient(HttpClientName).GetAsync(path, cancellationToken);
                logger.LogInformation("FRED {What} answered {Status} in {Milliseconds} ms", what, (int)response.StatusCode,
                    (int)Stopwatch.GetElapsedTime(started).TotalMilliseconds);

                if (response.StatusCode == HttpStatusCode.TooManyRequests) return (FredOutcome.RateLimited, null);
                if (response.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden) return (FredOutcome.Refused, null);
                // A redirect isn't followed (FRED doesn't send one), and its Location is never read: it could echo the query
                if (!response.IsSuccessStatusCode) return (FredOutcome.Failed, null);

                await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
                var body = await JsonSerializer.DeserializeAsync<T>(stream, Json, cancellationToken);
                return body == null ? (FredOutcome.Failed, null) : (FredOutcome.Ok, body);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                logger.LogWarning("FRED {What} timed out after {Milliseconds} ms", what, (int)Stopwatch.GetElapsedTime(started).TotalMilliseconds);
                return (FredOutcome.Failed, null);
            }
            catch (FredKeyException ex)
            {
                logger.LogError("FRED {What} wasn't called: {Reason}", what, ex.Message);
                return (FredOutcome.Refused, null);
            }
            catch (Exception ex) when (ex is HttpRequestException or JsonException or NotSupportedException or InvalidOperationException)
            {
                // The type only, never the message or the exception itself
                logger.LogWarning("FRED {What} failed: {Error}", what, ex.GetType().Name);
                return (FredOutcome.Failed, null);
            }
        }
    }
}
