using Elysian.Application.Exceptions;
using Elysian.Application.Features.Placements.Models;
using Elysian.Application.Features.Platform;
using Elysian.Application.Features.Samples;
using Elysian.Application.Features.Testimonials;
using Elysian.Application.Interfaces;
using Elysian.Domain.Constants;
using Elysian.Domain.Data;
using Elysian.Domain.Platforms;
using Elysian.Domain.Security;
using Elysian.Infrastructure.Context;
using Elysian.Infrastructure.Services;
using Elysian.Infrastructure.Settings;
using Finbuckle.MultiTenant.Abstractions;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Elysian.Application.Features.Sandbox
{
    /// <summary>A site's sandbox, as the admin app shows it. Asked for from either side.</summary>
    /// <param name="Offered">The site can have one. False, and nothing else filled in, for a site that can't.</param>
    /// <param name="Site">The real site's identifier</param>
    /// <param name="Sandbox">The sandbox's identifier, once there is one</param>
    /// <param name="State">One of <see cref="SandboxStates"/>; null before there is one</param>
    /// <param name="CopiedAt">When the real site was last copied into it</param>
    /// <param name="Address">Where its public site is, with the scheme</param>
    /// <param name="Emails">Who its emails go to</param>
    public sealed record SiteSandboxModel(bool Offered, string? Site = null, string? Sandbox = null, string? State = null,
        DateTimeOffset? CopiedAt = null, string? Address = null, IReadOnlyList<string>? Emails = null)
    {
        public static readonly SiteSandboxModel None = new(false);
    }

    /// <summary>What the requests here share: the two sites, and setting a copy going</summary>
    public class SiteSandboxReader(PlatformContext platform, IMultiTenantContextAccessor<ElysianTenantInfo> tenants, IOptions<SandboxSettings> settings,
        TimeProvider timeProvider)
    {
        /// <summary>A copy that has said nothing for this long has died, and can be asked for again</summary>
        public static readonly TimeSpan GivenUpAfter = TimeSpan.FromMinutes(20);

        public ElysianTenantInfo Tenant => tenants.MultiTenantContext.TenantInfo!;

        public bool Offers(ElysianTenantInfo site) => SiteSandboxes.CanHaveOne(site) && settings.Value.Allows(site.Identifier);

        /// <summary>The real site and its sandbox, read afresh, whichever of the two this request is in</summary>
        public async Task<(ElysianTenantInfo? Site, ElysianTenantInfo? Sandbox)> BothAsync(CancellationToken cancellationToken)
        {
            var siteId = SiteSandboxes.IsSandbox(Tenant) ? Tenant.SandboxOf : Tenant.Id;
            var rows = await platform.Tenants.Where(t => t.Id == siteId || t.SandboxOf == siteId).ToListAsync(cancellationToken);
            return (rows.FirstOrDefault(t => t.Id == siteId), rows.FirstOrDefault(t => t.SandboxOf == siteId));
        }

        public bool Stuck(ElysianTenantInfo sandbox) => sandbox.SandboxState == SandboxStates.Copying
            && (sandbox.SandboxAskedAt == null || sandbox.SandboxAskedAt < timeProvider.GetUtcNow() - GivenUpAfter);

        public async Task<SiteSandboxModel> ModelAsync(CancellationToken cancellationToken)
        {
            var (site, sandbox) = await BothAsync(cancellationToken);
            if (site == null || !Offers(site))
            {
                return SiteSandboxModel.None;
            }

            var emails = (await platform.TenantMemberships.AsNoTracking()
                    .Where(m => m.TenantId == site.Id && m.Email != null && (m.Role == RoleNames.Owner || m.Role == RoleNames.Editor))
                    .OrderBy(m => m.TenantMembershipId).Select(m => new { m.Email, m.Role }).ToListAsync(cancellationToken))
                .OrderBy(m => m.Role == RoleNames.Owner ? 0 : 1).Select(m => m.Email!).Distinct(StringComparer.OrdinalIgnoreCase)
                .Take(SandboxEmailService.MaxRecipients).ToList();
            if (sandbox == null)
            {
                return new SiteSandboxModel(true, site.Identifier, Emails: emails);
            }

            var host = await platform.TenantDomains.AsNoTracking().Where(d => d.TenantId == sandbox.Id && d.IsPrimary).Select(d => d.Host).FirstOrDefaultAsync(cancellationToken);
            return new SiteSandboxModel(true, site.Identifier, sandbox.Identifier, Stuck(sandbox) ? SandboxStates.Failed : sandbox.SandboxState,
                sandbox.SandboxCopiedAt, host == null ? null : TenantHosts.Url(host), emails);
        }
    }

    [Authorize]
    public record GetSiteSandboxQuery : IRequest<SiteSandboxModel>;

    public class GetSiteSandboxQueryHandler(SiteSandboxReader reader) : IRequestHandler<GetSiteSandboxQuery, SiteSandboxModel>
    {
        public Task<SiteSandboxModel> Handle(GetSiteSandboxQuery request, CancellationToken cancellationToken) => reader.ModelAsync(cancellationToken);
    }

    /// <summary>
    /// Makes the site's sandbox the first time somebody asks for it, and tries again when the last copy didn't
    /// finish. With one that is there or on its way it changes nothing. The copying itself is a queued job
    /// (<see cref="CopySiteToSandboxCommand"/>).
    /// </summary>
    [Authorize]
    [NotInSandbox("Another sandbox can't be made")]
    public record PrepareSandboxCommand : IRequest<SiteSandboxModel>;

    public class PrepareSandboxCommandHandler(PlatformContext platform, SiteSandboxReader reader, ITenantJobQueue queue, TimeProvider timeProvider,
        IClaimsPrincipalAccessor claimsPrincipalAccessor, IOptions<PlatformDomainSettings> domains, ILogger<PrepareSandboxCommandHandler> logger)
        : IRequestHandler<PrepareSandboxCommand, SiteSandboxModel>
    {
        public async Task<SiteSandboxModel> Handle(PrepareSandboxCommand request, CancellationToken cancellationToken)
        {
            var (site, sandbox) = await reader.BothAsync(cancellationToken);
            if (site == null || !reader.Offers(site))
            {
                throw new ConflictException("This site doesn't have a sandbox.");
            }

            if (sandbox != null && sandbox.SandboxState != SandboxStates.Failed && !reader.Stuck(sandbox))
            {
                return await reader.ModelAsync(cancellationToken);
            }

            var now = timeProvider.GetUtcNow();
            if (sandbox == null)
            {
                sandbox = await AddAsync(site, now, cancellationToken);
            }
            (sandbox.SandboxState, sandbox.SandboxAskedAt) = (SandboxStates.Copying, now);
            try
            {
                await platform.SaveChangesAsync(cancellationToken);
            }
            catch (DbUpdateException ex) when (sandbox.SandboxCopiedAt == null)
            {
                // Two people, or two taps, at once: the database lets one sandbox through for a site
                platform.ChangeTracker.Clear();
                if ((await reader.BothAsync(cancellationToken)).Sandbox == null)
                {
                    throw;
                }
                logger.LogInformation(ex, "{Site}'s sandbox was being made already", site.Identifier);
                return await reader.ModelAsync(cancellationToken);
            }

            await queue.EnqueueAsync(new TenantJobMessage(sandbox.Identifier!, TenantJobCatalog.SandboxCopy), cancellationToken);
            return await reader.ModelAsync(cancellationToken);
        }

        private async Task<ElysianTenantInfo> AddAsync(ElysianTenantInfo site, DateTimeOffset now, CancellationToken cancellationToken)
        {
            var identifier = SiteSandboxes.IdentifierFor(site.Identifier!);
            var address = domains.Value.AddressFor(PlatformCatalog.Of(site.Platform).Key, identifier);
            if (await platform.Tenants.AnyAsync(t => t.Identifier == identifier, cancellationToken)
                || await platform.Merchants.IgnoreQueryFilters().AnyAsync(m => m.MerchantIdentifier == identifier, cancellationToken)
                || address == null || await platform.TenantDomains.AnyAsync(d => d.Host == address, cancellationToken))
            {
                logger.LogError("{Site} can't be given a sandbox: {Identifier} or its address is taken, or its platform has no domain", site.Identifier, identifier);
                throw new ConflictException("Your sandbox couldn't be set up. Please contact support.");
            }

            var actor = claimsPrincipalAccessor.UserId ?? "system";
            var merchant = await platform.Merchants.AsNoTracking().FirstAsync(m => m.MerchantIdentifier == site.Identifier, cancellationToken);
            var sandbox = new ElysianTenantInfo
            {
                Id = Guid.NewGuid().ToString(),
                Identifier = identifier,
                SandboxOf = site.Id,
                Name = site.Name,
                Platform = site.Platform,
                Runtime = site.Runtime,
                Status = site.Status,
                DeleteAfter = site.DeleteAfter,
                TemplateKey = site.TemplateKey,
                TemplateVersion = site.TemplateVersion,
                StorageQuotaGb = site.StorageQuotaGb,
                DeliveryQuotaGb = site.DeliveryQuotaGb,
            };
            platform.Tenants.Add(sandbox);
            platform.Merchants.Add(PlatformContext.Stamp(new Merchant
            {
                MerchantIdentifier = identifier, Name = site.Name ?? identifier, Description = site.Name ?? identifier, WebsiteUrl = string.Empty,
                MerchantTypeId = merchant.MerchantTypeId,
            }, actor, now));
            platform.TenantDomains.Add(PlatformContext.Stamp(new TenantDomain
            {
                TenantId = sandbox.Id, Host = address, Kind = TenantDomainKinds.Subdomain, Status = TenantDomainStatuses.Active, IsPrimary = true,
            }, actor, now));
            // The site's add-ons, and never what pays for them. From here on they follow the site's (PlatformContext).
            foreach (var module in await platform.TenantModules.AsNoTracking().Where(m => m.TenantId == site.Id).ToListAsync(cancellationToken))
            {
                platform.TenantModules.Add(PlatformContext.Stamp(new TenantModule { TenantId = sandbox.Id, ModuleKey = module.ModuleKey, Status = module.Status }, actor, now));
            }
            return sandbox;
        }
    }

    /// <summary>
    /// Empties the sandbox this is sent in and copies the real site into it again. Only an owner, and only from
    /// inside the sandbox: sent in a real site it is refused, and the emptying checks again for itself.
    /// </summary>
    [Authorize(Policy = PolicyNames.MemberWrite)]
    public record StartSandboxOverCommand : IRequest<SiteSandboxModel>;

    public class StartSandboxOverCommandHandler(PlatformContext platform, SiteSandboxReader reader, ITenantJobQueue queue, TimeProvider timeProvider)
        : IRequestHandler<StartSandboxOverCommand, SiteSandboxModel>
    {
        public async Task<SiteSandboxModel> Handle(StartSandboxOverCommand request, CancellationToken cancellationToken)
        {
            var (site, sandbox) = await reader.BothAsync(cancellationToken);
            if (site == null || sandbox == null || sandbox.Id != reader.Tenant.Id)
            {
                throw new ConflictException("Only a sandbox can be started over.");
            }
            if (sandbox.SandboxState == SandboxStates.Copying && !reader.Stuck(sandbox))
            {
                return await reader.ModelAsync(cancellationToken);
            }

            (sandbox.SandboxState, sandbox.SandboxAskedAt) = (SandboxStates.Copying, timeProvider.GetUtcNow());
            await platform.SaveChangesAsync(cancellationToken);
            await queue.EnqueueAsync(new TenantJobMessage(sandbox.Identifier!, TenantJobCatalog.SandboxCopy), cancellationToken);
            return await reader.ModelAsync(cancellationToken);
        }
    }

    /// <summary>
    /// Runs in a sandbox, from the host's queue: empties it, copies its real site's rows and files in, and puts
    /// it on the web. Always starts from empty, so a run that was cut off is finished by running it again.
    /// It carries no [Authorize], and does nothing anywhere but in a sandbox that is waiting to be copied.
    /// </summary>
    [RequiresModule(null)]
    public record CopySiteToSandboxCommand : IRequest<string>;

    public class CopySiteToSandboxCommandHandler(ElysianContext context, PlatformContext platform, DbContextOptions<ElysianContext> options, ITenantDataEraser eraser,
        IMultiTenantContextAccessor<ElysianTenantInfo> tenants, TimeProvider timeProvider, ILogger<CopySiteToSandboxCommandHandler> logger,
        SiteExtrasPublisher publisher, IPhotoStorage? photos = null, IEdgeHostMap? hostMap = null, IEdgeConfigStore? edge = null,
        IPlacementPublishQueue? placements = null, SampleEdge? samples = null) : IRequestHandler<CopySiteToSandboxCommand, string>
    {
        public const string NotWaiting = "Skipped: not a sandbox waiting to be copied";

        public async Task<string> Handle(CopySiteToSandboxCommand request, CancellationToken cancellationToken)
        {
            var current = tenants.MultiTenantContext.TenantInfo!;

            // Read afresh, and held to it: what the message was resolved with may be a moment old
            var sandbox = await platform.Tenants.FirstOrDefaultAsync(t => t.Id == current.Id, cancellationToken);
            if (sandbox?.SandboxOf is not { Length: > 0 } siteId || sandbox.SandboxState is not (SandboxStates.Copying or SandboxStates.Failed))
            {
                logger.LogWarning("Refused to copy a site into {Tenant}: it isn't a sandbox waiting for one", current.Identifier);
                return NotWaiting;
            }
            var site = await platform.Tenants.AsNoTracking().FirstOrDefaultAsync(t => t.Id == siteId && t.SandboxOf == null, cancellationToken)
                ?? throw new InvalidOperationException($"{sandbox.Identifier} is the sandbox of a site that isn't there.");

            try
            {
                var said = await CopyAsync(site, sandbox, current, cancellationToken);
                (sandbox.SandboxState, sandbox.SandboxCopiedAt) = (SandboxStates.Ready, timeProvider.GetUtcNow());
                await platform.SaveChangesAsync(cancellationToken);
                // Last, once it is ready: this is what makes its address answer
                if (hostMap != null)
                {
                    await hostMap.SyncAsync(sandbox.Identifier!, cancellationToken);
                }
                logger.LogInformation("Copied {Site} into its sandbox: {What}", site.Identifier, said);
                return said;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Copying {Site} into its sandbox failed", site.Identifier);
                platform.ChangeTracker.Clear();
                if (await platform.Tenants.FirstOrDefaultAsync(t => t.Id == current.Id, CancellationToken.None) is { } row)
                {
                    row.SandboxState = SandboxStates.Failed;
                    await platform.SaveChangesAsync(CancellationToken.None);
                }
                throw;
            }
        }

        private async Task<string> CopyAsync(ElysianTenantInfo site, ElysianTenantInfo sandbox, ElysianTenantInfo current, CancellationToken cancellationToken)
        {
            var folder = $"{sandbox.Identifier}/";

            // 1. Off the web while it is taken apart
            foreach (var host in await platform.TenantDomains.AsNoTracking().Where(d => d.TenantId == sandbox.Id).Select(d => d.Host).ToListAsync(cancellationToken))
            {
                if (hostMap != null)
                {
                    await hostMap.RemoveAsync(host, cancellationToken);
                }
            }

            // 2. Empty it: its files, then its rows
            var versions = await context.SiteContentVersions.AsNoTracking().Select(v => v.Version).ToListAsync(cancellationToken);
            var version = Math.Max(sandbox.ContentVersion ?? 0, versions.DefaultIfEmpty(0).Max()) + 1;
            if (edge is { IsConfigured: true })
            {
                foreach (var old in versions)
                {
                    await edge.DeleteAsync(EdgeKeys.Content(sandbox.Identifier!, old), cancellationToken);
                }
            }
            if (photos != null)
            {
                await photos.DeleteVariantsAsync(folder, cancellationToken);
                await photos.DeleteOriginalsAsync(folder, cancellationToken);
            }
            var removed = await eraser.EmptySandboxAsync(sandbox.Id!, SandboxTables.Emptied, cancellationToken);
            context.ChangeTracker.Clear();

            // 3. What the site itself is. Its number stays below the one about to be written, so that one is sent.
            var published = false;
            ElysianContext from;
            await using ((from = SandboxCopier.ContextFor(site, options)).ConfigureAwait(false))
            {
                published = await from.SiteContentVersions.AnyAsync(cancellationToken);
                (sandbox.Name, sandbox.TemplateKey, sandbox.TemplateVersion, sandbox.StorageQuotaGb, sandbox.DeliveryQuotaGb, sandbox.Samples, sandbox.ContentVersion) =
                    (site.Name, site.TemplateKey, site.TemplateVersion, site.StorageQuotaGb, site.DeliveryQuotaGb, null, published ? version - 1 : null);
                await platform.SaveChangesAsync(cancellationToken);
                // The rest of this run is in the tenant as it now is
                (current.Name, current.TemplateKey, current.TemplateVersion, current.Samples, current.ContentVersion) =
                    (sandbox.Name, sandbox.TemplateKey, sandbox.TemplateVersion, null, sandbox.ContentVersion);

                // 4. Its rows, then its files. An original that lands is looked up by name, so its row is there first.
                var merchantId = await platform.Merchants.Where(m => m.MerchantIdentifier == sandbox.Identifier).Select(m => m.MerchantId).FirstAsync(cancellationToken);
                var (copier, rows) = await SandboxCopier.CopyAsync(from, context, site, sandbox, merchantId, version, cancellationToken);
                var files = photos == null ? 0 : await photos.CopyFolderAsync($"{site.Identifier}/", folder, copier.Renamed, cancellationToken);

                // 5. On the web: its fixed images, then its pages
                if (placements != null)
                {
                    await placements.SendAsync(new PlacementPublishMessage(sandbox.Identifier!, "sandbox-copied", Force: true), cancellationToken: cancellationToken);
                }
                if (published && !await publisher.PublishAsync(cancellationToken))
                {
                    throw new InvalidOperationException("The sandbox was copied but couldn't be put on the web.");
                }
                if (samples != null)
                {
                    await samples.RefreshAsync(cancellationToken);
                }
                // The publish wrote these through a row of its own
                await platform.Entry(sandbox).ReloadAsync(cancellationToken);
                return $"{removed} rows removed, {rows} rows and {files} files copied";
            }
        }
    }
}
