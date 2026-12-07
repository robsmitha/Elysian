using Elysian.Application.Exceptions;
using Elysian.Application.Interfaces;
using Elysian.Domain.Security;
using MediatR;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading.Tasks;

namespace Elysian.Application.Behaviors
{
    public class AuthorizationBehavior<TRequest, TResponse>(IClaimsPrincipalAccessor claimsPrincipalAccessor, IIdentityService identityService) : IPipelineBehavior<TRequest, TResponse> where TRequest : notnull
    {
        public async Task<TResponse> Handle(TRequest request, RequestHandlerDelegate<TResponse> next, CancellationToken cancellationToken)
        {
            // Signed in, but not necessarily a member of any tenant
            if (request.GetType().GetCustomAttribute<RequiresSignInAttribute>() != null && !claimsPrincipalAccessor.IsAuthenticated)
            {
                throw new UnauthorizedAccessException();
            }

            // The people who run the platform, acting outside any tenant
            if (request.GetType().GetCustomAttribute<RequiresPlatformAdminAttribute>() != null)
            {
                if (!claimsPrincipalAccessor.IsAuthenticated)
                {
                    throw new UnauthorizedAccessException();
                }

                if (!identityService.IsPlatformAdmin(claimsPrincipalAccessor.Principal))
                {
                    throw new ForbiddenAccessException();
                }
            }

            var authorizeAttributes = request.GetType().GetCustomAttributes<AuthorizeAttribute>();
            if (authorizeAttributes.Any())
            {
                // Must be authenticated user
                if(!claimsPrincipalAccessor.IsAuthenticated)
                {
                    throw new UnauthorizedAccessException();
                }

                var user = await identityService.GetOrCreateAsync(claimsPrincipalAccessor.Principal!);

                // Role-based authorization
                var authorizeAttributesWithRoles = authorizeAttributes.Where(a => !string.IsNullOrWhiteSpace(a.Roles));

                if (authorizeAttributesWithRoles.Any())
                {
                    var authorized = false;

                    foreach (var roles in authorizeAttributesWithRoles.Select(a => a.Roles.Split(',')))
                    {
                        foreach (var role in roles)
                        {
                            var isInRole = await identityService.IsInRoleAsync(user, role.Trim());
                            if (isInRole)
                            {
                                authorized = true;
                                break;
                            }
                        }
                    }

                    // Must be a member of at least one role in roles
                    if (!authorized)
                    {
                        throw new ForbiddenAccessException();
                    }
                }

                // Policy-based authorization
                var authorizeAttributesWithPolicies = authorizeAttributes.Where(a => !string.IsNullOrWhiteSpace(a.Policy));
                if (authorizeAttributesWithPolicies.Any())
                {
                    foreach (var policy in authorizeAttributesWithPolicies.Select(a => a.Policy))
                    {
                        var authorized = await identityService.AuthorizeAsync(user, policy);

                        if (!authorized)
                        {
                            throw new ForbiddenAccessException();
                        }
                    }
                }
            }

            // User is authorized / authorization not required
            return await next(cancellationToken);
        }
    }
}
