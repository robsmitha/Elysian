using System.Text.Json;
using Elysian.Application.Features.Blog;
using Elysian.Application.Features.SiteContent;
using Elysian.Application.Features.Testimonials;
using Elysian.Application.Features.Testimonials.Commands;
using Elysian.Application.Interfaces;
using Elysian.Domain.Constants;
using Elysian.Domain.Data;
using Elysian.Domain.Platforms;
using Elysian.Infrastructure.Context;
using Elysian.Infrastructure.Services;
using Elysian.Tests.RichText;
using Finbuckle.MultiTenant.Abstractions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace Elysian.Tests.Sites
{
    /// <summary>
    /// A site with its own code has no published content for its posts, testimonials and mailing-list
    /// invitation to ride in. They are written to the edge on their own, for the site's own Worker.
    /// </summary>
    public class OwnCodeExtrasTests : IDisposable
    {
        private static readonly DateTimeOffset Now = new(2026, 12, 13, 15, 0, 0, TimeSpan.Zero);
        private static readonly ElysianTenantInfo Site = TestHost.Tenant with { Runtime = RuntimeNames.Custom };

        private readonly TestHost host = new();
        private readonly PlatformContext platform;
        private readonly Edge edge = new();
        private ElysianTenantInfo tenant = Site;

        public OwnCodeExtrasTests()
        {
            platform = new PlatformContext(new DbContextOptionsBuilder<PlatformContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
            platform.Tenants.Add(Site with { });
            platform.SaveChanges();
        }

        public void Dispose()
        {
            host.Dispose();
            platform.Dispose();
        }

        [Fact]
        public async Task A_testimonial_shown_on_a_site_with_its_own_code_is_written_to_the_edge_and_said_to_be_on_the_site()
        {
            var list = await CreateAsync("Lovely from start to finish.", "Ana Ruiz", "Wedding, 2026");

            Assert.True(list.OnSite);
            var head = edge.Head!.Value;
            Assert.Equal("test", head.GetProperty("tenant").GetString());
            Assert.Equal(1, head.GetProperty("version").GetInt32());
            var shown = Assert.Single(head.GetProperty("testimonials").EnumerateArray());
            Assert.Equal("Ana Ruiz", shown.GetProperty("name").GetString());
            Assert.Equal("Lovely from start to finish.", shown.GetProperty("quote").GetString());
            // No published content is made for a site that has none
            Assert.Empty(host.Context.SiteContentVersions);
            Assert.DoesNotContain(edge.Calls, call => call.StartsWith("write ") || call.StartsWith("point "));

            var row = await platform.Tenants.AsNoTracking().SingleAsync();
            Assert.Equal(1, row.ExtrasVersion);
            Assert.NotNull(row.ExtrasMark);
            Assert.Null(row.ContentVersion);
        }

        [Fact]
        public async Task The_document_says_what_is_switched_on_and_nothing_else_about_the_site()
        {
            await Publisher().PublishAsync(CancellationToken.None);
            var features = edge.Head!.Value.GetProperty("features");
            Assert.False(features.GetProperty("clients").GetBoolean());
            Assert.False(features.GetProperty("blog").GetBoolean());
            Assert.False(features.GetProperty("mailingList").GetBoolean());
            Assert.Equal(JsonValueKind.Null, edge.Head!.Value.GetProperty("signup").ValueKind);
            Assert.Equal(["features", "posts", "signup", "tenant", "testimonials", "version"], edge.Head!.Value.EnumerateObject().Select(p => p.Name).Order());

            platform.TenantModules.Add(PlatformContext.Stamp(new TenantModule { TenantId = Site.Id!, ModuleKey = ModuleNames.Studio, Status = TenantModuleStatus.Active }, "seed", Now));
            await platform.SaveChangesAsync();
            host.Context.MailingListSettings.Add(new MailingListSettings { Enabled = true, Heading = "Stay in touch", Text = "News now and then." });
            await host.Context.SaveChangesAsync();
            await PublishedPostAsync("A morning at the coast");

            features = edge.Head!.Value.GetProperty("features");
            Assert.True(features.GetProperty("clients").GetBoolean());
            Assert.True(features.GetProperty("blog").GetBoolean());
            Assert.True(features.GetProperty("mailingList").GetBoolean());
            Assert.Equal("Stay in touch", edge.Head!.Value.GetProperty("signup").GetProperty("heading").GetString());
        }

        [Fact]
        public async Task The_add_on_of_another_site_or_a_suspended_one_does_not_switch_clients_on()
        {
            platform.TenantModules.Add(PlatformContext.Stamp(new TenantModule { TenantId = "someone-else", ModuleKey = ModuleNames.Studio, Status = TenantModuleStatus.Active }, "seed", Now));
            platform.TenantModules.Add(PlatformContext.Stamp(new TenantModule { TenantId = Site.Id!, ModuleKey = ModuleNames.Studio, Status = TenantModuleStatus.Suspended }, "seed", Now));
            await platform.SaveChangesAsync();

            await Publisher().PublishAsync(CancellationToken.None);

            Assert.False(edge.Head!.Value.GetProperty("features").GetProperty("clients").GetBoolean());
        }

        [Fact]
        public async Task A_published_post_is_listed_in_the_document_and_its_words_are_written_first_under_the_same_number()
        {
            var post = await PublishedPostAsync("A morning at the coast");

            Assert.True(post.OnSite);
            var version = edge.Head!.Value.GetProperty("version").GetInt32();
            var listed = Assert.Single(edge.Head!.Value.GetProperty("posts").EnumerateArray());
            Assert.Equal(post.Slug, listed.GetProperty("slug").GetString());
            Assert.Equal("A morning at the coast", listed.GetProperty("title").GetString());
            // The list carries no words; the post in full is beside it
            Assert.False(listed.TryGetProperty("body", out _));
            using var blog = JsonDocument.Parse(edge.Blogs[version]);
            Assert.Equal(post.Slug, blog.RootElement.GetProperty("posts")[0].GetProperty("slug").GetString());
            Assert.Equal(JsonValueKind.Object, blog.RootElement.GetProperty("posts")[0].GetProperty("body").ValueKind);
            Assert.Equal([$"extras-blog test {version}", $"extras test {version}"], edge.Calls.TakeLast(2));
        }

        [Fact]
        public async Task Taking_the_last_post_down_writes_a_document_with_no_posts_and_no_words_beside_it()
        {
            var post = await PublishedPostAsync("A morning at the coast");
            edge.Calls.Clear();

            var down = await SetAsync(post.PostId, PostStatuses.Draft);

            Assert.True(down.OnSite);
            Assert.Empty(edge.Head!.Value.GetProperty("posts").EnumerateArray());
            Assert.False(edge.Head!.Value.GetProperty("features").GetProperty("blog").GetBoolean());
            Assert.Equal([$"extras test {edge.Head!.Value.GetProperty("version").GetInt32()}"], edge.Calls);
        }

        [Fact]
        public async Task Nothing_is_written_when_nothing_has_changed()
        {
            await CreateAsync("Lovely.", "Ana Ruiz");
            edge.Calls.Clear();

            Assert.True(await Publisher().PublishAsync(CancellationToken.None));
            Assert.True(await Publisher().IsCurrentAsync(CancellationToken.None));

            Assert.Empty(edge.Calls);
            Assert.Equal(1, (await platform.Tenants.AsNoTracking().SingleAsync()).ExtrasVersion);
        }

        [Fact]
        public async Task A_write_that_fails_is_saved_but_not_on_the_site_and_the_next_visit_of_the_job_puts_it_there()
        {
            edge.FailWrites = true;
            var list = await CreateAsync("Lovely.", "Ana Ruiz");

            Assert.False(list.OnSite);
            Assert.Single(host.Context.Testimonials);
            Assert.Null((await platform.Tenants.AsNoTracking().SingleAsync()).ExtrasVersion);
            Assert.False(await Publisher().CatchUpAsync(CancellationToken.None));

            edge.FailWrites = false;
            var said = await new PublishDuePostsCommandHandler(host.Context, Clock(), Publisher()).Handle(new PublishDuePostsCommand(), CancellationToken.None);

            Assert.Equal("Published 0 posts", said);
            Assert.Single(edge.Head!.Value.GetProperty("testimonials").EnumerateArray());
            Assert.True(await Publisher().IsCurrentAsync(CancellationToken.None));
        }

        [Fact]
        public async Task Being_given_the_clients_add_on_reaches_the_site_at_the_jobs_next_visit()
        {
            await Publisher().PublishAsync(CancellationToken.None);
            platform.TenantModules.Add(PlatformContext.Stamp(new TenantModule { TenantId = Site.Id!, ModuleKey = ModuleNames.Studio, Status = TenantModuleStatus.Active }, "seed", Now));
            await platform.SaveChangesAsync();
            Assert.False(await Publisher().IsCurrentAsync(CancellationToken.None));

            await new PublishDuePostsCommandHandler(host.Context, Clock(), Publisher()).Handle(new PublishDuePostsCommand(), CancellationToken.None);

            Assert.True(edge.Head!.Value.GetProperty("features").GetProperty("clients").GetBoolean());
            Assert.Equal(2, edge.Head!.Value.GetProperty("version").GetInt32());
        }

        [Fact]
        public async Task A_site_drawn_with_a_template_is_left_to_its_own_way_of_publishing()
        {
            tenant = Site with { Runtime = RuntimeNames.Cloud, TemplateKey = "classic", TemplateVersion = 1 };

            // Never published: as before, the change waits for the first publish
            Assert.False((await CreateAsync("Lovely.", "Ana Ruiz")).OnSite);
            // And the job does not start publishing for it
            Assert.True(await Publisher().CatchUpAsync(CancellationToken.None));
            Assert.Null(edge.Head);
            Assert.Empty(edge.Calls);
        }

        [Fact]
        public void The_keys_name_the_tenant()
        {
            Assert.Equal("extras:harbor", EdgeKeys.Extras("harbor"));
            Assert.Equal("extras:harbor:blog:7", EdgeKeys.ExtrasBlog("harbor", 7));
        }

        // ---- Helpers

        private static TimeProvider Clock()
        {
            var clock = new Mock<TimeProvider>();
            clock.Setup(c => c.GetUtcNow()).Returns(Now);
            return clock.Object;
        }

        private SiteExtrasPublisher Publisher()
        {
            var accessor = new Mock<IMultiTenantContextAccessor<ElysianTenantInfo>>();
            accessor.Setup(a => a.MultiTenantContext).Returns(() => new MultiTenantContext<ElysianTenantInfo>(tenant));
            return new SiteExtrasPublisher(host.Context, platform, edge, accessor.Object, NullLogger<SiteExtrasPublisher>.Instance);
        }

        private Task<TestimonialsModel> CreateAsync(string quote, string name, string? detail = null) =>
            new CreateTestimonialCommandHandler(host.Context, Clock(), Publisher()).Handle(new CreateTestimonialCommand(quote, name, detail), CancellationToken.None);

        private Task<PostModel> SetAsync(Guid postId, string status) =>
            new SetPostStatusCommandHandler(host.Context, Clock(), Publisher()).Handle(new SetPostStatusCommand(postId, status), CancellationToken.None);

        private async Task<PostModel> PublishedPostAsync(string title)
        {
            var post = await new CreatePostCommandHandler(host.Context).Handle(new CreatePostCommand(title), CancellationToken.None);
            post = await new UpdatePostCommandHandler(host.Context, Publisher())
                .Handle(new UpdatePostCommand(post.PostId, post.Title, post.Slug, post.Excerpt, post.CoverPhotoId, Docs.Words("Words.")), CancellationToken.None);
            return await SetAsync(post.PostId, PostStatuses.Published);
        }

        private sealed class Edge : ISiteContentEdge
        {
            public List<string> Calls { get; } = [];
            public Dictionary<int, string> Blogs { get; } = [];
            public JsonElement? Head { get; private set; }
            public bool FailWrites { get; set; }

            public Task WriteVersionAsync(string tenantIdentifier, int version, string templateKey, int templateVersion, string json, CancellationToken cancellationToken)
            {
                Calls.Add($"write {tenantIdentifier} {version}");
                return Task.CompletedTask;
            }

            public Task PointToVersionAsync(string tenantIdentifier, int version, CancellationToken cancellationToken)
            {
                Calls.Add($"point {tenantIdentifier} {version}");
                return Task.CompletedTask;
            }

            public Task WriteExtrasAsync(string tenantIdentifier, int version, string headJson, string? blogJson, CancellationToken cancellationToken)
            {
                if (FailWrites)
                {
                    throw new InvalidOperationException("The edge store could not be reached.");
                }
                if (blogJson != null)
                {
                    Calls.Add($"extras-blog {tenantIdentifier} {version}");
                    Blogs[version] = blogJson;
                }
                Calls.Add($"extras {tenantIdentifier} {version}");
                Head = JsonSerializer.Deserialize<JsonElement>(headJson);
                return Task.CompletedTask;
            }
        }
    }
}
