using Elysian.Application.Behaviors;
using Elysian.Application.Exceptions;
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
            new(post.PostId, post.Slug, post.Title, post.Excerpt, post.CoverPhotoId, Posts.BlocksOf(post), post.SeoTitle, post.SeoDescription, post.Status,
                post.PublishedAt, post.ModifiedAt, onSite ?? (publisher == null || await publisher.IsCurrentAsync(cancellationToken)),
                await context.PrimaryUrlAsync(cancellationToken));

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
    [Authorize(Policy = PolicyNames.SiteWrite)]
    public record UpdatePostCommand(Guid PostId, string? Title, string? Slug, string? Excerpt, Guid? CoverPhotoId, IReadOnlyList<PostBlock>? Blocks,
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
            RuleFor(v => v.Blocks).Custom((blocks, validation) =>
            {
                foreach (var problem in Posts.Problems(blocks))
                {
                    validation.AddFailure(nameof(UpdatePostCommand.Blocks), problem);
                }
            });
        }
    }

    public class UpdatePostCommandHandler(ElysianContext context, SiteExtrasPublisher? publisher = null) : IRequestHandler<UpdatePostCommand, PostModel>
    {
        public const string SlugTaken = "Another post already has that address. Choose a different one.";
        public const string NoSuchPhoto = "A photo in this post isn't in your library any more. Choose another or remove it.";

        public async Task<PostModel> Handle(UpdatePostCommand request, CancellationToken cancellationToken)
        {
            var post = await context.PostAsync(request.PostId, cancellationToken);
            var blocks = Posts.Clean(request.Blocks);

            if (request.Slug != post.Slug && await context.Posts.AnyAsync(p => p.PostId != post.PostId && p.Slug == request.Slug, cancellationToken))
            {
                throw new ConflictException(SlugTaken);
            }
            // Only this site's photos: the tenant filter leaves out everyone else's
            var photoIds = blocks.Select(b => b.PhotoId).Append(request.CoverPhotoId).OfType<Guid>().Distinct().ToList();
            if (photoIds.Count > 0 && await context.Photos.CountAsync(p => photoIds.Contains(p.PhotoId), cancellationToken) != photoIds.Count)
            {
                throw new ConflictException(NoSuchPhoto);
            }

            post.Title = SiteTestimonials.CleanLine(request.Title)!;
            post.Slug = request.Slug!;
            post.Excerpt = SiteTestimonials.CleanLine(request.Excerpt);
            post.CoverPhotoId = request.CoverPhotoId;
            post.BlocksJson = Posts.ToJson(blocks);
            post.SeoTitle = SiteTestimonials.CleanLine(request.SeoTitle);
            post.SeoDescription = SiteTestimonials.CleanLine(request.SeoDescription);
            await context.SaveChangesAsync(cancellationToken);

            bool? onSite = post.Status == PostStatuses.Published && publisher != null ? await publisher.PublishAsync(cancellationToken) : null;
            return await context.ToPostModelAsync(post, publisher, onSite, cancellationToken);
        }
    }

    /// <summary>Puts a post on the site, or takes it down. Its words are whatever was last saved.</summary>
    [Authorize(Policy = PolicyNames.SiteWrite)]
    public record SetPostStatusCommand(Guid PostId, string? Status) : IRequest<PostModel>;

    public class SetPostStatusCommandValidator : AbstractValidator<SetPostStatusCommand>
    {
        public SetPostStatusCommandValidator() =>
            RuleFor(v => v.Status).Must(s => s is PostStatuses.Draft or PostStatuses.Published).WithMessage("Choose to publish it or to take it down.");
    }

    public class SetPostStatusCommandHandler(ElysianContext context, TimeProvider timeProvider, SiteExtrasPublisher? publisher = null)
        : IRequestHandler<SetPostStatusCommand, PostModel>
    {
        public const string Empty = "This post has nothing in it yet. Add some words or a photo, save, then publish.";

        public async Task<PostModel> Handle(SetPostStatusCommand request, CancellationToken cancellationToken)
        {
            var post = await context.PostAsync(request.PostId, cancellationToken);
            if (post.Status != request.Status)
            {
                if (request.Status == PostStatuses.Published)
                {
                    if (Posts.BlocksOf(post).Count == 0)
                    {
                        throw new ConflictException(Empty);
                    }
                    if (await context.Posts.CountAsync(p => p.Status == PostStatuses.Published, cancellationToken) >= Post.MaxPublished)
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
