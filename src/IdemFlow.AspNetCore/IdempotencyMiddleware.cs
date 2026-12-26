using System;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Options;

namespace IdemFlow.AspNetCore
{
    /// <summary>
    /// Middleware enforcing idempotency for endpoints marked with <see cref="IdempotentAttribute"/>,
    /// or for every unsafe request when <see cref="IdemFlowHttpOptions.EnableForAllUnsafeMethods"/> is enabled.
    /// Register after <c>UseRouting()</c> so endpoint metadata is available.
    /// </summary>
    public sealed class IdempotencyMiddleware
    {
        private readonly RequestDelegate _next;
        private readonly IdempotencyExecutor _executor;
        private readonly IdemFlowHttpOptions _httpOptions;

        /// <summary>Creates the middleware.</summary>
        public IdempotencyMiddleware(RequestDelegate next, IdempotencyExecutor executor, IOptions<IdemFlowHttpOptions> httpOptions)
        {
            _next = next ?? throw new ArgumentNullException(nameof(next));
            _executor = executor ?? throw new ArgumentNullException(nameof(executor));
            _httpOptions = (httpOptions ?? throw new ArgumentNullException(nameof(httpOptions))).Value;
        }

        /// <summary>Processes the request.</summary>
        public Task InvokeAsync(HttpContext httpContext)
        {
            if (httpContext is null) throw new ArgumentNullException(nameof(httpContext));

            Endpoint? endpoint = httpContext.GetEndpoint();
            if (endpoint?.Metadata.GetMetadata<IdempotencyEndpointFilterMetadata>() is not null)
            {
                // The endpoint filter owns this endpoint; avoid double processing.
                return _next(httpContext);
            }

            bool optedIn = _httpOptions.EnableForAllUnsafeMethods
                || endpoint?.Metadata.GetMetadata<IdempotentAttribute>() is not null;
            if (!optedIn)
            {
                return _next(httpContext);
            }

            return _executor.ExecuteAsync(httpContext, () => _next(httpContext));
        }
    }
}
