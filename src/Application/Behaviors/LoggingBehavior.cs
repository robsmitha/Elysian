using Elysian.Application.Interfaces;
using MediatR;
using MediatR.Pipeline;
using Microsoft.Extensions.Logging;
using System.Threading;
using System.Threading.Tasks;

namespace Elysian.Application.Behaviors
{
    /// <summary>
    /// Logs each request by name and who sent it, never what it carries. A request can hold an assistant question, a
    /// token, a visitor's name and message, or an amount, and none of those may reach the logs, so nothing here depends
    /// on a request's ToString hiding them.
    /// </summary>
    public class LoggingBehavior<TRequest, TResponse>(
        ILogger<TRequest> logger, IClaimsPrincipalAccessor claimsPrincipalAccessor)
         : IPipelineBehavior<TRequest, TResponse>
        where TRequest : notnull
    {
        private readonly ILogger _logger = logger;

        public async Task<TResponse> Handle(TRequest request, RequestHandlerDelegate<TResponse> next, CancellationToken cancellationToken)
        {
            var requestName = typeof(TRequest).Name;
            var user = claimsPrincipalAccessor.IsAuthenticated ? claimsPrincipalAccessor.UserId : "Anonymous";

            _logger.LogInformation("Application Request [User: {User}, RequestName: {RequestName}]", user, requestName);

            return await next(cancellationToken);
        }
    }
}
