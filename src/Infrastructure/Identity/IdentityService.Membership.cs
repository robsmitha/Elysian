using Elysian.Application.Exceptions;
using Elysian.Application.Features.UserManagement;
using Elysian.Application.Interfaces;
using Elysian.Domain.Constants;
using Elysian.Domain.Data;
using Elysian.Domain.Security;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.Extensions.Logging;
using System.Reflection;
using System.Security.Claims;

namespace Elysian.Infrastructure.Identity
{
    public partial class IdentityService
    {
        public const string PlatformAdminAccessAction = "PlatformAdminAccess";

        public bool IsPlatformAdmin(ClaimsPrincipal? principal)
        {
            var subject = principal?.FindFirst(ClaimTypes.NameIdentifier)?.Value;
            return !string.IsNullOrWhiteSpace(subject)
                && authOptions?.Value.PlatformAdminSubjects.Contains(subject, StringComparer.OrdinalIgnoreCase) == true;
        }

        /// <summary>
        /// Roles come from the person's membership of this tenant, not from the sign-in token: the same person can
        /// own one site and have no place in another. Someone with no membership is refused, unless they run the
        /// platform.
        /// </summary>
        private async Task<User> GetOrCreateFromMembershipAsync(ClaimsPrincipal principal)
        {
            var subject = principal.FindFirst(ClaimTypes.NameIdentifier)?.Value;
            if (string.IsNullOrWhiteSpace(subject))
            {
                throw new ForbiddenAccessException();
            }

            var email = EmailOf(principal);
            var isPlatformAdmin = IsPlatformAdmin(principal);

            // A sandbox has no members of its own: whoever works on the real site works on it, in the same role.
            // Read outside the tenant because the rows are the real site's, by that one site's id. An invite is
            // claimed on the real site, never here.
            var sandboxOf = tenantInfo.SandboxOf;
            var membership = !string.IsNullOrEmpty(sandboxOf)
                ? platform == null ? null : await platform.TenantMemberships.AsNoTracking().FirstOrDefaultAsync(m => m.TenantId == sandboxOf && m.Subject == subject)
                : await context.TenantMemberships.FirstOrDefaultAsync(m => m.Subject == subject);
            if (membership == null && email != null && string.IsNullOrEmpty(sandboxOf))
            {
                // Added by email before they had an account: this sign-in claims it
                membership = await context.TenantMemberships.FirstOrDefaultAsync(m => m.Subject == null && m.Email == email);
                if (membership != null)
                {
                    membership.Subject = subject;
                }
            }

            if (membership == null && !isPlatformAdmin)
            {
                throw new ForbiddenAccessException();
            }

            List<string> roles = isPlatformAdmin ? [RoleNames.SystemAdmin] : [membership!.Role];
            var userName = principal.FindFirst(ClaimTypes.Name)?.Value ?? email ?? subject;
            var identityProvider = principal.FindFirst(SignInClaims.IdentityProvider)?.Value ?? SignInClaims.ExternalIdProvider;

            var user = await context.Users.FirstOrDefaultAsync(u => u.ExternalUserId == subject);
            var firstAccess = user == null;

            if (user == null && membership != null && email != null)
            {
                user = await MoveExistingUserAsync(email, subject, identityProvider);
            }

            if (user == null)
            {
                user = new User
                {
                    ExternalUserId = subject,
                    UserName = userName,
                    Email = email,
                    IdentityProvider = identityProvider,
                    AccessControl = new AccessControl { Roles = roles, Policies = PolicyNames.GetDefaultPolicies(roles) }
                };
                await context.AddAsync(user);
            }
            else if (!SameRoles(user.AccessControl?.Roles, roles))
            {
                // The membership changed since they last signed in. Policies restart from the new role's defaults.
                user.AccessControl = new AccessControl { Roles = roles, Policies = PolicyNames.GetDefaultPolicies(roles) };
            }
            else
            {
                // The role is the same but has been given more since they first signed in (a new feature's
                // policies). What is saved for a person is from that first day, so without this nobody who
                // already had an account could use the new feature. Only ever adds: anything they hold stays.
                var missing = PolicyNames.GetDefaultPolicies(roles)
                    .Except(user.AccessControl.Policies ?? [], StringComparer.OrdinalIgnoreCase)
                    .ToList();
                if (missing.Count > 0)
                {
                    user.AccessControl = new AccessControl { Roles = roles, Policies = [.. user.AccessControl.Policies ?? [], .. missing] };
                }
            }

            if (isPlatformAdmin && membership == null)
            {
                logger.LogInformation("Platform admin {Subject} is acting in tenant {Tenant}", subject, tenantInfo.Identifier);
                if (firstAccess)
                {
                    context.UserAuditLogs.Add(new UserAuditLog
                    {
                        ActorUserId = subject,
                        ActorName = userName,
                        Action = PlatformAdminAccessAction,
                        TargetEmail = email,
                        Details = "A platform admin acted in this tenant for the first time",
                        OccurredAt = timeProvider.GetUtcNow()
                    });
                }
            }

            if (context.ChangeTracker.HasChanges())
            {
                try
                {
                    await context.SaveChangesAsync();
                }
                catch (DbUpdateException) when (firstAccess)
                {
                    // A page makes several requests at once, and on someone's first visit each of them tries to
                    // create the person. The database lets one through; this one lost. Use the winner's row.
                    context.ChangeTracker.Clear();
                    var created = await context.Users.FirstOrDefaultAsync(u => u.ExternalUserId == subject);
                    if (created == null)
                    {
                        // Not that race: something else stopped the save
                        throw;
                    }

                    return created;
                }
            }

            return user;
        }

        /// <summary>
        /// The tenant's user from before the sign-in provider changed, found by the email their membership was
        /// made for, moved to the new sign-in id along with their data. Null when there isn't exactly one.
        /// </summary>
        private async Task<User?> MoveExistingUserAsync(string email, string subject, string identityProvider)
        {
            var candidates = await context.Users
                .Where(u => u.ExternalUserId != subject && (u.Email == email || u.UserName.ToLower() == email))
                .Take(2)
                .ToListAsync();

            if (candidates.Count != 1)
            {
                return null;
            }

            var user = candidates[0];
            await MoveUserDataAsync(user.ExternalUserId, subject);

            logger.LogInformation("Moved user {UserId} to a new sign-in id on their first membership sign-in", user.UserId);
            user.ExternalUserId = subject;
            user.IdentityProvider = identityProvider;
            user.Email ??= email;

            return user;
        }

        /// <summary>
        /// Rows that store the sign-in id directly, rather than the user's key, follow the user to a new id:
        /// budgets and their months, categories and rules, income, debts, goals, saved bills, the assistant's
        /// history and the GitHub connection. Which tables those are is read from the model
        /// (<see cref="UserOwnedEntityTypes"/>), so a table added later is moved without anyone remembering to
        /// list it here. Loaded and changed row by row (rather than ExecuteUpdate) so it runs in the same
        /// transaction as the user.
        /// </summary>
        private async Task MoveUserDataAsync(string previousId, string newId)
        {
            foreach (var entityType in UserOwnedEntityTypes(context.Model))
            {
                var move = typeof(IdentityService).GetMethod(nameof(MoveRowsAsync), BindingFlags.NonPublic | BindingFlags.Instance)!
                    .MakeGenericMethod(entityType.ClrType);
                await (Task)move.Invoke(this, [previousId, newId])!;
            }
        }

        private async Task MoveRowsAsync<T>(string previousId, string newId) where T : class
        {
            foreach (var row in await context.Set<T>().Where(e => EF.Property<string>(e, UserIdProperty) == previousId).ToListAsync())
            {
                // A token for any other provider belongs to the sign-in that is being left behind
                if (row is OAuthToken token && token.OAuthProvider != OAuthProviders.GitHub)
                {
                    continue;
                }
                context.Entry(row).Property(UserIdProperty).CurrentValue = newId;
            }
        }

        private const string UserIdProperty = "UserId";

        /// <summary>
        /// Every table that says whose a row is by holding the person's sign-in id in a text column named
        /// UserId. Tables that point at the user's own row (a number) follow it without help.
        /// </summary>
        public static IEnumerable<IEntityType> UserOwnedEntityTypes(IModel model) =>
            model.GetEntityTypes().Where(t => !t.IsOwned() && t.ClrType != typeof(User) && t.FindProperty(UserIdProperty)?.ClrType == typeof(string));

        private static string? EmailOf(ClaimsPrincipal principal)
        {
            var candidate = principal.FindFirst(ClaimTypes.Email)?.Value ?? principal.FindFirst(ClaimTypes.Name)?.Value;
            return UserManagementService.LooksLikeEmail(candidate) ? UserManagementService.NormalizeEmail(candidate!) : null;
        }

        private static bool SameRoles(List<string>? current, List<string> expected) =>
            current != null && current.Count == expected.Count
            && !current.Except(expected, StringComparer.OrdinalIgnoreCase).Any();
    }
}
