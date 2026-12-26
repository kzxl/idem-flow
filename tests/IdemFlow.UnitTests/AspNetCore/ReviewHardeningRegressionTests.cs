using System;
using System.Net;
using System.Net.Http;
using System.Security.Claims;
using System.Threading.Tasks;
using IdemFlow.Abstractions;
using IdemFlow.AspNetCore;
using IdemFlow.Core;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace IdemFlow.UnitTests.AspNetCore
{
    public sealed class ReviewHardeningRegressionTests
    {
        [Fact]
        public void ScopeResolver_ResolvesClientIdAndEntraOid_AndNeverCollapsesAuthenticatedToAnonymous()
        {
            var clientA = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim("client_id", "svc-a") }, "Bearer"));
            var clientB = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim("http://schemas.microsoft.com/identity/claims/objectidentifier", "oid-b") }, "Bearer"));
            var customClaimA = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim("custom_uid", "u1") }, "Bearer"));
            var customClaimB = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim("custom_uid", "u2") }, "Bearer"));

            string scopeA = ClaimsIdempotencyScopeResolver.Resolve(clientA);
            string scopeB = ClaimsIdempotencyScopeResolver.Resolve(clientB);
            string scopeCA = ClaimsIdempotencyScopeResolver.Resolve(customClaimA);
            string scopeCB = ClaimsIdempotencyScopeResolver.Resolve(customClaimB);

            Assert.Equal("t:|a:svc-a", scopeA);
            Assert.Equal("t:|a:oid-b", scopeB);
            Assert.StartsWith("auth:", scopeCA, StringComparison.Ordinal);
            Assert.NotEqual(ClaimsIdempotencyScopeResolver.AnonymousScope, scopeCA);
            Assert.NotEqual(scopeCA, scopeCB);
        }

        [Fact]
        public async Task Replay_NoContent204_OmitsContentLengthHeader()
        {
            using var host = await new HostBuilder()
                .ConfigureWebHost(web =>
                {
                    web.UseTestServer();
                    web.ConfigureServices(services =>
                    {
                        services.AddRouting();
                        services.AddIdemFlow();
                    });
                    web.Configure(app =>
                    {
                        app.UseRouting();
                        app.UseIdemFlow();
                        app.UseEndpoints(endpoints =>
                        {
                            endpoints.MapDelete("/api/items/1", () => Results.NoContent()).WithIdempotency();
                        });
                    });
                })
                .StartAsync();

            var client = host.GetTestClient();
            using var req1 = new HttpRequestMessage(HttpMethod.Delete, "/api/items/1");
            req1.Headers.Add("Idempotency-Key", "del-204");
            using var res1 = await client.SendAsync(req1);
            Assert.Equal(HttpStatusCode.NoContent, res1.StatusCode);

            using var req2 = new HttpRequestMessage(HttpMethod.Delete, "/api/items/1");
            req2.Headers.Add("Idempotency-Key", "del-204");
            using var res2 = await client.SendAsync(req2);
            Assert.Equal(HttpStatusCode.NoContent, res2.StatusCode);
            Assert.Equal("true", string.Join(",", res2.Headers.GetValues("Idempotency-Replayed")));
            Assert.False(res2.Content.Headers.TryGetValues("Content-Length", out _));
        }

        [Fact]
        public async Task InMemoryStore_CompleteAsync_DoesNotOverwriteDifferentRequestHash()
        {
            var store = new InMemoryIdempotencyStore();
            var key = ScopedKeyBuilder.Build("tenant-a", "POST", "/orders", "k1");

            var acquired = await store.TryReserveAsync(key, "tenant-a", "hash-new", TimeSpan.FromMinutes(2), TimeSpan.FromHours(1));
            Assert.Equal(ReservationOutcome.Acquired, acquired.Outcome);

            // Late stale completion from an earlier request with a different hash must be ignored.
            await store.CompleteAsync(new IdempotencyRecord
            {
                StorageKey = key,
                RequestHash = "hash-old",
                StatusCode = 200,
                CreatedUtc = DateTime.UtcNow,
                ExpiresUtc = DateTime.UtcNow.AddHours(1)
            });

            var check = await store.TryReserveAsync(key, "tenant-a", "hash-new", TimeSpan.FromMinutes(2), TimeSpan.FromHours(1));
            Assert.Equal(ReservationOutcome.ConflictInProgress, check.Outcome);
        }

        [Fact]
        public void ScopedKeyBuilder_LengthPrefixed_DisambiguatesDelimiterInScope()
        {
            string k1 = ScopedKeyBuilder.Build("a|POST", "/x", "k", "r");
            string k2 = ScopedKeyBuilder.Build("a", "POST|/x", "k", "r");
            Assert.NotEqual(k1, k2);
        }
    }
}
