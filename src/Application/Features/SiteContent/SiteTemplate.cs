using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Elysian.Application.Features.Sites;
using Elysian.Domain.Platforms;

namespace Elysian.Application.Features.SiteContent
{
    /// <summary>
    /// A set of colours an owner can choose. <see cref="OnAccent"/> is the colour of text placed on the accent,
    /// e.g. a button's label.
    /// </summary>
    public sealed record SiteTemplatePalette(string Key, string Name, string Background, string Surface, string Text, string Muted,
        string Accent, string OnAccent);

    /// <summary>
    /// A heading and body font pairing the template ships with. Only the key travels; the template knows the fonts.
    /// </summary>
    public sealed record SiteTemplateFont(string Key, string Name);

    /// <summary>
    /// One line or block of wording an owner can change
    /// </summary>
    /// <param name="Key">Stable name the template reads it by, e.g. "home.heading"</param>
    /// <param name="Group">The heading it is edited under, e.g. "Home"</param>
    /// <param name="Type">
    /// "text" (one line), "multiline" (plain paragraphs) or "richtext" (formatted words: a document under
    /// <c>rich</c> in the content, with its plain text beside it under <c>text</c>)
    /// </param>
    /// <param name="Default">What the site shows until the owner writes their own</param>
    /// <param name="Section">The part of a page it shows in, by the section's key (see <see cref="SiteTemplatePage"/>)</param>
    /// <param name="Help">A sentence for the owner about what it is for, shown under the input</param>
    public sealed record SiteTemplateField(string Key, string Label, string Group, string Type = SiteTemplateFieldTypes.Text,
        int MaxLength = 120, bool Required = false, string? Default = null, string? Section = null, string? Help = null);

    /// <summary>
    /// One part of a page, as the owner would point at it: "Top of the page", "About you". Its key is unique
    /// in the template. The template marks the same part of the drawn page with the key as an anchor, dots as
    /// dashes ("home.about" is #home-about), so an editing screen can show the owner where they are.
    /// </summary>
    /// <param name="Kind">
    /// What is edited there: "fields" (the wording that names this section), or something an editing screen
    /// has its own controls for, such as "theme", "links" or "categories". A kind a screen doesn't know is
    /// left out by it.
    /// </param>
    public sealed record SiteTemplateSection(string Key, string Name, string Kind = SiteTemplateSection.Fields, string? Help = null)
    {
        public const string Fields = "fields";
    }

    /// <summary>
    /// A page of the site, or something that runs through all of it (<paramref name="WholeSite"/>), with its
    /// sections in the order they appear
    /// </summary>
    /// <param name="Path">Where to look at it on the site, e.g. "/about"</param>
    /// <param name="Module">The module a site needs for the page to exist, e.g. "booking"</param>
    public sealed record SiteTemplatePage(string Key, string Name, string Path, IReadOnlyList<SiteTemplateSection> Sections,
        bool WholeSite = false, string? Module = null, string? Help = null);

    public static class SiteTemplateFieldTypes
    {
        public const string Text = "text";
        public const string Multiline = "multiline";

        /// <summary>
        /// Paragraphs with small headings, lists, bold, italic and links. Until a site saves a document for
        /// it, its wording is plain text and held to the rules of <see cref="Multiline"/>.
        /// </summary>
        public const string RichText = "richtext";

        public static readonly IReadOnlyList<string> All = [Text, Multiline, RichText];
    }

    /// <summary>
    /// A photo category the template has pages for. The slug is in public addresses and storage paths and never
    /// changes; an owner can rename a category and switch it on or off.
    /// </summary>
    /// <param name="Enabled">
    /// Whether a site shows it before its owner has said either way. A template lists every kind of work it has
    /// pages for and switches on the few most sites offer; the rest are there for an owner to turn on.
    /// Left out of a schema, a category is on.
    /// </param>
    public sealed record SiteTemplateCategory(string Slug, string Name, bool Enabled = true);

    /// <summary>
    /// What one version of a shared template lets a site's owner change: which palettes and fonts exist, which
    /// lines of wording, which links and which categories. It is the template's own file (template.schema.json),
    /// handed to Elysian by the host; the admin app builds its editing screen from the same document, and
    /// everything an owner saves is checked against it. A breaking change is a new version.
    /// </summary>
    public sealed partial class SiteTemplate
    {
        public const int MaxLength = 128 * 1024;

        public string Key { get; init; } = string.Empty;

        public int Version { get; init; }

        public string Name { get; init; } = string.Empty;

        /// <summary>
        /// The product line whose sites it draws, one of <see cref="PlatformNames"/>: a site is only ever
        /// drawn with a template of its own platform. A schema that doesn't say is a photography template's,
        /// as every one was before there was a second platform.
        /// </summary>
        public string Platform { get; init; } = PlatformNames.Photography;

        /// <summary>
        /// A sentence about how it looks, for someone choosing between templates
        /// </summary>
        public string? Description { get; init; }

        /// <summary>
        /// Where it comes when templates are listed for someone to choose from: the lowest first. A template
        /// that doesn't say comes after every one that does, by name.
        /// </summary>
        public int Order { get; init; } = int.MaxValue;

        public IReadOnlyList<SiteTemplatePalette> Palettes { get; init; } = [];

        /// <summary>
        /// Whether an owner may replace a palette's accent with a colour of their own
        /// </summary>
        public bool AllowCustomAccent { get; init; }

        public IReadOnlyList<SiteTemplateFont> Fonts { get; init; } = [];

        public IReadOnlyList<SiteTemplateField> Fields { get; init; } = [];

        /// <summary>
        /// The site's pages and their sections, in the order an owner meets them. Empty for a template that
        /// doesn't say, whose wording is then edited under each field's group.
        /// </summary>
        public IReadOnlyList<SiteTemplatePage> Pages { get; init; } = [];

        /// <summary>
        /// Names of the outside links the template shows, e.g. "instagram"
        /// </summary>
        public IReadOnlyList<string> Links { get; init; } = [];

        public IReadOnlyList<SiteTemplateCategory> Categories { get; init; } = [];

        /// <summary>
        /// The template's site manifest: its pages, the spots a photo can be picked for and the reserved image
        /// slots, the same for every site drawn with it. It is the template's own file (site-manifest.json),
        /// with site.name and site.publicUrl left for each site to fill. Null when the host gave none, in
        /// which case the template's sites have no reserved images.
        /// </summary>
        [JsonIgnore]
        public string? ManifestJson { get; private set; }

        /// <summary>
        /// The template's manifest made out for one site. <paramref name="categoryNames"/> are the owner's
        /// own names for categories, by slug; a category without one keeps the template's name.
        /// </summary>
        /// <returns>Null when the template has no manifest</returns>
        public string? ManifestFor(string siteName, string publicUrl, IReadOnlyDictionary<string, string>? categoryNames = null)
        {
            if (ManifestJson == null)
            {
                return null;
            }

            var manifest = JsonNode.Parse(ManifestJson, documentOptions: new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true })!.AsObject();
            var site = manifest["site"] as JsonObject ?? [];
            site["name"] = siteName;
            site["publicUrl"] = publicUrl;
            manifest["site"] = site;

            foreach (var category in manifest["categories"]?.AsArray() ?? [])
            {
                if (category is JsonObject item && item["slug"]?.GetValue<string>() is { } slug
                    && categoryNames != null && categoryNames.TryGetValue(slug, out var name) && !string.IsNullOrWhiteSpace(name))
                {
                    item["name"] = name;
                }
            }

            return manifest.ToJsonString();
        }

        /// <summary>
        /// Attaches the template's manifest, checking it the way a site's own manifest is checked and that it
        /// lists the same categories as the schema, so a mistake is caught when the host starts.
        /// </summary>
        /// <exception cref="InvalidOperationException">With what is wrong, in plain words</exception>
        public SiteTemplate WithManifest(string manifestJson)
        {
            ManifestJson = manifestJson;
            var name = $"Template {Key}@{Version}";

            SiteManifestDocument document;
            try
            {
                document = SiteManifestDocument.FromJson(ManifestFor("Example", "https://example.invalid")!);
            }
            catch (Exception ex) when (ex is InvalidOperationException or JsonException or FormatException)
            {
                ManifestJson = null;
                throw new InvalidOperationException($"{name}: its site manifest can't be used. {ex.Message}", ex);
            }

            var inSchema = Categories.Select(c => c.Slug).Order(StringComparer.Ordinal);
            var inManifest = document.Categories.Select(c => c.Slug).Order(StringComparer.Ordinal);
            if (!inSchema.SequenceEqual(inManifest))
            {
                ManifestJson = null;
                throw new InvalidOperationException($"{name}: its schema and its site manifest list different categories.");
            }
            return this;
        }

        internal static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
        {
            ReadCommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true,
        };

        [GeneratedRegex("^[a-z0-9]+(?:[.-][a-z0-9]+)*$")]
        private static partial Regex KeyPattern();

        public static bool IsKey(string? key) => key is { Length: > 0 and <= 64 } && KeyPattern().IsMatch(key);

        public SiteTemplatePalette? FindPalette(string? key) => Palettes.FirstOrDefault(p => p.Key == key);
        public SiteTemplateFont? FindFont(string? key) => Fonts.FirstOrDefault(f => f.Key == key);
        public SiteTemplateField? FindField(string? key) => Fields.FirstOrDefault(f => f.Key == key);
        public SiteTemplateCategory? FindCategory(string? slug) => Categories.FirstOrDefault(c => c.Slug == slug);

        /// <summary>
        /// Reads a template's schema and checks it holds together, so a mistake in a template is caught when
        /// the host starts and not when an owner saves.
        /// </summary>
        /// <exception cref="InvalidOperationException">With what is wrong, in plain words</exception>
        public static SiteTemplate FromJson(string json)
        {
            if (string.IsNullOrWhiteSpace(json))
            {
                throw new InvalidOperationException("The template schema is empty.");
            }
            if (json.Length > MaxLength)
            {
                throw new InvalidOperationException($"The template schema is larger than {MaxLength / 1024} KB.");
            }

            SiteTemplate? template;
            try
            {
                template = JsonSerializer.Deserialize<SiteTemplate>(json, JsonOptions);
            }
            catch (JsonException ex)
            {
                throw new InvalidOperationException($"The template schema is not valid JSON: {ex.Message}");
            }

            template = template ?? throw new InvalidOperationException("The template schema is empty.");
            template.Check();
            return template;
        }

        private void Check()
        {
            var name = $"Template {Key}@{Version}";
            Require(IsKey(Key), "A template needs a key of lowercase letters, digits, dots and dashes.");
            Require(Version >= 1, $"{name}: the version must be 1 or more.");
            Require(!string.IsNullOrWhiteSpace(Name), $"{name}: give it a name.");
            Require(PlatformCatalog.Find(Platform) is { HasCloudRuntime: true } && Platform == PlatformCatalog.Find(Platform)!.Key,
                $"{name}: the platform must be one whose sites are drawn with templates ({string.Join(", ", PlatformCatalog.All.Where(p => p.HasCloudRuntime).Select(p => p.Key))}).");
            Require(Description is null or { Length: <= 200 }, $"{name}: the description must be 200 characters or fewer.");

            Require(Palettes.Count > 0, $"{name}: at least one palette is needed.");
            Unique(Palettes.Select(p => p.Key), $"{name}: palette");
            foreach (var palette in Palettes)
            {
                var label = $"{name}, palette {palette.Key}";
                Require(IsKey(palette.Key) && !string.IsNullOrWhiteSpace(palette.Name), $"{label}: needs a key and a name.");
                foreach (var (role, value) in new[]
                {
                    ("background", palette.Background), ("surface", palette.Surface), ("text", palette.Text),
                    ("muted", palette.Muted), ("accent", palette.Accent), ("onAccent", palette.OnAccent),
                })
                {
                    Require(SiteColors.IsHex(value), $"{label}: {role} must be a colour like #1f5f4f.");
                }

                // A palette the template offers must itself be readable, on both grounds text is set on
                foreach (var ground in new[] { palette.Background, palette.Surface })
                {
                    Require(SiteColors.Contrast(palette.Text, ground) >= SiteColors.TextContrast, $"{label}: text is too close to its background to read.");
                    Require(SiteColors.Contrast(palette.Muted, ground) >= SiteColors.TextContrast, $"{label}: muted text is too close to its background to read.");
                }
                Require(SiteContentRules.AccentProblem(palette, palette.Accent) == null, $"{label}: its own accent fails the rules a custom accent is held to.");
            }

            Require(Fonts.Count > 0, $"{name}: at least one font pairing is needed.");
            Unique(Fonts.Select(f => f.Key), $"{name}: font");
            Require(Fonts.All(f => IsKey(f.Key) && !string.IsNullOrWhiteSpace(f.Name)), $"{name}: every font pairing needs a key and a name.");

            Unique(Fields.Select(f => f.Key), $"{name}: field");
            foreach (var field in Fields)
            {
                var label = $"{name}, field {field.Key}";
                Require(IsKey(field.Key), $"{label}: the key must be lowercase letters, digits, dots and dashes.");
                Require(!string.IsNullOrWhiteSpace(field.Label) && !string.IsNullOrWhiteSpace(field.Group), $"{label}: needs a label and a group.");
                Require(SiteTemplateFieldTypes.All.Contains(field.Type), $"{label}: the type must be text, multiline or richtext.");
                Require(field.MaxLength is >= 1 and <= SiteContentRules.MaxFieldLength, $"{label}: the length limit must be between 1 and {SiteContentRules.MaxFieldLength}.");
                Require(SiteContentRules.TextProblem(field, field.Default ?? string.Empty, checkRequired: false) == null, $"{label}: its default breaks its own rules.");
                Require(!field.Required || !string.IsNullOrWhiteSpace(field.Default), $"{label}: a required field needs a default, so a new site is never missing it.");
            }

            Unique(Pages.Select(p => p.Key), $"{name}: page");
            Unique(Pages.SelectMany(p => p.Sections ?? []).Select(s => s.Key), $"{name}: section");
            foreach (var page in Pages)
            {
                var label = $"{name}, page {page.Key}";
                Require(IsKey(page.Key) && !string.IsNullOrWhiteSpace(page.Name), $"{label}: needs a key and a name.");
                Require(page.Path is { Length: > 0 and <= 200 } && page.Path.StartsWith('/') && !page.Path.StartsWith("//"), $"{label}: the path must start with one /.");
                Require(page.Module == null || IsKey(page.Module), $"{label}: the module must be lowercase letters, digits and dashes.");
                Require(page.Sections is { Count: > 0 }, $"{label}: at least one section is needed.");
                Require(page.Sections!.All(s => IsKey(s.Key) && !string.IsNullOrWhiteSpace(s.Name) && IsKey(s.Kind)), $"{label}: every section needs a key, a name and a kind.");
            }

            var sections = Pages.SelectMany(p => p.Sections).Select(s => s.Key).ToHashSet(StringComparer.Ordinal);
            foreach (var field in Fields.Where(f => f.Section != null))
            {
                Require(sections.Contains(field.Section!), $"{name}, field {field.Key}: there is no section {field.Section}.");
            }
            // Once a template lays out its pages, every field has a place on one, so none is lost from the editing screen
            Require(Pages.Count == 0 || Fields.All(f => f.Section != null), $"{name}: every field needs a section once the template lists its pages.");
            Require(Fields.All(f => f.Help is null or { Length: <= 200 }), $"{name}: a field's help must be 200 characters or fewer.");

            Unique(Links, $"{name}: link");
            Require(Links.All(IsKey), $"{name}: link names must be lowercase letters, digits, dots and dashes.");

            Require(Categories.Count > 0, $"{name}: at least one category is needed.");
            Require(Categories.Any(c => c.Enabled), $"{name}: at least one category must be on to begin with.");
            Unique(Categories.Select(c => c.Slug), $"{name}: category");
            Require(Categories.All(c => IsKey(c.Slug) && !c.Slug.Contains('.') && SiteContentRules.CategoryNameProblem(c.Name) == null),
                $"{name}: every category needs a slug of lowercase letters, digits and dashes, and a name of {SiteContentRules.MaxCategoryNameLength} characters or fewer.");
        }

        private static void Require(bool condition, string message)
        {
            if (!condition)
            {
                throw new InvalidOperationException(message);
            }
        }

        private static void Unique(IEnumerable<string> keys, string what)
        {
            var repeated = keys.GroupBy(k => k, StringComparer.Ordinal).FirstOrDefault(g => g.Count() > 1);
            Require(repeated == null, $"{what} {repeated?.Key} is listed twice.");
        }
    }

    /// <summary>
    /// The template versions this host knows, registered when it starts. A tenant pinned to a version the host
    /// doesn't have can't be edited or published until the host is given it.
    /// </summary>
    public sealed class SiteTemplateCatalog(IEnumerable<SiteTemplate>? templates = null)
    {
        private readonly Dictionary<(string Key, int Version), SiteTemplate> templates =
            (templates ?? []).ToDictionary(t => (t.Key, t.Version));

        public IReadOnlyCollection<SiteTemplate> All => templates.Values;

        public SiteTemplate? Find(string? key, int? version) =>
            key != null && version != null && templates.TryGetValue((key, version.Value), out var template) ? template : null;

        /// <summary>
        /// The newest version of a template this host has, which is what a new site starts on
        /// </summary>
        public SiteTemplate? Latest(string? key) =>
            templates.Values.Where(t => t.Key == key).MaxBy(t => t.Version);

        /// <summary>
        /// The newest version of a template, when it is one of <paramref name="platform"/>'s. A photography
        /// template is nothing a stays site can be drawn with, and the other way round.
        /// </summary>
        /// <param name="platform">One of <see cref="PlatformNames"/>; a tenant with none recorded is a photography site</param>
        public SiteTemplate? Latest(string? key, string? platform) =>
            Latest(key) is { } template && IsFor(template, platform) ? template : null;

        public static bool IsFor(SiteTemplate template, string? platform) =>
            string.Equals(template.Platform, string.IsNullOrEmpty(platform) ? PlatformNames.Photography : platform, StringComparison.OrdinalIgnoreCase);

        /// <summary>
        /// The templates someone can choose from, in the order to show them: the newest version of each that
        /// ships its own image slots
        /// </summary>
        /// <param name="platform">Only this platform's; left out, every platform's</param>
        public IReadOnlyList<SiteTemplate> Choices(string? platform = null) =>
            [.. templates.Values
                .GroupBy(t => t.Key)
                .Select(g => g.MaxBy(t => t.Version)!)
                .Where(t => t.ManifestJson != null && (platform == null || IsFor(t, platform)))
                .OrderBy(t => t.Order)
                .ThenBy(t => t.Name, StringComparer.OrdinalIgnoreCase)];

        /// <summary>
        /// Reads each schema; a host passes the template files it was built with
        /// </summary>
        public static SiteTemplateCatalog FromJson(params string[] schemas) => new(schemas.Select(SiteTemplate.FromJson));

        /// <summary>
        /// Reads each template's schema together with its site manifest, when it has one
        /// </summary>
        public static SiteTemplateCatalog FromFiles(IEnumerable<(string Schema, string? Manifest)> templates) =>
            new(templates.Select(t => t.Manifest == null ? SiteTemplate.FromJson(t.Schema) : SiteTemplate.FromJson(t.Schema).WithManifest(t.Manifest)));
    }
}
