using System;
using IdemFlow.Abstractions;
using IdemFlow.Core;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace IdemFlow.AspNetCore
{
    /// <summary>
    /// Service registration for IdemFlow.
    /// </summary>
    public static class IdemFlowServiceCollectionExtensions
    {
        /// <summary>
        /// Registers the IdemFlow executor, fingerprint provider, scope resolver, and store (in-memory unless configured).
        /// </summary>
        public static IServiceCollection AddIdemFlow(
            this IServiceCollection services,
            Action<IdempotencyOptions>? configureOptions = null,
            Action<IdemFlowBuilder>? configureBuilder = null)
        {
            if (services is null) throw new ArgumentNullException(nameof(services));

            var optionsBuilder = services.AddOptions<IdempotencyOptions>();
            if (configureOptions is not null)
            {
                optionsBuilder.Configure(configureOptions);
            }

            services.AddOptions<IdemFlowHttpOptions>();
            services.AddOptions<IdemPruneOptions>();

            configureBuilder?.Invoke(new IdemFlowBuilder(services));

            services.TryAddSingleton<IIdempotencyStore>(_ => new InMemoryIdempotencyStore());
            services.TryAddSingleton<IRequestFingerprintProvider, Sha256RequestFingerprintProvider>();
            services.TryAddSingleton<IIdempotencyScopeResolver, ClaimsIdempotencyScopeResolver>();
            services.TryAddSingleton<IdempotencyExecutor>();
            return services;
        }
    }

    /// <summary>
    /// Pipeline registration for IdemFlow.
    /// </summary>
    public static class IdemFlowApplicationBuilderExtensions
    {
        /// <summary>
        /// Adds <see cref="IdempotencyMiddleware"/>. Call after <c>UseRouting()</c> and authentication.
        /// </summary>
        public static IApplicationBuilder UseIdemFlow(this IApplicationBuilder app)
        {
            if (app is null) throw new ArgumentNullException(nameof(app));
            return app.UseMiddleware<IdempotencyMiddleware>();
        }
    }
}
