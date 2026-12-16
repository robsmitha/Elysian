using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
using Elysian.Application.Interfaces;
using Microsoft.Extensions.Logging;

namespace Elysian.Infrastructure.Services.CongressTrades
{
    /// <summary>
    /// LDA.gov's lobbying disclosure API (https://lda.gov/api/v1/), which replaced lda.senate.gov in 2026. Pages of
    /// 25, followed by their "next" link only while it stays on lda.gov. The key goes in the Authorization header
    /// (<see cref="LdaKeyHandler"/>). Logs what was asked for in general terms and the status, never a name or URL.
    /// </summary>
    public class LdaClient(IHttpClientFactory httpClientFactory, ILogger<LdaClient> logger) : ILobbyingSource
    {
        public const string HttpClientName = "Lda";

        /// <summary>A search that finds more than this many pages is too broad to be one company</summary>
        public const int MaxPages = 20;

        private static readonly JsonSerializerOptions Json = new()
        {
            PropertyNameCaseInsensitive = false,
            NumberHandling = JsonNumberHandling.AllowReadingFromString,
        };

        public async Task<CongressSourceResult<IReadOnlyList<LobbyingClientInfo>>> SearchClientsAsync(string name, CancellationToken cancellationToken)
        {
            var (outcome, pages) = await GetAllAsync<ClientJson>("clients", $"clients/?client_name={Uri.EscapeDataString(name)}", cancellationToken);
            if (outcome != CongressSourceOutcome.Ok) return CongressSourceResult<IReadOnlyList<LobbyingClientInfo>>.Not(outcome);
            return CongressSourceResult<IReadOnlyList<LobbyingClientInfo>>.Ok(
                [.. pages!.Where(c => c.Id is > 0 && !string.IsNullOrWhiteSpace(c.Name)).Select(c => new LobbyingClientInfo(c.Id!.Value, c.Name!.Trim()))]);
        }

        public async Task<CongressSourceResult<IReadOnlyList<LobbyingFiling>>> GetFilingsAsync(string clientName, int year, string period, CancellationToken cancellationToken)
        {
            var path = $"filings/?client_name={Uri.EscapeDataString(clientName)}&filing_year={year}&filing_period={Uri.EscapeDataString(period)}";
            var (outcome, pages) = await GetAllAsync<FilingJson>("filings", path, cancellationToken);
            if (outcome != CongressSourceOutcome.Ok) return CongressSourceResult<IReadOnlyList<LobbyingFiling>>.Not(outcome);

            var filings = new List<LobbyingFiling>();
            foreach (var f in pages!)
            {
                if (string.IsNullOrWhiteSpace(f.FilingUuid) || f.Client?.Id is not int clientId || string.IsNullOrWhiteSpace(f.Client.Name)) continue;
                filings.Add(new LobbyingFiling(f.FilingUuid.Trim(), clientId, f.Client.Name.Trim(), f.Registrant?.Name?.Trim(),
                    f.FilingYear ?? year, f.FilingPeriod ?? period, f.FilingType?.Trim() ?? "",
                    Uri.TryCreate(f.FilingDocumentUrl, UriKind.Absolute, out var url) && url.Scheme == Uri.UriSchemeHttps ? url.AbsoluteUri : null,
                    f.Income, f.Expenses,
                    DateTimeOffset.TryParse(f.Posted, CultureInfo.InvariantCulture, DateTimeStyles.None, out var posted) ? posted : null,
                    [.. (f.Activities ?? []).Select(a => a.Description).Where(d => !string.IsNullOrWhiteSpace(d)).Select(d => d!)]));
            }
            return CongressSourceResult<IReadOnlyList<LobbyingFiling>>.Ok(filings);
        }

        private async Task<(CongressSourceOutcome, List<T>?)> GetAllAsync<T>(string what, string firstPath, CancellationToken cancellationToken)
        {
            var client = httpClientFactory.CreateClient(HttpClientName);
            var all = new List<T>();
            Uri? next = new(client.BaseAddress!, firstPath);
            for (var page = 0; next != null; page++)
            {
                if (page >= MaxPages)
                {
                    logger.LogWarning("LDA {What}: more than {Pages} pages, the rest not read", what, MaxPages);
                    break;
                }
                var started = Stopwatch.GetTimestamp();
                try
                {
                    using var response = await client.GetAsync(next, cancellationToken);
                    logger.LogInformation("LDA {What} answered {Status} in {Milliseconds} ms", what, (int)response.StatusCode,
                        (int)Stopwatch.GetElapsedTime(started).TotalMilliseconds);
                    if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden) return (CongressSourceOutcome.Refused, null);
                    if (!response.IsSuccessStatusCode) return (CongressSourceOutcome.Failed, null);

                    await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
                    var body = await JsonSerializer.DeserializeAsync<PageJson<T>>(stream, Json, cancellationToken);
                    if (body == null) return (CongressSourceOutcome.Failed, null);
                    all.AddRange(body.Results ?? []);

                    // Only ever follow a next page on LDA's own address
                    next = Uri.TryCreate(body.Next, UriKind.Absolute, out var link) && link.Scheme == Uri.UriSchemeHttps
                        && string.Equals(link.Host, client.BaseAddress!.Host, StringComparison.OrdinalIgnoreCase) ? link : null;
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    logger.LogWarning("LDA {What} timed out", what);
                    return (CongressSourceOutcome.Failed, null);
                }
                catch (SourceKeyException ex)
                {
                    logger.LogError("LDA {What} wasn't asked for: {Reason}", what, ex.Message);
                    return (CongressSourceOutcome.Refused, null);
                }
                catch (Exception ex) when (ex is HttpRequestException or JsonException or NotSupportedException or InvalidOperationException)
                {
                    logger.LogWarning("LDA {What} failed: {Error}", what, ex.GetType().Name);
                    return (CongressSourceOutcome.Failed, null);
                }
            }
            return (CongressSourceOutcome.Ok, all);
        }

        public class PageJson<T>
        {
            [JsonPropertyName("next")] public string? Next { get; set; }
            [JsonPropertyName("results")] public List<T>? Results { get; set; }
        }

        public class ClientJson
        {
            [JsonPropertyName("id")] public int? Id { get; set; }
            [JsonPropertyName("name")] public string? Name { get; set; }
        }

        public class NamedJson
        {
            [JsonPropertyName("name")] public string? Name { get; set; }
        }

        public class FilingJson
        {
            [JsonPropertyName("filing_uuid")] public string? FilingUuid { get; set; }
            [JsonPropertyName("filing_type")] public string? FilingType { get; set; }
            [JsonPropertyName("filing_year")] public int? FilingYear { get; set; }
            [JsonPropertyName("filing_period")] public string? FilingPeriod { get; set; }
            [JsonPropertyName("filing_document_url")] public string? FilingDocumentUrl { get; set; }
            [JsonPropertyName("income")] public decimal? Income { get; set; }
            [JsonPropertyName("expenses")] public decimal? Expenses { get; set; }
            [JsonPropertyName("dt_posted")] public string? Posted { get; set; }
            [JsonPropertyName("client")] public ClientJson? Client { get; set; }
            [JsonPropertyName("registrant")] public NamedJson? Registrant { get; set; }
            [JsonPropertyName("lobbying_activities")] public List<ActivityJson>? Activities { get; set; }
        }

        public class ActivityJson
        {
            [JsonPropertyName("description")] public string? Description { get; set; }
        }
    }
}
