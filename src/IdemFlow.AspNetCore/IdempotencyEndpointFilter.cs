using System;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace IdemFlow.AspNetCore
{
    /// <summary>
    /// Minimal API endpoint filter running the shared <see cref="IdempotencyExecutor"/> pipeline.
    /// Apply with <see cref="IdempotencyEndpointConventionExtensions.WithIdempotency{TBuilder}"/>.
    /// </summary>
    public sealed class IdempotencyEndpointFilter : IEndpointFilter
    {
        /// <inheritdoc />
        public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
        {
            if (context is null) throw new ArgumentNullException(nameof(context));
            if (next is null) throw new ArgumentNullException(nameof(next));

            HttpContext httpContext = context.HttpContext;
            IdempotencyExecutor executor = httpContext.RequestServices.GetRequiredService<IdempotencyExecutor>();

            // The handler result is executed inside the pipeline so the written response can be captured.
            await executor.ExecuteAsync(httpContext, async () =>
            {
                object? result = await next(context).ConfigureAwait(false);
                await WriteResultAsync(httpContext, result).ConfigureAwait(false);
            }).ConfigureAwait(false);

            return Results.Empty;
        }

        internal static async Task WriteResultAsync(HttpContext httpContext, object? result)
        {
            switch (result)
            {
                case null:
                    return;
                case IResult httpResult:
                    await httpResult.ExecuteAsync(httpContext).ConfigureAwait(false);
                    return;
                case string text:
                    httpContext.Response.ContentType ??= "text/plain; charset=utf-8";
                    await httpContext.Response.WriteAsync(text, httpContext.RequestAborted).ConfigureAwait(false);
                    return;
                default:
                    await httpContext.Response.WriteAsJsonAsync(result, result.GetType(), httpContext.RequestAborted).ConfigureAwait(false);
                    return;
            }
        }
    }

    /// <summary>
    /// Endpoint convention extensions for IdemFlow.
    /// </summary>
    public static class IdempotencyEndpointConventionExtensions
    {
        /// <summary>
        /// Enables idempotency for the endpoint(s) through <see cref="IdempotencyEndpointFilter"/>.
        /// The request body is buffered before parameter binding so it can be fingerprinted.
        /// </summary>
        public static TBuilder WithIdempotency<TBuilder>(this TBuilder builder)
            where TBuilder : IEndpointConventionBuilder
        {
            if (builder is null) throw new ArgumentNullException(nameof(builder));

            builder.Add(endpointBuilder =>
            {
                endpointBuilder.Metadata.Add(IdempotencyEndpointFilterMetadata.Instance);

                RequestDelegate? inner = endpointBuilder.RequestDelegate;
                if (inner is null)
                {
                    return;
                }

                endpointBuilder.RequestDelegate = async httpContext =>
                {
                    IdempotencyExecutor executor = httpContext.RequestServices.GetRequiredService<IdempotencyExecutor>();
                    if (!await executor.TryPrebufferRequestBodyAsync(httpContext).ConfigureAwait(false))
                    {
                        return;
                    }

                    await inner(httpContext).ConfigureAwait(false);
                };
            });

            builder.AddEndpointFilter(new IdempotencyEndpointFilter());
            return builder;
        }
    }
}
