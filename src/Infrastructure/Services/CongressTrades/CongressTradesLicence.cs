using Elysian.Application.Features.CongressTrades.Queries;
using Elysian.Application.Interfaces;
using Elysian.Domain.Data;
using Elysian.Domain.Security;
using Elysian.Infrastructure.Settings;
using Finbuckle.MultiTenant.Abstractions;
using Microsoft.Extensions.Options;

namespace Elysian.Infrastructure.Services.CongressTrades
{
    /// <summary>The site in this request is one CongressTrades:Tenants lists</summary>
    public class CongressTradesLicence(IOptions<CongressTradesSettings> settings, IMultiTenantContextAccessor<ElysianTenantInfo> tenants) : ICongressTradesLicence
    {
        public bool IsLicensed => GetCongressTradesPageQueryHandler.Licensed(settings.Value, tenants);
    }
}
