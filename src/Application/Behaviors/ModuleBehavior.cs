using Elysian.Application.Exceptions;
using Elysian.Application.Interfaces;
using Elysian.Domain.Data;
using Elysian.Domain.Platforms;
using Finbuckle.MultiTenant.Abstractions;
using MediatR;

namespace Elysian.Application.Behaviors
{
    /// <summary>
    /// Rejects a request whose module the tenant doesn't have, before authorization, the handler or any
    /// external call runs. A part of the studio the tenant's kind of site doesn't have is refused the same way.
    /// </summary>
    public class ModuleBehavior<TRequest, TResponse>(ITenantModuleService tenantModuleService,
        IMultiTenantContextAccessor<ElysianTenantInfo>? multiTenantContextAccessor = null) : IPipelineBehavior<TRequest, TResponse> where TRequest : notnull
    {
        public async Task<TResponse> Handle(TRequest request, RequestHandlerDelegate<TResponse> next, CancellationToken cancellationToken)
        {
            // Usually one module; a few features are open to a site with either of two
            var modules = RequestModules.AnyOf(request.GetType());
            if (modules.Count > 0)
            {
                var enabled = false;
                foreach (var module in modules)
                {
                    if (await tenantModuleService.IsEnabledAsync(module, cancellationToken))
                    {
                        enabled = true;
                        break;
                    }
                }

                if (!enabled)
                {
                    throw new ModuleNotEnabledException(modules[0]);
                }
            }

            // Not a module's to say, and so checked whether or not modules are enforced: a stay's or a shop's
            // site has no page for a contract or an invoice to open on
            if (RequestModules.StudioPartOf(request.GetType()) is { } part
                && multiTenantContextAccessor?.MultiTenantContext?.TenantInfo is { } tenant && !PlatformCatalog.Of(tenant.Platform).HasStudioPart(part))
            {
                throw new ModuleNotEnabledException(part);
            }

            return await next(cancellationToken);
        }
    }
}
