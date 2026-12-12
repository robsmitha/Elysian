using System.Reflection;
using System.Text.Json;
using Elysian.Application.Behaviors;
using Elysian.Application.Exceptions;
using Elysian.Application.Features.Blog;
using Elysian.Application.Features.SiteContent;
using Elysian.Application.Features.Testimonials;
using Elysian.Application.Interfaces;
using Elysian.Domain.Constants;
using Elysian.Domain.Data;
using Elysian.Domain.Platforms;
using Elysian.Domain.Security;
using Elysian.Infrastructure.Context;
using Finbuckle.MultiTenant.Abstractions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace Elysian.Tests.Blog
{
    public class PostTests : IDisposable
    {
        private static readonly DateTimeOffset Now = new(2026, 12, 12, 15, 0, 0, TimeSpan.Zero);
        private static readonly ElysianTenantInfo Site = TestHost.Tenant with { TemplateKey = "classic", TemplateVersion = 1 };
        private const string LiveContent = """{"theme":{"palette":"paper","accent":null,"font":"sans"},"text":{"home.heading":"Hello"},"links":{},"categories":[]}""";

        private readonly TestHost host = new();
        private readonly PlatformContext platform;
        private readonly Edge edge = new();
        private readonly Guid photoId = Guid.NewGuid();
        private DateTimeOffset now = Now;

        public PostTests()
        {
            platform = new PlatformContext(new DbContextOptionsBuilder<PlatformContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
            platform.Tenants.Add(Site with { });
            platform.SaveChanges();
            host.Context.SiteContentVersions.Add(new SiteContentVersion { Version = 1, Json = LiveContent, TemplateKey = "classic", TemplateVersion = 1 });
            host.Context.Photos.Add(new Photo
            {
                PhotoId = photoId, Category = "weddings", Status = PhotoStatus.Ready, Version = 2, Width = 2400, Height = 1600, VariantWidths = [1600, 480, 960],
                AltText = "Two people on a beach", OriginalBlobName = "o", OriginalFileName = "a.jpg",
            });
            host.Context.SaveChanges();
        }

        public void Dispose()
        {
            host.Dispose();
            platform.Dispose();
        }

        [Fact]
        public void The_blog_comes_with_photos_and_every_request_needs_a_site_policy()
        {
            Assert.Equal(ModuleNames.Photos, RequestModules.For(typeof(GetPostsQuery)));

            var requests = typeof(GetPostsQuery).Assembly.GetTypes()
                .Where(t => t.Namespace == "Elysian.Application.Features.Blog"
                    && t.GetInterfaces().Any(i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(MediatR.IRequest<>)))
                .ToDictionary(t => t.Name, t => t.GetCustomAttribute<AuthorizeAttribute>()?.Policy);

            // The job that publishes scheduled posts is run by the host for a site, never by a person
            Assert.Null(requests["PublishDuePostsCommand"]);
            requests.Remove("PublishDuePostsCommand");
            Assert.Equal(6, requests.Count);
            Assert.All(requests.Where(r => r.Key.StartsWith("Get")), r => Assert.Equal(PolicyNames.SiteRead, r.Value));
            Assert.All(requests.Where(r => !r.Key.StartsWith("Get")), r => Assert.Equal(PolicyNames.SiteWrite, r.Value));
        }

        [Fact]
        public async Task A_site_with_no_posts_publishes_what_it_always_did()
        {
            Assert.Same(LiveContent, Posts.WithBlog(LiveContent, new PublishedBlog([])));
            Assert.Same(LiveContent, await host.Context.WithExtrasAsync(LiveContent, CancellationToken.None));
        }

        [Fact]
        public async Task A_draft_changes_nothing_on_the_site_and_publishing_writes_the_posts_before_the_version()
        {
            var post = await CreateAsync("A Day at the Coast & Back");
            Assert.Equal(("a-day-at-the-coast-and-back", PostStatuses.Draft), (post.Slug, post.Status));

            post = await UpdateAsync(post, blocks: [new("text", Text: "  It rained.\r\n\r\n\r\nThen it stopped. "), new("photo", PhotoId: photoId, Caption: " The  shore "), new("quote", Text: "Lovely.", By: "Ana"), new("button", Label: "Book", Href: "/booking")], cover: photoId);
            Assert.Empty(edge.Calls);
            Assert.Equal("It rained.\n\nThen it stopped.", post.Blocks[0].Text);
            Assert.Equal("The shore", post.Blocks[1].Caption);

            post = await SetAsync(post.PostId, PostStatuses.Published);

            Assert.True(post.OnSite);
            Assert.Equal(Now, post.PublishedAt);
            Assert.Equal(["blog test 2", "write test 2 classic@1", "point test 2"], edge.Calls);

            using var content = JsonDocument.Parse(edge.Written[2]);
            var mark = content.RootElement.GetProperty("blog");
            Assert.Equal(1, mark.GetProperty("posts").GetInt32());
            Assert.Equal(16, mark.GetProperty("rev").GetString()!.Length);

            using var blog = JsonDocument.Parse(edge.Blogs[2]);
            var published = blog.RootElement.GetProperty("posts")[0];
            Assert.Equal("a-day-at-the-coast-and-back", published.GetProperty("slug").GetString());
            var cover = published.GetProperty("cover");
            Assert.Equal((photoId, 2, 2400, 1600), (cover.GetProperty("id").GetGuid(), cover.GetProperty("version").GetInt32(), cover.GetProperty("width").GetInt32(), cover.GetProperty("height").GetInt32()));
            Assert.Equal([480, 960, 1600], cover.GetProperty("widths").EnumerateArray().Select(w => w.GetInt32()));
            Assert.Equal(["text", "photo", "quote", "button"], published.GetProperty("blocks").EnumerateArray().Select(b => b.GetProperty("type").GetString()));
            // No ids of rows, and nothing about who wrote it
            Assert.DoesNotContain("postId", edge.Blogs[2]);
            Assert.DoesNotContain("admin@example.com", edge.Blogs[2]);
        }

        [Fact]
        public async Task Saving_a_published_post_updates_the_site_and_saving_it_unchanged_does_not()
        {
            var post = await PublishedAsync("First");
            var calls = edge.Calls.Count;

            await UpdateAsync(post);
            Assert.Equal(calls, edge.Calls.Count);

            var changed = await UpdateAsync(post, blocks: [new("text", Text: "New words.")]);
            Assert.True(changed.OnSite);
            Assert.Contains("New words.", edge.Blogs[edge.Blogs.Keys.Max()]);
        }

        [Fact]
        public async Task Taking_a_post_down_and_deleting_one_take_them_off_the_site_and_the_date_is_kept()
        {
            var first = await PublishedAsync("First");
            now = Now.AddDays(1);
            var second = await PublishedAsync("Second");
            using (var blog = JsonDocument.Parse(edge.Blogs[edge.Blogs.Keys.Max()]))
            {
                // Newest first
                Assert.Equal(["second", "first"], blog.RootElement.GetProperty("posts").EnumerateArray().Select(p => p.GetProperty("slug").GetString()));
            }

            await SetAsync(second.PostId, PostStatuses.Draft);
            Assert.DoesNotContain("second", edge.Blogs[edge.Blogs.Keys.Max()]);
            now = Now.AddDays(9);
            Assert.Equal(Now.AddDays(1), (await SetAsync(second.PostId, PostStatuses.Published)).PublishedAt);

            await new DeletePostCommandHandler(host.Context, Publisher()).Handle(new DeletePostCommand(second.PostId), CancellationToken.None);
            await new DeletePostCommandHandler(host.Context, Publisher()).Handle(new DeletePostCommand(first.PostId), CancellationToken.None);
            // With the last post gone the content has no blog in it again, and no posts are written
            Assert.DoesNotContain("\"blog\"", edge.Written[edge.Written.Keys.Max()]);
            Assert.DoesNotContain(edge.Written.Keys.Max(), edge.Blogs.Keys);
            await Assert.ThrowsAsync<NotFoundException>(() => new GetPostQueryHandler(host.Context).Handle(new GetPostQuery(first.PostId), CancellationToken.None));
        }

        [Fact]
        public async Task A_photo_that_is_gone_or_not_ready_is_left_out_of_the_page_without_breaking_it()
        {
            var post = await CreateAsync("With photos");
            await UpdateAsync(post, blocks: [new("photo", PhotoId: photoId), new("text", Text: "Words.")], cover: photoId);
            await SetAsync(post.PostId, PostStatuses.Published);

            (await host.Context.Photos.SingleAsync()).Status = PhotoStatus.Processing;
            await host.Context.SaveChangesAsync();
            var blog = await host.Context.PublishedAsync(CancellationToken.None);

            Assert.Null(blog.Posts[0].Cover);
            Assert.Equal(["text"], blog.Posts[0].Blocks.Select(b => b.Type));
        }

        [Fact]
        public async Task An_empty_post_cannot_be_published_and_two_posts_cannot_share_an_address()
        {
            var empty = await CreateAsync("Empty");
            Assert.Equal(SetPostStatusCommandHandler.Empty, (await Assert.ThrowsAsync<ConflictException>(() => SetAsync(empty.PostId, PostStatuses.Published))).Message);

            var again = await CreateAsync("Empty");
            Assert.Equal("empty-2", again.Slug);
            var refused = await Assert.ThrowsAsync<ConflictException>(() => UpdateAsync(again, slug: "empty"));
            Assert.Equal(UpdatePostCommandHandler.SlugTaken, refused.Message);
        }

        [Fact]
        public async Task A_post_can_only_use_this_sites_photos_and_another_site_sees_no_posts()
        {
            var post = await CreateAsync("Mine");
            var refused = await Assert.ThrowsAsync<ConflictException>(() => UpdateAsync(post, blocks: [new("photo", PhotoId: Guid.NewGuid())]));
            Assert.Equal(UpdatePostCommandHandler.NoSuchPhoto, refused.Message);

            var (other, _) = host.AsTenant(new ElysianTenantInfo { Id = "tenant-2", Identifier = "other", Name = "Another Site" });
            Assert.Empty((await new GetPostsQueryHandler(other).Handle(new GetPostsQuery(), CancellationToken.None)).Items);
            await Assert.ThrowsAsync<NotFoundException>(() => new GetPostQueryHandler(other).Handle(new GetPostQuery(post.PostId), CancellationToken.None));
            // The other site can't put this site's photo in a post of its own
            var theirs = await new CreatePostCommandHandler(other).Handle(new CreatePostCommand("Theirs"), CancellationToken.None);
            await Assert.ThrowsAsync<ConflictException>(() => new UpdatePostCommandHandler(other)
                .Handle(new UpdatePostCommand(theirs.PostId, "Theirs", "theirs", null, photoId, []), CancellationToken.None));
        }

        [Theory]
        [InlineData("/booking", true)]
        [InlineData("/booking/mini-session", true)]
        [InlineData("https://example.com/page?x=1", true)]
        [InlineData("//evil.example", false)]
        [InlineData("http://example.com", false)]
        [InlineData("javascript:alert(1)", false)]
        [InlineData("https://user:pw@example.com", false)]
        [InlineData("/a b", false)]
        [InlineData("", false)]
        public void A_button_leads_to_this_site_or_an_https_address(string href, bool allowed) => Assert.Equal(allowed, Posts.IsLink(href));

        [Fact]
        public void Blocks_that_cannot_be_drawn_are_refused_with_words_that_say_which()
        {
            Assert.Empty(Posts.Problems([new("text", Text: "Fine."), new("photo", PhotoId: Guid.NewGuid()), new("quote", Text: "q"), new("button", Label: "Go", Href: "/contact")]));

            Assert.Contains("Block 1 isn't a kind of block", Posts.Problems([new("html", Text: "<b>")])[0]);
            Assert.Contains("Block 1 is empty", Posts.Problems([new("text", Text: "  ")])[0]);
            Assert.Contains("Block 2 has no photo", Posts.Problems([new("text", Text: "a"), new("photo")])[0]);
            Assert.Contains("leads nowhere", Posts.Problems([new("button", Label: "Go", Href: "javascript:alert(1)")])[0]);
            Assert.Contains("too long", Posts.Problems([new("text", Text: new string('a', 5001))])[0]);
            Assert.Contains("can't be shown", Posts.Problems([new("quote", Text: "q", By: "A\nB")])[0]);
            Assert.Contains("up to 60", Posts.Problems([.. Enumerable.Repeat(new PostBlock("text", Text: "a"), 61)])[0]);

            var validator = new UpdatePostCommandValidator();
            Assert.False(validator.Validate(new UpdatePostCommand(Guid.NewGuid(), "T", "Not A Slug", null, null, [])).IsValid);
            Assert.False(validator.Validate(new UpdatePostCommand(Guid.NewGuid(), " ", "ok", null, null, [])).IsValid);
            Assert.True(validator.Validate(new UpdatePostCommand(Guid.NewGuid(), "T", "a-b-2", null, null, null)).IsValid);
        }

        // ---- Helpers

        private TimeProvider Clock()
        {
            var clock = new Mock<TimeProvider>();
            clock.Setup(c => c.GetUtcNow()).Returns(() => now);
            return clock.Object;
        }

        private SiteExtrasPublisher Publisher()
        {
            var accessor = new Mock<IMultiTenantContextAccessor<ElysianTenantInfo>>();
            accessor.Setup(a => a.MultiTenantContext).Returns(() => new MultiTenantContext<ElysianTenantInfo>(Site));
            return new SiteExtrasPublisher(host.Context, platform, edge, accessor.Object, NullLogger<SiteExtrasPublisher>.Instance);
        }

        private Task<PostModel> CreateAsync(string title) => new CreatePostCommandHandler(host.Context).Handle(new CreatePostCommand(title), CancellationToken.None);

        private Task<PostModel> UpdateAsync(PostModel post, IReadOnlyList<PostBlock>? blocks = null, Guid? cover = null, string? slug = null) =>
            new UpdatePostCommandHandler(host.Context, Publisher())
                .Handle(new UpdatePostCommand(post.PostId, post.Title, slug ?? post.Slug, post.Excerpt, cover ?? post.CoverPhotoId, blocks ?? post.Blocks), CancellationToken.None);

        private Task<PostModel> SetAsync(Guid postId, string status) =>
            new SetPostStatusCommandHandler(host.Context, Clock(), Publisher()).Handle(new SetPostStatusCommand(postId, status), CancellationToken.None);

        private async Task<PostModel> PublishedAsync(string title)
        {
            var post = await UpdateAsync(await CreateAsync(title), blocks: [new("text", Text: "Words.")]);
            return await SetAsync(post.PostId, PostStatuses.Published);
        }

        private sealed class Edge : ISiteContentEdge
        {
            public List<string> Calls { get; } = [];
            public Dictionary<int, string> Written { get; } = [];
            public Dictionary<int, string> Blogs { get; } = [];

            public Task WriteVersionAsync(string tenantIdentifier, int version, string templateKey, int templateVersion, string json, CancellationToken cancellationToken)
            {
                Calls.Add($"write {tenantIdentifier} {version} {templateKey}@{templateVersion}");
                Written[version] = json;
                return Task.CompletedTask;
            }

            public Task WriteBlogAsync(string tenantIdentifier, int version, string json, CancellationToken cancellationToken)
            {
                Calls.Add($"blog {tenantIdentifier} {version}");
                Blogs[version] = json;
                return Task.CompletedTask;
            }

            public Task PointToVersionAsync(string tenantIdentifier, int version, CancellationToken cancellationToken)
            {
                Calls.Add($"point {tenantIdentifier} {version}");
                return Task.CompletedTask;
            }
        }
    }
}
