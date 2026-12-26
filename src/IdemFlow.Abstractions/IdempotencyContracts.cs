using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace IdemFlow.Abstractions
{
    /// <summary>
    /// Lifecycle status of an idempotency reservation.
    /// </summary>
    public enum IdempotencyStatus
    {
        /// <summary>A request holding this key is currently executing.</summary>
        InProgress = 0,

        /// <summary>Execution finished and a replayable response snapshot is stored.</summary>
        Completed = 1
    }

    /// <summary>
    /// Stored metadata and captured HTTP response for an idempotent request.
    /// </summary>
    public sealed class IdempotencyRecord
    {
        /// <summary>Gets or sets the scoped storage key (maximum 200 UTF-16 characters).</summary>
        public string StorageKey { get; set; } = string.Empty;

        /// <summary>Gets or sets the logical tenant/partition scope.</summary>
        public string? Scope { get; set; }

        /// <summary>Gets or sets the SHA-256 hex digest of the canonical request fingerprint.</summary>
        public string RequestHash { get; set; } = string.Empty;

        /// <summary>Gets or sets the current lifecycle status.</summary>
        public IdempotencyStatus Status { get; set; }

        /// <summary>Gets or sets the captured HTTP status code when completed.</summary>
        public int? StatusCode { get; set; }

        /// <summary>Gets or sets the captured response Content-Type header.</summary>
        public string? ContentType { get; set; }

        /// <summary>Gets or sets the captured response body bytes.</summary>
        public byte[]? ResponseBody { get; set; }

        /// <summary>Gets or sets serialized subset of replayable response headers.</summary>
        public string? ResponseHeadersJson { get; set; }

        /// <summary>Gets or sets the UTC timestamp when the record was created.</summary>
        public DateTime CreatedUtc { get; set; }

        /// <summary>Gets or sets the UTC timestamp when the record expires and may be purged.</summary>
        public DateTime ExpiresUtc { get; set; }
    }

    /// <summary>
    /// Result of attempting to reserve an idempotency key.
    /// </summary>
    public enum ReservationOutcome
    {
        /// <summary>Caller owns the reservation and should execute the request.</summary>
        Acquired = 0,

        /// <summary>A completed record exists with a matching fingerprint and should be replayed.</summary>
        Replay = 1,

        /// <summary>An active in-flight reservation exists with a matching fingerprint (HTTP 409).</summary>
        ConflictInProgress = 2,

        /// <summary>The key was already used with a different request fingerprint (HTTP 422).</summary>
        PayloadMismatch = 3
    }

    /// <summary>
    /// Outcome returned by <see cref="IIdempotencyStore.TryReserveAsync"/>.
    /// </summary>
    public sealed class ReservationResult
    {
        public ReservationResult(ReservationOutcome outcome, IdempotencyRecord? existing = null)
        {
            Outcome = outcome;
            Existing = existing;
        }

        /// <summary>Gets the reservation outcome.</summary>
        public ReservationOutcome Outcome { get; }

        /// <summary>Gets the existing stored record when <see cref="Outcome"/> is not <see cref="ReservationOutcome.Acquired"/>.</summary>
        public IdempotencyRecord? Existing { get; }
    }

    /// <summary>
    /// Persistent or in-memory store backing idempotency key reservation, replay, and TTL cleanup.
    /// </summary>
    public interface IIdempotencyStore
    {
        /// <summary>
        /// Atomically reserves <paramref name="storageKey"/> or returns the existing state (replay, conflict, or mismatch).
        /// </summary>
        Task<ReservationResult> TryReserveAsync(
            string storageKey,
            string? scope,
            string requestHash,
            TimeSpan inProgressLockDuration,
            TimeSpan retentionDuration,
            CancellationToken cancellationToken = default);

        /// <summary>Marks an owned reservation as completed with the captured response snapshot.</summary>
        Task CompleteAsync(
            IdempotencyRecord record,
            CancellationToken cancellationToken = default);

        /// <summary>Releases an in-progress reservation so a failed request may be retried.</summary>
        Task ReleaseAsync(
            string storageKey,
            string requestHash,
            CancellationToken cancellationToken = default);

        /// <summary>Deletes expired records in bounded batches to avoid lock escalation.</summary>
        Task<int> PruneOlderThanAsync(
            DateTime cutoffUtc,
            int batchSize = 500,
            CancellationToken cancellationToken = default);

        /// <summary>Creates backing schema objects when supported by the store.</summary>
        Task EnsureSchemaAsync(CancellationToken cancellationToken = default);
    }

    /// <summary>
    /// Canonical request payload passed to <see cref="IRequestFingerprintProvider"/>.
    /// </summary>
    public sealed class IdempotentRequestDescriptor
    {
        public string Method { get; set; } = string.Empty;
        public string Path { get; set; } = string.Empty;
        public string QueryString { get; set; } = string.Empty;
        public string? ContentType { get; set; }
        public byte[] Body { get; set; } = Array.Empty<byte>();
        public IReadOnlyDictionary<string, string>? Headers { get; set; }
    }

    /// <summary>
    /// Computes deterministic digests for canonical request comparison.
    /// </summary>
    public interface IRequestFingerprintProvider
    {
        /// <summary>Computes a stable lowercase SHA-256 hex digest for the request.</summary>
        string ComputeFingerprint(IdempotentRequestDescriptor request);
    }

    /// <summary>
    /// Shared options controlling idempotency enforcement and memory bounds.
    /// </summary>
    public sealed class IdempotencyOptions
    {
        /// <summary>HTTP request header carrying the client-supplied idempotency key. Default: <c>Idempotency-Key</c>.</summary>
        public string HeaderName { get; set; } = "Idempotency-Key";

        /// <summary>Response header set to <c>true</c> on replayed responses. Default: <c>Idempotency-Replayed</c>.</summary>
        public string ReplayHeaderName { get; set; } = "Idempotency-Replayed";

        /// <summary>Maximum allowed length of the raw client key. Default: 128.</summary>
        public int MaxKeyLength { get; set; } = 128;

        /// <summary>Maximum buffered request body bytes hashed for fingerprinting. Default: 1 MiB.</summary>
        public int MaxRequestBodyBytes { get; set; } = 1024 * 1024;

        /// <summary>Maximum response body bytes captured for replay. Default: 2 MiB.</summary>
        public int MaxResponseBodyBytes { get; set; } = 2 * 1024 * 1024;

        /// <summary>Lifetime of completed replay records. Default: 24 hours.</summary>
        public TimeSpan RetentionDuration { get; set; } = TimeSpan.FromHours(24);

        /// <summary>Lease duration for in-progress reservations before a crashed request becomes retryable. Default: 2 minutes.</summary>
        public TimeSpan InProgressLockDuration { get; set; } = TimeSpan.FromMinutes(2);

        /// <summary>Retry-After seconds returned on HTTP 409 conflicts. Default: 2.</summary>
        public int ConflictRetryAfterSeconds { get; set; } = 2;

        /// <summary>Whether 4xx responses (excluding 408/429) should be cached for replay. Default: true.</summary>
        public bool CacheClientErrors { get; set; } = true;

        /// <summary>Whether requests without an idempotency key are rejected with HTTP 400. Default: false.</summary>
        public bool RequireKey { get; set; }

        /// <summary>Validates option invariants.</summary>
        public void Validate()
        {
            if (string.IsNullOrWhiteSpace(HeaderName))
            {
                throw new ArgumentException("HeaderName must not be empty.", nameof(HeaderName));
            }

            if (MaxKeyLength <= 0 || MaxKeyLength > 512)
            {
                throw new ArgumentOutOfRangeException(nameof(MaxKeyLength), "MaxKeyLength must be between 1 and 512.");
            }

            if (MaxRequestBodyBytes <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(MaxRequestBodyBytes), "MaxRequestBodyBytes must be positive.");
            }

            if (MaxResponseBodyBytes <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(MaxResponseBodyBytes), "MaxResponseBodyBytes must be positive.");
            }

            if (RetentionDuration <= TimeSpan.Zero)
            {
                throw new ArgumentOutOfRangeException(nameof(RetentionDuration), "RetentionDuration must be positive.");
            }

            if (InProgressLockDuration <= TimeSpan.Zero)
            {
                throw new ArgumentOutOfRangeException(nameof(InProgressLockDuration), "InProgressLockDuration must be positive.");
            }

            if (ConflictRetryAfterSeconds <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(ConflictRetryAfterSeconds), "ConflictRetryAfterSeconds must be positive.");
            }
        }
    }
}
