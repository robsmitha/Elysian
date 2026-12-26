using Elysian.Application.Exceptions;
using Elysian.Application.Features.SiteContent;
using Elysian.Domain.Platforms;

namespace Elysian.Tests.Stays
{
    /// <summary>A template draws one platform's sites: a stays site is never drawn as a photographer's, nor the other way round</summary>
    public class StayTemplateTests
    {
        internal static string Schema(string key, string? platform, int version = 1) => $$"""
            {
              "key": "{{key}}", "version": {{version}}, "name": "{{key}}",{{(platform == null ? "" : $" \"platform\": \"{platform}\",")}}
              "palettes": [ { "key": "paper", "name": "Paper", "background": "#ffffff", "surface": "#f3f5f7", "text": "#16181d", "muted": "#4a5160", "accent": "#1f5f4f", "onAccent": "#ffffff" } ],
              "fonts": [ { "key": "sans", "name": "Sans" } ],
              "fields": [],
              "links": [],
              "categories": [ { "slug": "properties", "name": "Properties" } ]
            }
            """;

        internal static string Manifest(string prefix) => $$"""
            {
              "version": 1,
              "site": { "name": "", "publicUrl": "" },
              "categories": [ { "slug": "properties", "name": "Properties", "hasGallery": true, "hasStories": false } ],
              "pages": [ { "key": "home", "name": "Home", "path": "/" }, { "key": "site", "name": "Whole site", "path": "/" } ],
              "spots": [ { "key": "home-hero", "label": "Hero", "page": "home" }, { "key": "site-default", "label": "Fallback", "page": "site" } ],
              "placements": {
                "recipeVersion": 1,
                "siteDefaultKey": "site-default",
                "slots": [ { "key": "home-hero", "name": "{{prefix}}home-hero", "ratio": 1.6, "widths": [320, 640], "alt": "Featured" } ]
              }
            }
            """;

        private static readonly SiteTemplateCatalog Catalog = SiteTemplateCatalog.FromFiles([
            (Schema("classic", null), Manifest("")),
            (Schema("gallery", "photography"), Manifest("g-")),
            (Schema("haven", "stays"), Manifest("hv-")),
            (Schema("haven", "stays", 2), Manifest("hv2-")),
        ]);

        [Fact]
        public void A_template_that_does_not_say_is_a_photographers_as_every_one_was()
        {
            Assert.Equal(PlatformNames.Photography, Catalog.Latest("classic")!.Platform);
            Assert.Equal(PlatformNames.Photography, Catalog.Latest("gallery")!.Platform);
            Assert.Equal(PlatformNames.Stays, Catalog.Latest("haven")!.Platform);
        }

        [Fact]
        public void A_template_is_found_only_for_the_platform_it_draws()
        {
            Assert.Equal(("haven", 2), (Catalog.Latest("haven", PlatformNames.Stays)!.Key, Catalog.Latest("haven", PlatformNames.Stays)!.Version));
            Assert.Null(Catalog.Latest("haven", PlatformNames.Photography));
            Assert.Null(Catalog.Latest("classic", PlatformNames.Stays));
            Assert.NotNull(Catalog.Latest("classic", PlatformNames.Photography));
            // A tenant from before platforms were recorded is a photography site
            Assert.NotNull(Catalog.Latest("classic", null));
            Assert.Null(Catalog.Latest("haven", null));
            Assert.Null(Catalog.Latest("nothing", PlatformNames.Stays));
        }

        [Fact]
        public void The_templates_offered_to_a_site_are_its_own_platforms()
        {
            Assert.Equal(["classic", "gallery"], Catalog.Choices(PlatformNames.Photography).Select(t => t.Key));
            Assert.Equal([("haven", 2)], Catalog.Choices(PlatformNames.Stays).Select(t => (t.Key, t.Version)));
            Assert.Equal(["classic", "gallery", "haven"], Catalog.Choices().Select(t => t.Key));
        }

        [Theory]
        [InlineData("personal")]
        [InlineData("hotels")]
        [InlineData("Stays")]
        [InlineData("")]
        public void A_template_for_a_platform_that_has_no_template_sites_is_refused_when_the_host_starts(string platform)
        {
            var problem = Assert.ThrowsAny<Exception>(() => SiteTemplateCatalog.FromFiles([(Schema("odd", platform), Manifest("o-"))]));
            Assert.Contains("platform", problem.Message);
        }

        [Fact]
        public async Task The_list_for_someone_making_a_site_says_which_platform_each_template_is_for()
        {
            var all = await new GetSiteTemplatesQueryHandler(Catalog).Handle(new GetSiteTemplatesQuery(), default);
            Assert.Equal([("classic", "photography"), ("gallery", "photography"), ("haven", "stays")], all.Select(t => (t.Key, t.Platform!)));
        }
    }
}
