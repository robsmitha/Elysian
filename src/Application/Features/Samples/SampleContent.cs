using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Elysian.Application.Features.Photos.Models;
using Elysian.Application.Features.RichText;
using Elysian.Application.Features.SiteContent;
using Elysian.Application.Interfaces;
using Elysian.Domain.Data;
using Elysian.Domain.Platforms;
using Elysian.Infrastructure.Context;
using Microsoft.EntityFrameworkCore;

namespace Elysian.Application.Features.Samples
{
    // Sample content: what a new site is filled with so its owner sees a finished site and only has to put their
    // own work in (docs/plans/sample-content.md in the host's repo). The words, prices and photos are files the
    // host is built with, never code, and the same files draw a template with no site behind it.

    /// <summary>One piece of a sample post: exactly one of these is set</summary>
    public sealed record SamplePostBlock(string? P = null, string? H = null, IReadOnlyList<string>? List = null, string? Quote = null);

    public sealed record SamplePost(string Slug, string Title, string Excerpt, string Cover, IReadOnlyList<SamplePostBlock> Body);

    /// <param name="From">The price is where it starts, not what it always is</param>
    public sealed record SampleSession(string Slug, string Name, string Description, int Minutes, decimal Price, string Collection,
        IReadOnlyList<string> Features, string Category, string Cover, bool From = false);

    public sealed record SampleTestimonial(string Quote, string Name);

    /// <param name="Text">Wording by field key. A list is choices: the first that asks for nothing unknown is used.</param>
    public sealed record SampleSpecialtyContent(IReadOnlyDictionary<string, JsonElement> Text, IReadOnlyList<SampleSession> Sessions,
        IReadOnlyList<SampleTestimonial> Testimonials, IReadOnlyList<SamplePost> Posts);

    /// <summary>samples/content.json</summary>
    /// <param name="Properties">A stays set's made-up places to stay. A photographer's set has none.</param>
    /// <param name="Locations">A shop set's made-up locations: where the sample business is and when it is open</param>
    /// <param name="Items">A shop set's made-up things for sale</param>
    public sealed record SampleContentFile(IReadOnlyDictionary<string, JsonElement> Text, string TestimonialDetail, IReadOnlyList<SamplePost> Posts,
        IReadOnlyDictionary<string, SampleSpecialtyContent> Specialties, IReadOnlyList<SamplePlace>? Properties = null,
        IReadOnlyList<SamplePlace>? Locations = null, IReadOnlyList<SamplePlace>? Items = null);

    /// <summary>
    /// One made-up place to stay of a stays set: as much of it as is needed here, which is what to call it.
    /// The rest of the file's entry (its rooms, prices and photos) is the edge's to draw from the same file.
    /// </summary>
    public sealed record SamplePlace(string Slug, string Name);

    /// <param name="Name">As an owner reads it: "Weddings and couples"</param>
    /// <param name="Categories">The kinds of work a new site of this specialty shows, in order</param>
    public sealed record SampleSpecialty(string Name, IReadOnlyList<string> Categories);

    /// <summary>One photo of samples/photos.json. Only whole photos are of use here: a session's cover is one.</summary>
    public sealed record SamplePhoto(int Version, int Width, int Height, string Alt, IReadOnlyList<int>? Full = null, string? Placeholder = null);

    /// <summary>What is known of who a site is for. What isn't is left out, and no wording asks for it.</summary>
    public sealed record SamplePerson(string? FirstName = null, string? BusinessName = null, string? City = null);

    /// <summary>The sample content and photos this host was built with. Empty on a host that was given none.</summary>
    public sealed partial class SampleContentCatalog
    {
        public static readonly SampleContentCatalog Empty = new(null, new Dictionary<string, SampleSpecialty>(), string.Empty, new Dictionary<string, SamplePhoto>());

        private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

        private sealed record SpecialtiesFile(string Default, Dictionary<string, SampleSpecialty> Specialties);
        private sealed record PhotosFile(Dictionary<string, SamplePhoto> Photos);

        private readonly SampleContentFile? content;

        /// <summary>The sets other platforms' sites are filled from, by platform</summary>
        private IReadOnlyDictionary<string, SampleContentCatalog> others = new Dictionary<string, SampleContentCatalog>();

        private SampleContentCatalog(SampleContentFile? content, IReadOnlyDictionary<string, SampleSpecialty> specialties, string defaultSpecialty,
            IReadOnlyDictionary<string, SamplePhoto> photos)
        {
            this.content = content;
            Specialties = specialties;
            DefaultSpecialty = defaultSpecialty;
            Photos = photos;
        }

        /// <summary>Kinds of work to choose from, in the order to show them</summary>
        public IReadOnlyDictionary<string, SampleSpecialty> Specialties { get; }
        public string DefaultSpecialty { get; }
        public IReadOnlyDictionary<string, SamplePhoto> Photos { get; }
        public bool HasContent => content != null;
        public string TestimonialDetail => content!.TestimonialDetail;

        /// <summary>The made-up places a site of this set shows while it lists none of its own. Empty for a photographer's set.</summary>
        public IReadOnlyList<SamplePlace> Places => content?.Properties ?? content?.Locations ?? [];

        /// <summary>The made-up things for sale a shop of this set shows while it sells none of its own. Empty for every other set.</summary>
        public IReadOnlyList<SamplePlace> Items => content?.Items ?? [];

        /// <summary>This catalog, with the sites of another platform filled from a set of their own</summary>
        public SampleContentCatalog With(string platform, SampleContentCatalog set) =>
            new(content, Specialties, DefaultSpecialty, Photos) { others = new Dictionary<string, SampleContentCatalog>(others) { [platform.ToLowerInvariant()] = set } };

        /// <summary>
        /// What a site of a platform is filled from: this for a photographer's, which is also what a tenant
        /// from before platforms were recorded is, and for any other platform the set it was given. A
        /// platform given none gets nothing: a stays site is never filled with weddings.
        /// </summary>
        public SampleContentCatalog Of(string? platform) =>
            platform == null || string.Equals(platform, PlatformNames.Photography, StringComparison.OrdinalIgnoreCase) ? this
                : others.GetValueOrDefault(platform.ToLowerInvariant()) ?? Empty;

        /// <summary>Reads the three files and checks they hold together, so a mistake stops the host from starting and not a sign-up</summary>
        /// <exception cref="InvalidOperationException">With what is wrong</exception>
        public static SampleContentCatalog FromJson(string contentJson, string specialtiesJson, string photosJson)
        {
            var content = Read<SampleContentFile>(contentJson, "content");
            var specialties = Read<SpecialtiesFile>(specialtiesJson, "specialties");
            var photos = Read<PhotosFile>(photosJson, "photos");
            if (!specialties.Specialties.ContainsKey(specialties.Default) || specialties.Specialties.Keys.Any(key => !content.Specialties.ContainsKey(key)))
            {
                throw new InvalidOperationException("The sample content: every specialty needs its own content, and the default must be one of them.");
            }
            foreach (var post in content.Posts.Concat(content.Specialties.Values.SelectMany(s => s.Posts)))
            {
                if (RichText.RichText.Parse(JsonSerializer.SerializeToElement(Document(post)), RichTextPreset.Blog, Blog.Posts.BodyOptions) is { Ok: false } parsed)
                {
                    throw new InvalidOperationException($"The sample post {post.Slug}: {parsed.Problems[0]}");
                }
            }
            return new SampleContentCatalog(content, specialties.Specialties, specialties.Default, photos.Photos);
        }

        /// <summary>
        /// Reads a stays set: the same three files, where the content is wording and made-up places and
        /// nothing else, and there is one kind of site to choose (templates/stays/shared/samples in the host).
        /// </summary>
        /// <exception cref="InvalidOperationException">With what is wrong</exception>
        public static SampleContentCatalog FromPlacesJson(string contentJson, string specialtiesJson, string photosJson)
        {
            var content = Read<SampleContentFile>(contentJson, "content");
            var specialties = Read<SpecialtiesFile>(specialtiesJson, "specialties");
            var photos = Read<PhotosFile>(photosJson, "photos");
            if (specialties.Specialties is not { Count: 1 } || !specialties.Specialties.ContainsKey(specialties.Default ?? string.Empty))
            {
                throw new InvalidOperationException("The sample places: there is one kind of site to choose, and it is the default.");
            }
            if (content.Text == null || content.Properties is not { Count: > 0 } places
                || places.Any(p => !Stays.StayProperties.IsSlug(p.Slug) || string.IsNullOrWhiteSpace(p.Name) || p.Name.Length > StayProperty.MaxNameLength)
                || places.Select(p => p.Slug).Distinct(StringComparer.Ordinal).Count() != places.Count)
            {
                throw new InvalidOperationException("The sample places: each needs a name and an address of its own, and there must be wording.");
            }
            // Nothing but wording and places: every other part is there and empty, so the rest of this reads it as it does a photographer's
            var none = new SampleSpecialtyContent(new Dictionary<string, JsonElement>(), [], [], []);
            return new SampleContentCatalog(new SampleContentFile(content.Text, string.Empty, [], specialties.Specialties.ToDictionary(s => s.Key, _ => none), places),
                specialties.Specialties, specialties.Default!, photos.Photos ?? []);
        }

        /// <summary>
        /// Reads a shop set: the same three files, where the content is wording, a made-up location and made-up
        /// things for sale, and there is one kind of business to choose (templates/shop/shared/samples in the host).
        /// </summary>
        /// <exception cref="InvalidOperationException">With what is wrong</exception>
        public static SampleContentCatalog FromShopJson(string contentJson, string specialtiesJson, string photosJson)
        {
            var content = Read<SampleContentFile>(contentJson, "content");
            var specialties = Read<SpecialtiesFile>(specialtiesJson, "specialties");
            var photos = Read<PhotosFile>(photosJson, "photos");
            if (specialties.Specialties is not { Count: 1 } || !specialties.Specialties.ContainsKey(specialties.Default ?? string.Empty))
            {
                throw new InvalidOperationException("The sample shop: there is one kind of business to choose, and it is the default.");
            }
            static bool Named(IReadOnlyList<SamplePlace>? list, int max) => list != null
                && list.All(p => Business.BusinessLocations.IsSlug(p.Slug) && !string.IsNullOrWhiteSpace(p.Name) && p.Name.Length <= max)
                && list.Select(p => p.Slug).Distinct(StringComparer.Ordinal).Count() == list.Count;
            if (content.Text == null || content.Locations is not { Count: > 0 } locations || !Named(locations, BusinessLocation.MaxNameLength)
                || !Named(content.Items ?? [], 120))
            {
                throw new InvalidOperationException("The sample shop: it needs wording and a location, and each location and item needs a name and an address of its own.");
            }
            // Nothing but wording, a location and items: every other part is there and empty, so the rest of this reads it as it does a photographer's
            var none = new SampleSpecialtyContent(new Dictionary<string, JsonElement>(), [], [], []);
            return new SampleContentCatalog(new SampleContentFile(content.Text, string.Empty, [], specialties.Specialties.ToDictionary(s => s.Key, _ => none),
                    Locations: locations, Items: content.Items ?? []),
                specialties.Specialties, specialties.Default!, photos.Photos ?? []);
        }

        private static T Read<T>(string json, string what)
        {
            try
            {
                return JsonSerializer.Deserialize<T>(json, Json) ?? throw new InvalidOperationException($"The sample {what} is empty.");
            }
            catch (JsonException ex)
            {
                throw new InvalidOperationException($"The sample {what} can't be read: {ex.Message}", ex);
            }
        }

        /// <summary>
        /// A sample session's cover, as a photo of the site's own would be given. The sample photos are beside
        /// the sites' photos on the images host, in a folder of their own. Null when there is no such photo.
        /// </summary>
        public PortfolioPhotoModel? Cover(ProductSession session, IPhotoStorage photoStorage)
        {
            if (session.SampleCover is not { } id || !Photos.TryGetValue(id, out var photo) || photo.Full is not { Count: > 0 } widths
                || photoStorage.GetPublicUrl("x") is not { } url || url.LastIndexOf('/') is var end && end <= 0 || url.LastIndexOf('/', end - 1) is var folder && folder <= 0)
            {
                return null;
            }
            return new PortfolioPhotoModel(Guid.Empty, session.PortfolioCategory ?? string.Empty, [], 0, photo.Alt, photo.Width, photo.Height, 0.5, 0.5, photo.Placeholder,
                $"{url[..folder]}/samples/{id}/v{photo.Version}/full", [.. widths.Order()]);
        }

        /// <summary>A specialty this catalog has: the one asked for, or the default</summary>
        public string SpecialtyFor(string? asked) => asked != null && Specialties.ContainsKey(asked.Trim().ToLowerInvariant()) ? asked.Trim().ToLowerInvariant() : DefaultSpecialty;

        public SampleSpecialtyContent For(string specialty) => content!.Specialties[SpecialtyFor(specialty)];

        /// <summary>A specialty's own posts and then the ones every site gets, newest first</summary>
        public IReadOnlyList<SamplePost> PostsFor(string specialty) => [.. For(specialty).Posts, .. content!.Posts];

        /// <summary>The wording for a person, by field key. A field whose every choice needs something unknown is left out.</summary>
        public Dictionary<string, string> WordsFor(string specialty, SamplePerson person)
        {
            var words = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var (key, value) in content!.Text.Concat(For(specialty).Text))
            {
                if (Words(value, person) is { } text)
                {
                    words[key] = text;
                }
            }
            return words;
        }

        [GeneratedRegex(@"\{(firstName|businessName|city)\}")]
        private static partial Regex Blank();

        /// <summary>
        /// The first choice that asks for nothing unknown, filled in, or null. Must match sampleWords in the
        /// host's templates/photography/shared/sampleContent.ts.
        /// </summary>
        public static string? Words(JsonElement value, SamplePerson person)
        {
            var choices = value.ValueKind == JsonValueKind.Array ? value.EnumerateArray().Select(v => v.GetString()!) : [value.GetString()!];
            foreach (var choice in choices)
            {
                var known = true;
                var filled = Blank().Replace(choice, blank =>
                {
                    var found = (blank.Groups[1].Value switch { "firstName" => person.FirstName, "businessName" => person.BusinessName, _ => person.City })?.Trim();
                    known &= !string.IsNullOrEmpty(found);
                    return found ?? string.Empty;
                });
                if (known)
                {
                    return filled;
                }
            }
            return null;
        }

        /// <summary>A sample post's words as the document the editor would have made</summary>
        public static JsonObject Document(SamplePost post)
        {
            static JsonObject Text(string words) => new() { ["type"] = "text", ["text"] = words };
            static JsonObject Paragraph(string words) => new() { ["type"] = "paragraph", ["content"] = new JsonArray(Text(words)) };
            static JsonObject Node(SamplePostBlock block) =>
                block.P != null ? Paragraph(block.P)
                : block.H != null ? new JsonObject { ["type"] = "heading", ["attrs"] = new JsonObject { ["level"] = 2 }, ["content"] = new JsonArray(Text(block.H)) }
                : block.List != null ? new JsonObject
                {
                    ["type"] = "bulletList",
                    ["content"] = new JsonArray([.. block.List.Select(item => (JsonNode)new JsonObject { ["type"] = "listItem", ["content"] = new JsonArray(Paragraph(item)) })]),
                }
                : new JsonObject { ["type"] = "blockquote", ["content"] = new JsonArray(Paragraph(block.Quote!)) };

            return new JsonObject { ["type"] = "doc", ["content"] = new JsonArray([.. post.Body.Select(block => (JsonNode)Node(block))]) };
        }
    }

    /// <summary>
    /// What a site remembers of its samples, kept as a <see cref="TenantSetting"/>. That row is also what makes
    /// adding them safe to run twice: it is saved with them, and a site can have only one.
    /// </summary>
    /// <param name="On">Places with nothing of the owner's show sample photos. Off once the owner has removed the samples.</param>
    /// <param name="Live">The owner chose to publish with samples still there, so visitors see them</param>
    /// <param name="Text">The wording that was put in, by field. A field that still says it is still a sample.</param>
    /// <param name="First">
    /// For a site that had not been published: what it shows until it is. Kept apart from the draft, so
    /// nothing its owner writes is on their site before they publish it.
    /// </param>
    public sealed record SampleState(string Specialty, bool On, bool Live, DateTimeOffset AddedAt, IReadOnlyDictionary<string, string> Text, string? First = null)
    {
        public const string Section = "SampleContent";

        public static SampleState? Read(string? json)
        {
            try
            {
                return string.IsNullOrWhiteSpace(json) ? null : JsonSerializer.Deserialize<SampleState>(json, JsonSerializerOptions.Web);
            }
            catch (JsonException)
            {
                return null;
            }
        }

        public string ToJson() => JsonSerializer.Serialize(this, JsonSerializerOptions.Web);

        /// <summary>The fields of <paramref name="content"/> that still say what they were given</summary>
        public IReadOnlyList<string> Unchanged(SiteContentDocument content) =>
            [.. Text.Where(seeded => content.Text.TryGetValue(seeded.Key, out var now) && now == seeded.Value
                && content.Rich?.ContainsKey(seeded.Key) != true).Select(seeded => seeded.Key).Order(StringComparer.Ordinal)];

        /// <summary><paramref name="content"/> with the fields named put back to the template's own wording</summary>
        public static SiteContentDocument Without(SiteContentDocument content, IReadOnlyCollection<string> fields) => new()
        {
            Theme = content.Theme,
            Text = content.Text.Where(t => !fields.Contains(t.Key)).ToDictionary(t => t.Key, t => t.Value),
            Rich = content.Rich?.Where(r => !fields.Contains(r.Key)).ToDictionary(r => r.Key, r => r.Value) is { Count: > 0 } rich ? rich : null,
            Links = content.Links,
            Categories = content.Categories,
            Logo = content.Logo,
            Icon = content.Icon,
        };
    }

    /// <summary>What a new site is to be filled with, kept on the tenant until it is</summary>
    public sealed record SampleAsk(string? Specialty = null, string? FirstName = null, string? City = null);

    /// <summary>
    /// What the edge is told about a site's samples, in its host entry. The Worker reads exactly this
    /// (HostSamples in cloud-photography/src/site.ts).
    /// </summary>
    /// <param name="Slots">Keys of the reserved image slots with nothing of the owner's behind them</param>
    /// <param name="Categories">Categories whose gallery has none of the owner's photos</param>
    /// <param name="Sessions">Some sessions are samples</param>
    /// <param name="Starter">What a site shows before its first publish: the last part of "content:{tenant}:starter-{this}"</param>
    /// <param name="Places">
    /// A stays site shows the made-up places, having none of its own for visitors to see. Left out when it
    /// doesn't, so a photographer's entry says exactly what it did before there were any.
    /// </param>
    /// <param name="Items">
    /// A shop that takes orders shows the made-up things for sale, having none of its own on the site. Left out
    /// when it doesn't, so every other entry says exactly what it did.
    /// </param>
    public sealed record EdgeSamples(string Specialty, IReadOnlyList<string> Slots, IReadOnlyList<string> Categories, bool Sessions,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Starter = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool Places = false,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool Items = false);

    /// <summary>The tenant row's note about samples (<see cref="ElysianTenantInfo.Samples"/>)</summary>
    /// <param name="Ask">To be filled with these once the site exists; null when nobody asked or it has been done</param>
    /// <param name="Edge">What its host entries say; null for a site visitors see no samples on</param>
    /// <param name="Unsent">The host entries may not say it yet</param>
    /// <param name="Replaced">A starter nothing points at any more, deleted the next time round: an address may be a minute behind</param>
    public sealed record TenantSamples(SampleAsk? Ask = null, EdgeSamples? Edge = null, bool Unsent = false, string? Replaced = null)
    {
        private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

        public static TenantSamples Read(string? json)
        {
            try
            {
                return (string.IsNullOrWhiteSpace(json) ? null : JsonSerializer.Deserialize<TenantSamples>(json, Json)) ?? new TenantSamples();
            }
            catch (JsonException)
            {
                return new TenantSamples();
            }
        }

        /// <summary>Null when there is nothing to note, so a site with no samples has no note</summary>
        public string? ToJson() => this == new TenantSamples() ? null : JsonSerializer.Serialize(this, Json);
    }

    public static class SampleReads
    {
        public const string FieldsKey = "sampleFields";

        public static async Task<SampleState?> SampleStateAsync(this ElysianContext context, CancellationToken cancellationToken) =>
            SampleState.Read(await context.TenantSettings.AsNoTracking().Where(s => s.Section == SampleState.Section).Select(s => s.Json).FirstOrDefaultAsync(cancellationToken));

        /// <summary>
        /// Whether visitors may see this site's samples: before its first publish, when the whole site is one
        /// and is kept out of search results, and afterwards only when its owner chose to publish with them
        /// </summary>
        public static async Task<bool> SamplesShownAsync(this ElysianContext context, CancellationToken cancellationToken) =>
            await context.SampleStateAsync(cancellationToken) is not { Live: false } || !await context.SiteContentVersions.AnyAsync(cancellationToken);

        /// <summary>The sessions of live products, samples and all</summary>
        public static IQueryable<ProductSession> LiveSessions(this ElysianContext context) =>
            context.ProductSessions.AsNoTracking().Where(s => context.Products.Any(p => p.ProductId == s.ProductId));

        /// <summary>
        /// Content that says which of its fields are still sample wording, so a page made of it is kept out of
        /// search results. Content with none comes back untouched, byte for byte.
        /// </summary>
        public static async Task<string> WithSampleFieldsAsync(this ElysianContext context, string contentJson, CancellationToken cancellationToken)
        {
            var state = await context.SampleStateAsync(cancellationToken);
            var fields = state == null || state.Text.Count == 0 ? [] : state.Unchanged(SiteContentDocument.FromJson(contentJson));
            if (fields.Count == 0 && !contentJson.Contains($"\"{FieldsKey}\"", StringComparison.Ordinal))
            {
                return contentJson;
            }
            var root = JsonNode.Parse(contentJson)!.AsObject();
            root.Remove(FieldsKey);
            if (fields.Count > 0)
            {
                root[FieldsKey] = new JsonArray([.. fields.Select(field => (JsonNode)field)]);
            }
            return root.ToJsonString(SiteTemplate.JsonOptions);
        }
    }
}
