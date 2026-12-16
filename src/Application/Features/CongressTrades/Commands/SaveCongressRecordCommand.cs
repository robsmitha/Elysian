using Elysian.Domain.Data;
using Elysian.Application.Interfaces;
using Elysian.Infrastructure.Context;
using Elysian.Infrastructure.Settings;
using Finbuckle.MultiTenant.Abstractions;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Elysian.Application.Features.CongressTrades.Commands
{
    /// <summary>
    /// The hourly job behind the trades (robsmitha.com docs/congress-trades-plan.md, Phases 2 to 5): members and
    /// who traded, votes, committees, lobbying, then the links. Each step reads its source only when what it saved
    /// is old enough, and stays within its own per-run limits; one failing never stops the others. Only for the
    /// sites in CongressTrades:Tenants, like the trades themselves.
    /// </summary>
    public record SaveCongressRecordCommand : IRequest<string>;

    public class SaveCongressRecordCommandHandler(ElysianContext context, PlatformContext platform, ISender sender,
        IOptions<CongressTradesSettings> settings, IMultiTenantContextAccessor<ElysianTenantInfo> tenants, TimeProvider clock,
        ILogger<SaveCongressRecordCommandHandler> logger) : IRequestHandler<SaveCongressRecordCommand, string>
    {
        /// <summary>Lobbying reports come in quarterly; looking a few times a day is plenty</summary>
        public static readonly TimeSpan LobbyingEvery = TimeSpan.FromHours(6);

        /// <summary>The links are worked out again this often, and sooner when a trade has none yet</summary>
        public static readonly TimeSpan LinksEvery = TimeSpan.FromHours(3);

        public async Task<string> Handle(SaveCongressRecordCommand request, CancellationToken cancellationToken)
        {
            var tenant = tenants.MultiTenantContext?.TenantInfo?.Identifier;
            if (tenant == null || !settings.Value.Tenants.Contains(tenant, StringComparer.OrdinalIgnoreCase))
            {
                logger.LogInformation("Congress record: {Line}", SaveCongressTradesCommandHandler.NotLicensed);
                return SaveCongressTradesCommandHandler.NotLicensed;
            }

            var now = clock.GetUtcNow();
            var parts = new List<string>
            {
                await StepAsync("members", new SaveCongressMembersCommand(), cancellationToken),
                await StepAsync("votes", new SaveCongressVotesCommand(), cancellationToken),
                await StepAsync("committees", new SaveCongressCommitteesCommand(), cancellationToken),
            };

            var lobbying = await CongressSources.RunAsync(platform, CongressSources.Lobbying, cancellationToken);
            if (!CongressSources.Fresh(lobbying, now, LobbyingEvery)) parts.Add(await StepAsync("lobbying", new SaveLobbyingCommand(), cancellationToken));

            // The links read this site's own approvals, so when they were worked out is kept on its trades
            var stale = now - LinksEvery;
            if (await context.CongressTrades.AnyAsync(t => t.RelatedAt == null || t.RelatedAt < stale, cancellationToken))
            {
                parts.Add(await StepAsync("links", new SaveTradeLinksCommand(), cancellationToken));
            }
            return string.Join(" | ", parts);
        }

        private async Task<string> StepAsync(string step, IRequest<string> command, CancellationToken cancellationToken)
        {
            try
            {
                return $"{step}: {await sender.Send(command, cancellationToken)}";
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                // The type only: a message can carry a name from the data
                logger.LogError("Congress record: the {Step} step failed ({Error})", step, ex.GetType().Name);
                context.ChangeTracker.Clear();
                platform.ChangeTracker.Clear();
                return $"{step} failed";
            }
        }
    }
}
