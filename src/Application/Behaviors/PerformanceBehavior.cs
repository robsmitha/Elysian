using MediatR;
using Microsoft.Extensions.Logging;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;

namespace Elysian.Application.Behaviors
{
    /// <summary>Warns about a slow request by name and time only, never what it carries (see <see cref="LoggingBehavior{TRequest, TResponse}"/>)</summary>
    public class PerformanceBehavior<TRequest, TResponse>(
        ILogger<TRequest> logger)
         : IPipelineBehavior<TRequest, TResponse>
        where TRequest : notnull
    {
        private readonly Stopwatch _timer = new Stopwatch();

        public async Task<TResponse> Handle(TRequest request, RequestHandlerDelegate<TResponse> next, CancellationToken cancellationToken)
        {
            _timer.Start();

            var response = await next(cancellationToken);

            _timer.Stop();

            var elapsedMilliseconds = _timer.ElapsedMilliseconds;

            if (elapsedMilliseconds > 500)
            {
                var requestName = typeof(TRequest).Name;

                logger.LogWarning("Application Long Running Request: {RequestName} ({ElapsedMilliseconds} milliseconds)",
                    requestName, elapsedMilliseconds);
            }

            return await Task.FromResult(response);
        }
    }
}
