using System;

namespace IdemFlow.AspNetCore
{
    /// <summary>
    /// Marks an endpoint (controller, action, or Minimal API handler) as idempotent so that
    /// <see cref="IdempotencyMiddleware"/> enforces the Idempotency-Key contract for it.
    /// </summary>
    [AttributeUsage(AttributeTargets.Class | AttributeTargets.Method | AttributeTargets.Delegate, AllowMultiple = false, Inherited = true)]
    public sealed class IdempotentAttribute : Attribute
    {
    }

    /// <summary>
    /// Endpoint metadata added by <see cref="IdempotencyEndpointConventionExtensions.WithIdempotency{TBuilder}"/>.
    /// The middleware skips endpoints carrying this marker because the endpoint filter handles them.
    /// </summary>
    public sealed class IdempotencyEndpointFilterMetadata
    {
        /// <summary>Gets the shared marker instance.</summary>
        public static IdempotencyEndpointFilterMetadata Instance { get; } = new IdempotencyEndpointFilterMetadata();

        private IdempotencyEndpointFilterMetadata()
        {
        }
    }
}
