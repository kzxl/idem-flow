using System;
using IdemFlow.Abstractions;
using IdemFlow.Core;
using IdemFlow.SqlServer;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;

namespace IdemFlow.AspNetCore
{
    /// <summary>
    /// Fluent configuration surface passed to <see cref="IdemFlowServiceCollectionExtensions.AddIdemFlow"/>.
    /// </summary>
    public sealed class IdemFlowBuilder
    {
        internal IdemFlowBuilder(IServiceCollection services)
        {
            Services = services ?? throw new ArgumentNullException(nameof(services));
        }

        /// <summary>Gets the underlying service collection.</summary>
        public IServiceCollection Services { get; }

        /// <summary>Uses the thread-safe in-memory store (single node only). This is the default.</summary>
        public IdemFlowBuilder UseInMemory()
        {
            Services.RemoveAll<IIdempotencyStore>();
            Services.AddSingleton<IIdempotencyStore>(_ => new InMemoryIdempotencyStore());
            return this;
        }

        /// <summary>Uses a custom <see cref="IIdempotencyStore"/> implementation registered as a singleton.</summary>
        public IdemFlowBuilder UseStore<TStore>()
            where TStore : class, IIdempotencyStore
        {
            Services.RemoveAll<IIdempotencyStore>();
            Services.AddSingleton<IIdempotencyStore, TStore>();
            return this;
        }

        /// <summary>Uses <see cref="SqlServerIdempotencyStore"/> with the given connection string.</summary>
        public IdemFlowBuilder UseSqlServer(string connectionString, Action<SqlServerIdempotencyOptions>? configure = null)
        {
            if (string.IsNullOrWhiteSpace(connectionString))
            {
                throw new ArgumentException("Connection string must not be empty.", nameof(connectionString));
            }

            return UseSqlServer(_ =>
            {
                SqlServerIdempotencyOptions options = new SqlServerIdempotencyOptions { ConnectionString = connectionString };
                configure?.Invoke(options);
                return options;
            });
        }

        /// <summary>Uses <see cref="SqlServerIdempotencyStore"/> with options produced by <paramref name="optionsFactory"/>.</summary>
        public IdemFlowBuilder UseSqlServer(Func<IServiceProvider, SqlServerIdempotencyOptions> optionsFactory)
        {
            if (optionsFactory is null) throw new ArgumentNullException(nameof(optionsFactory));

            Services.RemoveAll<IIdempotencyStore>();
            Services.AddSingleton<IIdempotencyStore>(sp => new SqlServerIdempotencyStore(optionsFactory(sp)));
            return this;
        }

        /// <summary>Replaces the default claims-based scope resolver.</summary>
        public IdemFlowBuilder UseScopeResolver<TResolver>()
            where TResolver : class, IIdempotencyScopeResolver
        {
            Services.RemoveAll<IIdempotencyScopeResolver>();
            Services.AddSingleton<IIdempotencyScopeResolver, TResolver>();
            return this;
        }

        /// <summary>Enforces idempotency for every POST/PUT/PATCH/DELETE request carrying the key header.</summary>
        public IdemFlowBuilder EnableGlobalOptIn()
        {
            Services.Configure<IdemFlowHttpOptions>(o => o.EnableForAllUnsafeMethods = true);
            return this;
        }

        /// <summary>Configures HTTP-specific options (global opt-in, replayable header allowlist).</summary>
        public IdemFlowBuilder ConfigureHttp(Action<IdemFlowHttpOptions> configure)
        {
            if (configure is null) throw new ArgumentNullException(nameof(configure));
            Services.Configure(configure);
            return this;
        }

        /// <summary>Registers <see cref="IdemPruneBackgroundService"/> to delete expired records periodically.</summary>
        public IdemFlowBuilder EnableBackgroundPrune(TimeSpan? interval = null, int batchSize = 500)
        {
            IdemPruneOptions probe = new IdemPruneOptions { BatchSize = batchSize };
            if (interval.HasValue)
            {
                probe.Interval = interval.Value;
            }

            probe.Validate();
            Services.Configure<IdemPruneOptions>(o =>
            {
                o.Interval = probe.Interval;
                o.BatchSize = probe.BatchSize;
            });
            Services.TryAddEnumerable(ServiceDescriptor.Singleton<IHostedService, IdemPruneBackgroundService>());
            return this;
        }
    }
}
