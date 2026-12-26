using Elysian.Application.Features.Testimonials;
using MediatR;

namespace Elysian.Application.Features.Stays
{
    /// <summary>
    /// Puts a stays site back in step with its properties when nothing the owner did would have: the "from"
    /// price on a card is the least a night costs from today on, so it changes by itself the day a cheaper
    /// season ends. Run every hour for each stays site (<see cref="Platform.TenantJobCatalog.StayRefresh"/>).
    /// Sent by the host's tenant-jobs queue, never from a route, so it carries no [Authorize]. A site that
    /// already shows today's properties is read and left alone: nothing is published and no page is redrawn.
    /// </summary>
    public record RefreshStaySiteCommand : IRequest<string>;

    /// <param name="publisher">Left out on a host with no edge: there is then no site to keep in step</param>
    public class RefreshStaySiteCommandHandler(SiteExtrasPublisher? publisher = null) : IRequestHandler<RefreshStaySiteCommand, string>
    {
        public async Task<string> Handle(RefreshStaySiteCommand request, CancellationToken cancellationToken) =>
            publisher == null ? "No edge to publish to"
                : await publisher.PublishAsync(cancellationToken) ? "The site shows today's properties"
                : "The site could not be brought up to date";
    }
}
