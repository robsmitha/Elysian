using Finbuckle.MultiTenant.Abstractions;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace Elysian.Domain.Data
{
    public record ElysianTenantInfo : ITenantInfo
    {
        public string? Id { get; set; }
        public string? Identifier { get; set; }
        public string? Name { get; set; }
        public string? CmsUrl { get; set; }

        /// <summary>
        /// The product line the tenant belongs to, one of <see cref="Platforms.PlatformNames"/>
        /// </summary>
        public string? Platform { get; set; }

        /// <summary>
        /// Which code renders the tenant's public site, one of <see cref="Platforms.RuntimeNames"/>
        /// </summary>
        public string? Runtime { get; set; }

        /// <summary>
        /// One of <see cref="Platforms.TenantStatusNames"/>
        /// </summary>
        public string? Status { get; set; }

        /// <summary>
        /// The shared template a cloud tenant's site is drawn with, e.g. "classic". Null for a custom site,
        /// which has its own code.
        /// </summary>
        public string? TemplateKey { get; set; }

        /// <summary>
        /// The version of <see cref="TemplateKey"/> the tenant is pinned to. A breaking change to a template is
        /// a new version, and tenants move to it one at a time.
        /// </summary>
        public int? TemplateVersion { get; set; }

        /// <summary>
        /// The published version of the tenant's site content (colours, wording) that the edge serves. Null
        /// until something has been published.
        /// </summary>
        public int? ContentVersion { get; set; }

        /// <summary>
        /// For a site with its own code: how many times its extras (published posts, shown testimonials,
        /// the mailing list's invitation) have been written to the edge. Null until the first time. A site
        /// drawn with a shared template carries them in <see cref="ContentVersion"/> instead.
        /// </summary>
        public int? ExtrasVersion { get; set; }

        /// <summary>
        /// A mark made from the extras as they were last written to the edge, so it can be told whether
        /// the site shows today's without reading them back
        /// </summary>
        public string? ExtrasMark { get; set; }

        /// <summary>
        /// A note about the site's sample content, as JSON (Features/Samples, TenantSamples): what it is to be
        /// filled with once it exists, and which places the edge shows samples in. Null for a site with none.
        /// </summary>
        public string? Samples { get; set; }

        /// <summary>
        /// For a site marked as being deleted: when its photos and data are removed. Until then nothing has
        /// been removed and the site can be brought back. Null for every other site.
        /// </summary>
        public DateTimeOffset? DeleteAfter { get; set; }

        /// <summary>
        /// The uploaded photos this site may hold, in gigabytes, when it has a limit of its own. Null for the
        /// platform's default (PlatformStorage:DefaultQuotaGb).
        /// </summary>
        public int? StorageQuotaGb { get; set; }

        /// <summary>
        /// What this site's client galleries may hold, in gigabytes, when it has an allowance of its own. Null
        /// for the platform's default (PlatformStorage:DefaultDeliveryQuotaGb). Separate from
        /// <see cref="StorageQuotaGb"/>: the photos on the site and the photos delivered to clients are sold apart.
        /// </summary>
        public int? DeliveryQuotaGb { get; set; }

        /// <summary>
        /// Whether the site's visitors can pay by card: one of <see cref="Platforms.PaymentsModes"/>. Null is
        /// sandbox, which is where every site starts. Only the people who run the platform change it.
        /// It says nothing about the site itself, which is public either way.
        /// </summary>
        public string? PaymentsMode { get; set; }

        /// <summary>When <see cref="PaymentsMode"/> was last changed</summary>
        public DateTimeOffset? PaymentsModeChangedAt { get; set; }

        /// <summary>Who changed it: the platform admin's own id</summary>
        public string? PaymentsModeChangedBy { get; set; }

        /// <summary>When the site's owner last asked for payments to be switched on for their visitors. Cleared when they are.</summary>
        public DateTimeOffset? PaymentsLiveRequestedAt { get; set; }

        /// <summary>
        /// The id of the site this one is the sandbox of (<see cref="Platforms.SiteSandboxes"/>). Null for every
        /// real site. Set when the sandbox is made and never changed: it is what keeps a sandbox from ever
        /// reaching a live Stripe key, a customer's inbox or another service.
        /// </summary>
        public string? SandboxOf { get; set; }

        /// <summary>For a sandbox: one of <see cref="Platforms.SandboxStates"/></summary>
        public string? SandboxState { get; set; }

        /// <summary>For a sandbox: when a copy was last asked for, so one that died can be told from one still going</summary>
        public DateTimeOffset? SandboxAskedAt { get; set; }

        /// <summary>For a sandbox: when its real site was last copied into it</summary>
        public DateTimeOffset? SandboxCopiedAt { get; set; }
    }
}
