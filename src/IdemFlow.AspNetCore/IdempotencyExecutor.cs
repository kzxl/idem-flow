using System;
using System.Buffers;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using IdemFlow.Abstractions;
using IdemFlow.Core;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;

namespace IdemFlow.AspNetCore
{
    /// <summary>
    /// Core idempotency pipeline shared by <see cref="IdempotencyMiddleware"/> and <see cref="IdempotencyEndpointFilter"/>:
    /// key validation, bounded body buffering, fingerprinting, reservation, replay, response capture, and release.
    /// </summary>
    public sealed class IdempotencyExecutor
    {
        /// <summary>Content type of Server-Sent Events responses, which are never cached.</summary>
        public const string EventStreamContentType = "text/event-stream";

        /// <summary>Maximum persisted scope length; longer scopes are replaced by their SHA-256 digest.</summary>
        public const int MaxScopeLength = 128;

        internal const string HandledItemKey = "IdemFlow.Handled";
        internal const string BufferedBodyItemKey = "IdemFlow.BufferedBody";

        private const string ProblemContentType = "application/problem+json";
        private const int ReadChunkSize = 16 * 1024;

        private static readonly Action<ILogger, string, string, Exception?> LogReleased =
            LoggerMessage.Define<string, string>(
                LogLevel.Debug,
                new EventId(1, "IdempotencyReservationReleased"),
                "Released idempotency reservation {StorageKey} ({Reason}).");

        private static readonly Action<ILogger, string, Exception?> LogCompleteFailed =
            LoggerMessage.Define<string>(
                LogLevel.Warning,
                new EventId(2, "IdempotencyCompleteFailed"),
                "Failed to persist idempotency record {StorageKey}; releasing the reservation.");

        private static readonly Action<ILogger, string, Exception?> LogReleaseFailed =
            LoggerMessage.Define<string>(
                LogLevel.Warning,
                new EventId(3, "IdempotencyReleaseFailed"),
                "Failed to release idempotency reservation {StorageKey}.");

        private readonly IIdempotencyStore _store;
        private readonly IRequestFingerprintProvider _fingerprints;
        private readonly IIdempotencyScopeResolver _scopeResolver;
        private readonly IdempotencyOptions _options;
        private readonly IdemFlowHttpOptions _httpOptions;
        private readonly ILogger _logger;
        private readonly TimeProvider _time;

        /// <summary>Creates the executor.</summary>
        public IdempotencyExecutor(
            IIdempotencyStore store,
            IRequestFingerprintProvider fingerprintProvider,
            IIdempotencyScopeResolver scopeResolver,
            IOptions<IdempotencyOptions> options,
            IOptions<IdemFlowHttpOptions> httpOptions,
            ILogger<IdempotencyExecutor>? logger = null,
            TimeProvider? timeProvider = null)
        {
            _store = store ?? throw new ArgumentNullException(nameof(store));
            _fingerprints = fingerprintProvider ?? throw new ArgumentNullException(nameof(fingerprintProvider));
            _scopeResolver = scopeResolver ?? throw new ArgumentNullException(nameof(scopeResolver));
            _options = (options ?? throw new ArgumentNullException(nameof(options))).Value;
            _options.Validate();
            _httpOptions = (httpOptions ?? throw new ArgumentNullException(nameof(httpOptions))).Value;
            _logger = (ILogger?)logger ?? NullLogger.Instance;
            _time = timeProvider ?? TimeProvider.System;
        }

        /// <summary>Gets the effective idempotency options.</summary>
        public IdempotencyOptions Options => _options;

        /// <summary>Returns <c>true</c> for HTTP methods subject to idempotency enforcement (POST, PUT, PATCH, DELETE).</summary>
        public static bool IsIdempotentMethod(string? method) =>
            HttpMethods.IsPost(method ?? string.Empty)
            || HttpMethods.IsPut(method ?? string.Empty)
            || HttpMethods.IsPatch(method ?? string.Empty)
            || HttpMethods.IsDelete(method ?? string.Empty);

        /// <summary>
        /// Runs the idempotency pipeline around <paramref name="next"/>. <paramref name="next"/> must fully write the response.
        /// </summary>
        public async Task ExecuteAsync(HttpContext httpContext, Func<Task> next)
        {
            if (httpContext is null) throw new ArgumentNullException(nameof(httpContext));
            if (next is null) throw new ArgumentNullException(nameof(next));

            if (httpContext.Items.ContainsKey(HandledItemKey))
            {
                await next().ConfigureAwait(false);
                return;
            }

            httpContext.Items[HandledItemKey] = true;
            HttpRequest request = httpContext.Request;
            if (!IsIdempotentMethod(request.Method))
            {
                await next().ConfigureAwait(false);
                return;
            }

            StringValues keyValues = request.Headers[_options.HeaderName];
            if (keyValues.Count == 0)
            {
                if (_options.RequireKey)
                {
                    await WriteProblemAsync(httpContext, StatusCodes.Status400BadRequest, "Missing idempotency key",
                        "The '" + _options.HeaderName + "' header is required for this request.").ConfigureAwait(false);
                    return;
                }

                await next().ConfigureAwait(false);
                return;
            }

            string? rawKey = keyValues.Count == 1 ? keyValues[0] : null;
            if (string.IsNullOrWhiteSpace(rawKey) || rawKey.Length > _options.MaxKeyLength)
            {
                await WriteProblemAsync(httpContext, StatusCodes.Status400BadRequest, "Invalid idempotency key",
                    "The '" + _options.HeaderName + "' header must contain a single non-empty value of at most " +
                    _options.MaxKeyLength.ToString(CultureInfo.InvariantCulture) + " characters.").ConfigureAwait(false);
                return;
            }

            byte[]? body = await BufferRequestBodyAsync(httpContext).ConfigureAwait(false);
            if (body is null)
            {
                await WriteRequestTooLargeAsync(httpContext).ConfigureAwait(false);
                return;
            }

            string? resolvedScope = await _scopeResolver.ResolveScopeAsync(httpContext, httpContext.RequestAborted).ConfigureAwait(false);
            string scope = NormalizeScope(resolvedScope);
            string path = (request.PathBase + request.Path).Value ?? "/";
            string storageKey = ScopedKeyBuilder.Build(scope, request.Method, path, rawKey);
            string requestHash = _fingerprints.ComputeFingerprint(new IdempotentRequestDescriptor
            {
                Method = request.Method,
                Path = path,
                QueryString = request.QueryString.Value ?? string.Empty,
                ContentType = request.ContentType,
                Body = body
            });

            ReservationResult reservation = await _store.TryReserveAsync(
                storageKey,
                scope,
                requestHash,
                _options.InProgressLockDuration,
                _options.RetentionDuration,
                httpContext.RequestAborted).ConfigureAwait(false);

            if (reservation.Outcome == ReservationOutcome.Acquired)
            {
                await ExecuteOwnedAsync(httpContext, next, storageKey, scope, requestHash, reservation.Existing).ConfigureAwait(false);
                return;
            }

            if (reservation.Outcome == ReservationOutcome.PayloadMismatch)
            {
                await WriteProblemAsync(httpContext, StatusCodes.Status422UnprocessableEntity, "Idempotency key reused",
                    "The idempotency key was already used with a different request payload.").ConfigureAwait(false);
                return;
            }

            if (reservation.Outcome == ReservationOutcome.Replay && reservation.Existing is not null)
            {
                await WriteReplayAsync(httpContext, reservation.Existing).ConfigureAwait(false);
                return;
            }

            httpContext.Response.Headers["Retry-After"] = _options.ConflictRetryAfterSeconds.ToString(CultureInfo.InvariantCulture);
            await WriteProblemAsync(httpContext, StatusCodes.Status409Conflict, "Request in progress",
                "A request with the same idempotency key is still being processed.").ConfigureAwait(false);
        }

        /// <summary>
        /// Buffers the request body before model binding (used by <see cref="IdempotencyEndpointFilter"/> endpoints).
        /// Returns <c>false</c> after writing HTTP 413 when the body exceeds <see cref="IdempotencyOptions.MaxRequestBodyBytes"/>.
        /// </summary>
        public async Task<bool> TryPrebufferRequestBodyAsync(HttpContext httpContext)
        {
            if (httpContext is null) throw new ArgumentNullException(nameof(httpContext));
            if (!IsIdempotentMethod(httpContext.Request.Method) || !httpContext.Request.Headers.ContainsKey(_options.HeaderName))
            {
                return true;
            }

            byte[]? body = await BufferRequestBodyAsync(httpContext).ConfigureAwait(false);
            if (body is not null)
            {
                return true;
            }

            await WriteRequestTooLargeAsync(httpContext).ConfigureAwait(false);
            return false;
        }

        /// <summary>Normalizes a resolved scope: empty values become <c>anonymous</c>; values over 128 characters are hashed.</summary>
        public static string NormalizeScope(string? scope)
        {
            if (string.IsNullOrWhiteSpace(scope))
            {
                return ClaimsIdempotencyScopeResolver.AnonymousScope;
            }

            string trimmed = scope.Trim();
            if (trimmed.Length <= MaxScopeLength)
            {
                return trimmed;
            }

            byte[] digest = SHA256.HashData(Encoding.UTF8.GetBytes(trimmed));
            return "sha256:" + Convert.ToHexString(digest).ToLowerInvariant();
        }

        internal bool ShouldBypassCaching(int statusCode, string? contentType, bool overflowed, out string reason)
        {
            if (statusCode >= 500)
            {
                reason = "server-error";
                return true;
            }

            if (statusCode == StatusCodes.Status408RequestTimeout || statusCode == StatusCodes.Status429TooManyRequests)
            {
                reason = "transient-client-error";
                return true;
            }

            if (statusCode >= 400 && !_options.CacheClientErrors)
            {
                reason = "client-error";
                return true;
            }

            if (IsEventStream(contentType))
            {
                reason = "streaming";
                return true;
            }

            if (overflowed)
            {
                reason = "response-too-large";
                return true;
            }

            reason = string.Empty;
            return false;
        }

        internal static bool IsEventStream(string? contentType) =>
            contentType is not null && contentType.TrimStart().StartsWith(EventStreamContentType, StringComparison.OrdinalIgnoreCase);

        internal async Task<byte[]?> BufferRequestBodyAsync(HttpContext httpContext)
        {
            if (httpContext.Items.TryGetValue(BufferedBodyItemKey, out object? cached) && cached is byte[] cachedBytes)
            {
                return cachedBytes;
            }

            HttpRequest request = httpContext.Request;
            int max = _options.MaxRequestBodyBytes;
            if (request.ContentLength.HasValue && request.ContentLength.Value > max)
            {
                return null;
            }

            request.EnableBuffering();
            if (request.Body.CanSeek && request.Body.Position > 0)
            {
                request.Body.Position = 0;
            }
            using MemoryStream copy = new MemoryStream();
            byte[] chunk = ArrayPool<byte>.Shared.Rent(ReadChunkSize);
            try
            {
                while (true)
                {
                    int read = await request.Body.ReadAsync(chunk.AsMemory(0, chunk.Length), httpContext.RequestAborted).ConfigureAwait(false);
                    if (read == 0)
                    {
                        break;
                    }

                    if (copy.Length + read > max)
                    {
                        request.Body.Position = 0;
                        return null;
                    }

                    copy.Write(chunk, 0, read);
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(chunk);
            }

            // Rewind so model binding / the next delegate reads the full body again.
            request.Body.Position = 0;
            byte[] bytes = copy.ToArray();
            httpContext.Items[BufferedBodyItemKey] = bytes;
            return bytes;
        }

        private async Task ExecuteOwnedAsync(
            HttpContext httpContext,
            Func<Task> next,
            string storageKey,
            string scope,
            string requestHash,
            IdempotencyRecord? owned)
        {
            HttpResponse response = httpContext.Response;
            Stream originalBody = response.Body;
            using ResponseCaptureStream capture = new ResponseCaptureStream(originalBody, _options.MaxResponseBodyBytes);
            response.Body = capture;

            bool succeeded = false;
            try
            {
                await next().ConfigureAwait(false);
                succeeded = true;
            }
            finally
            {
                response.Body = originalBody;
                if (!succeeded)
                {
                    await SafeReleaseAsync(storageKey, requestHash, "exception").ConfigureAwait(false);
                }
            }

            if (ShouldBypassCaching(response.StatusCode, response.ContentType, capture.Overflowed, out string reason))
            {
                await SafeReleaseAsync(storageKey, requestHash, reason).ConfigureAwait(false);
                return;
            }

            DateTime now = _time.GetUtcNow().UtcDateTime;
            IdempotencyRecord record = new IdempotencyRecord
            {
                StorageKey = storageKey,
                Scope = scope,
                RequestHash = requestHash,
                Status = IdempotencyStatus.Completed,
                StatusCode = response.StatusCode,
                ContentType = response.ContentType,
                ResponseBody = capture.GetCapturedBytes() ?? Array.Empty<byte>(),
                ResponseHeadersJson = CaptureHeaders(response),
                CreatedUtc = owned?.CreatedUtc ?? now,
                ExpiresUtc = now + _options.RetentionDuration
            };

            try
            {
                await _store.CompleteAsync(record, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                LogCompleteFailed(_logger, storageKey, ex);
                await SafeReleaseAsync(storageKey, requestHash, "complete-failed").ConfigureAwait(false);
            }
        }

        private async Task SafeReleaseAsync(string storageKey, string requestHash, string reason)
        {
            try
            {
                await _store.ReleaseAsync(storageKey, requestHash, CancellationToken.None).ConfigureAwait(false);
                LogReleased(_logger, storageKey, reason, null);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                LogReleaseFailed(_logger, storageKey, ex);
            }
        }

        private string? CaptureHeaders(HttpResponse response)
        {
            Dictionary<string, string?[]>? captured = null;
            foreach (string name in _httpOptions.ReplayableResponseHeaders)
            {
                if (response.Headers.TryGetValue(name, out StringValues values) && values.Count > 0)
                {
                    captured ??= new Dictionary<string, string?[]>(StringComparer.OrdinalIgnoreCase);
                    captured[name] = values.ToArray();
                }
            }

            return captured is null ? null : JsonSerializer.Serialize(captured);
        }

        private async Task WriteReplayAsync(HttpContext httpContext, IdempotencyRecord record)
        {
            HttpResponse response = httpContext.Response;
            response.StatusCode = record.StatusCode ?? StatusCodes.Status200OK;
            if (!string.IsNullOrEmpty(record.ContentType))
            {
                response.ContentType = record.ContentType;
            }

            Dictionary<string, string?[]>? headers = DeserializeHeaders(record.ResponseHeadersJson);
            if (headers is not null)
            {
                foreach (KeyValuePair<string, string?[]> header in headers)
                {
                    if (_httpOptions.ReplayableResponseHeaders.Contains(header.Key))
                    {
                        response.Headers[header.Key] = new StringValues(header.Value);
                    }
                }
            }

            if (!string.IsNullOrEmpty(_options.ReplayHeaderName))
            {
                response.Headers[_options.ReplayHeaderName] = "true";
            }

            byte[] body = record.ResponseBody ?? Array.Empty<byte>();
            if (response.StatusCode >= 200 && response.StatusCode != StatusCodes.Status204NoContent && response.StatusCode != StatusCodes.Status304NotModified)
            {
                response.ContentLength = body.Length;
            }
            if (body.Length > 0)
            {
                await response.Body.WriteAsync(body, httpContext.RequestAborted).ConfigureAwait(false);
            }
        }

        private static Dictionary<string, string?[]>? DeserializeHeaders(string? json)
        {
            if (string.IsNullOrWhiteSpace(json))
            {
                return null;
            }

            try
            {
                return JsonSerializer.Deserialize<Dictionary<string, string?[]>>(json);
            }
            catch (JsonException)
            {
                return null;
            }
        }

        private Task WriteRequestTooLargeAsync(HttpContext httpContext) =>
            WriteProblemAsync(httpContext, StatusCodes.Status413PayloadTooLarge, "Request body too large",
                "Idempotent request bodies are limited to " +
                _options.MaxRequestBodyBytes.ToString(CultureInfo.InvariantCulture) + " bytes.");

        private static async Task WriteProblemAsync(HttpContext httpContext, int statusCode, string title, string detail)
        {
            HttpResponse response = httpContext.Response;
            if (response.HasStarted)
            {
                return;
            }

            response.StatusCode = statusCode;
            response.ContentType = ProblemContentType;
            Dictionary<string, object> payload = new Dictionary<string, object>(StringComparer.Ordinal)
            {
                ["type"] = "about:blank",
                ["title"] = title,
                ["status"] = statusCode,
                ["detail"] = detail
            };
            await JsonSerializer.SerializeAsync(response.Body, payload, cancellationToken: httpContext.RequestAborted).ConfigureAwait(false);
        }
    }
}
