using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Text.Json;
using Elysian.Application.Interfaces;
using Elysian.Domain.Responses.Edgar;
using Elysian.Infrastructure.Settings;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Elysian.Infrastructure.Services.Edgar
{
    /// <summary>
    /// SEC EDGAR's ticker list, each company's filings and its reported figures. Logs which call and its status only: a company's id in a
    /// log would say what someone holds, and the User-Agent carries an email.
    /// </summary>
    public partial class EdgarClient(IHttpClientFactory httpClientFactory, IOptions<EdgarSettings> settings, ILogger<EdgarClient> logger) : IEdgarClient
    {
        public const string HttpClientName = "Edgar";

        /// <summary>The forms kept: current reports and their amendments</summary>
        public static readonly IReadOnlySet<string> CurrentReports = new HashSet<string>(StringComparer.Ordinal) { "8-K", "8-K/A" };

        private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = false };

        public async Task<EdgarResult<IReadOnlyList<EdgarCompany>>> GetTickersAsync(CancellationToken cancellationToken)
        {
            var (outcome, body) = await GetAsync<Dictionary<string, EdgarTickerRow>>("tickers", Url(settings.Value.FilesUrl, "files/company_tickers.json"),
                TimeSpan.FromSeconds(30), cancellationToken);
            if (outcome != EdgarOutcome.Ok) return new(outcome);
            return EdgarResult<IReadOnlyList<EdgarCompany>>.Ok([.. body!.Values
                .Where(r => r.Cik > 0 && !string.IsNullOrWhiteSpace(r.Ticker))
                .Select(r => new EdgarCompany(r.Cik, r.Ticker!.Trim().ToUpperInvariant()))]);
        }

        public async Task<EdgarResult<IReadOnlyList<EdgarFiling>>> GetCurrentReportsAsync(long cik, CancellationToken cancellationToken)
        {
            var (outcome, body) = await GetAsync<EdgarSubmissions>("submissions", Url(settings.Value.DataUrl, $"submissions/CIK{cik:D10}.json"),
                TimeSpan.FromSeconds(15), cancellationToken);
            if (outcome != EdgarOutcome.Ok) return new(outcome);

            var recent = body!.Filings?.Recent;
            var forms = recent?.Form ?? [];
            var filings = new List<EdgarFiling>();
            for (var i = 0; i < forms.Count; i++)
            {
                if (forms[i] is not { } form || !CurrentReports.Contains(form)) continue;
                var accession = At(recent!.AccessionNumber, i);
                var document = At(recent.PrimaryDocument, i);
                if (Date(At(recent.FilingDate, i)) is not DateOnly filed || accession == null || document == null) continue;
                var items = (At(recent.Items, i) ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .Select(ItemCode).OfType<string>().Distinct().ToList();
                filings.Add(new EdgarFiling(form, filed, Accepted(At(recent.AcceptanceDateTime, i)), items, accession, document));
            }
            return EdgarResult<IReadOnlyList<EdgarFiling>>.Ok([.. filings.OrderByDescending(f => f.FiledOn).ThenByDescending(f => f.AcceptedAt)]);
        }

        /// <summary>The forms a company's figures are read from: annual and quarterly reports, and their amendments</summary>
        public static readonly IReadOnlySet<string> PeriodicReports = new HashSet<string>(StringComparer.Ordinal) { "10-K", "10-K/A", "10-Q", "10-Q/A" };

        public async Task<EdgarResult<EdgarConcept>> GetConceptAsync(long cik, string taxonomy, string tag, CancellationToken cancellationToken)
        {
            if (!ConceptPart().IsMatch(taxonomy) || !ConceptPart().IsMatch(tag)) return new(EdgarOutcome.NotFound);
            var (outcome, body) = await GetAsync<EdgarConceptResponse>("concept", Url(settings.Value.DataUrl, $"api/xbrl/companyconcept/CIK{cik:D10}/{taxonomy}/{tag}.json"),
                TimeSpan.FromSeconds(15), cancellationToken);
            if (outcome != EdgarOutcome.Ok) return new(outcome);

            var facts = new List<ConceptFact>();
            foreach (var (unit, rows) in body!.Units ?? [])
            {
                foreach (var row in rows ?? [])
                {
                    if (row.Form is not { } form || !PeriodicReports.Contains(form) || row.Value is not decimal value || row.Accession is not { Length: > 0 } accession) continue;
                    if (Date(row.End) is not DateOnly end || Date(row.Filed) is not DateOnly filed) continue;
                    facts.Add(new ConceptFact(unit, Date(row.Start), end, value, accession, form, filed));
                }
            }
            return EdgarResult<EdgarConcept>.Ok(new EdgarConcept(body.EntityName?.Trim(), facts));
        }

        /// <summary>A taxonomy or tag as the SEC writes them: letters and digits, with a dash in "us-gaap"</summary>
        [System.Text.RegularExpressions.GeneratedRegex(@"^[A-Za-z][A-Za-z0-9\-]{1,150}$")]
        private static partial System.Text.RegularExpressions.Regex ConceptPart();

        /// <summary>"5.02" from "5.02" or "Item 5.02"; null for anything that isn't a code</summary>
        public static string? ItemCode(string raw)
        {
            var code = raw.StartsWith("Item ", StringComparison.OrdinalIgnoreCase) ? raw[5..].Trim() : raw;
            return code.Length is >= 3 and <= 5 && code.Count(c => c == '.') == 1 && code.All(c => char.IsAsciiDigit(c) || c == '.') ? code : null;
        }

        private static string? At(List<string?>? list, int i) => list != null && i < list.Count && !string.IsNullOrWhiteSpace(list[i]) ? list[i]!.Trim() : null;

        private static DateOnly? Date(string? value) =>
            DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day) ? day : null;

        private static DateTimeOffset? Accepted(string? value) =>
            DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at) ? at : null;

        private static Uri Url(string root, string path) => new(new Uri(root.EndsWith('/') ? root : root + "/"), path);

        private async Task<(EdgarOutcome Outcome, T? Body)> GetAsync<T>(string what, Uri url, TimeSpan timeout, CancellationToken cancellationToken)
            where T : class
        {
            var started = Stopwatch.GetTimestamp();
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limit.CancelAfter(timeout);
            try
            {
                using var response = await httpClientFactory.CreateClient(HttpClientName).GetAsync(url, HttpCompletionOption.ResponseHeadersRead, limit.Token);
                logger.LogInformation("EDGAR {What} answered {Status} in {Milliseconds} ms", what, (int)response.StatusCode,
                    (int)Stopwatch.GetElapsedTime(started).TotalMilliseconds);

                if (response.StatusCode == HttpStatusCode.TooManyRequests) return (EdgarOutcome.RateLimited, null);
                if (response.StatusCode == HttpStatusCode.Forbidden) return (EdgarOutcome.Refused, null);
                if (response.StatusCode == HttpStatusCode.NotFound) return (EdgarOutcome.NotFound, null);
                if (!response.IsSuccessStatusCode) return (EdgarOutcome.Failed, null);

                await using var stream = await response.Content.ReadAsStreamAsync(limit.Token);
                var body = await JsonSerializer.DeserializeAsync<T>(stream, Json, limit.Token);
                return body == null ? (EdgarOutcome.Failed, null) : (EdgarOutcome.Ok, body);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                logger.LogWarning("EDGAR {What} timed out after {Milliseconds} ms", what, (int)Stopwatch.GetElapsedTime(started).TotalMilliseconds);
                return (EdgarOutcome.Failed, null);
            }
            catch (EdgarRefusedException ex)
            {
                logger.LogError("EDGAR {What} wasn't called: {Reason}", what, ex.Message);
                return (EdgarOutcome.Refused, null);
            }
            catch (Exception ex) when (ex is HttpRequestException or JsonException or NotSupportedException or InvalidOperationException)
            {
                // The type only, never the message or the exception itself
                logger.LogWarning("EDGAR {What} failed: {Error}", what, ex.GetType().Name);
                return (EdgarOutcome.Failed, null);
            }
        }
    }
}
