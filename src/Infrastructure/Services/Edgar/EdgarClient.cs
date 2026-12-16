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
            var result = await GetFilingsAsync(cik, CurrentReports, cancellationToken);
            return result.Outcome == EdgarOutcome.Ok ? EdgarResult<IReadOnlyList<EdgarFiling>>.Ok(result.Value!.Filings) : new(result.Outcome);
        }

        public async Task<EdgarResult<EdgarFilingList>> GetFilingsAsync(long cik, IReadOnlySet<string> forms, CancellationToken cancellationToken)
        {
            var (outcome, body) = await GetAsync<EdgarSubmissions>("submissions", Url(settings.Value.DataUrl, $"submissions/CIK{cik:D10}.json"),
                TimeSpan.FromSeconds(15), cancellationToken);
            if (outcome != EdgarOutcome.Ok) return new(outcome);

            var recent = body!.Filings?.Recent;
            var all = recent?.Form ?? [];
            var filings = new List<EdgarFiling>();
            for (var i = 0; i < all.Count; i++)
            {
                if (all[i] is not { } form || !forms.Contains(form)) continue;
                var accession = At(recent!.AccessionNumber, i);
                var document = At(recent.PrimaryDocument, i);
                if (Date(At(recent.FilingDate, i)) is not DateOnly filed || accession == null || document == null) continue;
                var items = (At(recent.Items, i) ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .Select(ItemCode).OfType<string>().Distinct().ToList();
                filings.Add(new EdgarFiling(form, filed, Accepted(At(recent.AcceptanceDateTime, i)), items, accession, document, Date(At(recent.ReportDate, i))));
            }
            var name = body.Name?.Trim();
            return EdgarResult<EdgarFilingList>.Ok(new EdgarFilingList(name is { Length: > 0 and <= 200 } ? name : null,
                [.. filings.OrderByDescending(f => f.FiledOn).ThenByDescending(f => f.AcceptedAt)]));
        }

        public async Task<EdgarResult<IReadOnlyList<string>>> GetFilingIndexAsync(long cik, string accession, CancellationToken cancellationToken)
        {
            if (Folder(accession) is not { } folder) return new(EdgarOutcome.NotFound);
            var (outcome, body) = await GetAsync<EdgarFilingIndex>("index", Url(settings.Value.FilesUrl, $"Archives/edgar/data/{cik.ToString(CultureInfo.InvariantCulture)}/{folder}/index.json"),
                TimeSpan.FromSeconds(10), cancellationToken);
            if (outcome != EdgarOutcome.Ok) return new(outcome);
            return EdgarResult<IReadOnlyList<string>>.Ok([.. (body!.Directory?.Item ?? []).Select(i => i?.Name?.Trim()).OfType<string>().Where(IsDocumentName)]);
        }

        public async Task<EdgarResult<EdgarDocument>> GetDocumentAsync(long cik, string accession, string document, CancellationToken cancellationToken)
        {
            if (Folder(accession) is not { } folder || !IsDocumentName(document)) return new(EdgarOutcome.NotFound);
            var url = Url(settings.Value.FilesUrl, $"Archives/edgar/data/{cik.ToString(CultureInfo.InvariantCulture)}/{folder}/{document}");
            var started = Stopwatch.GetTimestamp();
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limit.CancelAfter(TimeSpan.FromSeconds(30));
            try
            {
                using var response = await httpClientFactory.CreateClient(HttpClientName).GetAsync(url, HttpCompletionOption.ResponseHeadersRead, limit.Token);
                if (!response.IsSuccessStatusCode)
                {
                    logger.LogInformation("EDGAR document answered {Status} in {Milliseconds} ms", (int)response.StatusCode, (int)Stopwatch.GetElapsedTime(started).TotalMilliseconds);
                    return new(response.StatusCode switch
                    {
                        HttpStatusCode.TooManyRequests => EdgarOutcome.RateLimited,
                        HttpStatusCode.Forbidden => EdgarOutcome.Refused,
                        HttpStatusCode.NotFound => EdgarOutcome.NotFound,
                        _ => EdgarOutcome.Failed,
                    });
                }
                await using var stream = await response.Content.ReadAsStreamAsync(limit.Token);
                var (bytes, cut) = await ReadUpToAsync(stream, IEdgarClient.MaxDocumentBytes, limit.Token);
                logger.LogInformation("EDGAR document answered {Status} in {Milliseconds} ms, {Kilobytes} KB{Cut}", (int)response.StatusCode,
                    (int)Stopwatch.GetElapsedTime(started).TotalMilliseconds, bytes.Length / 1024, cut ? ", cut" : "");
                return EdgarResult<EdgarDocument>.Ok(new EdgarDocument(Decode(bytes), cut));
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                logger.LogWarning("EDGAR document timed out after {Milliseconds} ms", (int)Stopwatch.GetElapsedTime(started).TotalMilliseconds);
                return new(EdgarOutcome.Failed);
            }
            catch (EdgarRefusedException ex)
            {
                logger.LogError("EDGAR document wasn't called: {Reason}", ex.Message);
                return new(EdgarOutcome.Refused);
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidOperationException)
            {
                logger.LogWarning("EDGAR document failed: {Error}", ex.GetType().Name);
                return new(EdgarOutcome.Failed);
            }
        }

        /// <summary>An accession number's folder: its 18 digits without dashes; null for anything else</summary>
        public static string? Folder(string accession)
        {
            var folder = accession.Replace("-", "");
            return folder.Length == 18 && folder.All(char.IsAsciiDigit) ? folder : null;
        }

        /// <summary>A file name as EDGAR writes them: letters, digits, dots, dashes and underscores, no path</summary>
        public static bool IsDocumentName(string? name) =>
            name is { Length: > 0 and <= 120 } && name[0] != '.' && name.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_');

        private static async Task<(byte[] Bytes, bool Cut)> ReadUpToAsync(Stream stream, int most, CancellationToken cancellationToken)
        {
            using var buffer = new MemoryStream();
            var chunk = new byte[81920];
            while (buffer.Length <= most)
            {
                var read = await stream.ReadAsync(chunk, cancellationToken);
                if (read == 0) return (buffer.ToArray(), false);
                buffer.Write(chunk, 0, read);
            }
            var all = buffer.ToArray();
            return (all[..Utf8Boundary(all, most)], true);
        }

        /// <summary>Where to cut at or before <paramref name="end"/> without splitting a UTF-8 character</summary>
        public static int Utf8Boundary(byte[] bytes, int end)
        {
            var k = end - 1;
            var back = 0;
            while (k >= 0 && back < 3 && (bytes[k] & 0xC0) == 0x80)
            {
                k--;
                back++;
            }
            if (k < 0 || bytes[k] < 0xC0) return end;
            var length = bytes[k] >= 0xF0 ? 4 : bytes[k] >= 0xE0 ? 3 : 2;
            return end - k < length ? k : end;
        }

        /// <summary>
        /// UTF-8 when it is; otherwise Windows-1252, as older filings are, with its curly quotes and dashes kept (Latin-1
        /// would turn them into control characters)
        /// </summary>
        public static string Decode(byte[] bytes)
        {
            try
            {
                return new System.Text.UTF8Encoding(false, true).GetString(bytes);
            }
            catch (System.Text.DecoderFallbackException)
            {
                var chars = System.Text.Encoding.Latin1.GetString(bytes).ToCharArray();
                for (var i = 0; i < chars.Length; i++)
                {
                    chars[i] = chars[i] switch
                    {
                        '\u0091' => '‘',
                        '\u0092' => '’',
                        '\u0093' => '“',
                        '\u0094' => '”',
                        '\u0095' => '•',
                        '\u0096' => '–',
                        '\u0097' => '—',
                        '\u0085' => '…',
                        '\u0080' => '€',
                        var c when c is >= '\u0080' and <= '\u009f' => ' ',
                        var c => c,
                    };
                }
                return new string(chars);
            }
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
