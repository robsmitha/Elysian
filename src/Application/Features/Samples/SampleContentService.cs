using System.Text.Json;
using Elysian.Application.Exceptions;
using Elysian.Application.Features.Blog;
using Elysian.Application.Features.RichText;
using Elysian.Application.Features.SiteContent;
using Elysian.Application.Features.Sites;
using Elysian.Application.Features.Testimonials;
using Elysian.Application.Interfaces;
using Elysian.Domain.Constants;
using Elysian.Domain.Data;
using Elysian.Domain.Platforms;
using Elysian.Infrastructure.Context;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Elysian.Application.Features.Samples
{
    public static class SampleKinds
    {
        public const string Session = "session";
        public const string Testimonial = "testimonial";
        public const string Post = "post";

        /// <summary>The wording of one page, by the group its fields are in: "About"</summary>
        public const string Wording = "wording";

        /// <summary>A reserved image, by its slot's key</summary>
        public const string Photo = "photo";

        /// <summary>A gallery, by its category's slug</summary>
        public const string Gallery = "gallery";

        /// <summary>A made-up place to stay, by the last part of its page's address</summary>
        public const string Place = "place";

        /// <summary>A shop's made-up thing for sale, by the last part of its page's address</summary>
        public const string Item = "item";
    }

    /// <param name="Kind">One of <see cref="SampleKinds"/></param>
    /// <param name="Id">What to open or remove it by</param>
    /// <param name="Name">As its owner knows it</param>
    public sealed record SampleItem(string Kind, string Id, string Name);

    public sealed record SampleSpecialtyOption(string Key, string Name);

    /// <param name="Items">Everything on the site that is still a sample</param>
    /// <param name="Visible">Visitors see them: the site has not been published yet, or was published with them</param>
    /// <param name="Published">The site has been published</param>
    /// <param name="AskToPublish">Publishing has to say what is to become of them</param>
    /// <param name="CanAdd">There is something this site could be filled with</param>
    /// <param name="Asked">Samples were asked for and are on their way</param>
    public sealed record SampleContentModel(IReadOnlyList<SampleItem> Items, bool Visible, bool Published, bool AskToPublish, bool CanAdd, bool Asked,
        string? Specialty, IReadOnlyList<SampleSpecialtyOption> Specialties);

    /// <summary>
    /// Puts sample content on a site, says what of it is left, and takes it away. A sample is only ever put
    /// where the owner has nothing: nothing of theirs is changed, hidden or counted.
    /// </summary>
    public class SampleContentService(ElysianContext context, PlatformContext platform, SampleContentCatalog catalogs, SiteContentReader reader,
        ITenantModuleService modules, TimeProvider timeProvider, SampleEdge sampleEdge, SiteExtrasPublisher publisher, ILogger<SampleContentService> logger,
        SiteManifestReader? manifests = null)
    {
        public const string NotHere = "Sample content isn't available for this site.";

        /// <summary>What a site of this one's kind is filled from: a photographer's set, or a stays site's own</summary>
        private SampleContentCatalog Catalog => catalogs.Of(reader.Tenant.Platform);

        /// <summary>The days before today that sample posts are dated, newest first. As in the host's sampleContent.ts.</summary>
        private static readonly int[] PostDays = [6, 34];

        // ---- Adding

        /// <summary>
        /// Fills the site's empty places, in one save: all of it is there or none is. Running it again while the
        /// samples are there adds nothing.
        /// </summary>
        /// <param name="ask">Null to use what was asked for when the site was made</param>
        /// <returns>Whether anything was added</returns>
        public async Task<bool> AddAsync(SampleAsk? ask, CancellationToken cancellationToken)
        {
            var tenant = reader.Tenant;
            if (!Catalog.HasContent || !string.Equals(tenant.Runtime, RuntimeNames.Cloud, StringComparison.OrdinalIgnoreCase))
            {
                throw new ConflictException(NotHere);
            }
            var template = reader.Template();
            var row = await platform.Tenants.FirstOrDefaultAsync(t => t.Id == tenant.Id, cancellationToken) ?? throw new NotFoundException();
            ask ??= TenantSamples.Read(row.Samples).Ask ?? new SampleAsk();

            var setting = await context.TenantSettings.FirstOrDefaultAsync(s => s.Section == SampleState.Section, cancellationToken);
            var added = false;
            if (SampleState.Read(setting?.Json) is not { On: true })
            {
                await FillAsync(tenant, template, setting, ask, cancellationToken);
                try
                {
                    await context.SaveChangesAsync(cancellationToken);
                    added = true;
                }
                catch (DbUpdateException ex)
                {
                    // Another run got there first: a site has one note of its samples, and the whole save goes with it
                    context.ChangeTracker.Clear();
                    if (await context.SampleStateAsync(cancellationToken) is not { On: true })
                    {
                        throw;
                    }
                    logger.LogInformation(ex, "{Tenant} was being given its samples already", tenant.Identifier);
                }
                manifests?.Invalidate();
            }

            // Done, so it is no longer wanted; and the edge is told, also when an earlier run was cut off before that
            var noted = TenantSamples.Read(row.Samples);
            if (noted.Ask != null)
            {
                row.Samples = (noted with { Ask = null }).ToJson();
                await platform.SaveChangesAsync(cancellationToken);
            }
            await sampleEdge.RefreshAsync(cancellationToken);
            return added;
        }

        private async Task FillAsync(ElysianTenantInfo tenant, SiteTemplate template, TenantSetting? setting, SampleAsk ask, CancellationToken cancellationToken)
        {
            var now = timeProvider.GetUtcNow();
            var specialty = Catalog.SpecialtyFor(ask.Specialty);
            var city = Short(ask.City, 40);
            var business = Short(tenant.Name, 60);
            var person = new SamplePerson(Short(ask.FirstName, 30), business, city);
            var samples = Catalog.For(specialty);

            // ---- The wording: only a field the owner has left alone, and only one this template has
            var draft = await context.SiteContentDrafts.FirstOrDefaultAsync(cancellationToken);
            var published = await context.SiteContentVersions.AnyAsync(cancellationToken);
            var content = draft == null ? SiteContentDocument.DefaultFor(template).Normalize() : SiteContentDocument.FromJson(draft.Json).Normalize();
            var text = content.Text.ToDictionary(t => t.Key, t => t.Value);
            var given = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var (key, value) in Catalog.WordsFor(specialty, person))
            {
                if (Put(text, template, key, value))
                {
                    given[key] = text[key];
                }
            }
            // Their own name and city are not samples
            Put(text, template, NameField, business);
            Put(text, template, CityField, city);

            // A site nobody has touched shows the kinds of work its owner does
            var shown = Catalog.Specialties[specialty].Categories.Where(slug => template.FindCategory(slug) != null).ToList();
            var categories = draft != null || published || shown.Count == 0 ? content.Categories : Shown(template, shown);

            var filled = SiteContentReader.Checked(new SiteContentDocument
            {
                Theme = content.Theme, Text = text, Rich = content.Rich, Links = content.Links, Categories = categories, Logo = content.Logo, Icon = content.Icon,
            }, template);
            if (draft == null)
            {
                draft = new SiteContentDraft();
                context.SiteContentDrafts.Add(draft);
            }
            (draft.Json, draft.TemplateKey, draft.TemplateVersion) = (filled.ToJson(), template.Key, template.Version);

            // What visitors see until the first publish: the samples as they were put in, and never a word of the draft
            var first = published ? null : First(template, Catalog.WordsFor(specialty, person), business, city, shown).ToJson();

            // ---- Sessions, for a site that has somewhere to show them and none of its own
            var has = await modules.GetActiveModulesAsync(cancellationToken);
            if (has.Contains(ModuleNames.Booking, StringComparer.OrdinalIgnoreCase) && !await context.LiveSessions().AnyAsync(cancellationToken))
            {
                var merchantId = await context.Merchants.Where(m => m.MerchantIdentifier == tenant.Identifier).Select(m => m.MerchantId).FirstOrDefaultAsync(cancellationToken);
                var slugs = samples.Sessions.Select(s => s.Slug).ToList();
                var taken = await context.Products.Where(p => slugs.Contains(p.SerialNumber)).Select(p => p.SerialNumber).ToListAsync(cancellationToken);
                foreach (var (session, index) in samples.Sessions.Select((s, i) => (s, i)).Where(s => merchantId != 0 && !taken.Contains(s.s.Slug)))
                {
                    context.ProductSessions.Add(new ProductSession
                    {
                        Product = new Product
                        {
                            SerialNumber = session.Slug, Name = session.Name, Description = session.Description, Grade = string.Empty, Code = string.Empty,
                            Sku = string.Empty, LookupCode = string.Empty, DefaultTaxRates = true, MerchantId = merchantId, Price = session.Price,
                            ProductTypeId = (int)ProductTypes.Session, UnitTypeId = (int)UnitTypes.Quantity,
                            PriceTypeId = (int)(session.From ? PriceTypes.Variable : PriceTypes.Fixed),
                        },
                        DurationMinutes = session.Minutes, Collection = session.Collection, Features = [.. session.Features],
                        PortfolioCategory = session.Category, SortOrder = index + 1, IsBookable = false, IsSample = true, SampleCover = session.Cover,
                    });
                }
            }

            // ---- Testimonials and posts, the same way
            if (!await context.Testimonials.AnyAsync(cancellationToken))
            {
                context.Testimonials.AddRange(samples.Testimonials.Select((item, index) => new Testimonial
                {
                    TestimonialId = Guid.NewGuid(), Quote = item.Quote, Name = item.Name, Detail = Catalog.TestimonialDetail,
                    Status = TestimonialStatuses.Shown, Source = TestimonialSources.Owner, SortOrder = index + 1, IsSample = true,
                }));
            }
            if (!await context.Posts.AnyAsync(cancellationToken))
            {
                foreach (var (post, index) in Catalog.PostsFor(specialty).Select((p, i) => (p, i)))
                {
                    context.Posts.Add(new Post
                    {
                        PostId = Guid.NewGuid(), Slug = post.Slug, Title = post.Title, Excerpt = post.Excerpt, SampleCover = post.Cover, IsSample = true,
                        Body = RichText.RichText.Parse(JsonSerializer.SerializeToElement(SampleContentCatalog.Document(post)), RichTextPreset.Blog, Posts.BodyOptions).Doc!.Json,
                        BlocksJson = "[]", Status = PostStatuses.Published, PublishedAt = now.AddDays(-PostDays[Math.Min(index, PostDays.Length - 1)]),
                    });
                }
            }

            if (setting == null)
            {
                setting = new TenantSetting { Section = SampleState.Section };
                context.TenantSettings.Add(setting);
            }
            setting.Json = new SampleState(specialty, On: true, Live: false, now, given, first).ToJson();
        }

        private const string NameField = "site.name";
        private const string CityField = "site.location";

        /// <summary>Fills one field, when the template has it, there is room for the words, and nothing is there</summary>
        private static bool Put(Dictionary<string, string> text, SiteTemplate template, string key, string? value)
        {
            var words = SiteContentRules.NormalizeText(value ?? string.Empty);
            if (words.Length == 0 || text.ContainsKey(key) || template.FindField(key) is not { } field || words.Length > field.MaxLength)
            {
                return false;
            }
            text[key] = words;
            return true;
        }

        private static List<SiteContentCategory> Shown(SiteTemplate template, IReadOnlyCollection<string> shown) =>
            [.. shown.Select(slug => new SiteContentCategory(slug, null, true)),
                .. template.Categories.Where(c => !shown.Contains(c.Slug)).Select(c => new SiteContentCategory(c.Slug, null, false))];

        /// <summary>The template with nothing but samples in it</summary>
        private static SiteContentDocument First(SiteTemplate template, IReadOnlyDictionary<string, string> words, string? business, string? city,
            IReadOnlyCollection<string> shown)
        {
            var usual = SiteContentDocument.DefaultFor(template);
            var text = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var (key, value) in words)
            {
                Put(text, template, key, value);
            }
            Put(text, template, NameField, business);
            Put(text, template, CityField, city);
            return new SiteContentDocument { Theme = usual.Theme, Text = text, Links = usual.Links, Categories = shown.Count == 0 ? usual.Categories : Shown(template, shown) }.Normalize();
        }

        private static string? Short(string? value, int max)
        {
            var line = SiteTestimonials.CleanLine(value);
            return string.IsNullOrEmpty(line) || line.Length > max || line.Any(char.IsControl) ? null : line;
        }

        // ---- What is left

        public async Task<SampleContentModel> SummaryAsync(CancellationToken cancellationToken)
        {
            var tenant = reader.Tenant;
            if (!Catalog.HasContent || !string.Equals(tenant.Runtime, RuntimeNames.Cloud, StringComparison.OrdinalIgnoreCase) || string.IsNullOrEmpty(tenant.TemplateKey))
            {
                return new SampleContentModel([], false, false, false, false, false, null, []);
            }

            var options = Catalog.Specialties.Select(s => new SampleSpecialtyOption(s.Key, s.Value.Name)).ToList();
            var template = reader.Template();
            var state = await context.SampleStateAsync(cancellationToken);
            var published = await context.SiteContentVersions.AnyAsync(cancellationToken);
            if (state == null)
            {
                var json = await platform.Tenants.AsNoTracking().Where(t => t.Id == tenant.Id).Select(t => t.Samples).FirstOrDefaultAsync(cancellationToken);
                return new SampleContentModel([], false, published, false, true, TenantSamples.Read(json).Ask != null, null, options);
            }

            var items = new List<SampleItem>();
            items.AddRange((await context.LiveSessions().Where(s => s.IsSample).OrderBy(s => s.SortOrder).Select(s => new { s.ProductId, s.Product.Name }).ToListAsync(cancellationToken))
                .Select(s => new SampleItem(SampleKinds.Session, s.ProductId.ToString(), s.Name)));
            items.AddRange((await context.Testimonials.AsNoTracking().Where(t => t.IsSample).OrderBy(t => t.SortOrder).Select(t => new { t.TestimonialId, t.Name }).ToListAsync(cancellationToken))
                .Select(t => new SampleItem(SampleKinds.Testimonial, t.TestimonialId.ToString(), t.Name)));
            items.AddRange((await context.Posts.AsNoTracking().Where(p => p.IsSample).OrderByDescending(p => p.PublishedAt).Select(p => new { p.PostId, p.Title }).ToListAsync(cancellationToken))
                .Select(p => new SampleItem(SampleKinds.Post, p.PostId.ToString(), p.Title)));

            var draft = await reader.DraftAsync(template, cancellationToken);
            items.AddRange(state.Unchanged(draft).Select(key => template.FindField(key)?.Group).OfType<string>().Distinct()
                .OrderBy(group => template.Fields.TakeWhile(f => f.Group != group).Count())
                .Select(group => new SampleItem(SampleKinds.Wording, group, group)));

            // Until the photos themselves have been chosen, a place with none shows its plain frame: nothing to replace
            if (state.On && Catalog.Photos.Count > 0)
            {
                var shown = template.Categories
                    .Select(c => (c.Slug, Name: draft.Categories.FirstOrDefault(d => d.Slug == c.Slug)?.Name ?? c.Name, On: draft.Categories.FirstOrDefault(d => d.Slug == c.Slug)?.Enabled ?? c.Enabled))
                    .Where(c => c.On)
                    .ToDictionary(c => c.Slug, c => c.Name);
                const string cover = "portfolio-cover-";
                var spots = template.ManifestFor("Site", "https://site.invalid") is { } manifest ? SiteManifestDocument.FromJson(manifest).Spots : [];
                // A gallery's cover goes when the gallery does, so it is not counted twice
                items.AddRange((await sampleEdge.SlotsAsync(template, cancellationToken)).Where(key => !key.StartsWith(cover, StringComparison.Ordinal))
                    .Select(key => new SampleItem(SampleKinds.Photo, key, spots.FirstOrDefault(s => s.Key == key)?.Label ?? key)));
                // A stays set has no galleries: its photos are its places'
                if (Catalog.Places.Count == 0)
                {
                    items.AddRange((await sampleEdge.CategoriesAsync(template, cancellationToken)).Where(shown.ContainsKey).Select(slug => new SampleItem(SampleKinds.Gallery, slug, shown[slug])));
                }
            }

            // The made-up places, for as long as the site lists none of its owner's: listing one takes them all away
            if (state.On && await sampleEdge.PlacesLeftAsync(cancellationToken))
            {
                items.AddRange(Catalog.Places.Select(place => new SampleItem(SampleKinds.Place, place.Slug, place.Name)));
            }
            // And a shop's made-up things for sale, the same: putting one of its own on sale takes them all away
            if (state.On && await sampleEdge.ItemsLeftAsync(cancellationToken))
            {
                items.AddRange(Catalog.Items.Select(item => new SampleItem(SampleKinds.Item, item.Slug, item.Name)));
            }

            return new SampleContentModel(items, items.Count > 0 && (state.Live || !published), published, items.Count > 0 && !state.Live, !state.On, false, state.Specialty, options);
        }

        // ---- Taking them away

        /// <summary>
        /// Removes what is still a sample: all of it, sample photos too, or one page's wording. Nothing the
        /// owner has written or edited is touched.
        /// </summary>
        /// <param name="group">One page's wording (<see cref="SampleKinds.Wording"/>), or null for everything</param>
        /// <param name="republish">False when the site is about to be published anyway</param>
        public async Task RemoveAsync(string? group, bool republish, CancellationToken cancellationToken)
        {
            var setting = await context.TenantSettings.FirstOrDefaultAsync(s => s.Section == SampleState.Section, cancellationToken);
            if (SampleState.Read(setting?.Json) is not { } state)
            {
                return;
            }
            var template = reader.Template();
            var fields = state.Text.Keys.Where(key => group == null || template.FindField(key)?.Group == group).ToList();

            SiteContentDocument Cleared(SiteContentDocument content) => SampleState.Without(content, [.. state.Unchanged(content).Intersect(fields)]).Normalize();
            var draft = await context.SiteContentDrafts.FirstOrDefaultAsync(cancellationToken);
            if (draft != null)
            {
                draft.Json = Cleared(SiteContentDocument.FromJson(draft.Json).Normalize()).ToJson();
            }

            if (group == null)
            {
                // As when its owner deletes one: the product is kept and hidden
                foreach (var product in await context.Products.Where(p => context.ProductSessions.Any(s => s.ProductId == p.ProductId && s.IsSample)).ToListAsync(cancellationToken))
                {
                    product.IsDeleted = true;
                }

                context.Testimonials.RemoveRange(await context.Testimonials.Where(t => t.IsSample).ToListAsync(cancellationToken));

                context.Posts.RemoveRange(await context.Posts.Where(p => p.IsSample).ToListAsync(cancellationToken));

                // What was put in is remembered: an older version the owner goes back to may still say it
                setting!.Json = (state with { On = false, Live = false, First = null }).ToJson();
            }

            await context.SaveChangesAsync(cancellationToken);
            manifests?.Invalidate();
            if (republish)
            {
                await publisher.PublishAsync(cancellationToken, Cleared);
                await sampleEdge.RefreshQuietlyAsync(cancellationToken);
            }
        }

        /// <summary>The owner has said visitors may see what is left</summary>
        public async Task KeepAsync(CancellationToken cancellationToken)
        {
            var setting = await context.TenantSettings.FirstOrDefaultAsync(s => s.Section == SampleState.Section, cancellationToken);
            if (SampleState.Read(setting?.Json) is { Live: false } state)
            {
                setting!.Json = (state with { Live = true }).ToJson();
                await context.SaveChangesAsync(cancellationToken);
            }
        }

        public Task RefreshQuietlyAsync(CancellationToken cancellationToken) => sampleEdge.RefreshQuietlyAsync(cancellationToken);
    }
}
