using Elysian.Application.Exceptions;
using Elysian.Application.Features.Sites;
using Elysian.Domain.Security;
using Elysian.Infrastructure.Context;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace Elysian.Application.Features.Testimonials.Queries
{
    /// <summary>
    /// Every testimonial the site has, waiting ones first, then the ones shown in the site's order, then the
    /// hidden; and the clients who were asked and haven't answered
    /// </summary>
    [Authorize(Policy = PolicyNames.SiteRead)]
    public record GetTestimonialsQuery : IRequest<TestimonialsModel>;

    public class GetTestimonialsQueryHandler(ElysianContext context, TimeProvider timeProvider, SiteExtrasPublisher? publisher = null)
        : IRequestHandler<GetTestimonialsQuery, TestimonialsModel>
    {
        public Task<TestimonialsModel> Handle(GetTestimonialsQuery request, CancellationToken cancellationToken) =>
            context.ToTestimonialsModelAsync(timeProvider, publisher, null, cancellationToken);
    }

    public static class TestimonialReads
    {
        /// <param name="onSite">What a change that just published answered, or null to work it out</param>
        public static async Task<TestimonialsModel> ToTestimonialsModelAsync(this ElysianContext context, TimeProvider timeProvider,
            SiteExtrasPublisher? publisher, bool? onSite, CancellationToken cancellationToken)
        {
            var rows = await context.Testimonials.AsNoTracking().ToListAsync(cancellationToken);
            static int Rank(string status) => status switch
            {
                Domain.Constants.TestimonialStatuses.Waiting => 0,
                Domain.Constants.TestimonialStatuses.Shown => 1,
                _ => 2,
            };
            var items = rows.OrderBy(t => Rank(t.Status)).ThenBy(t => t.SortOrder).ThenBy(t => t.CreatedAt).Select(t => t.ToModel()).ToList();

            var now = timeProvider.GetUtcNow();
            var asked = await context.TestimonialRequests.AsNoTracking()
                .Where(r => r.AnsweredAt == null && r.ExpiresAt > now)
                .OrderByDescending(r => r.CreatedAt)
                .Select(r => new TestimonialRequestModel(r.RequestId, r.Name, r.Email, r.CreatedAt, r.ExpiresAt))
                .ToListAsync(cancellationToken);

            onSite ??= publisher != null && await publisher.IsCurrentAsync(cancellationToken);
            return new TestimonialsModel(items, asked, onSite.Value, await context.PrimaryUrlAsync(cancellationToken) != null);
        }
    }

    /// <summary>
    /// What the page a client is sent to shows before they write: who is asking and who they are. Open to
    /// whoever holds the link. A link that is used, expired or unknown is "not found", with no hint of which.
    /// </summary>
    public record GetTestimonialRequestQuery(string? Token) : IRequest<TestimonialAskModel>
    {
        public override string ToString() => nameof(GetTestimonialRequestQuery);
    }

    public sealed record TestimonialAskModel(string Name);

    public class GetTestimonialRequestQueryHandler(ElysianContext context, TimeProvider timeProvider)
        : IRequestHandler<GetTestimonialRequestQuery, TestimonialAskModel>
    {
        public const string NotFound = "This link has been used or has expired.";

        public async Task<TestimonialAskModel> Handle(GetTestimonialRequestQuery request, CancellationToken cancellationToken)
        {
            var asked = await context.OpenRequestAsync(request.Token, timeProvider.GetUtcNow(), cancellationToken)
                ?? throw new NotFoundException(NotFound);
            return new TestimonialAskModel(asked.Name);
        }
    }
}
