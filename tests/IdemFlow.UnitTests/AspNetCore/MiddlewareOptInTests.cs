using System.Linq;
using System.Net.Http;
using System.Threading.Tasks;

namespace IdemFlow.UnitTests.AspNetCore;

public sealed class MiddlewareOptInTests
{
    private static bool IsReplay(HttpResponseMessage response) =>
        response.Headers.TryGetValues("Idempotency-Replayed", out var values) && values.Contains("true");

    [Fact]
    public async Task EndpointWithoutAttribute_IsNotIntercepted_ByDefault()
    {
        await using TestApp app = await TestApp.StartAsync(PipelineMode.Middleware);

        await app.PostAsync("/open", "key-1");
        HttpResponseMessage second = await app.PostAsync("/open", "key-1");

        Assert.False(IsReplay(second));
        Assert.Equal(2, app.State.Calls("open"));
    }

    [Fact]
    public async Task GlobalOptIn_InterceptsEndpointWithoutAttribute()
    {
        await using TestApp app = await TestApp.StartAsync(PipelineMode.Middleware, configureBuilder: b => b.EnableGlobalOptIn());

        await app.PostAsync("/open", "key-1");
        HttpResponseMessage second = await app.PostAsync("/open", "key-1");

        Assert.True(IsReplay(second));
        Assert.Equal("open-1", await second.Content.ReadAsStringAsync());
        Assert.Equal(1, app.State.Calls("open"));
    }

    [Fact]
    public async Task IdempotentAttributeOnLambda_IsHonoredByMiddleware()
    {
        await using TestApp app = await TestApp.StartAsync(PipelineMode.Middleware);

        await app.PostAsync("/attr", "key-1");
        HttpResponseMessage second = await app.PostAsync("/attr", "key-1");

        Assert.True(IsReplay(second));
        Assert.Equal(1, app.State.Calls("attr"));
    }

    [Fact]
    public async Task CustomReplayHeaderName_IsUsed()
    {
        await using TestApp app = await TestApp.StartAsync(PipelineMode.Filter, o => o.ReplayHeaderName = "X-Replayed");

        await app.PostAsync("/created", "key-1");
        HttpResponseMessage second = await app.PostAsync("/created", "key-1");

        Assert.True(second.Headers.TryGetValues("X-Replayed", out var values));
        Assert.Equal("true", Assert.Single(values));
        Assert.False(second.Headers.Contains("Idempotency-Replayed"));
    }
}
