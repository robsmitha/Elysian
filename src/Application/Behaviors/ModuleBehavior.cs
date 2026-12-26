using Elysian.Application.Exceptions;
using Elysian.Application.Interfaces;
using MediatR;

namespace Elysian.Application.Behaviors
{
    /// <summary>
    /// Rejects a request whose module the tenant doesn't have, before authorization, the handler or any
    /// external call runs.
    /// </summary>
    public class ModuleBehavior<TRequest, TResponse>(ITenantModuleService tenantModuleService) : IPipelineBehavior<TRequest, TResponse> where TRequest : notnull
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

            return await next(cancellationToken);
        }
    }
}
