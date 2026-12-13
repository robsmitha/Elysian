namespace Elysian.Application.Features.Stories
{
    public static class StoryValidation
    {
        /// <summary>
        /// Lowercase words joined by single hyphens, e.g. "emily-and-james-goodwood-museum"
        /// </summary>
        public const string SlugPattern = "^[a-z0-9]+(?:-[a-z0-9]+)*$";

        public const int SlugMaxLength = 128;
        public const int TitleMaxLength = 160;
        public const int DescriptionMaxLength = 2000;
        public const int VenueNameMaxLength = 160;
        public const int CityMaxLength = 100;
        public const int StateMaxLength = 64;
        public const int SeoTitleMaxLength = 70;
        public const int SeoDescriptionMaxLength = 160;
    }

    /// <summary>A story's description as formatted words: paragraphs with bold, italic and links</summary>
    public static class StoryDescriptions
    {
        public static readonly RichText.RichTextOptions Options = new(MaxLength: StoryValidation.DescriptionMaxLength);

        /// <summary>Whether a request carried a document at all. Without one, the plain description is what was edited.</summary>
        public static bool Given(System.Text.Json.JsonElement? doc) =>
            doc is { ValueKind: not (System.Text.Json.JsonValueKind.Null or System.Text.Json.JsonValueKind.Undefined) };

        /// <summary>The stored document, or null for a story whose description is only plain text</summary>
        public static System.Text.Json.JsonElement? DocOf(Domain.Data.Story story) =>
            story.DescriptionJson == null ? null : RichText.RichText.ElementOf(RichText.RichText.Read(story.DescriptionJson, RichText.RichTextPreset.Inline));

        /// <summary>
        /// Keeps a description from a request. With a document: the document, and its words beside it (links
        /// as their words only) for everything that reads <see cref="Domain.Data.Story.Description"/>.
        /// Without: the plain text as it always was, and no document, so the two can never disagree.
        /// </summary>
        public static void Keep(Domain.Data.Story story, string? description, System.Text.Json.JsonElement? doc)
        {
            if (!Given(doc))
            {
                story.Description = string.IsNullOrWhiteSpace(description) ? null : description.Trim();
                story.DescriptionJson = null;
                return;
            }
            var parsed = RichText.RichText.Parse(doc, RichText.RichTextPreset.Inline, Options);
            if (!parsed.Ok)
            {
                throw new Exceptions.ConflictException(parsed.Problems[0]);
            }
            story.DescriptionJson = parsed.Doc?.Json;
            story.Description = parsed.Doc == null ? null : RichText.RichText.PlainText(parsed.Doc, links: false);
        }
    }
}
