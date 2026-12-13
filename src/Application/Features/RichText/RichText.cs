using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Elysian.Application.Features.RichText
{
    /// <summary>
    /// What one kind of formatted writing may hold: its blocks, heading levels, marks, what a link may be, and
    /// whether details filled in for each person may be put in. Must match PRESETS in the platform's
    /// packages/ui/src/richtext.
    /// </summary>
    public sealed record RichTextPreset(string Name, IReadOnlyList<string> Blocks, IReadOnlyList<int> Headings, IReadOnlyList<string> Marks,
        IReadOnlyList<string> Links, bool Tags)
    {
        /// <summary>A blog post: everything</summary>
        public static readonly RichTextPreset Blog = new("blog",
            ["paragraph", "heading", "bulletList", "orderedList", "blockquote", "horizontalRule", "photo", "button"], [2, 3],
            ["bold", "italic", "underline", "link"], ["https", "mailto", "path"], false);

        /// <summary>A page of a site: small headings, lists, links</summary>
        public static readonly RichTextPreset Site = new("site", ["paragraph", "heading", "bulletList", "orderedList"], [3],
            ["bold", "italic", "link"], ["https", "mailto", "path"], false);

        /// <summary>An email's words: only what every email program draws, and details filled in for each person</summary>
        public static readonly RichTextPreset Email = new("email", ["paragraph", "heading", "bulletList", "orderedList"], [2],
            ["bold", "italic", "link"], ["https", "mailto"], true);

        /// <summary>A contract: a document that stands on its own, so no links</summary>
        public static readonly RichTextPreset Contract = new("contract", ["paragraph", "heading", "bulletList", "orderedList"], [2, 3],
            ["bold", "italic", "underline"], [], true);

        /// <summary>Paragraphs with bold, italic and links</summary>
        public static readonly RichTextPreset Inline = new("inline", ["paragraph"], [], ["bold", "italic", "link"], ["https", "mailto", "path"], false);
    }

    /// <param name="Tags">The details this field can fill in for each person. Without them no tag is allowed.</param>
    /// <param name="MaxLength">The most characters, counted as <see cref="RichDoc.Length"/> counts</param>
    /// <param name="MaxPhotos">The most photos</param>
    public sealed record RichTextOptions(IReadOnlyCollection<string>? Tags = null, int? MaxLength = null, int? MaxPhotos = null);

    /// <summary>
    /// Formatted words that have been checked: a tree of the nodes its preset allows and nothing else.
    /// <see cref="Json"/> is its canonical form, which is what is stored and, for a contract, hashed.
    /// </summary>
    public sealed class RichDoc
    {
        internal RichDoc(JsonObject root)
        {
            Root = root;
            Json = root.ToJsonString(RichText.Canonical);
            Length = RichText.LengthOf(root);
        }

        internal JsonObject Root { get; }

        /// <summary>The document as it is stored: keys in a fixed order, nothing it shouldn't hold</summary>
        public string Json { get; }

        /// <summary>Its characters, and one for each thing that isn't words (a line break, a tag, a photo, a button, a rule)</summary>
        public int Length { get; }

        /// <summary>The document for a response: the same JSON, as a value a serializer writes out as it is</summary>
        public JsonElement Element => JsonSerializer.Deserialize<JsonElement>(Json);
    }

    public sealed record RichTextResult(RichDoc? Doc, IReadOnlyList<string> Problems)
    {
        public bool Ok => Problems.Count == 0;
    }

    /// <summary>
    /// Formatted words as data, never HTML (the platform's docs/plans/rich-text-editor.md, section 8).
    /// <see cref="Parse"/> is the check on save: it rebuilds a document from only what its preset allows and
    /// says what is wrong with anything else. <see cref="Read"/> is the forgiving form for what is already
    /// stored: what it can't read it leaves out. Words typed before there was an editor are read as paragraphs.
    /// Both must give the answers in tests/Elysian.Tests/RichText/richtext-cases.json, which the platform's
    /// reader shares.
    /// </summary>
    public static partial class RichText
    {
        public const int MaxNodes = 2000;
        public const int MaxDepth = 8;
        public const int MaxBytes = 256 * 1024;
        public const int MaxLinkLength = 500;
        public const int MaxCaptionLength = 200;
        public const int MaxLabelLength = 40;
        public const int MaxButtonLinkLength = 300;

        public const string Broken = "This can’t be saved as it is. Reload the page and try again.";
        public const string TooMuch = "There is too much here to save. Make it shorter.";
        public const string Characters = "This has characters in it that can’t be saved. Type it again instead of pasting it.";
        public const string PhotoMissing = "A photo is missing. Choose it again or remove it.";
        public const string ButtonProblem = "A button needs words (40 characters at most) and somewhere to lead: a page of your site, such as /contact, or a web address that starts with https://.";

        public static string NotHere(string what) => $"{what} can’t be used here.";
        public static string UnknownTag(string name) => $"{{{{{name}}}}} isn’t something this can fill in.";
        public static string TooLong(int length, int max) => $"This is {length:N0} characters. Keep it to {max:N0}.";
        public static string TooManyPhotos(int max) => $"This has more than {max} photos, which is the most it can hold.";

        /// <summary>How a document is written out. Relaxed escaping, because it is only ever sent as JSON and never put in a page.</summary>
        public static readonly JsonSerializerOptions Canonical = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

        private static readonly string[] MarkOrder = ["bold", "italic", "underline", "link"];

        private static readonly Dictionary<string, string> What = new()
        {
            ["heading"] = "A heading", ["bulletList"] = "A list", ["orderedList"] = "A numbered list", ["blockquote"] = "A quote",
            ["horizontalRule"] = "A dividing line", ["photo"] = "A photo", ["button"] = "A button", ["bold"] = "Bold", ["italic"] = "Italic",
            ["underline"] = "Underline", ["link"] = "A link", ["mergeTag"] = "A filled-in detail",
        };

        // The same three expressions as the platform's reader. ECMAScript's \s is wider than .NET's in that mode,
        // so the class is written out; RegexOptions.CultureInvariant keeps "i" from depending on the server.
        private const string Space = @"\s\u0000-\u001F\u007F\u0085\u00A0\u1680\u2000-\u200A\u2028\u2029\u202F\u205F\u3000\uFEFF";

        [GeneratedRegex(@"^https://[^" + Space + @"/?#@\\]+\.[^" + Space + @"/?#@\\]+(?:[/?#][^" + Space + @"\\]*)?\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
        private static partial Regex HttpsPattern();

        [GeneratedRegex(@"^mailto:[^" + Space + @"@/?#\\]+@[^" + Space + @"@/?#\\]+\.[^" + Space + @"@/?#\\]+\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
        private static partial Regex MailtoPattern();

        [GeneratedRegex(@"^/(?!/)[^" + Space + @"\\]*\z", RegexOptions.CultureInvariant)]
        private static partial Regex PathPattern();

        [GeneratedRegex(@"^[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}\z")]
        private static partial Regex IdPattern();

        [GeneratedRegex(@"^[a-z_]{1,40}\z")]
        private static partial Regex TagNamePattern();

        [GeneratedRegex(@"\{\{[ \t]*([a-z_]+)[ \t]*\}\}")]
        private static partial Regex TagInTextPattern();

        [GeneratedRegex(@"\n[ \t]*\n")]
        private static partial Regex BlankLinePattern();

        /// <summary>Whether <paramref name="href"/> is a link of one of <paramref name="kinds"/> ("https", "mailto", "path")</summary>
        public static bool IsLink(string? href, IReadOnlyList<string> kinds, int max = MaxLinkLength)
        {
            if (string.IsNullOrEmpty(href) || href.Length > max)
            {
                return false;
            }
            return (kinds.Contains("https") && HttpsPattern().IsMatch(href))
                || (kinds.Contains("mailto") && MailtoPattern().IsMatch(href))
                || (kinds.Contains("path") && PathPattern().IsMatch(href));
        }

        /// <summary>What a link may be, in words for the person typing one</summary>
        public static string LinkRule(IReadOnlyList<string> kinds)
        {
            var said = new List<string>();
            if (kinds.Contains("https")) said.Add("a web address that starts with https://");
            if (kinds.Contains("mailto")) said.Add("an email address");
            if (kinds.Contains("path")) said.Add("a page of your site, such as /contact");
            var words = said.Count > 1 ? $"{string.Join(", ", said.Take(said.Count - 1))} or {said[^1]}" : said.FirstOrDefault() ?? "left out";
            return $"A link must be {words}.";
        }

        // Everything below a space but tab, and DEL
        private static bool IsControl(char c) => (c < ' ' && c != '\t') || c == '\u007F';

        private sealed class Walk(RichTextPreset preset, IReadOnlyCollection<string>? tags, bool strict)
        {
            public RichTextPreset Preset { get; } = preset;
            public HashSet<string> Tags { get; } = [.. tags ?? []];
            public bool Strict { get; } = strict;
            public List<string> Problems { get; } = [];
            public int Nodes { get; set; }

            public JsonObject? Bad(string problem)
            {
                if (!Problems.Contains(problem))
                {
                    Problems.Add(problem);
                }
                return null;
            }

            /// <summary>In strict form a node may hold only the keys it should</summary>
            public bool Keys(JsonElement node, params string[] allowed)
            {
                if (!Strict)
                {
                    return true;
                }
                foreach (var property in node.EnumerateObject())
                {
                    if (!allowed.Contains(property.Name))
                    {
                        Bad(Broken);
                        return false;
                    }
                }
                return true;
            }

            public bool Counted(int depth)
            {
                Nodes++;
                if (Nodes > MaxNodes || depth > MaxDepth)
                {
                    Bad(TooMuch);
                    return false;
                }
                return true;
            }
        }

        private static bool IsObject(JsonElement value) => value.ValueKind == JsonValueKind.Object;

        private static string? TypeOf(JsonElement node) =>
            IsObject(node) && node.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.String ? type.GetString() : null;

        private static bool Has(JsonElement node, string name, out JsonElement value)
        {
            if (node.TryGetProperty(name, out value) && value.ValueKind != JsonValueKind.Undefined)
            {
                return true;
            }
            value = default;
            return false;
        }

        /// <summary>The marks of a run of words, in canonical order, or null when they can't be used (strict)</summary>
        private static JsonArray? ReadMarks(Walk walk, JsonElement node)
        {
            var marks = new JsonArray();
            if (!Has(node, "marks", out var value))
            {
                return marks;
            }
            if (value.ValueKind != JsonValueKind.Array)
            {
                walk.Bad(Broken);
                return null;
            }
            var found = new Dictionary<string, JsonObject>();
            foreach (var item in value.EnumerateArray())
            {
                var type = TypeOf(item);
                if (type == null)
                {
                    if (walk.Strict) { walk.Bad(Broken); return null; }
                    continue;
                }
                if (!MarkOrder.Contains(type) || !walk.Preset.Marks.Contains(type))
                {
                    if (walk.Strict) { walk.Bad(MarkOrder.Contains(type) ? NotHere(What[type]) : Broken); return null; }
                    continue;
                }
                if (found.ContainsKey(type))
                {
                    if (walk.Strict) { walk.Bad(Broken); return null; }
                    continue;
                }
                if (type == "link")
                {
                    if (!walk.Keys(item, "type", "attrs") || !Has(item, "attrs", out var attrs) || !IsObject(attrs) || !walk.Keys(attrs, "href"))
                    {
                        if (walk.Strict) { walk.Bad(Broken); return null; }
                        continue;
                    }
                    var href = Has(attrs, "href", out var h) && h.ValueKind == JsonValueKind.String ? h.GetString() : null;
                    if (!IsLink(href, walk.Preset.Links))
                    {
                        // The words stay; only the link goes
                        if (walk.Strict) { walk.Bad(LinkRule(walk.Preset.Links)); return null; }
                        continue;
                    }
                    found[type] = new JsonObject { ["type"] = type, ["attrs"] = new JsonObject { ["href"] = href } };
                }
                else
                {
                    if (!walk.Keys(item, "type"))
                    {
                        return null;
                    }
                    found[type] = new JsonObject { ["type"] = type };
                }
            }
            foreach (var type in MarkOrder)
            {
                if (found.TryGetValue(type, out var mark))
                {
                    marks.Add(mark);
                }
            }
            return marks;
        }

        private static string MarksKey(JsonObject text) => text["marks"]?.ToJsonString(Canonical) ?? "[]";

        /// <summary>A run of inline nodes, or null when it can't be used (strict)</summary>
        private static JsonArray? ReadInline(Walk walk, JsonElement node, int depth)
        {
            var result = new JsonArray();
            if (!Has(node, "content", out var value))
            {
                return result;
            }
            if (value.ValueKind != JsonValueKind.Array)
            {
                walk.Bad(Broken);
                return null;
            }
            foreach (var item in value.EnumerateArray())
            {
                var type = TypeOf(item);
                if (type == null)
                {
                    if (walk.Strict) { walk.Bad(Broken); return null; }
                    continue;
                }
                if (!walk.Counted(depth))
                {
                    if (walk.Strict) return null;
                    break;
                }
                switch (type)
                {
                    case "text":
                    {
                        if (!walk.Keys(item, "type", "text", "marks"))
                        {
                            return null;
                        }
                        if (!Has(item, "text", out var t) || t.ValueKind != JsonValueKind.String)
                        {
                            if (walk.Strict) { walk.Bad(Broken); return null; }
                            continue;
                        }
                        var text = t.GetString()!;
                        if (text.Any(IsControl))
                        {
                            if (walk.Strict) { walk.Bad(Characters); return null; }
                            text = string.Concat(text.Select(c => IsControl(c) ? ' ' : c));
                        }
                        var marks = ReadMarks(walk, item);
                        if (marks == null)
                        {
                            return null;
                        }
                        if (text.Length == 0)
                        {
                            continue;
                        }
                        var run = new JsonObject { ["type"] = "text", ["text"] = text };
                        if (marks.Count > 0)
                        {
                            run["marks"] = marks;
                        }
                        if (result.Count > 0 && result[^1] is JsonObject last && (string?)last["type"] == "text" && MarksKey(last) == MarksKey(run))
                        {
                            last["text"] = (string)last["text"]! + text;
                        }
                        else
                        {
                            result.Add(run);
                        }
                        break;
                    }
                    case "hardBreak":
                        if (!walk.Keys(item, "type"))
                        {
                            return null;
                        }
                        result.Add(new JsonObject { ["type"] = "hardBreak" });
                        break;
                    case "mergeTag":
                    {
                        var name = walk.Keys(item, "type", "attrs") && Has(item, "attrs", out var attrs) && IsObject(attrs) && walk.Keys(attrs, "name")
                            && Has(attrs, "name", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString() : null;
                        if (name == null || !TagNamePattern().IsMatch(name))
                        {
                            if (walk.Strict) { walk.Bad(Broken); return null; }
                            continue;
                        }
                        if (!walk.Preset.Tags || !walk.Tags.Contains(name))
                        {
                            if (walk.Strict) { walk.Bad(walk.Preset.Tags ? UnknownTag(name) : NotHere(What["mergeTag"])); return null; }
                            continue;
                        }
                        result.Add(new JsonObject { ["type"] = "mergeTag", ["attrs"] = new JsonObject { ["name"] = name } });
                        break;
                    }
                    default:
                        if (walk.Strict) { walk.Bad(Broken); return null; }
                        break;
                }
            }
            return result;
        }

        private static JsonObject WithContent(JsonObject node, JsonArray content)
        {
            if (content.Count > 0)
            {
                node["content"] = content;
            }
            return node;
        }

        private static JsonObject? ReadParagraph(Walk walk, JsonElement node, int depth)
        {
            if (!walk.Keys(node, "type", "content"))
            {
                return null;
            }
            var content = ReadInline(walk, node, depth + 1);
            return content == null ? null : WithContent(new JsonObject { ["type"] = "paragraph" }, content);
        }

        private static JsonObject? ReadList(Walk walk, JsonElement node, string type, int depth)
        {
            if (!walk.Keys(node, "type", "content"))
            {
                return null;
            }
            if (!Has(node, "content", out var value) || value.ValueKind != JsonValueKind.Array)
            {
                return walk.Bad(Broken);
            }
            var items = new JsonArray();
            foreach (var item in value.EnumerateArray())
            {
                if (TypeOf(item) != "listItem" || !Has(item, "content", out var inner) || inner.ValueKind != JsonValueKind.Array || !walk.Keys(item, "type", "content"))
                {
                    if (walk.Strict) return walk.Bad(Broken);
                    continue;
                }
                if (!walk.Counted(depth + 1))
                {
                    if (walk.Strict) return null;
                    break;
                }
                var content = new JsonArray();
                foreach (var child in inner.EnumerateArray())
                {
                    var childType = TypeOf(child);
                    if (childType == null)
                    {
                        if (walk.Strict) return walk.Bad(Broken);
                        continue;
                    }
                    if (!walk.Counted(depth + 2))
                    {
                        if (walk.Strict) return null;
                        break;
                    }
                    var read = childType == "paragraph" ? ReadParagraph(walk, child, depth + 2)
                        : childType is "bulletList" or "orderedList" && content.Count > 0 ? ReadList(walk, child, childType, depth + 2)
                        : walk.Bad(Broken);
                    if (read != null)
                    {
                        content.Add(read);
                    }
                    else if (walk.Strict)
                    {
                        return null;
                    }
                }
                // A list item starts with its words
                if (content.Count > 0 && (string?)content[0]!["type"] == "paragraph")
                {
                    items.Add(new JsonObject { ["type"] = "listItem", ["content"] = content });
                }
                else if (walk.Strict)
                {
                    return walk.Bad(Broken);
                }
            }
            if (items.Count == 0)
            {
                return walk.Strict ? walk.Bad(Broken) : null;
            }
            return new JsonObject { ["type"] = type, ["content"] = items };
        }

        /// <summary>A value that must be one line of at most <paramref name="max"/> characters, or null when it isn't</summary>
        private static string? OneLine(JsonElement value, int max)
        {
            if (value.ValueKind != JsonValueKind.String)
            {
                return null;
            }
            var text = value.GetString()!;
            return text.Length <= max && !text.Any(c => c < ' ' || c == '\u007F') ? text : null;
        }

        private static JsonObject? ReadBlock(Walk walk, JsonElement node, int depth)
        {
            var type = TypeOf(node);
            if (type == null)
            {
                return walk.Strict ? walk.Bad(Broken) : null;
            }
            if (!walk.Counted(depth))
            {
                return null;
            }
            if (!walk.Preset.Blocks.Contains(type))
            {
                return walk.Strict ? walk.Bad(What.TryGetValue(type, out var what) ? NotHere(what) : Broken) : null;
            }
            switch (type)
            {
                case "paragraph":
                    return ReadParagraph(walk, node, depth);
                case "heading":
                {
                    if (!walk.Keys(node, "type", "attrs", "content") || !Has(node, "attrs", out var attrs) || !IsObject(attrs) || !walk.Keys(attrs, "level"))
                    {
                        return walk.Strict ? walk.Bad(Broken) : null;
                    }
                    var content = ReadInline(walk, node, depth + 1);
                    if (content == null)
                    {
                        return null;
                    }
                    var level = Has(attrs, "level", out var l) && l.ValueKind == JsonValueKind.Number && l.TryGetInt32(out var number) ? number : 0;
                    if (!walk.Preset.Headings.Contains(level))
                    {
                        // A heading this kind of writing doesn't have is still its words
                        return walk.Strict ? walk.Bad(NotHere(What["heading"])) : WithContent(new JsonObject { ["type"] = "paragraph" }, content);
                    }
                    return WithContent(new JsonObject { ["type"] = "heading", ["attrs"] = new JsonObject { ["level"] = level } }, content);
                }
                case "bulletList":
                case "orderedList":
                    return ReadList(walk, node, type, depth);
                case "blockquote":
                {
                    if (!walk.Keys(node, "type", "content"))
                    {
                        return null;
                    }
                    if (!Has(node, "content", out var value) || value.ValueKind != JsonValueKind.Array)
                    {
                        return walk.Strict ? walk.Bad(Broken) : null;
                    }
                    var content = new JsonArray();
                    foreach (var child in value.EnumerateArray())
                    {
                        if (TypeOf(child) != "paragraph")
                        {
                            if (walk.Strict) return walk.Bad(Broken);
                            continue;
                        }
                        if (!walk.Counted(depth + 1))
                        {
                            if (walk.Strict) return null;
                            break;
                        }
                        var paragraph = ReadParagraph(walk, child, depth + 1);
                        if (paragraph != null)
                        {
                            content.Add(paragraph);
                        }
                        else if (walk.Strict)
                        {
                            return null;
                        }
                    }
                    if (content.Count == 0)
                    {
                        return walk.Strict ? walk.Bad(Broken) : null;
                    }
                    return new JsonObject { ["type"] = "blockquote", ["content"] = content };
                }
                case "horizontalRule":
                    return walk.Keys(node, "type") ? new JsonObject { ["type"] = "horizontalRule" } : null;
                case "photo":
                {
                    if (!walk.Keys(node, "type", "attrs"))
                    {
                        return null;
                    }
                    var id = Has(node, "attrs", out var attrs) && IsObject(attrs) && walk.Keys(attrs, "photoId", "caption")
                        && Has(attrs, "photoId", out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;
                    if (id == null || !IdPattern().IsMatch(id))
                    {
                        return walk.Strict ? walk.Bad(PhotoMissing) : null;
                    }
                    var photo = new JsonObject { ["photoId"] = id.ToLowerInvariant() };
                    if (Has(attrs, "caption", out var c) && c.ValueKind != JsonValueKind.Null)
                    {
                        var caption = OneLine(c, MaxCaptionLength);
                        if (caption == null)
                        {
                            if (walk.Strict) return walk.Bad(Broken);
                        }
                        else if (caption.Length > 0)
                        {
                            photo["caption"] = caption;
                        }
                    }
                    return new JsonObject { ["type"] = "photo", ["attrs"] = photo };
                }
                case "button":
                {
                    if (!walk.Keys(node, "type", "attrs") || !Has(node, "attrs", out var attrs) || !IsObject(attrs) || !walk.Keys(attrs, "label", "href"))
                    {
                        return walk.Strict ? walk.Bad(Broken) : null;
                    }
                    var label = Has(attrs, "label", out var lb) ? OneLine(lb, MaxLabelLength) : null;
                    var href = Has(attrs, "href", out var h) && h.ValueKind == JsonValueKind.String ? h.GetString() : null;
                    if (string.IsNullOrWhiteSpace(label) || !IsLink(href, ["https", "path"], MaxButtonLinkLength))
                    {
                        return walk.Strict ? walk.Bad(ButtonProblem) : null;
                    }
                    return new JsonObject { ["type"] = "button", ["attrs"] = new JsonObject { ["label"] = label, ["href"] = href } };
                }
                default:
                    return walk.Strict ? walk.Bad(Broken) : null;
            }
        }

        private static JsonObject? WalkDoc(Walk walk, JsonElement value)
        {
            if (TypeOf(value) != "doc" || !walk.Keys(value, "type", "content"))
            {
                return walk.Bad(Broken);
            }
            var content = new JsonArray();
            if (Has(value, "content", out var blocks))
            {
                if (blocks.ValueKind != JsonValueKind.Array)
                {
                    return walk.Bad(Broken);
                }
                foreach (var node in blocks.EnumerateArray())
                {
                    var block = ReadBlock(walk, node, 1);
                    if (block != null)
                    {
                        content.Add(block);
                    }
                    else if (walk.Strict)
                    {
                        return null;
                    }
                    if (walk.Nodes > MaxNodes)
                    {
                        break;
                    }
                }
            }
            return new JsonObject { ["type"] = "doc", ["content"] = content };
        }

        /// <summary>
        /// Words typed before there was an editor, as a document: blank lines separate paragraphs, a line break
        /// stays one, and <c>{{name}}</c> of a tag in <paramref name="tags"/> becomes that tag. Null when there are no words.
        /// </summary>
        public static RichDoc? FromText(string? text, IReadOnlyCollection<string>? tags = null)
        {
            var known = new HashSet<string>(tags ?? []);
            var content = new JsonArray();
            foreach (var piece in BlankLinePattern().Split((text ?? string.Empty).Replace("\r\n", "\n").Replace('\r', '\n')))
            {
                var lines = piece.Split('\n').Select(line => TrimEnd(string.Concat(line.Select(c => IsControl(c) ? ' ' : c)))).Where(line => line.Trim().Length > 0).ToList();
                if (lines.Count == 0)
                {
                    continue;
                }
                var inline = new JsonArray();
                for (var index = 0; index < lines.Count; index++)
                {
                    if (index > 0)
                    {
                        inline.Add(new JsonObject { ["type"] = "hardBreak" });
                    }
                    var line = lines[index];
                    var from = 0;
                    foreach (Match match in TagInTextPattern().Matches(line))
                    {
                        if (!known.Contains(match.Groups[1].Value))
                        {
                            continue;
                        }
                        if (match.Index > from)
                        {
                            inline.Add(new JsonObject { ["type"] = "text", ["text"] = line[from..match.Index] });
                        }
                        inline.Add(new JsonObject { ["type"] = "mergeTag", ["attrs"] = new JsonObject { ["name"] = match.Groups[1].Value } });
                        from = match.Index + match.Length;
                    }
                    if (from < line.Length)
                    {
                        inline.Add(new JsonObject { ["type"] = "text", ["text"] = line[from..] });
                    }
                }
                content.Add(new JsonObject { ["type"] = "paragraph", ["content"] = inline });
            }
            return content.Count == 0 ? null : new RichDoc(new JsonObject { ["type"] = "doc", ["content"] = content });
        }

        // What JavaScript's trimEnd takes off, so old text reads the same at the edge and here
        private static string TrimEnd(string line) => line.TrimEnd().TrimEnd('\uFEFF');

        /// <summary>
        /// Checks what a request sent. A document comes back rebuilt in canonical form; a string is read as old
        /// text; nothing, or a document that says nothing, is no document and no problem.
        /// </summary>
        public static RichTextResult Parse(JsonElement? value, RichTextPreset preset, RichTextOptions? options = null)
        {
            options ??= new RichTextOptions();
            if (value is not { } given || given.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
            {
                return new RichTextResult(null, []);
            }
            RichDoc? doc;
            if (given.ValueKind == JsonValueKind.String)
            {
                doc = FromText(given.GetString(), preset.Tags ? options.Tags : null);
            }
            else
            {
                var walk = new Walk(preset, options.Tags, strict: true);
                var root = given.ValueKind == JsonValueKind.Object ? WalkDoc(walk, given) : walk.Bad(Broken);
                if (root == null || walk.Problems.Count > 0)
                {
                    return new RichTextResult(null, walk.Problems.Count > 0 ? walk.Problems : [Broken]);
                }
                doc = new RichDoc(root);
            }
            if (doc == null || doc.Length == 0)
            {
                return new RichTextResult(null, []);
            }
            if (options.MaxLength is { } max && doc.Length > max)
            {
                return new RichTextResult(null, [TooLong(doc.Length, max)]);
            }
            if (options.MaxPhotos is { } photos && PhotoIds(doc).Count > photos)
            {
                return new RichTextResult(null, [TooManyPhotos(photos)]);
            }
            if (Encoding.UTF8.GetByteCount(doc.Json) > MaxBytes)
            {
                return new RichTextResult(null, [TooMuch]);
            }
            return new RichTextResult(doc, []);
        }

        /// <summary>
        /// What is stored, as a document: canonical JSON, or words from before there was an editor. Forgiving:
        /// what it can't read it leaves out. Null when there is nothing to show.
        /// </summary>
        public static RichDoc? Read(string? stored, RichTextPreset preset, IReadOnlyCollection<string>? tags = null)
        {
            if (string.IsNullOrWhiteSpace(stored))
            {
                return null;
            }
            if (stored.AsSpan().TrimStart().StartsWith("{\"type\":\"doc\""))
            {
                try
                {
                    using var parsed = JsonDocument.Parse(stored);
                    var root = WalkDoc(new Walk(preset, tags, strict: false), parsed.RootElement);
                    var doc = root == null ? null : new RichDoc(root);
                    return doc == null || doc.Length == 0 ? null : doc;
                }
                catch (JsonException)
                {
                    // Not a document after all: words that happen to start like one
                }
            }
            return FromText(stored, preset.Tags ? tags : null);
        }

        /// <summary>The document a response carries, or null</summary>
        public static JsonElement? ElementOf(RichDoc? doc) => doc?.Element;

        private static IEnumerable<JsonObject> Children(JsonNode? node) =>
            node?["content"] is JsonArray content ? content.OfType<JsonObject>() : [];

        private static string Type(JsonObject node) => (string)node["type"]!;

        /// <summary>Every node of a document, parents before children</summary>
        internal static IEnumerable<JsonObject> Nodes(JsonObject root)
        {
            foreach (var child in Children(root))
            {
                yield return child;
                foreach (var below in Nodes(child))
                {
                    yield return below;
                }
            }
        }

        internal static int LengthOf(JsonObject root)
        {
            var total = 0;
            foreach (var node in Nodes(root))
            {
                total += Type(node) switch
                {
                    "text" => ((string)node["text"]!).Length,
                    "hardBreak" or "mergeTag" or "photo" or "button" or "horizontalRule" => 1,
                    _ => 0,
                };
            }
            return total;
        }

        /// <summary>The photos a document shows, in order, repeats included</summary>
        public static IReadOnlyList<Guid> PhotoIds(RichDoc? doc) =>
            doc == null ? [] : [.. Nodes(doc.Root).Where(node => Type(node) == "photo").Select(node => Guid.Parse((string)node["attrs"]!["photoId"]!))];

        /// <summary>The tags a document uses, each once, in the order they first appear</summary>
        public static IReadOnlyList<string> Tags(RichDoc? doc) =>
            doc == null ? [] : [.. Nodes(doc.Root).Where(node => Type(node) == "mergeTag").Select(node => (string)node["attrs"]!["name"]!).Distinct()];

        /// <summary>
        /// Braces typed as words (<c>{{name}}</c> inside a run of text), each name once. They are not tags:
        /// nothing fills them, and they would reach a client exactly as typed.
        /// </summary>
        public static IReadOnlyList<string> TypedTags(RichDoc? doc) =>
            doc == null ? [] : [.. Nodes(doc.Root).Where(node => Type(node) == "text").SelectMany(node => TagInTextPattern().Matches((string)node["text"]!).Select(match => match.Groups[1].Value)).Distinct()];

        public static string TypedTag(string name) => $"{{{{{name}}}}} was typed as words, so nothing would fill it in. Put it in from the list of details instead.";

        /// <summary>What is wrong with braces typed as words in a field that fills tags in, or null</summary>
        public static string? TagProblem(RichDoc? doc, IReadOnlyCollection<string>? tags) =>
            TypedTags(doc).FirstOrDefault() is { } name ? (tags?.Contains(name) == true ? TypedTag(name) : UnknownTag(name)) : null;

        /// <summary>
        /// <see cref="Parse"/> for a field whose tags are filled in for each person (an email's wording, a
        /// contract template): braces typed as words are refused too, as they were before there was an editor.
        /// Words sent as a string have their known tags read as tags first, so only a tag the field doesn't
        /// have is left to refuse.
        /// </summary>
        public static RichTextResult ParseTagged(JsonElement? value, RichTextPreset preset, RichTextOptions options)
        {
            var result = Parse(value, preset, options);
            return result.Doc != null && TagProblem(result.Doc, options.Tags) is { } problem ? new RichTextResult(null, [problem]) : result;
        }

        private static string? Href(JsonObject text) =>
            (text["marks"] as JsonArray)?.OfType<JsonObject>().Where(mark => Type(mark) == "link").Select(mark => (string?)mark["attrs"]!["href"]).FirstOrDefault();

        internal static bool HasMark(JsonObject text, string mark) =>
            (text["marks"] as JsonArray)?.OfType<JsonObject>().Any(m => Type(m) == mark) == true;

        internal static string? LinkOf(JsonObject text) => Href(text);

        /// <summary>What a tag becomes: its value on one line, or <c>{{name}}</c> when no values are given</summary>
        internal static string TagValue(JsonObject tag, IReadOnlyDictionary<string, string>? values)
        {
            var name = (string)tag["attrs"]!["name"]!;
            if (values == null)
            {
                return $"{{{{{name}}}}}";
            }
            return values.TryGetValue(name, out var value) && value != null ? LineBreaks().Replace(value, " ") : string.Empty;
        }

        [GeneratedRegex(@"\s*[\r\n]+\s*")]
        private static partial Regex LineBreaks();

        /// <summary>
        /// The lines of a run of inline nodes (a line break starts a new one). With <paramref name="dropEmpty"/>, a
        /// line that has tags, all of which came out empty for this person, is left out, as an email's wording
        /// has always promised.
        /// </summary>
        internal static List<List<JsonObject>> Lines(JsonNode? block, IReadOnlyDictionary<string, string>? values, bool dropEmpty)
        {
            var lines = new List<List<JsonObject>> { new() };
            foreach (var node in Children(block))
            {
                if (Type(node) == "hardBreak")
                {
                    lines.Add([]);
                }
                else
                {
                    lines[^1].Add(node);
                }
            }
            if (dropEmpty && values != null)
            {
                lines.RemoveAll(line =>
                {
                    var tags = line.Where(node => Type(node) == "mergeTag").ToList();
                    return tags.Count > 0 && tags.All(tag => TagValue(tag, values).Trim().Length == 0);
                });
            }
            return lines;
        }

        private static string LineText(List<JsonObject> line, IReadOnlyDictionary<string, string>? values, bool links)
        {
            var text = new StringBuilder();
            for (var i = 0; i < line.Count; i++)
            {
                var node = line[i];
                if (Type(node) == "mergeTag")
                {
                    text.Append(TagValue(node, values));
                    continue;
                }
                var href = links ? Href(node) : null;
                if (href == null)
                {
                    text.Append((string)node["text"]!);
                    continue;
                }
                // A link's words may be several runs (part of it bold): the address follows the last of them
                var words = new StringBuilder((string)node["text"]!);
                while (i + 1 < line.Count && Type(line[i + 1]) == "text" && Href(line[i + 1]) == href)
                {
                    i++;
                    words.Append((string)line[i]["text"]!);
                }
                var bare = href.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase) ? href[7..] : href;
                var said = words.ToString();
                text.Append(said == href || said == bare ? said : $"{said} ({bare})");
            }
            return text.ToString();
        }

        private static List<string> InlineLines(JsonNode? block, PlainOptions options) =>
            [.. Lines(block, options.Values, options.DropEmptyTagLines).Select(line => LineText(line, options.Values, options.Links))];

        private sealed record PlainOptions(IReadOnlyDictionary<string, string>? Values, bool Links, bool DropEmptyTagLines);

        private static List<string> ListText(JsonObject list, PlainOptions options, string indent)
        {
            var lines = new List<string>();
            var number = 0;
            foreach (var item in Children(list))
            {
                var mark = Type(list) == "orderedList" ? $"{number + 1}. " : "- ";
                var first = true;
                var any = false;
                foreach (var child in Children(item))
                {
                    if (Type(child) == "paragraph")
                    {
                        var words = InlineLines(child, options);
                        for (var at = 0; at < words.Count; at++)
                        {
                            lines.Add($"{indent}{(first && at == 0 ? mark : new string(' ', mark.Length))}{words[at]}");
                            any = true;
                        }
                        first = words.Count == 0 && first;
                    }
                    else
                    {
                        var nested = ListText(child, options, indent + "  ");
                        lines.AddRange(nested);
                        any |= nested.Count > 0;
                    }
                }
                if (any)
                {
                    number++;
                }
            }
            return lines;
        }

        /// <summary>
        /// A document as plain text (section 8.6 of the plan): an email's text part, a summary, the copy of a
        /// signed contract. Must match the platform's <c>docText</c>.
        /// </summary>
        /// <param name="values">What each tag becomes. Without them a tag is written as <c>{{name}}</c>.</param>
        /// <param name="links">False leaves a link's address out</param>
        /// <param name="dropEmptyTagLines">Leave out a line whose tags all came out empty</param>
        public static string PlainText(RichDoc? doc, IReadOnlyDictionary<string, string>? values = null, bool links = true, bool dropEmptyTagLines = false)
        {
            if (doc == null)
            {
                return string.Empty;
            }
            var options = new PlainOptions(values, links, dropEmptyTagLines);
            var pieces = new List<string>();
            foreach (var block in Children(doc.Root))
            {
                switch (Type(block))
                {
                    case "paragraph":
                    case "heading":
                        pieces.Add(string.Join("\n", InlineLines(block, options)));
                        break;
                    case "bulletList":
                    case "orderedList":
                        pieces.Add(string.Join("\n", ListText(block, options, string.Empty)));
                        break;
                    case "blockquote":
                        pieces.Add(string.Join("\n>\n", Children(block).Select(paragraph => string.Join("\n", InlineLines(paragraph, options).Select(line => $"> {line}")))));
                        break;
                    case "horizontalRule":
                        pieces.Add("----");
                        break;
                    case "photo":
                        pieces.Add((string?)block["attrs"]!["caption"] ?? string.Empty);
                        break;
                    case "button":
                        pieces.Add($"{(string)block["attrs"]!["label"]!}: {(string)block["attrs"]!["href"]!}");
                        break;
                }
            }
            return string.Join("\n\n", pieces.Select(TrimEnd).Where(piece => piece.Trim().Length > 0));
        }

        [GeneratedRegex(@"\s+")]
        private static partial Regex Whitespace();

        /// <summary>The first paragraph that says something, as words on one line: a summary of a longer piece</summary>
        public static string FirstParagraph(RichDoc? doc)
        {
            if (doc == null)
            {
                return string.Empty;
            }
            var options = new PlainOptions(null, false, false);
            foreach (var block in Children(doc.Root).Where(block => Type(block) == "paragraph"))
            {
                var words = Whitespace().Replace(string.Join("\n", InlineLines(block, options)), " ").Trim();
                if (words.Length > 0)
                {
                    return words;
                }
            }
            return string.Empty;
        }

        /// <summary>
        /// A document with its tags replaced by words, once and for good (a contract made from a template). A tag
        /// with no value in <paramref name="values"/> stays a tag, for a person to replace by hand.
        /// </summary>
        public static RichDoc Fill(RichDoc doc, IReadOnlyDictionary<string, string> values)
        {
            var root = (JsonObject)doc.Root.DeepClone();
            FillIn(root, values);
            return new RichDoc(root);
        }

        private static void FillIn(JsonObject node, IReadOnlyDictionary<string, string> values)
        {
            if (node["content"] is not JsonArray content)
            {
                return;
            }
            var filled = new JsonArray();
            foreach (var child in content.OfType<JsonObject>().ToList())
            {
                content.Remove(child);
                if (Type(child) == "mergeTag" && values.TryGetValue((string)child["attrs"]!["name"]!, out var value) && !string.IsNullOrWhiteSpace(value))
                {
                    var words = string.Concat(LineBreaks().Replace(value, " ").Select(c => IsControl(c) ? ' ' : c));
                    if (filled.Count > 0 && filled[^1] is JsonObject last && Type(last) == "text" && last["marks"] == null)
                    {
                        last["text"] = (string)last["text"]! + words;
                    }
                    else
                    {
                        filled.Add(new JsonObject { ["type"] = "text", ["text"] = words });
                    }
                    continue;
                }
                if (Type(child) == "text" && child["marks"] == null && filled.Count > 0 && filled[^1] is JsonObject before && Type(before) == "text" && before["marks"] == null)
                {
                    before["text"] = (string)before["text"]! + (string)child["text"]!;
                    continue;
                }
                FillIn(child, values);
                filled.Add(child);
            }
            node["content"] = filled;
        }
    }
}
