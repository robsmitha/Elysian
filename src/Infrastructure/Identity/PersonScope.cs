using System.Security.Claims;
using Elysian.Application.Interfaces;
using MediatR;
using Microsoft.Extensions.DependencyInjection;

namespace Elysian.Infrastructure.Identity
{
    /// <summary>
    /// A new DI scope for one person, with a principal that carries only their sign-in subject and a marker: no email
    /// (so it can't claim a pending invitation made for that address), no name, no roles. The pages' checks then run as
    /// they would for the person: someone who lost access is refused before anything is read. The principal is cleared
    /// when the work ends, so nothing of one person reaches the next.
    /// </summary>
    public sealed class PersonScope(IServiceScopeFactory scopes, IClaimsPrincipalAccessor accessor) : IPersonScope
    {
        public async Task<T> RunAsync<T>(string subject, Func<ISender, CancellationToken, Task<T>> work, CancellationToken cancellationToken)
        {
            if (string.IsNullOrWhiteSpace(subject)) throw new ArgumentException("A person's subject is needed.", nameof(subject));
            // A job has nobody signed in. Running inside someone's request would replace who they are.
            if (accessor.Principal != null) throw new InvalidOperationException("A person's run starts only where nobody is signed in.");

            await using var scope = scopes.CreateAsyncScope();
            accessor.Principal = Principal(subject);
            try
            {
                return await work(scope.ServiceProvider.GetRequiredService<ISender>(), cancellationToken);
            }
            finally
            {
                accessor.Principal = null;
            }
        }

        public static ClaimsPrincipal Principal(string subject)
        {
            var identity = new ClaimsIdentity(PersonScopeClaims.AuthenticationType);
            identity.AddClaim(new Claim(ClaimTypes.NameIdentifier, subject));
            identity.AddClaim(new Claim(PersonScopeClaims.BriefingRun, "true"));
            return new ClaimsPrincipal(identity);
        }
    }
}
