using System.Text.Json;
using Elysian.Application.Behaviors;
using Elysian.Application.Exceptions;
using Elysian.Application.Features.RichText;
using Elysian.Application.Features.Sites;
using Elysian.Application.Features.Testimonials;
using Elysian.Domain.Data;
using Elysian.Domain.Security;
using Elysian.Infrastructure.Context;
using FluentValidation;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace Elysian.Application.Features.Blog
{
    public static class PostReads
    {
        public static async Task<PostModel> ToPostModelAsync(this ElysianContext context, Post post, SiteExtrasPublisher? publisher, bool? onSite, CancellationToken cancellationToken) =>
            new(post.PostId, post.Slug, post.Title, post.Excerpt, post.CoverPhotoId, RichText.RichText.ElementOf(Posts.BodyOf(post)), post.SeoTitle, post.SeoDescription, post.Status,
                post.PublishedAt, post.ModifiedAt, onSite ?? (publisher == null || await publisher.IsCurrentAsync(cancellationToken)),
                await context.PrimaryUrlAsync(cancellationToken), post.PublishAt, post.IsSample);

        public static async Task<Post> PostAsync(this ElysianContext context, Guid postId, CancellationToken cancellationToken) =>
            await context.Posts.FirstOrDefaultAsync(p => p.PostId == postId, cancellationToken) ?? throw new NotFoundException(Posts.NotFound);
    }

    /// <summary>Every post, drafts too, newest first</summary>
    [Authorize(Policy = PolicyNames.SiteRead)]
    public record GetPostsQuery : IRequest<PostsModel>;

    public class GetPostsQueryHandler(ElysianContext context, SiteExtrasPublisher? publisher = null) : IRequestHandler<GetPostsQuery, PostsModel>
    {
        public async Task<PostsModel> Handle(GetPostsQuery request, CancellationToken cancellationToken)
        {
            var posts = await context.Posts.AsNoTracking().OrderByDescending(p => p.PublishedAt ?? p.CreatedAt).ToListAsync(cancellationToken);
            return new PostsModel([.. posts.Select(p => p.ToSummary())], publisher == null || await publisher.IsCurrentAsync(cancellationToken),
                await context.PrimaryUrlAsync(cancellationToken));
        }
    }

    [Authorize(Policy = PolicyNames.SiteRead)]
    public record GetPostQuery(Guid PostId) : IRequest<PostModel>;

    public class GetPostQueryHandler(ElysianContext context, SiteExtrasPublisher? publisher = null) : IRequestHandler<GetPostQuery, PostModel>
    {
        public async Task<PostModel> Handle(GetPostQuery request, CancellationToken cancellationToken) =>
            await context.ToPostModelAsync(await context.PostAsync(request.PostId, cancellationToken), publisher, null, cancellationToken);
    }

    public static class PostRules
    {
        public static void Title<T>(IRuleBuilderInitial<T, string?> rule) => rule
            .Must(t => SiteTestimonials.CleanLine(t) != null).WithMessage("Give the post a title.")
            .Must(t => (SiteTestimonials.CleanLine(t)?.Length ?? 0) <= Post.MaxTitleLength).WithMessage($"A title must be {Post.MaxTitleLength} characters or fewer.")
            .Must(t => !(t ?? string.Empty).Any(char.IsControl)).WithMessage("A title must be a single line.");

        public static void Line<T>(IRuleBuilderInitial<T, string?> rule, int max, string what) => rule
            .Must(t => (SiteTestimonials.CleanLine(t)?.Length ?? 0) <= max).WithMessage($"{what} must be {max} characters or fewer.")
            .Must(t => !(t ?? string.Empty).Any(char.IsControl)).WithMessage($"{what} must be a single line.");
    }

    /// <summary>Starts a post as a draft with a title. Nothing about the site changes.</summary>
    [Authorize(Policy = PolicyNames.SiteWrite)]
    public record CreatePostCommand(string? Title) : IRequest<PostModel>;

    public class CreatePostCommandValidator : AbstractValidator<CreatePostCommand>
    {
        public CreatePostCommandValidator() => PostRules.Title(RuleFor(v => v.Title));
    }

    public class CreatePostCommandHandler(ElysianContext context) : IRequestHandler<CreatePostCommand, PostModel>
    {
        public async Task<PostModel> Handle(CreatePostCommand request, CancellationToken cancellationToken)
        {
            var title = SiteTestimonials.CleanLine(request.Title)!;
            var post = new Post
            {
                PostId = Guid.NewGuid(),
                Title = title,
                Slug = await context.UniqueSlugAsync(Posts.SlugFrom(title), null, cancellationToken),
                BlocksJson = "[]",
                Status = PostStatuses.Draft,
            };
            context.Posts.Add(post);
            await context.SaveChangesAsync(cancellationToken);
            return await context.ToPostModelAsync(post, null, true, cancellationToken);
        }
    }

    /// <summary>
    /// Saves a post's words and photos. A published post is on the site as soon as this returns; a draft
    /// changes nothing a visitor sees.
    /// </summary>
    /// <param name="Body">The body as one document (the "blog" kind of formatted words); null or empty for none yet</param>
    [Authorize(Policy = PolicyNames.SiteWrite)]
    public record UpdatePostCommand(Guid PostId, string? Title, string? Slug, string? Excerpt, Guid? CoverPhotoId, JsonElement? Body,
        string? SeoTitle = null, string? SeoDescription = null) : IRequest<PostModel>;

    public class UpdatePostCommandValidator : AbstractValidator<UpdatePostCommand>
    {
        public UpdatePostCommandValidator()
        {
            PostRules.Title(RuleFor(v => v.Title));
            RuleFor(v => v.Slug).Must(Posts.IsSlug).WithMessage("The address can have lower-case letters, numbers and single hyphens, such as a-day-at-the-coast.");
            PostRules.Line(RuleFor(v => v.Excerpt), Post.MaxExcerptLength, "The summary");
            PostRules.Line(RuleFor(v => v.SeoTitle), Post.MaxSeoTitleLength, "The search title");
            PostRules.Line(RuleFor(v => v.SeoDescription), Post.MaxSeoDescriptionLength, "The search description");
            RuleFor(v => v.Body).Document(RichTextPreset.Blog, Posts.BodyOptions);
        }
    }

    public class UpdatePostCommandHandler(ElysianContext context, SiteExtrasPublisher? publisher = null) : IRequestHandler<UpdatePostCommand, PostModel>
    {
        public const string SlugTaken = "Another post already has that address. Choose a different one.";
        public const string NoSuchPhoto = "A photo in this post isn't in your library any more. Choose another or remove it.";

        public async Task<PostModel> Handle(UpdatePostCommand request, CancellationToken cancellationToken)
        {
            var post = await context.PostAsync(request.PostId, cancellationToken);
            var body = RichText.RichText.Parse(request.Body, RichTextPreset.Blog, Posts.BodyOptions);
            if (!body.Ok)
            {
                // The validator says why; this is for a caller that came round it
                throw new ConflictException(body.Problems[0]);
            }

            if (request.Slug != post.Slug && await context.Posts.AnyAsync(p => p.PostId != post.PostId && p.Slug == request.Slug, cancellationToken))
            {
                throw new ConflictException(SlugTaken);
            }
            // Only this site's photos: the tenant filter leaves out everyone else's
            var photoIds = RichText.RichText.PhotoIds(body.Doc).Select(id => (Guid?)id).Append(request.CoverPhotoId).OfType<Guid>().Distinct().ToList();
            if (photoIds.Count > 0 && await context.Photos.CountAsync(p => photoIds.Contains(p.PhotoId), cancellationToken) != photoIds.Count)
            {
                throw new ConflictException(NoSuchPhoto);
            }

            post.Title = SiteTestimonials.CleanLine(request.Title)!;
            post.Slug = request.Slug!;
            post.Excerpt = SiteTestimonials.CleanLine(request.Excerpt);
            post.CoverPhotoId = request.CoverPhotoId;
            post.Body = body.Doc?.Json;
            // Its old blocks, if it had any, were read into the document that was just saved
            post.BlocksJson = "[]";
            post.SeoTitle = SiteTestimonials.CleanLine(request.SeoTitle);
            post.SeoDescription = SiteTestimonials.CleanLine(request.SeoDescription);
            // Whoever edits a sample has made it their own, and their own post has nobody else's photo on it
            (post.IsSample, post.SampleCover) = (false, null);
            await context.SaveChangesAsync(cancellationToken);

            bool? onSite = post.Status == PostStatuses.Published && publisher != null ? await publisher.PublishAsync(cancellationToken) : null;
            return await context.ToPostModelAsync(post, publisher, onSite, cancellationToken);
        }
    }

    /// <summary>Puts a post on the site, or takes it down. Its words are whatever was last saved.</summary>
    [Authorize(Policy = PolicyNames.SiteWrite)]
    /// <param name="PublishAt">With the status "scheduled": when it is to go on the site</param>
    public record SetPostStatusCommand(Guid PostId, string? Status, DateTimeOffset? PublishAt = null) : IRequest<PostModel>;

    public class SetPostStatusCommandValidator : AbstractValidator<SetPostStatusCommand>
    {
        public SetPostStatusCommandValidator() =>
            RuleFor(v => v.Status).Must(s => s is PostStatuses.Draft or PostStatuses.Published or PostStatuses.Scheduled).WithMessage("Choose to publish it, to schedule it or to take it down.");
    }

    public class SetPostStatusCommandHandler(ElysianContext context, TimeProvider timeProvider, SiteExtrasPublisher? publisher = null)
        : IRequestHandler<SetPostStatusCommand, PostModel>
    {
        public const string Empty = "This post has nothing in it yet. Add some words or a photo, save, then publish.";
        public const string NoTime = "Choose a day and time in the next year for it to go on your site.";

        public async Task<PostModel> Handle(SetPostStatusCommand request, CancellationToken cancellationToken)
        {
            var post = await context.PostAsync(request.PostId, cancellationToken);
            var now = timeProvider.GetUtcNow();
            if (request.Status == PostStatuses.Scheduled)
            {
                if (request.PublishAt is not { } at || at <= now || at > now.AddYears(1))
                {
                    throw new ConflictException(NoTime);
                }
                if (Posts.BodyOf(post) == null)
                {
                    throw new ConflictException(Empty);
                }
                var wasOnSite = post.Status == PostStatuses.Published;
                post.Status = PostStatuses.Scheduled;
                post.PublishAt = at;
                post.PublishedAt = null;
                await context.SaveChangesAsync(cancellationToken);
                // Scheduling a post that is on the site takes it down until its time
                bool? shown = wasOnSite && publisher != null ? await publisher.PublishAsync(cancellationToken) : null;
                return await context.ToPostModelAsync(post, publisher, shown, cancellationToken);
            }
            if (post.Status != request.Status)
            {
                post.PublishAt = null;
                if (request.Status == PostStatuses.Published)
                {
                    if (Posts.BodyOf(post) == null)
                    {
                        throw new ConflictException(Empty);
                    }
                    if (!post.IsSample && await context.Posts.CountAsync(p => p.Status == PostStatuses.Published && !p.IsSample, cancellationToken) >= Post.MaxPublished)
                    {
                        throw new ConflictException(Posts.TooMany);
                    }
                    post.PublishedAt ??= timeProvider.GetUtcNow();
                }
                post.Status = request.Status!;
                await context.SaveChangesAsync(cancellationToken);
            }
            var onSite = publisher == null || await publisher.PublishAsync(cancellationToken);
            return await context.ToPostModelAsync(post, publisher, onSite, cancellationToken);
        }
    }

    /// <summary>
    /// Puts the site's scheduled posts whose time has come on the site. Run every quarter of an hour for each
    /// site with photos (<see cref="Platform.TenantJobCatalog.BlogPublish"/>). Sent by the host's tenant-jobs
    /// queue, never from a route, so it carries no [Authorize]. Safe to run twice: a post it published is
    /// no longer scheduled. A site that can't be republished just now keeps the posts marked published, and
    /// the admin app says the site isn't showing them yet, as it does for any change.
    /// </summary>
    public record PublishDuePostsCommand : IRequest<string>;

    public class PublishDuePostsCommandHandler(ElysianContext context, TimeProvider timeProvider, SiteExtrasPublisher? publisher = null) : IRequestHandler<PublishDuePostsCommand, string>
    {
        public async Task<string> Handle(PublishDuePostsCommand request, CancellationToken cancellationToken)
        {
            var now = timeProvider.GetUtcNow();
            var due = await context.Posts.Where(p => p.Status == PostStatuses.Scheduled && p.PublishAt != null && p.PublishAt <= now).OrderBy(p => p.PublishAt).ToListAsync(cancellationToken);
            if (due.Count == 0)
            {
                // Nothing is due. This is also the one job that visits every site with photos every few
                // minutes, so it is where a site with its own code is put back in step with the edge.
                return publisher == null || await publisher.CatchUpAsync(cancellationToken) ? "Published 0 posts" : "Published 0 posts, and the site could not be brought up to date";
            }
            var room = Post.MaxPublished - await context.Posts.CountAsync(p => p.Status == PostStatuses.Published && !p.IsSample, cancellationToken);
            var going = due.Take(Math.Max(0, room)).ToList();
            foreach (var post in going)
            {
                post.Status = PostStatuses.Published;
                post.PublishedAt = post.PublishAt;
                post.PublishAt = null;
            }
            await context.SaveChangesAsync(cancellationToken);
            var onSite = going.Count == 0 || publisher == null || await publisher.PublishAsync(cancellationToken);
            return $"Published {going.Count} posts{(onSite ? string.Empty : ", and the site could not be republished")}{(going.Count < due.Count ? $"; {due.Count - going.Count} wait for room" : string.Empty)}";
        }
    }

    /// <summary>Deletes a post for good. A published one comes off the site.</summary>
    [Authorize(Policy = PolicyNames.SiteWrite)]
    public record DeletePostCommand(Guid PostId) : IRequest<bool>;

    public class DeletePostCommandHandler(ElysianContext context, SiteExtrasPublisher? publisher = null) : IRequestHandler<DeletePostCommand, bool>
    {
        public async Task<bool> Handle(DeletePostCommand request, CancellationToken cancellationToken)
        {
            var post = await context.PostAsync(request.PostId, cancellationToken);
            var wasPublished = post.Status == PostStatuses.Published;
            context.Posts.Remove(post);
            await context.SaveChangesAsync(cancellationToken);
            if (wasPublished && publisher != null)
            {
                await publisher.PublishAsync(cancellationToken);
            }
            return true;
        }
    }
}
