namespace Elysian.Domain.Constants
{
    /// <summary>
    /// Every look a client gallery's page can be given. Each value is a key from a fixed list; the gallery
    /// page (src/theme.ts, src/covers.ts, src/layout.ts) and the admin app (admin/src/galleryDesign.ts) hold
    /// the same lists, and a test on each side keeps the three from drifting. The first of each list is its
    /// default, and is what every gallery made before the list existed reads as.
    /// </summary>
    public static class ClientGalleryDesigns
    {
        public static readonly IReadOnlyList<string> Covers = ["center", "left", "split", "frame", "banner", "journal"];
        public static readonly IReadOnlyList<string> Palettes = ["light", "cream", "blush", "slate", "dark", "black"];
        public static readonly IReadOnlyList<string> Fonts = ["sans", "jost", "cormorant-jost", "playfair-inter", "fraunces-manrope", "lora-source-sans"];
        public static readonly IReadOnlyList<string> Grids = ["masonry", "rows"];
        public static readonly IReadOnlyList<string> Sizes = ["regular", "large"];
        public static readonly IReadOnlyList<string> Spacings = ["regular", "large"];
        public static readonly IReadOnlyList<string> Navs = ["bar", "menu"];

        public const string Cover = "center";
        public const string Palette = "light";
        public const string Font = "sans";
        public const string Grid = "masonry";
        public const string Size = "regular";
        public const string Spacing = "regular";
        public const string Nav = "bar";

        public const string UnknownCover = "Choose a cover layout from the list.";
        public const string UnknownPalette = "Choose a color palette from the list.";
        public const string UnknownFont = "Choose a font pairing from the list.";
        public const string UnknownGrid = "Choose a grid layout from the list.";
        public const string UnknownSize = "Choose a photo size from the list.";
        public const string UnknownSpacing = "Choose a spacing from the list.";
        public const string UnknownNav = "Choose a menu style from the list.";

        /// <summary>
        /// Everything wrong with a look that was sent, in the order of the keys, each with the message the
        /// photographer reads; empty when it can be saved. No I/O.
        /// </summary>
        public static IReadOnlyList<(string Key, string Message)> Check(string? cover, string? palette, string? font, string? grid, string? size,
            string? spacing, string? nav)
        {
            var wrong = new List<(string, string)>();
            Add(Covers, cover, "cover", UnknownCover);
            Add(Palettes, palette, "palette", UnknownPalette);
            Add(Fonts, font, "font", UnknownFont);
            Add(Grids, grid, "grid", UnknownGrid);
            Add(Sizes, size, "size", UnknownSize);
            Add(Spacings, spacing, "spacing", UnknownSpacing);
            Add(Navs, nav, "nav", UnknownNav);
            return wrong;

            void Add(IReadOnlyList<string> allowed, string? value, string key, string message)
            {
                if (value == null || !allowed.Contains(value, StringComparer.Ordinal))
                {
                    wrong.Add((key, message));
                }
            }
        }
    }

    /// <summary>
    /// The languages a gallery's page may be set to. Only some are translated yet: the page itself decides
    /// which are complete and draws the rest in English, so this list is the eight that have a table at all.
    /// </summary>
    public static class ClientGalleryLanguages
    {
        public const string Default = "en";

        public static readonly IReadOnlyList<string> All = [Default, "es", "fr", "de", "it", "pt", "nl", "sv"];

        public const string Unknown = "Choose a language from the list.";

        public static bool IsKnown(string? language) => language != null && All.Contains(language, StringComparer.Ordinal);
    }

    /// <summary>
    /// Who one photo is shown to, as the admin app reads and sets it. The set a photo is in has its own
    /// (<see cref="ClientGallerySetVisibility"/>); a visitor is listed a photo only when both say yes.
    /// </summary>
    public static class ClientGalleryMediaVisibilities
    {
        /// <summary>Anyone who can open the gallery</summary>
        public const string Everyone = "everyone";

        /// <summary>Only people who have proven an address on the gallery's contact list</summary>
        public const string Contacts = "contacts";

        /// <summary>No visitor; only the photographer, in the admin app</summary>
        public const string Hidden = "hidden";

        public static readonly IReadOnlyList<string> All = [Everyone, Contacts, Hidden];
    }

    /// <summary>
    /// Who a request is answered as, when deciding what it is listed. Worked out afresh on every request.
    /// </summary>
    public enum ClientGalleryAudience
    {
        /// <summary>Anyone who may view the gallery</summary>
        Guest,

        /// <summary>
        /// Someone who read the code emailed to an address that is on the gallery's contact list now
        /// </summary>
        Contact
    }

    /// <summary>How an audience is written: on a ZIP's record and in a preview token</summary>
    public static class ClientGalleryAudiences
    {
        public const string Guest = "guest";
        public const string Contact = "contact";

        public static readonly IReadOnlyList<string> All = [Guest, Contact];

        public static string Name(this ClientGalleryAudience audience) => audience == ClientGalleryAudience.Contact ? Contact : Guest;

        /// <summary>Anything that is not exactly "contact" is a guest: the smaller of the two</summary>
        public static ClientGalleryAudience Parse(string? name) => name == Contact ? ClientGalleryAudience.Contact : ClientGalleryAudience.Guest;
    }
}
