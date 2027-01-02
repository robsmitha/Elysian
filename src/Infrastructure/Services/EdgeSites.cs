using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Elysian.Application.Features.Samples;
using Elysian.Application.Interfaces;
using Elysian.Domain.Data;
using Elysian.Domain.Platforms;
using Elysian.Infrastructure.Context;
using Elysian.Infrastructure.Settings;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Elysian.Infrastructure.Services
{
    /// <summary>
    /// The keys the edge store holds, and what is in them. The Worker that serves cloud sites reads exactly
    /// these, so a change here is a change there.
    /// </summary>
    public static class EdgeKeys
    {
        /// <summary>
        /// "host:{host}": which tenant an address belongs to and what to serve for it. JSON:
        /// <c>{ tenant, status, platform, template, templateVersion, contentVersion, primaryHost, modules }</c>.
        /// contentVersion is null until the site has published; primaryHost is where every other address
        /// redirects to. platform is the tenant's product line: each platform's Worker draws only its own
        /// sites, and an entry written before it was recorded has none. A site that shows samples also has <c>samples</c>: <c>{ specialty, slots, categories,
        /// sessions, starter }</c> (EdgeSamples). It is left out for every other site. A site's sandbox has
        /// <c>sandbox: true</c>, which is left out the same way.
        /// </summary>
        public static string Host(string host) => $"host:{host}";

        /// <summary>
        /// "content:{tenant}:{version}": one published version of a site's content, never changed once
        /// written. JSON: <c>{ tenant, version, template, templateVersion, content }</c>.
        /// </summary>
        public static string Content(string tenantIdentifier, int version) => $"content:{tenantIdentifier}:{version}";

        /// <summary>
        /// "gallery:{tenant}:{slug}": the head of one published or archived client gallery, which the Worker
        /// draws its cover screen from. JSON: <c>{ tenant, slug, galleryId, version, status, title, eventDate,
        /// expiresAt, language, requiresCode, cover, design, requiresEmail }</c> (ClientGalleryHeadModel). Never the access
        /// code or the download PIN.
        /// </summary>
        /// <summary>
        /// "blog:{tenant}:{version}": every published post of a site as it stood at one version of its
        /// content, which the Worker draws /blog and each post's page from. JSON: <c>{ posts: [ { slug, title,
        /// excerpt, publishedAt, cover, seoTitle, seoDescription, blocks } ] }</c> (PublishedBlog). Written
        /// only for a version whose content says there is a blog.
        /// </summary>
        public static string Blog(string tenantIdentifier, int version) => Blog(tenantIdentifier, version.ToString(CultureInfo.InvariantCulture));

        private static string Blog(string tenantIdentifier, string name) => $"blog:{tenantIdentifier}:{name}";

        /// <summary>
        /// What a site with samples shows before its first publish: the same two documents as a published
        /// version's, named by what they say instead of by a number. <c>samples.starter</c> in its host
        /// entries says which.
        /// </summary>
        public static (string Content, string Blog) Starter(string tenantIdentifier, string name) =>
            ($"content:{tenantIdentifier}:starter-{name}", Blog(tenantIdentifier, $"starter-{name}"));

        public static string Gallery(string tenantIdentifier, string slug) => $"gallery:{tenantIdentifier}:{slug}";

        /// <summary>
        /// "stays:{tenant}:{version}": every listed property of a stays site as it stood at one version of its
        /// content, which the Worker draws the list of properties and each property's page from. JSON:
        /// <c>{ properties: [ { slug, name, summary, description, type, guests, bedrooms, beds, bathrooms,
        /// amenities, rules, city, region, country, checkIn, checkOut, photos } ], amenities: [ { key, name,
        /// group } ] }</c> (PublishedStays). Written only for a version whose content says there are properties.
        /// </summary>
        public static string Stays(string tenantIdentifier, int version) => $"stays:{tenantIdentifier}:{version.ToString(CultureInfo.InvariantCulture)}";

        /// <summary>
        /// "business:{tenant}:{version}": every shown location of a local business as it stood at one version
        /// of its content, which the Worker draws its hours, addresses and locations pages from. JSON:
        /// <c>{ locations: [ { id, slug, name, line1, line2, city, region, postalCode, country, phone, email,
        /// timeZone, hours: [ { day, open, close } ], specialDays: [ { date, closed, windows, note } ],
        /// serviceArea, note } ] }</c> (PublishedBusiness). Written only for a version whose content says there
        /// are locations.
        /// </summary>
        public static string Business(string tenantIdentifier, int version) => $"business:{tenantIdentifier}:{version.ToString(CultureInfo.InvariantCulture)}";

        /// <summary>
        /// "catalog:{tenant}:{version}": a shop's headings and a card for every item on the site, as they stood
        /// at one version of its content. JSON: <c>{ currency, categories: [ { id, slug, name, description } ],
        /// items: [ { id, slug, name, summary, category, fromCents, varies, soldOut, kind, photo, rev } ] }</c>
        /// (PublishedCatalog). Written only for a version whose content says there are items.
        /// </summary>
        public static string Catalog(string tenantIdentifier, int version) => $"catalog:{tenantIdentifier}:{version.ToString(CultureInfo.InvariantCulture)}";

        /// <summary>
        /// "item:{tenant}:{item id}:{rev}": one item's own page (PublishedShopItem), under the mark its card in
        /// the catalogue names. Never changed once written.
        /// </summary>
        public static string ShopItem(string tenantIdentifier, Guid itemId, string rev) => $"item:{tenantIdentifier}:{itemId:N}:{rev}";

        /// <summary>
        /// "extras:{tenant}": for a site with its own code, what its own Worker draws besides the site's
        /// pages. Written over each time it changes. JSON: <c>{ tenant, version, features: { clients, blog,
        /// mailingList }, signup: { heading, text } | null, testimonials: [ { quote, name, detail, photo } ],
        /// posts: [ { slug, title, excerpt, publishedAt, cover } ] }</c> (SiteExtrasHead). <c>features</c>
        /// says what the site has switched on right now and nothing else about it.
        /// </summary>
        public static string Extras(string tenantIdentifier) => $"extras:{tenantIdentifier}";

        /// <summary>
        /// "extras:{tenant}:blog:{version}": every published post in full, as it stood at one version of
        /// the extras (PublishedBlog, the same shape as <see cref="Blog"/>). Written once, before the
        /// document that names the version, and only when there are posts.
        /// </summary>
        public static string ExtrasBlog(string tenantIdentifier, int version) => $"extras:{tenantIdentifier}:blog:{version}";

        /// <summary>
        /// "gallery-folder:{tenant}:{slug}": one shared folder of client galleries, which the Worker draws the
        /// folder's page from. JSON: <c>{ tenant, slug, folderId, version, name, galleries: [ { slug, title,
        /// eventDate, expiresAt, cover } ] }</c> (ClientGalleryFolderDocumentModel), built from the galleries'
        /// own heads, published ones only. Written only while the folder is shared.
        /// </summary>
        public static string GalleryFolder(string tenantIdentifier, string slug) => $"gallery-folder:{tenantIdentifier}:{slug}";
    }

    /// <summary>
    /// Published site content and the host map, written to the edge store. Order matters to visitors: a
    /// version is written before anything points at it, and an address is removed from the edge before its
    /// record is.
    /// </summary>
    public class EdgeSites(IEdgeConfigStore store, PlatformContext platform, ILogger<EdgeSites> logger) : ISiteContentEdge, IEdgeHostMap, ISampleContentEdge
    {
        private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

        public async Task WriteVersionAsync(string tenantIdentifier, int version, string templateKey, int templateVersion, string json,
            CancellationToken cancellationToken) =>
            await store.PutAsync(EdgeKeys.Content(tenantIdentifier, version), Document(tenantIdentifier, version, templateKey, templateVersion, json), cancellationToken);

        private static string Document(string tenantIdentifier, int version, string templateKey, int templateVersion, string json)
        {
            using var content = JsonDocument.Parse(json);
            return JsonSerializer.Serialize(new
            {
                tenant = tenantIdentifier,
                version,
                template = templateKey,
                templateVersion,
                content = content.RootElement,
            }, JsonOptions);
        }

        public async Task WriteStarterAsync(string tenantIdentifier, string name, string templateKey, int templateVersion, string json, string? blogJson,
            CancellationToken cancellationToken)
        {
            if (!store.IsConfigured)
            {
                return;
            }
            var keys = EdgeKeys.Starter(tenantIdentifier, name);
            if (blogJson != null)
            {
                await store.PutAsync(keys.Blog, blogJson, cancellationToken);
            }
            await store.PutAsync(keys.Content, Document(tenantIdentifier, 0, templateKey, templateVersion, json), cancellationToken);
        }

        public async Task RemoveStarterAsync(string tenantIdentifier, string name, CancellationToken cancellationToken)
        {
            if (!store.IsConfigured)
            {
                return;
            }
            var keys = EdgeKeys.Starter(tenantIdentifier, name);
            await store.DeleteAsync(keys.Content, cancellationToken);
            await store.DeleteAsync(keys.Blog, cancellationToken);
        }

        public Task WriteBlogAsync(string tenantIdentifier, int version, string json, CancellationToken cancellationToken) =>
            store.PutAsync(EdgeKeys.Blog(tenantIdentifier, version), json, cancellationToken);

        public Task WriteStaysAsync(string tenantIdentifier, int version, string json, CancellationToken cancellationToken) =>
            store.PutAsync(EdgeKeys.Stays(tenantIdentifier, version), json, cancellationToken);

        public Task WriteBusinessAsync(string tenantIdentifier, int version, string json, CancellationToken cancellationToken) =>
            store.PutAsync(EdgeKeys.Business(tenantIdentifier, version), json, cancellationToken);

        public Task WriteCatalogAsync(string tenantIdentifier, int version, string json, CancellationToken cancellationToken) =>
            store.PutAsync(EdgeKeys.Catalog(tenantIdentifier, version), json, cancellationToken);

        public Task WriteShopItemAsync(string tenantIdentifier, Guid itemId, string rev, string json, CancellationToken cancellationToken) =>
            store.PutAsync(EdgeKeys.ShopItem(tenantIdentifier, itemId, rev), json, cancellationToken);

        public Task WriteShopItemsAsync(string tenantIdentifier, IReadOnlyList<(Guid Id, string Rev, string Json)> items, CancellationToken cancellationToken) =>
            store.PutManyAsync([.. items.Select(i => KeyValuePair.Create(EdgeKeys.ShopItem(tenantIdentifier, i.Id, i.Rev), i.Json))], cancellationToken);

        public async Task WriteExtrasAsync(string tenantIdentifier, int version, string headJson, string? blogJson, CancellationToken cancellationToken)
        {
            if (blogJson != null)
            {
                await store.PutAsync(EdgeKeys.ExtrasBlog(tenantIdentifier, version), blogJson, cancellationToken);
            }
            await store.PutAsync(EdgeKeys.Extras(tenantIdentifier), headJson, cancellationToken);
        }

        public Task PointToVersionAsync(string tenantIdentifier, int version, CancellationToken cancellationToken) =>
            WriteHostsAsync(tenantIdentifier, version, required: true, cancellationToken);

        public async Task SyncAsync(string tenantIdentifier, CancellationToken cancellationToken)
        {
            await WriteHostsAsync(tenantIdentifier, contentVersion: null, required: false, cancellationToken);

            // A site's sandbox has its status and its add-ons, so what was just told about the one is told about
            // the other. One that is being copied has no address yet, and is told when it is done.
            var sandbox = await platform.Tenants.AsNoTracking()
                .Where(t => t.SandboxOf != null && t.SandboxState == SandboxStates.Ready && platform.Tenants.Any(s => s.Id == t.SandboxOf && s.Identifier == tenantIdentifier))
                .Select(t => t.Identifier).FirstOrDefaultAsync(cancellationToken);
            if (sandbox != null)
            {
                await WriteHostsAsync(sandbox, contentVersion: null, required: false, cancellationToken);
            }
        }

        public async Task RemoveAsync(string host, CancellationToken cancellationToken)
        {
            if (!store.IsConfigured)
            {
                return;
            }
            await store.DeleteAsync(EdgeKeys.Host(host), cancellationToken);
        }

        /// <param name="contentVersion">The version to point at, or null to use the one recorded on the tenant</param>
        /// <param name="required">A publish must reach the edge; keeping the map in step after another change only needs to when there is an edge</param>
        private async Task WriteHostsAsync(string tenantIdentifier, int? contentVersion, bool required, CancellationToken cancellationToken)
        {
            var tenant = await platform.Tenants.AsNoTracking().FirstOrDefaultAsync(t => t.Identifier == tenantIdentifier, cancellationToken)
                ?? throw new InvalidOperationException($"There is no site named {tenantIdentifier}.");

            if (!required && (!store.IsConfigured || tenant.Runtime != RuntimeNames.Cloud))
            {
                return;
            }

            var domains = await platform.TenantDomains.AsNoTracking()
                .Where(d => d.TenantId == tenant.Id)
                .ToListAsync(cancellationToken);

            if (domains.Count == 0)
            {
                // Nothing to point: the content is at the edge and is served as soon as the site has an address
                logger.LogWarning("{Tenant} has no addresses, so nothing at the edge points at its content yet", tenantIdentifier);
                return;
            }

            var primaryHost = domains.FirstOrDefault(d => d.IsPrimary)?.Host ?? domains.OrderBy(d => d.Host, StringComparer.Ordinal).First().Host;

            // What the site may show: a page that belongs to a module is only drawn for a site that has it
            var modules = (await platform.TenantModules.AsNoTracking()
                    .Where(m => m.TenantId == tenant.Id && m.Status != TenantModuleStatus.Suspended)
                    .Select(m => m.ModuleKey)
                    .ToListAsync(cancellationToken))
                .Order(StringComparer.Ordinal)
                .ToList();
            var fields = JsonSerializer.SerializeToNode(new
            {
                tenant = tenant.Identifier,
                status = tenant.Status ?? TenantStatusNames.Active,
                platform = tenant.Platform,
                template = tenant.TemplateKey,
                templateVersion = tenant.TemplateVersion,
                contentVersion = contentVersion ?? tenant.ContentVersion,
                primaryHost,
                modules,
            }, JsonOptions)!.AsObject();
            if (tenant.Platform == null)
            {
                // A tenant from before platforms were recorded says nothing, and is taken for a photography site
                fields.Remove("platform");
            }
            if (SiteSandboxes.IsSandbox(tenant))
            {
                // Its pages say so, and are kept out of search engines. Left out for every real site.
                fields["sandbox"] = true;
            }
            if (TenantSamples.Read(tenant.Samples).Edge is { } samples)
            {
                fields["samples"] = JsonSerializer.SerializeToNode(samples, JsonOptions);
            }
            var entry = fields.ToJsonString(JsonOptions);

            // The primary address last: if a write fails partway, the address visitors are sent to still
            // shows the previous version, never a mix
            foreach (var domain in domains.OrderBy(d => d.IsPrimary).ThenBy(d => d.Host, StringComparer.Ordinal))
            {
                await store.PutAsync(EdgeKeys.Host(domain.Host), entry, cancellationToken);
            }
        }
    }

    /// <summary>
    /// The edge store as a Cloudflare Workers KV namespace, written through Cloudflare's API:
    /// PUT and DELETE /accounts/{account}/storage/kv/namespaces/{namespace}/values/{key}, and PUT …/bulk for several.
    /// </summary>
    public class CloudflareKvEdgeStore(HttpClient httpClient, IOptions<EdgeStoreSettings> options, ILogger<CloudflareKvEdgeStore> logger)
        : IEdgeConfigStore
    {
        private const int MaxAttempts = 3;
        private const int MaxKeyBytes = 512;

        /// <summary>The most sent in one request. Cloudflare takes 10,000 keys and 100 MB; this stays far under both.</summary>
        private const int MaxTogether = 500;
        private const int MaxTogetherChars = 10_000_000;

        private readonly EdgeStoreSettings settings = options.Value;

        public bool IsConfigured => settings.IsConfigured;

        public Task PutAsync(string key, string json, CancellationToken cancellationToken) =>
            SendAsync(HttpMethod.Put, key, json, cancellationToken);

        public Task DeleteAsync(string key, CancellationToken cancellationToken) =>
            SendAsync(HttpMethod.Delete, key, null, cancellationToken);

        public async Task PutManyAsync(IReadOnlyList<KeyValuePair<string, string>> entries, CancellationToken cancellationToken)
        {
            if (entries.Count == 1)
            {
                await PutAsync(entries[0].Key, entries[0].Value, cancellationToken);
                return;
            }
            var together = new List<KeyValuePair<string, string>>();
            var chars = 0;
            foreach (var entry in entries)
            {
                if (together.Count == MaxTogether || (together.Count > 0 && chars + entry.Value.Length > MaxTogetherChars))
                {
                    await PutTogetherAsync(together, cancellationToken);
                    together = [];
                    chars = 0;
                }
                together.Add(entry);
                chars += entry.Value.Length;
            }
            if (together.Count > 0)
            {
                await PutTogetherAsync(together, cancellationToken);
            }
        }

        private async Task PutTogetherAsync(IReadOnlyList<KeyValuePair<string, string>> entries, CancellationToken cancellationToken)
        {
            foreach (var (key, _) in entries)
            {
                Check(key);
            }
            // Cloudflare can take a request and still leave some of its keys out, and names them: those go again
            var left = entries;
            for (var attempt = 1; ; attempt++)
            {
                var sent = left;
                IReadOnlyList<string> refused = [];
                await SendAsync(HttpMethod.Put, "bulk", $"{sent.Count} keys", () => JsonContent.Create(sent.Select(e => new { key = e.Key, value = e.Value })),
                    async response => refused = await RefusedAsync(response, cancellationToken), cancellationToken);
                if (refused.Count == 0)
                {
                    return;
                }
                logger.LogWarning("Edge store: {Refused} of {Sent} keys weren't written at attempt {Attempt}", refused.Count, sent.Count, attempt);
                if (attempt >= MaxAttempts)
                {
                    throw new InvalidOperationException("The edge store refused some of the changes.");
                }
                var again = refused.ToHashSet(StringComparer.Ordinal);
                left = [.. sent.Where(e => again.Contains(e.Key))];
                if (left.Count == 0)
                {
                    // It named something that wasn't sent: nothing to go by, so all of them
                    left = sent;
                }
                await Task.Delay(TimeSpan.FromMilliseconds(300 * attempt), cancellationToken);
            }
        }

        private static async Task<IReadOnlyList<string>> RefusedAsync(HttpResponseMessage response, CancellationToken cancellationToken)
        {
            try
            {
                using var answer = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(cancellationToken), cancellationToken: cancellationToken);
                return answer.RootElement.ValueKind == JsonValueKind.Object && answer.RootElement.TryGetProperty("result", out var result)
                    && result.ValueKind == JsonValueKind.Object && result.TryGetProperty("unsuccessful_keys", out var keys) && keys.ValueKind == JsonValueKind.Array
                    ? [.. keys.EnumerateArray().Where(k => k.ValueKind == JsonValueKind.String).Select(k => k.GetString()!)]
                    : [];
            }
            catch (JsonException)
            {
                // It said yes, and nothing that can be read about any key it left out
                return [];
            }
        }

        private void Check(string key)
        {
            if (!IsConfigured)
            {
                throw new InvalidOperationException(
                    $"{EdgeStoreSettings.SectionName}:AccountId, NamespaceId and ApiToken are not all configured, so nothing can be written to the edge.");
            }
            if (Encoding.UTF8.GetByteCount(key) > MaxKeyBytes || key.Any(c => char.IsWhiteSpace(c) || char.IsControl(c)))
            {
                throw new InvalidOperationException("That is not a key the edge store can hold.");
            }
        }

        private Task SendAsync(HttpMethod method, string key, string? value, CancellationToken cancellationToken)
        {
            Check(key);
            return SendAsync(method, $"values/{Uri.EscapeDataString(key)}", key,
                value == null ? null : () => new StringContent(value, Encoding.UTF8, "application/octet-stream"), null, cancellationToken);
        }

        /// <param name="what">What is being written, for the log</param>
        /// <param name="content">Made again for each attempt</param>
        /// <param name="read">Reads the answer of the attempt that was taken</param>
        private async Task SendAsync(HttpMethod method, string end, string what, Func<HttpContent>? content, Func<HttpResponseMessage, Task>? read, CancellationToken cancellationToken)
        {
            var path = $"accounts/{Uri.EscapeDataString(settings.AccountId!)}/storage/kv/namespaces/{Uri.EscapeDataString(settings.NamespaceId!)}/{end}";

            for (var attempt = 1; ; attempt++)
            {
                using var request = new HttpRequestMessage(method, path);
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", settings.ApiToken);
                request.Content = content?.Invoke();

                HttpStatusCode? status = null;
                try
                {
                    using var response = await httpClient.SendAsync(request, cancellationToken);
                    status = response.StatusCode;

                    // A key that was never there is as gone as one just removed
                    if (response.IsSuccessStatusCode || (method == HttpMethod.Delete && status == HttpStatusCode.NotFound))
                    {
                        if (read != null)
                        {
                            await read(response);
                        }
                        return;
                    }
                }
                catch (HttpRequestException ex)
                {
                    logger.LogWarning(ex, "Edge store {Method} {What}: attempt {Attempt} could not reach Cloudflare", method, what, attempt);
                }

                // Worth another try only when the fault may pass: no answer, too many requests, or Cloudflare's own error
                var retry = status is null or HttpStatusCode.TooManyRequests || (int?)status >= 500;
                if (!retry || attempt >= MaxAttempts)
                {
                    // The response body is left out on purpose: it is of no use to an owner, and nothing
                    // from the request, the token least of all, belongs in an error
                    throw new InvalidOperationException(status == null
                        ? "The edge store could not be reached."
                        : $"The edge store refused the change (HTTP {(int)status}).");
                }

                await Task.Delay(TimeSpan.FromMilliseconds(300 * attempt), cancellationToken);
            }
        }
    }
}
