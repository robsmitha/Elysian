using System.Globalization;
using System.Text.Json;
using Elysian.Application.Interfaces;
using Elysian.Infrastructure.Settings;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Elysian.Infrastructure.Services
{
    /// <summary>
    /// <see cref="IMapPictures"/> with Geoapify: where the town is, then a picture around it. The key rides in
    /// these addresses, so the factory's own loggers must be dropped, and only the kind of a failure is logged.
    /// </summary>
    public sealed class GeoapifyMapPictures(HttpClient http, IOptionsMonitor<MapSettings> options, ILogger<GeoapifyMapPictures> logger) : IMapPictures
    {
        public const int MaxBytes = 4 * 1024 * 1024;

        // A Key Vault reference whose secret was never made arrives as its own text: that is no key either
        public bool Available => options.CurrentValue.GeoapifyKey is { } key && !string.IsNullOrWhiteSpace(key) && !key.StartsWith("@Microsoft.KeyVault", StringComparison.OrdinalIgnoreCase);

        public async Task<byte[]?> DrawAsync(string area, int width, int height, CancellationToken cancellationToken = default)
        {
            if (!Available)
            {
                return null;
            }
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limit.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(options.CurrentValue.TimeoutSeconds, 1, 30)));
            try
            {
                var key = Uri.EscapeDataString(options.CurrentValue.GeoapifyKey!);
                using var found = await http.GetAsync($"https://api.geoapify.com/v1/geocode/search?format=json&limit=1&filter=countrycode:us&text={Uri.EscapeDataString(area)}&apiKey={key}", limit.Token);
                if (!found.IsSuccessStatusCode || Where(await found.Content.ReadAsStringAsync(limit.Token)) is not { } at)
                {
                    logger.LogInformation("No map: the place wasn't found ({Status})", (int)found.StatusCode);
                    return null;
                }
                // Two decimals is about a kilometre: the middle of a town, never a house
                var centre = string.Create(CultureInfo.InvariantCulture, $"lonlat:{at.Lon:0.00},{at.Lat:0.00}");
                using var drawn = await http.GetAsync($"https://maps.geoapify.com/v1/staticmap?style=osm-bright&format=png&width={width}&height={height}&zoom=10.5&center={centre}&apiKey={key}",
                    HttpCompletionOption.ResponseHeadersRead, limit.Token);
                if (!drawn.IsSuccessStatusCode || drawn.Content.Headers.ContentLength > MaxBytes)
                {
                    logger.LogInformation("No map: it couldn't be drawn ({Status})", (int)drawn.StatusCode);
                    return null;
                }
                var bytes = await drawn.Content.ReadAsByteArrayAsync(limit.Token);
                return bytes.Length is > 0 and <= MaxBytes ? bytes : null;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or IOException)
            {
                logger.LogInformation("No map: the service gave no answer ({Kind})", ex.GetType().Name);
                return null;
            }
        }

        public static (double Lon, double Lat)? Where(string json)
        {
            try
            {
                using var document = JsonDocument.Parse(json);
                var first = document.RootElement.GetProperty("results").EnumerateArray().FirstOrDefault();
                return first.ValueKind == JsonValueKind.Object ? (first.GetProperty("lon").GetDouble(), first.GetProperty("lat").GetDouble()) : null;
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException or FormatException)
            {
                return null;
            }
        }
    }
}
