using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using IdemFlow.Abstractions;

namespace IdemFlow.Core
{
    /// <summary>
    /// Builds deterministic, length-bounded storage keys scoped by tenant/partition, HTTP method, route, and client key.
    /// </summary>
    public static class ScopedKeyBuilder
    {
        public const int MaxStorageKeyLength = 200;

        public static string Build(string? scope, string method, string path, string rawKey)
        {
            if (string.IsNullOrWhiteSpace(method)) throw new ArgumentException("Method must not be empty.", nameof(method));
            if (string.IsNullOrWhiteSpace(rawKey)) throw new ArgumentException("Idempotency key must not be empty.", nameof(rawKey));

            string normalizedScope = string.IsNullOrWhiteSpace(scope) ? "default" : scope!.Trim();
            string normalizedMethod = method.Trim().ToUpperInvariant();
            string normalizedPath = (path ?? "/").Trim();
            string trimmedKey = rawKey.Trim();
            string combined = string.Concat(
                "idemflow:v1|",
                normalizedScope.Length.ToString(System.Globalization.CultureInfo.InvariantCulture), ":", normalizedScope, "|",
                normalizedMethod.Length.ToString(System.Globalization.CultureInfo.InvariantCulture), ":", normalizedMethod, "|",
                normalizedPath.Length.ToString(System.Globalization.CultureInfo.InvariantCulture), ":", normalizedPath, "|",
                trimmedKey.Length.ToString(System.Globalization.CultureInfo.InvariantCulture), ":", trimmedKey);

            using (SHA256 sha = SHA256.Create())
            {
                byte[] hash = sha.ComputeHash(Encoding.UTF8.GetBytes(combined));
                return "sha256:" + ToLowerHex(hash);
            }
        }

        internal static string ToLowerHex(byte[] bytes)
        {
            char[] chars = new char[bytes.Length * 2];
            const string hex = "0123456789abcdef";
            for (int i = 0; i < bytes.Length; i++)
            {
                byte b = bytes[i];
                chars[i * 2] = hex[b >> 4];
                chars[i * 2 + 1] = hex[b & 0x0F];
            }

            return new string(chars);
        }
    }

    /// <summary>
    /// Computes canonical SHA-256 fingerprints over HTTP method, path, query string, content-type, selected headers, and body bytes.
    /// </summary>
    public sealed class Sha256RequestFingerprintProvider : IRequestFingerprintProvider
    {
        public string ComputeFingerprint(IdempotentRequestDescriptor request)
        {
            if (request is null) throw new ArgumentNullException(nameof(request));

            using (IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
            {
                AppendField(hash, "method", (request.Method ?? string.Empty).ToUpperInvariant());
                AppendField(hash, "path", request.Path ?? string.Empty);
                AppendField(hash, "query", request.QueryString ?? string.Empty);
                AppendField(hash, "content-type", request.ContentType ?? string.Empty);

                if (request.Headers is not null && request.Headers.Count > 0)
                {
                    List<string> keys = new List<string>(request.Headers.Keys);
                    keys.Sort(StringComparer.OrdinalIgnoreCase);
                    foreach (string k in keys)
                    {
                        AppendField(hash, "hdr:" + k.ToLowerInvariant(), request.Headers[k] ?? string.Empty);
                    }
                }

                byte[] body = request.Body ?? Array.Empty<byte>();
                byte[] bodyLen = Encoding.UTF8.GetBytes(body.Length.ToString(System.Globalization.CultureInfo.InvariantCulture) + ":");
                hash.AppendData(bodyLen);
                if (body.Length > 0)
                {
                    hash.AppendData(body);
                }

                return ScopedKeyBuilder.ToLowerHex(hash.GetHashAndReset());
            }
        }

        private static void AppendField(IncrementalHash hash, string name, string value)
        {
            byte[] segment = Encoding.UTF8.GetBytes(name + "=" + value.Length + ":" + value + "\n");
            hash.AppendData(segment);
        }
    }

    /// <summary>
    /// Thread-safe in-memory <see cref="IIdempotencyStore"/> for unit tests and single-node deployments.
    /// </summary>
    public sealed class InMemoryIdempotencyStore : IIdempotencyStore
    {
        private readonly ConcurrentDictionary<string, IdempotencyRecord> _records =
            new ConcurrentDictionary<string, IdempotencyRecord>(StringComparer.Ordinal);
        private readonly Func<DateTime> _clock;
        private readonly object _gate = new object();

        public InMemoryIdempotencyStore(Func<DateTime>? utcNowProvider = null)
        {
            _clock = utcNowProvider ?? (() => DateTime.UtcNow);
        }

        public Task<ReservationResult> TryReserveAsync(
            string storageKey,
            string? scope,
            string requestHash,
            TimeSpan inProgressLockDuration,
            TimeSpan retentionDuration,
            CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(storageKey)) throw new ArgumentException("StorageKey must not be empty.", nameof(storageKey));
            if (string.IsNullOrWhiteSpace(requestHash)) throw new ArgumentException("RequestHash must not be empty.", nameof(requestHash));
            cancellationToken.ThrowIfCancellationRequested();

            DateTime now = _clock();
            lock (_gate)
            {
                if (_records.TryGetValue(storageKey, out IdempotencyRecord? existing))
                {
                    if (existing.ExpiresUtc <= now)
                    {
                        _records.TryRemove(storageKey, out _);
                    }
                    else if (!string.Equals(existing.RequestHash, requestHash, StringComparison.Ordinal))
                    {
                        IdemDiagnostics.RecordOutcome("mismatch");
                        return Task.FromResult(new ReservationResult(ReservationOutcome.PayloadMismatch, Clone(existing)));
                    }
                    else if (existing.Status == IdempotencyStatus.Completed)
                    {
                        IdemDiagnostics.RecordOutcome("replay");
                        return Task.FromResult(new ReservationResult(ReservationOutcome.Replay, Clone(existing)));
                    }
                    else
                    {
                        IdemDiagnostics.RecordOutcome("conflict");
                        return Task.FromResult(new ReservationResult(ReservationOutcome.ConflictInProgress, Clone(existing)));
                    }
                }

                IdempotencyRecord created = new IdempotencyRecord
                {
                    StorageKey = storageKey,
                    Scope = scope,
                    RequestHash = requestHash,
                    Status = IdempotencyStatus.InProgress,
                    CreatedUtc = now,
                    ExpiresUtc = now + inProgressLockDuration
                };
                _records[storageKey] = created;
                IdemDiagnostics.RecordOutcome("acquired");
                return Task.FromResult(new ReservationResult(ReservationOutcome.Acquired, Clone(created)));
            }
        }

        public Task CompleteAsync(IdempotencyRecord record, CancellationToken cancellationToken = default)
        {
            if (record is null) throw new ArgumentNullException(nameof(record));
            cancellationToken.ThrowIfCancellationRequested();

            lock (_gate)
            {
                if (_records.TryGetValue(record.StorageKey, out IdempotencyRecord? existing)
                    && existing.Status == IdempotencyStatus.InProgress
                    && string.Equals(existing.RequestHash, record.RequestHash, StringComparison.Ordinal))
                {
                    record.Status = IdempotencyStatus.Completed;
                    _records[record.StorageKey] = Clone(record);
                }
            }

            return Task.CompletedTask;
        }

        public Task ReleaseAsync(string storageKey, string requestHash, CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(storageKey)) return Task.CompletedTask;
            cancellationToken.ThrowIfCancellationRequested();

            lock (_gate)
            {
                if (_records.TryGetValue(storageKey, out IdempotencyRecord? existing)
                    && existing.Status == IdempotencyStatus.InProgress
                    && string.Equals(existing.RequestHash, requestHash, StringComparison.Ordinal))
                {
                    _records.TryRemove(storageKey, out _);
                }
            }

            return Task.CompletedTask;
        }

        public Task<int> PruneOlderThanAsync(DateTime cutoffUtc, int batchSize = 500, CancellationToken cancellationToken = default)
        {
            if (batchSize <= 0) throw new ArgumentOutOfRangeException(nameof(batchSize));
            cancellationToken.ThrowIfCancellationRequested();

            int removed = 0;
            lock (_gate)
            {
                foreach (KeyValuePair<string, IdempotencyRecord> pair in _records)
                {
                    if (pair.Value.ExpiresUtc < cutoffUtc)
                    {
                        if (_records.TryRemove(pair.Key, out _))
                        {
                            removed++;
                            if (removed >= batchSize) break;
                        }
                    }
                }
            }

            return Task.FromResult(removed);
        }

        public Task EnsureSchemaAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        private static IdempotencyRecord Clone(IdempotencyRecord r) => new IdempotencyRecord
        {
            StorageKey = r.StorageKey,
            Scope = r.Scope,
            RequestHash = r.RequestHash,
            Status = r.Status,
            StatusCode = r.StatusCode,
            ContentType = r.ContentType,
            ResponseBody = r.ResponseBody is null ? null : (byte[])r.ResponseBody.Clone(),
            ResponseHeadersJson = r.ResponseHeadersJson,
            CreatedUtc = r.CreatedUtc,
            ExpiresUtc = r.ExpiresUtc
        };
    }

    /// <summary>
    /// Lightweight OpenTelemetry diagnostics for IdemFlow (active on .NET 8+, no-op on netstandard2.0).
    /// </summary>
    public static class IdemDiagnostics
    {
        public const string ActivitySourceName = "IdemFlow";
        public const string MeterName = "IdemFlow";

#if NET8_0_OR_GREATER
        private static readonly System.Diagnostics.Metrics.Meter Meter = new System.Diagnostics.Metrics.Meter(MeterName);
        private static readonly System.Diagnostics.Metrics.Counter<long> OutcomeCounter =
            Meter.CreateCounter<long>("idemflow.requests");
#endif

        internal static void RecordOutcome(string outcome)
        {
#if NET8_0_OR_GREATER
            OutcomeCounter.Add(1, new System.Collections.Generic.KeyValuePair<string, object?>("idemflow.outcome", outcome));
#endif
        }
    }
}
