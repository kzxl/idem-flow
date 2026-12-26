using System;
using System.Collections.Generic;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;

namespace IdemFlow.AspNetCore
{
    /// <summary>
    /// Resolves the logical isolation scope (for example tenant and actor) of an idempotent request.
    /// Requests in different scopes never share idempotency records.
    /// </summary>
    public interface IIdempotencyScopeResolver
    {
        /// <summary>Returns the scope for <paramref name="httpContext"/>. Null or empty values map to <c>anonymous</c>.</summary>
        ValueTask<string?> ResolveScopeAsync(HttpContext httpContext, CancellationToken cancellationToken);
    }

    /// <summary>
    /// Default resolver combining tenant and actor claims of an authenticated principal; falls back to <c>anonymous</c>.
    /// </summary>
    public sealed class ClaimsIdempotencyScopeResolver : IIdempotencyScopeResolver
    {
        /// <summary>Scope used for unauthenticated principals or principals without tenant/actor claims.</summary>
        public const string AnonymousScope = "anonymous";

        private static readonly string[] TenantClaimTypes =
        {
            "tenant_id",
            "tenantid",
            "tid",
            "http://schemas.microsoft.com/identity/claims/tenantid"
        };

        private static readonly string[] ActorClaimTypes =
        {
            ClaimTypes.NameIdentifier,
            "sub",
            "oid",
            "http://schemas.microsoft.com/identity/claims/objectidentifier",
            "client_id",
            "azp",
            "appid",
            ClaimTypes.Name
        };

        /// <inheritdoc />
        public ValueTask<string?> ResolveScopeAsync(HttpContext httpContext, CancellationToken cancellationToken)
        {
            if (httpContext is null) throw new ArgumentNullException(nameof(httpContext));
            return new ValueTask<string?>(Resolve(httpContext.User));
        }

        /// <summary>Computes the scope string for <paramref name="principal"/>.</summary>
        public static string Resolve(ClaimsPrincipal? principal)
        {
            if (principal is null || principal.Identity is not { IsAuthenticated: true })
            {
                return AnonymousScope;
            }

            string? tenant = FindFirst(principal, TenantClaimTypes);
            string? actor = FindFirst(principal, ActorClaimTypes);
            if (actor is null && !string.IsNullOrWhiteSpace(principal.Identity?.Name))
            {
                actor = principal.Identity!.Name!.Trim();
            }

            if (tenant is null && actor is null)
            {
                // Never collapse authenticated principals without standard claims into the shared anonymous scope.
                return "auth:" + HashAllClaims(principal);
            }

            return "t:" + Escape(tenant) + "|a:" + Escape(actor);
        }

        private static string HashAllClaims(ClaimsPrincipal principal)
        {
            List<string> pairs = new List<string>();
            foreach (Claim claim in principal.Claims)
            {
                pairs.Add(claim.Type.Length + ":" + claim.Type + "=" + claim.Value.Length + ":" + claim.Value);
            }

            pairs.Sort(StringComparer.Ordinal);
            byte[] bytes = Encoding.UTF8.GetBytes(string.Join("\n", pairs));
            return Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        }

        private static string? FindFirst(ClaimsPrincipal principal, string[] claimTypes)
        {
            foreach (string type in claimTypes)
            {
                string? value = principal.FindFirst(type)?.Value;
                if (!string.IsNullOrWhiteSpace(value))
                {
                    return value.Trim();
                }
            }

            return null;
        }

        private static string Escape(string? value)
        {
            if (string.IsNullOrEmpty(value))
            {
                return string.Empty;
            }

            StringBuilder sb = new StringBuilder(value.Length + 4);
            foreach (char c in value)
            {
                if (c == '\\' || c == '|')
                {
                    sb.Append('\\');
                }

                sb.Append(c);
            }

            return sb.ToString();
        }
    }
}
