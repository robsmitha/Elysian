using System.Net;
using Elysian.Application.Interfaces;
using Elysian.Domain.Security;
using Elysian.Domain.Data;
using Elysian.Domain.Platforms;
using Elysian.Infrastructure.Context;
using Finbuckle.MultiTenant.Abstractions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Elysian.Infrastructure.Services
{
    /// <summary>
    /// What every email goes out through. For a real site it does nothing. For a site's sandbox it sends the
    /// email to the people who run the site instead of whoever it was written to, and says so: nobody outside
    /// the site ever gets an email from a sandbox, whatever address was typed into it.
    /// </summary>
    public class SandboxEmailService(IEmailService inner, PlatformContext platform, ILogger<SandboxEmailService> logger,
        IMultiTenantContextAccessor<ElysianTenantInfo>? tenants = null) : IEmailService
    {
        public const string SubjectPrefix = "[Sandbox] ";

        /// <summary>The most people one email is sent to</summary>
        public const int MaxRecipients = 5;

        public async Task<string?> SendAsync(OutgoingEmail email, CancellationToken cancellationToken = default)
        {
            var tenant = tenants?.MultiTenantContext?.TenantInfo;
            if (!SiteSandboxes.IsSandbox(tenant))
            {
                return await inner.SendAsync(email, cancellationToken);
            }

            var site = tenant!.SandboxOf!;
            var team = (await platform.TenantMemberships.AsNoTracking()
                    .Where(m => m.TenantId == site && m.Email != null && (m.Role == RoleNames.Owner || m.Role == RoleNames.Editor))
                    .OrderBy(m => m.TenantMembershipId)
                    .Select(m => new { m.Email, m.Role })
                    .ToListAsync(cancellationToken))
                // Owners first, so they are never the ones left out
                .OrderBy(m => m.Role == RoleNames.Owner ? 0 : 1)
                .Select(m => m.Email!.Trim()).Where(e => e.Length > 0)
                .Distinct(StringComparer.OrdinalIgnoreCase).Take(MaxRecipients).ToList();
            if (team.Count == 0)
            {
                logger.LogWarning("An email in the sandbox {Tenant} had nobody on the site's team to go to, so it wasn't sent", tenant.Identifier);
                return null;
            }

            string? first = null;
            for (var i = 0; i < team.Count; i++)
            {
                var id = await inner.SendAsync(Mark(email, team[i], i), cancellationToken);
                first ??= id;
            }
            return first;
        }

        /// <summary>The same email for one of the site's people: it says who it was for, and nothing in it writes back to a customer</summary>
        public static OutgoingEmail Mark(OutgoingEmail email, string to, int index = 0)
        {
            var line = $"This is from your sandbox. On your live site it would have gone to {email.To}. No money was taken and nobody else was emailed.";
            return email with
            {
                To = to,
                Subject = email.Subject.StartsWith(SubjectPrefix, StringComparison.Ordinal) ? email.Subject : SubjectPrefix + email.Subject,
                HtmlBody = $"""<p style="font-family: Arial, sans-serif; font-size: 15px; line-height: 1.5; color: #ffffff; padding: 10px 14px; background: #a35200; border-radius: 4px;"><strong>{WebUtility.HtmlEncode(line)}</strong></p>"""
                    + email.HtmlBody,
                TextBody = $"{line}\n\n{email.TextBody}",
                ReplyTo = null,
                Headers = null,
                // One email became several, and the provider sends each key only once
                IdempotencyKey = string.IsNullOrEmpty(email.IdempotencyKey) ? null : Key(email.IdempotencyKey, index),
            };
        }

        private static string Key(string key, int index)
        {
            var end = $"-sandbox-{index}";
            return (key.Length + end.Length > 256 ? key[..(256 - end.Length)] : key) + end;
        }
    }
}
