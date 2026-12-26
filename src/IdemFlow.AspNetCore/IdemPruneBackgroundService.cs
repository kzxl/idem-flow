using System;
using System.Threading;
using System.Threading.Tasks;
using IdemFlow.Abstractions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace IdemFlow.AspNetCore
{
    /// <summary>
    /// Options for <see cref="IdemPruneBackgroundService"/>.
    /// </summary>
    public sealed class IdemPruneOptions
    {
        /// <summary>Gets or sets the interval between prune runs. Default: 5 minutes.</summary>
        public TimeSpan Interval { get; set; } = TimeSpan.FromMinutes(5);

        /// <summary>Gets or sets the maximum rows deleted per batch. Default: 500.</summary>
        public int BatchSize { get; set; } = 500;

        /// <summary>Validates option invariants.</summary>
        public void Validate()
        {
            if (Interval <= TimeSpan.Zero)
            {
                throw new ArgumentOutOfRangeException(nameof(Interval), "Interval must be positive.");
            }

            if (BatchSize <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(BatchSize), "BatchSize must be positive.");
            }
        }
    }

    /// <summary>
    /// Hosted service that periodically deletes expired idempotency records through
    /// <see cref="IIdempotencyStore.PruneOlderThanAsync"/>.
    /// </summary>
    public sealed class IdemPruneBackgroundService : BackgroundService
    {
        private static readonly Action<ILogger, int, Exception?> LogPruned =
            LoggerMessage.Define<int>(
                LogLevel.Debug,
                new EventId(10, "IdempotencyRecordsPruned"),
                "Pruned {Count} expired idempotency records.");

        private static readonly Action<ILogger, Exception?> LogPruneFailed =
            LoggerMessage.Define(
                LogLevel.Warning,
                new EventId(11, "IdempotencyPruneFailed"),
                "Idempotency record prune run failed.");

        private readonly IIdempotencyStore _store;
        private readonly IdemPruneOptions _options;
        private readonly ILogger _logger;
        private readonly TimeProvider _time;

        /// <summary>Creates the service.</summary>
        public IdemPruneBackgroundService(
            IIdempotencyStore store,
            IOptions<IdemPruneOptions> options,
            ILogger<IdemPruneBackgroundService>? logger = null,
            TimeProvider? timeProvider = null)
        {
            _store = store ?? throw new ArgumentNullException(nameof(store));
            _options = (options ?? throw new ArgumentNullException(nameof(options))).Value;
            _options.Validate();
            _logger = (ILogger?)logger ?? NullLogger.Instance;
            _time = timeProvider ?? TimeProvider.System;
        }

        /// <summary>Runs a single prune pass deleting records that expired before the current UTC time.</summary>
        public async Task<int> PruneOnceAsync(CancellationToken cancellationToken = default)
        {
            DateTime cutoff = _time.GetUtcNow().UtcDateTime;
            int removed = await _store.PruneOlderThanAsync(cutoff, _options.BatchSize, cancellationToken).ConfigureAwait(false);
            LogPruned(_logger, removed, null);
            return removed;
        }

        /// <inheritdoc />
        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            using PeriodicTimer timer = new PeriodicTimer(_options.Interval, _time);
            try
            {
                do
                {
                    try
                    {
                        await PruneOnceAsync(stoppingToken).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (!(ex is OperationCanceledException && stoppingToken.IsCancellationRequested) && ex is not OutOfMemoryException)
                    {
                        LogPruneFailed(_logger, ex);
                    }
                }
                while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false));
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                // Normal shutdown.
            }
        }
    }
}
