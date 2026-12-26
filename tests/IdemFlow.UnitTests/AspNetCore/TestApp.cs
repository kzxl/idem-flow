using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Net.Http;
using System.Security.Claims;
using System.Text;
using System.Threading.Tasks;
using IdemFlow.Abstractions;
using IdemFlow.AspNetCore;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace IdemFlow.UnitTests.AspNetCore;

public enum PipelineMode
{
    Middleware,
    Filter
}

public sealed record Payload(string? Name);

/// <summary>Per-host mutable state observed by test endpoints.</summary>
public sealed class TestState
{
    private readonly ConcurrentDictionary<string, int> _counts = new(StringComparer.Ordinal);

    public TaskCompletionSource SlowEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public TaskCompletionSource SlowGate { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public int Increment(string name) => _counts.AddOrUpdate(name, 1, (_, value) => value + 1);

    public int Calls(string name) => _counts.TryGetValue(name, out int value) ? value : 0;
}

internal sealed class TestApp : IAsyncDisposable
{
    public const string DefaultBody = "{\"name\":\"alpha\"}";

    private readonly IHost _host;

    private TestApp(IHost host, TestState state)
    {
        _host = host;
        State = state;
        Client = host.GetTestClient();
    }

    public HttpClient Client { get; }

    public TestState State { get; }

    public IServiceProvider Services => _host.Services;

    public static async Task<TestApp> StartAsync(
        PipelineMode mode,
        Action<IdempotencyOptions>? configureOptions = null,
        Action<IdemFlowBuilder>? configureBuilder = null)
    {
        TestState state = new();
        IHost host = await new HostBuilder()
            .ConfigureWebHost(web => web
                .UseTestServer()
                .ConfigureServices(services =>
                {
                    services.AddRouting();
                    services.AddSingleton(state);
                    services.AddIdemFlow(configureOptions, configureBuilder);
                })
                .Configure(app =>
                {
                    app.Use(async (HttpContext context, RequestDelegate next) =>
                    {
                        try
                        {
                            await next(context);
                        }
                        catch (InvalidOperationException) when (!context.Response.HasStarted)
                        {
                            context.Response.Clear();
                            context.Response.StatusCode = StatusCodes.Status500InternalServerError;
                        }
                    });
                    app.Use(async (HttpContext context, RequestDelegate next) =>
                    {
                        AuthenticateFromHeaders(context);
                        await next(context);
                    });
                    app.UseRouting();
                    if (mode == PipelineMode.Middleware)
                    {
                        app.UseIdemFlow();
                    }

                    app.UseEndpoints(endpoints => MapEndpoints(endpoints, mode));
                }))
            .StartAsync();

        return new TestApp(host, state);
    }

    public Task<HttpResponseMessage> PostAsync(
        string path,
        string? key,
        string body = DefaultBody,
        string? tenant = null,
        string? user = null)
    {
        HttpRequestMessage request = new(HttpMethod.Post, path)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json")
        };
        if (key is not null)
        {
            request.Headers.TryAddWithoutValidation("Idempotency-Key", key);
        }

        if (tenant is not null)
        {
            request.Headers.TryAddWithoutValidation("X-Test-Tenant", tenant);
        }

        if (user is not null)
        {
            request.Headers.TryAddWithoutValidation("X-Test-User", user);
        }

        return Client.SendAsync(request);
    }

    public async ValueTask DisposeAsync()
    {
        Client.Dispose();
        await _host.StopAsync();
        _host.Dispose();
    }

    private static void AuthenticateFromHeaders(HttpContext context)
    {
        string? tenant = context.Request.Headers["X-Test-Tenant"];
        string? user = context.Request.Headers["X-Test-User"];
        if (string.IsNullOrEmpty(tenant) && string.IsNullOrEmpty(user))
        {
            return;
        }

        List<Claim> claims = new();
        if (!string.IsNullOrEmpty(tenant))
        {
            claims.Add(new Claim("tenant_id", tenant));
        }

        if (!string.IsNullOrEmpty(user))
        {
            claims.Add(new Claim(ClaimTypes.NameIdentifier, user));
        }

        context.User = new ClaimsPrincipal(new ClaimsIdentity(claims, "Test"));
    }

    private static void Apply(RouteHandlerBuilder builder, PipelineMode mode)
    {
        if (mode == PipelineMode.Filter)
        {
            builder.WithIdempotency();
        }
        else
        {
            builder.WithMetadata(new IdempotentAttribute());
        }
    }

    private static void MapEndpoints(IEndpointRouteBuilder endpoints, PipelineMode mode)
    {
        Apply(endpoints.MapPost("/created", (Payload payload, TestState state, HttpContext context) =>
        {
            int n = state.Increment("created");
            context.Response.Headers["X-Not-Replayed"] = "value-" + n;
            context.Response.Headers["ETag"] = "\"v" + n + "\"";
            return Results.Created("/items/" + n, new { id = n, name = payload.Name });
        }), mode);

        Apply(endpoints.MapPost("/status/{code:int}", (int code, TestState state) =>
            Results.Text("call-" + state.Increment("status"), "text/plain", statusCode: code)), mode);

        Apply(endpoints.MapPost("/fail-once/{code:int}", (int code, TestState state) =>
        {
            int n = state.Increment("fail-once");
            return n == 1
                ? Results.Text("fail", "text/plain", statusCode: code)
                : Results.Text("ok-" + n, "text/plain", statusCode: StatusCodes.Status200OK);
        }), mode);

        Apply(endpoints.MapPost("/throw-once", (TestState state) =>
        {
            int n = state.Increment("throw-once");
            if (n == 1)
            {
                throw new InvalidOperationException("Simulated handler failure.");
            }

            return Results.Text("ok-" + n, "text/plain");
        }), mode);

        Apply(endpoints.MapPost("/large", (TestState state) =>
            Results.Text(new string('x', 100) + state.Increment("large"), "text/plain")), mode);

        Apply(endpoints.MapPost("/sse", async (TestState state, HttpContext context) =>
        {
            int n = state.Increment("sse");
            context.Response.ContentType = "text/event-stream";
            await context.Response.WriteAsync("data: " + n + "\n\n");
            await context.Response.Body.FlushAsync();
        }), mode);

        Apply(endpoints.MapPost("/slow", async (TestState state) =>
        {
            int n = state.Increment("slow");
            if (n == 1)
            {
                state.SlowEntered.TrySetResult();
                await state.SlowGate.Task;
            }

            return Results.Text("slow-" + n, "text/plain");
        }), mode);

        Apply(endpoints.MapPost("/plain", (TestState state) => new { n = state.Increment("plain") }), mode);

        RouteHandlerBuilder safe = endpoints.MapGet("/safe", (TestState state) => Results.Text("safe-" + state.Increment("safe"), "text/plain"));
        Apply(safe, mode);

        endpoints.MapPost("/open", (TestState state) => Results.Text("open-" + state.Increment("open"), "text/plain"));

        endpoints.MapPost("/attr", [Idempotent] (TestState state) => Results.Text("attr-" + state.Increment("attr"), "text/plain"));
    }
}
