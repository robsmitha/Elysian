using System.Reflection;
using Elysian.Application.Exceptions;
using Elysian.Domain.Data;
using Elysian.Domain.Platforms;
using Finbuckle.MultiTenant.Abstractions;
using MediatR;

namespace Elysian.Application.Behaviors
{
    /// <summary>
    /// Refuses, in a site's sandbox, a request marked <see cref="NotInSandboxAttribute"/>. Before authorization
    /// and the handler, so nothing outside is reached.
    /// </summary>
    public class SandboxBehavior<TRequest, TResponse>(IMultiTenantContextAccessor<ElysianTenantInfo>? multiTenantContextAccessor = null)
        : IPipelineBehavior<TRequest, TResponse> where TRequest : notnull
    {
        public Task<TResponse> Handle(TRequest request, RequestHandlerDelegate<TResponse> next, CancellationToken cancellationToken)
        {
            if (request.GetType().GetCustomAttribute<NotInSandboxAttribute>() is { } refused
                && SiteSandboxes.IsSandbox(multiTenantContextAccessor?.MultiTenantContext?.TenantInfo))
            {
                throw new ConflictException(refused.Message);
            }
            return next(cancellationToken);
        }
    }
}
