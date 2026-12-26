using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading.Tasks;

namespace IdemFlow.UnitTests.AspNetCore;

/// <summary>
/// End-to-end scenarios executed identically through the middleware and the Minimal API endpoint filter.
/// </summary>
public sealed class IdempotencyPipelineTests
{
    private const string ReplayHeader = "Idempotency-Replayed";

    private static bool IsReplay(HttpResponseMessage response) =>
        response.Headers.TryGetValues(ReplayHeader, out var values) && values.Contains("true");

    [Theory]
    [InlineData(PipelineMode.Middleware)]
    [InlineData(PipelineMode.Filter)]
    public async Task FirstCall_ExecutesHandlerWithoutReplayHeader(PipelineMode mode)
    {
        await using TestApp app = await TestApp.StartAsync(mode);

        HttpResponseMessage response = await app.PostAsync("/created", "key-1");

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.False(IsReplay(response));
        Assert.Equal(1, app.State.Calls("created"));
        Assert.Contains("alpha", await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(PipelineMode.Middleware)]
    [InlineData(PipelineMode.Filter)]
    public async Task SecondCall_ReplaysExactResponse(PipelineMode mode)
    {
        await using TestApp app = await TestApp.StartAsync(mode);

        HttpResponseMessage first = await app.PostAsync("/created", "key-1");
        byte[] firstBody = await first.Content.ReadAsByteArrayAsync();
        HttpResponseMessage second = await app.PostAsync("/created", "key-1");
        byte[] secondBody = await second.Content.ReadAsByteArrayAsync();

        Assert.Equal(1, app.State.Calls("created"));
        Assert.Equal(first.StatusCode, second.StatusCode);
        Assert.Equal(first.Content.Headers.ContentType?.ToString(), second.Content.Headers.ContentType?.ToString());
        Assert.Equal(first.Headers.Location, second.Headers.Location);
        Assert.Equal(first.Headers.ETag?.Tag, second.Headers.ETag?.Tag);
        Assert.Equal(firstBody, secondBody);
        Assert.True(IsReplay(second));
        Assert.True(first.Headers.Contains("X-Not-Replayed"));
        Assert.False(second.Headers.Contains("X-Not-Replayed"));
    }

    [Theory]
    [InlineData(PipelineMode.Middleware)]
    [InlineData(PipelineMode.Filter)]
    public async Task SameKeyDifferentPayload_Returns422(PipelineMode mode)
    {
        await using TestApp app = await TestApp.StartAsync(mode);

        await app.PostAsync("/created", "key-1", "{\"name\":\"alpha\"}");
        HttpResponseMessage second = await app.PostAsync("/created", "key-1", "{\"name\":\"beta\"}");

        Assert.Equal(HttpStatusCode.UnprocessableEntity, second.StatusCode);
        Assert.Equal("application/problem+json", second.Content.Headers.ContentType?.MediaType);
        Assert.Equal(1, app.State.Calls("created"));
    }

    [Theory]
    [InlineData(PipelineMode.Middleware)]
    [InlineData(PipelineMode.Filter)]
    public async Task ConcurrentInFlightRequest_Returns409WithRetryAfter(PipelineMode mode)
    {
        await using TestApp app = await TestApp.StartAsync(mode);

        Task<HttpResponseMessage> firstTask = app.PostAsync("/slow", "key-1");
        await app.State.SlowEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));

        HttpResponseMessage conflict = await app.PostAsync("/slow", "key-1");
        app.State.SlowGate.TrySetResult();
        HttpResponseMessage first = await firstTask.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);
        Assert.Equal(TimeSpan.FromSeconds(2), conflict.Headers.RetryAfter?.Delta);
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Equal(1, app.State.Calls("slow"));

        HttpResponseMessage replay = await app.PostAsync("/slow", "key-1");
        Assert.True(IsReplay(replay));
        Assert.Equal("slow-1", await replay.Content.ReadAsStringAsync());
    }

    [Theory]
    [InlineData(PipelineMode.Middleware, 500)]
    [InlineData(PipelineMode.Middleware, 503)]
    [InlineData(PipelineMode.Middleware, 408)]
    [InlineData(PipelineMode.Middleware, 429)]
    [InlineData(PipelineMode.Filter, 500)]
    [InlineData(PipelineMode.Filter, 503)]
    [InlineData(PipelineMode.Filter, 408)]
    [InlineData(PipelineMode.Filter, 429)]
    public async Task RetryableFailure_ReleasesReservationForRetry(PipelineMode mode, int statusCode)
    {
        await using TestApp app = await TestApp.StartAsync(mode);
        string path = "/fail-once/" + statusCode;

        HttpResponseMessage failed = await app.PostAsync(path, "key-1");
        HttpResponseMessage retried = await app.PostAsync(path, "key-1");
        HttpResponseMessage replayed = await app.PostAsync(path, "key-1");

        Assert.Equal(statusCode, (int)failed.StatusCode);
        Assert.Equal(HttpStatusCode.OK, retried.StatusCode);
        Assert.False(IsReplay(retried));
        Assert.Equal("ok-2", await retried.Content.ReadAsStringAsync());
        Assert.True(IsReplay(replayed));
        Assert.Equal(2, app.State.Calls("fail-once"));
    }

    [Theory]
    [InlineData(PipelineMode.Middleware)]
    [InlineData(PipelineMode.Filter)]
    public async Task UnhandledException_ReleasesReservation(PipelineMode mode)
    {
        await using TestApp app = await TestApp.StartAsync(mode);

        HttpResponseMessage failed = await app.PostAsync("/throw-once", "key-1");
        HttpResponseMessage retried = await app.PostAsync("/throw-once", "key-1");

        Assert.Equal(HttpStatusCode.InternalServerError, failed.StatusCode);
        Assert.Equal(HttpStatusCode.OK, retried.StatusCode);
        Assert.Equal("ok-2", await retried.Content.ReadAsStringAsync());
    }

    [Theory]
    [InlineData(PipelineMode.Middleware)]
    [InlineData(PipelineMode.Filter)]
    public async Task ClientError_IsReplayed_WhenCacheClientErrorsEnabled(PipelineMode mode)
    {
        await using TestApp app = await TestApp.StartAsync(mode, o => o.CacheClientErrors = true);

        await app.PostAsync("/status/400", "key-1");
        HttpResponseMessage second = await app.PostAsync("/status/400", "key-1");

        Assert.Equal(HttpStatusCode.BadRequest, second.StatusCode);
        Assert.True(IsReplay(second));
        Assert.Equal("call-1", await second.Content.ReadAsStringAsync());
        Assert.Equal(1, app.State.Calls("status"));
    }

    [Theory]
    [InlineData(PipelineMode.Middleware)]
    [InlineData(PipelineMode.Filter)]
    public async Task ClientError_IsReExecuted_WhenCacheClientErrorsDisabled(PipelineMode mode)
    {
        await using TestApp app = await TestApp.StartAsync(mode, o => o.CacheClientErrors = false);

        await app.PostAsync("/status/404", "key-1");
        HttpResponseMessage second = await app.PostAsync("/status/404", "key-1");

        Assert.Equal(HttpStatusCode.NotFound, second.StatusCode);
        Assert.False(IsReplay(second));
        Assert.Equal("call-2", await second.Content.ReadAsStringAsync());
        Assert.Equal(2, app.State.Calls("status"));
    }

    [Theory]
    [InlineData(PipelineMode.Middleware)]
    [InlineData(PipelineMode.Filter)]
    public async Task OversizedRequestBody_Returns413(PipelineMode mode)
    {
        await using TestApp app = await TestApp.StartAsync(mode, o => o.MaxRequestBodyBytes = 16);

        HttpResponseMessage response = await app.PostAsync("/created", "key-1", "{\"name\":\"" + new string('a', 100) + "\"}");

        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
        Assert.Equal(0, app.State.Calls("created"));
    }

    [Theory]
    [InlineData(PipelineMode.Middleware)]
    [InlineData(PipelineMode.Filter)]
    public async Task OversizedRequestBody_WithoutKey_IsNotRejected(PipelineMode mode)
    {
        await using TestApp app = await TestApp.StartAsync(mode, o => o.MaxRequestBodyBytes = 16);

        HttpResponseMessage response = await app.PostAsync("/created", null, "{\"name\":\"" + new string('a', 100) + "\"}");

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
    }

    [Theory]
    [InlineData(PipelineMode.Middleware)]
    [InlineData(PipelineMode.Filter)]
    public async Task OversizedResponse_BypassesCaching(PipelineMode mode)
    {
        await using TestApp app = await TestApp.StartAsync(mode, o => o.MaxResponseBodyBytes = 32);

        HttpResponseMessage first = await app.PostAsync("/large", "key-1");
        HttpResponseMessage second = await app.PostAsync("/large", "key-1");

        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Equal(101, (await first.Content.ReadAsStringAsync()).Length);
        Assert.False(IsReplay(second));
        Assert.Equal(2, app.State.Calls("large"));
    }

    [Theory]
    [InlineData(PipelineMode.Middleware)]
    [InlineData(PipelineMode.Filter)]
    public async Task EventStreamResponse_BypassesCaching(PipelineMode mode)
    {
        await using TestApp app = await TestApp.StartAsync(mode);

        HttpResponseMessage first = await app.PostAsync("/sse", "key-1");
        HttpResponseMessage second = await app.PostAsync("/sse", "key-1");

        Assert.Equal("data: 1\n\n", await first.Content.ReadAsStringAsync());
        Assert.Equal("data: 2\n\n", await second.Content.ReadAsStringAsync());
        Assert.False(IsReplay(second));
        Assert.Equal(2, app.State.Calls("sse"));
    }

    [Theory]
    [InlineData(PipelineMode.Middleware)]
    [InlineData(PipelineMode.Filter)]
    public async Task SameKeyAcrossTenants_IsIsolated(PipelineMode mode)
    {
        await using TestApp app = await TestApp.StartAsync(mode);

        HttpResponseMessage tenantA = await app.PostAsync("/created", "shared", "{\"name\":\"alpha\"}", tenant: "tenant-a", user: "u1");
        HttpResponseMessage tenantB = await app.PostAsync("/created", "shared", "{\"name\":\"beta\"}", tenant: "tenant-b", user: "u1");
        HttpResponseMessage tenantAReplay = await app.PostAsync("/created", "shared", "{\"name\":\"alpha\"}", tenant: "tenant-a", user: "u1");

        Assert.Equal(HttpStatusCode.Created, tenantA.StatusCode);
        Assert.Equal(HttpStatusCode.Created, tenantB.StatusCode);
        Assert.False(IsReplay(tenantB));
        Assert.True(IsReplay(tenantAReplay));
        Assert.Equal(2, app.State.Calls("created"));
    }

    [Theory]
    [InlineData(PipelineMode.Middleware)]
    [InlineData(PipelineMode.Filter)]
    public async Task SameKeyAcrossActors_IsIsolated(PipelineMode mode)
    {
        await using TestApp app = await TestApp.StartAsync(mode);

        await app.PostAsync("/created", "shared", tenant: "tenant-a", user: "alice");
        HttpResponseMessage bob = await app.PostAsync("/created", "shared", tenant: "tenant-a", user: "bob");
        HttpResponseMessage anonymous = await app.PostAsync("/created", "shared");

        Assert.False(IsReplay(bob));
        Assert.False(IsReplay(anonymous));
        Assert.Equal(3, app.State.Calls("created"));
    }

    [Theory]
    [InlineData(PipelineMode.Middleware)]
    [InlineData(PipelineMode.Filter)]
    public async Task MissingKey_Returns400_WhenRequireKeyEnabled(PipelineMode mode)
    {
        await using TestApp app = await TestApp.StartAsync(mode, o => o.RequireKey = true);

        HttpResponseMessage response = await app.PostAsync("/created", null);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(0, app.State.Calls("created"));
    }

    [Theory]
    [InlineData(PipelineMode.Middleware)]
    [InlineData(PipelineMode.Filter)]
    public async Task MissingKey_PassesThrough_WhenKeyOptional(PipelineMode mode)
    {
        await using TestApp app = await TestApp.StartAsync(mode);

        await app.PostAsync("/created", null);
        HttpResponseMessage second = await app.PostAsync("/created", null);

        Assert.Equal(HttpStatusCode.Created, second.StatusCode);
        Assert.False(IsReplay(second));
        Assert.Equal(2, app.State.Calls("created"));
    }

    [Theory]
    [InlineData(PipelineMode.Middleware)]
    [InlineData(PipelineMode.Filter)]
    public async Task OverlongKey_Returns400(PipelineMode mode)
    {
        await using TestApp app = await TestApp.StartAsync(mode);

        HttpResponseMessage response = await app.PostAsync("/created", new string('k', 129));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(0, app.State.Calls("created"));
    }

    [Theory]
    [InlineData(PipelineMode.Middleware)]
    [InlineData(PipelineMode.Filter)]
    public async Task SameKeyOnDifferentRoutes_IsIndependent(PipelineMode mode)
    {
        await using TestApp app = await TestApp.StartAsync(mode);

        HttpResponseMessage first = await app.PostAsync("/status/201", "key-1");
        HttpResponseMessage second = await app.PostAsync("/status/202", "key-1");

        Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        Assert.Equal(HttpStatusCode.Accepted, second.StatusCode);
        Assert.False(IsReplay(second));
    }

    [Theory]
    [InlineData(PipelineMode.Middleware)]
    [InlineData(PipelineMode.Filter)]
    public async Task SafeMethod_IsNeverIntercepted(PipelineMode mode)
    {
        await using TestApp app = await TestApp.StartAsync(mode);

        using HttpRequestMessage first = new(HttpMethod.Get, "/safe");
        first.Headers.Add("Idempotency-Key", "key-1");
        using HttpRequestMessage second = new(HttpMethod.Get, "/safe");
        second.Headers.Add("Idempotency-Key", "key-1");
        await app.Client.SendAsync(first);
        HttpResponseMessage response = await app.Client.SendAsync(second);

        Assert.Equal("safe-2", await response.Content.ReadAsStringAsync());
        Assert.False(IsReplay(response));
    }

    [Theory]
    [InlineData(PipelineMode.Middleware)]
    [InlineData(PipelineMode.Filter)]
    public async Task PlainObjectResult_IsCapturedAndReplayed(PipelineMode mode)
    {
        await using TestApp app = await TestApp.StartAsync(mode);

        HttpResponseMessage first = await app.PostAsync("/plain", "key-1");
        HttpResponseMessage second = await app.PostAsync("/plain", "key-1");

        Assert.Equal("{\"n\":1}", await first.Content.ReadAsStringAsync());
        Assert.Equal("{\"n\":1}", await second.Content.ReadAsStringAsync());
        Assert.True(IsReplay(second));
        Assert.Equal(1, app.State.Calls("plain"));
    }
}
