using System;
using System.IO;
using System.Linq;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using IdemFlow.Abstractions;
using IdemFlow.AspNetCore;
using IdemFlow.Core;
using IdemFlow.SqlServer;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace IdemFlow.UnitTests.AspNetCore;

public sealed class ScopeResolverTests
{
    [Fact]
    public void Resolve_UnauthenticatedPrincipal_ReturnsAnonymous()
    {
        Assert.Equal("anonymous", ClaimsIdempotencyScopeResolver.Resolve(null));
        Assert.Equal("anonymous", ClaimsIdempotencyScopeResolver.Resolve(new ClaimsPrincipal(new ClaimsIdentity())));
    }

    [Fact]
    public void Resolve_AuthenticatedWithoutKnownClaims_ReturnsIsolatedAuthHash()
    {
        ClaimsPrincipal principal = new(new ClaimsIdentity(new[] { new Claim("role", "reader") }, "Test"));
        string scope = ClaimsIdempotencyScopeResolver.Resolve(principal);
        Assert.StartsWith("auth:", scope, StringComparison.Ordinal);
        Assert.NotEqual("anonymous", scope);
    }

    [Fact]
    public void Resolve_TenantAndActor_CombinesBoth()
    {
        ClaimsPrincipal principal = new(new ClaimsIdentity(
            new[] { new Claim("tid", "tenant-1"), new Claim("sub", "user-9") }, "Test"));

        Assert.Equal("t:tenant-1|a:user-9", ClaimsIdempotencyScopeResolver.Resolve(principal));
    }

    [Fact]
    public void Resolve_EscapesSeparatorsToPreventCollisions()
    {
        ClaimsPrincipal first = new(new ClaimsIdentity(
            new[] { new Claim("tenant_id", "a|a:b"), new Claim(ClaimTypes.NameIdentifier, "c") }, "Test"));
        ClaimsPrincipal second = new(new ClaimsIdentity(
            new[] { new Claim("tenant_id", "a"), new Claim(ClaimTypes.NameIdentifier, "b|a:c") }, "Test"));

        Assert.NotEqual(ClaimsIdempotencyScopeResolver.Resolve(first), ClaimsIdempotencyScopeResolver.Resolve(second));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void NormalizeScope_EmptyValues_BecomeAnonymous(string? scope)
    {
        Assert.Equal("anonymous", IdempotencyExecutor.NormalizeScope(scope));
    }

    [Fact]
    public void NormalizeScope_OverlongValue_IsHashedWithinColumnLimit()
    {
        string normalized = IdempotencyExecutor.NormalizeScope(new string('s', 500));

        Assert.StartsWith("sha256:", normalized, StringComparison.Ordinal);
        Assert.Equal(71, normalized.Length);
        Assert.True(normalized.Length <= SqlServerIdempotencyStore.MaxScopeLength);
        Assert.Equal(normalized, IdempotencyExecutor.NormalizeScope(new string('s', 500)));
    }
}

public sealed class ExecutorDecisionTests
{
    private static IdempotencyExecutor CreateExecutor(bool cacheClientErrors) => new(
        new InMemoryIdempotencyStore(),
        new Sha256RequestFingerprintProvider(),
        new ClaimsIdempotencyScopeResolver(),
        Options.Create(new IdempotencyOptions { CacheClientErrors = cacheClientErrors }),
        Options.Create(new IdemFlowHttpOptions()));

    [Theory]
    [InlineData(200, true, "application/json", false, false)]
    [InlineData(201, false, null, false, false)]
    [InlineData(400, true, "application/json", false, false)]
    [InlineData(400, false, "application/json", false, true)]
    [InlineData(409, false, null, false, true)]
    [InlineData(408, true, null, false, true)]
    [InlineData(429, true, null, false, true)]
    [InlineData(500, true, null, false, true)]
    [InlineData(502, true, null, false, true)]
    [InlineData(200, true, "text/event-stream", false, true)]
    [InlineData(200, true, "text/event-stream; charset=utf-8", false, true)]
    [InlineData(200, true, "application/json", true, true)]
    public void ShouldBypassCaching_FollowsReleasePolicy(int status, bool cacheClientErrors, string? contentType, bool overflowed, bool expected)
    {
        IdempotencyExecutor executor = CreateExecutor(cacheClientErrors);

        Assert.Equal(expected, executor.ShouldBypassCaching(status, contentType, overflowed, out _));
    }

    [Theory]
    [InlineData("POST", true)]
    [InlineData("PUT", true)]
    [InlineData("PATCH", true)]
    [InlineData("DELETE", true)]
    [InlineData("GET", false)]
    [InlineData("HEAD", false)]
    [InlineData("OPTIONS", false)]
    public void IsIdempotentMethod_CoversUnsafeMethodsOnly(string method, bool expected)
    {
        Assert.Equal(expected, IdempotencyExecutor.IsIdempotentMethod(method));
    }

    [Fact]
    public void Constructor_ValidatesOptions()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new IdempotencyExecutor(
            new InMemoryIdempotencyStore(),
            new Sha256RequestFingerprintProvider(),
            new ClaimsIdempotencyScopeResolver(),
            Options.Create(new IdempotencyOptions { MaxKeyLength = 0 }),
            Options.Create(new IdemFlowHttpOptions())));
    }
}

public sealed class ResponseCaptureStreamTests
{
    [Fact]
    public async Task Write_WithinCap_ForwardsAndCaptures()
    {
        using MemoryStream inner = new();
        using ResponseCaptureStream capture = new(inner, 8);

        await capture.WriteAsync(new byte[] { 1, 2, 3 });
        capture.Write(new byte[] { 4, 5 }, 0, 2);

        Assert.False(capture.Overflowed);
        Assert.Equal(new byte[] { 1, 2, 3, 4, 5 }, capture.GetCapturedBytes());
        Assert.Equal(new byte[] { 1, 2, 3, 4, 5 }, inner.ToArray());
    }

    [Fact]
    public async Task Write_BeyondCap_KeepsForwardingButDropsCapture()
    {
        using MemoryStream inner = new();
        using ResponseCaptureStream capture = new(inner, 4);

        await capture.WriteAsync(new byte[] { 1, 2, 3 });
        await capture.WriteAsync(new byte[] { 4, 5, 6 });

        Assert.True(capture.Overflowed);
        Assert.Null(capture.GetCapturedBytes());
        Assert.Equal(6, inner.ToArray().Length);
    }
}

public sealed class RegistrationTests
{
    private sealed class FixedScopeResolver : IIdempotencyScopeResolver
    {
        public ValueTask<string?> ResolveScopeAsync(HttpContext httpContext, CancellationToken cancellationToken) =>
            new ValueTask<string?>("fixed");
    }

    [Fact]
    public void AddIdemFlow_RegistersDefaults()
    {
        using ServiceProvider provider = new ServiceCollection().AddIdemFlow().BuildServiceProvider();

        Assert.IsType<InMemoryIdempotencyStore>(provider.GetRequiredService<IIdempotencyStore>());
        Assert.IsType<Sha256RequestFingerprintProvider>(provider.GetRequiredService<IRequestFingerprintProvider>());
        Assert.IsType<ClaimsIdempotencyScopeResolver>(provider.GetRequiredService<IIdempotencyScopeResolver>());
        Assert.NotNull(provider.GetRequiredService<IdempotencyExecutor>());
    }

    [Fact]
    public void AddIdemFlow_AppliesOptionsDelegate()
    {
        using ServiceProvider provider = new ServiceCollection()
            .AddIdemFlow(o => o.HeaderName = "X-Request-Key")
            .BuildServiceProvider();

        Assert.Equal("X-Request-Key", provider.GetRequiredService<IdempotencyExecutor>().Options.HeaderName);
    }

    [Fact]
    public void UseSqlServer_ConnectionString_RegistersSqlStore()
    {
        using ServiceProvider provider = new ServiceCollection()
            .AddIdemFlow(configureBuilder: b => b.UseSqlServer("Server=.;Database=Idem", o => o.SchemaName = "idem"))
            .BuildServiceProvider();

        SqlServerIdempotencyStore store = Assert.IsType<SqlServerIdempotencyStore>(provider.GetRequiredService<IIdempotencyStore>());
        Assert.Equal("[idem].[IdempotencyRecords]", store.Statements.QualifiedTableName);
    }

    [Fact]
    public void UseSqlServer_Factory_RegistersSqlStore()
    {
        using ServiceProvider provider = new ServiceCollection()
            .AddIdemFlow(configureBuilder: b => b.UseSqlServer(_ => new SqlServerIdempotencyOptions
            {
                ConnectionString = "Server=.;Database=Idem",
                TablePrefix = "App_"
            }))
            .BuildServiceProvider();

        SqlServerIdempotencyStore store = Assert.IsType<SqlServerIdempotencyStore>(provider.GetRequiredService<IIdempotencyStore>());
        Assert.Equal("App_IdempotencyRecords", store.Statements.TableName);
    }

    [Fact]
    public void UseInMemory_ReplacesPreviouslyConfiguredStore()
    {
        using ServiceProvider provider = new ServiceCollection()
            .AddIdemFlow(configureBuilder: b => b.UseSqlServer("Server=.;Database=Idem").UseInMemory())
            .BuildServiceProvider();

        Assert.IsType<InMemoryIdempotencyStore>(provider.GetRequiredService<IIdempotencyStore>());
    }

    [Fact]
    public void UseScopeResolver_ReplacesDefaultResolver()
    {
        using ServiceProvider provider = new ServiceCollection()
            .AddIdemFlow(configureBuilder: b => b.UseScopeResolver<FixedScopeResolver>())
            .BuildServiceProvider();

        Assert.IsType<FixedScopeResolver>(provider.GetRequiredService<IIdempotencyScopeResolver>());
    }

    [Fact]
    public void EnableBackgroundPrune_RegistersHostedServiceAndOptions()
    {
        using ServiceProvider provider = new ServiceCollection()
            .AddIdemFlow(configureBuilder: b => b.EnableBackgroundPrune(TimeSpan.FromSeconds(30), 250))
            .BuildServiceProvider();

        Assert.Contains(provider.GetServices<IHostedService>(), s => s is IdemPruneBackgroundService);
        IdemPruneOptions options = provider.GetRequiredService<IOptions<IdemPruneOptions>>().Value;
        Assert.Equal(TimeSpan.FromSeconds(30), options.Interval);
        Assert.Equal(250, options.BatchSize);
    }

    [Fact]
    public void EnableBackgroundPrune_RejectsInvalidArguments()
    {
        ServiceCollection services = new();
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            services.AddIdemFlow(configureBuilder: b => b.EnableBackgroundPrune(TimeSpan.Zero)));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            services.AddIdemFlow(configureBuilder: b => b.EnableBackgroundPrune(batchSize: 0)));
    }
}

public sealed class PruneBackgroundServiceTests
{
    private static readonly DateTime T0 = new(2026, 3, 1, 0, 0, 0, DateTimeKind.Utc);

    private sealed class FixedTimeProvider : TimeProvider
    {
        private readonly DateTimeOffset _now;

        public FixedTimeProvider(DateTime utcNow) => _now = new DateTimeOffset(utcNow);

        public override DateTimeOffset GetUtcNow() => _now;
    }

    private sealed class CountingStore : IIdempotencyStore
    {
        public TaskCompletionSource<DateTime> Pruned { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int LastBatchSize { get; private set; }

        public Task<ReservationResult> TryReserveAsync(string storageKey, string? scope, string requestHash, TimeSpan inProgressLockDuration, TimeSpan retentionDuration, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task CompleteAsync(IdempotencyRecord record, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task ReleaseAsync(string storageKey, string requestHash, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<int> PruneOlderThanAsync(DateTime cutoffUtc, int batchSize = 500, CancellationToken cancellationToken = default)
        {
            LastBatchSize = batchSize;
            Pruned.TrySetResult(cutoffUtc);
            return Task.FromResult(3);
        }

        public Task EnsureSchemaAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    [Fact]
    public async Task PruneOnce_RemovesExpiredRecordsFromStore()
    {
        InMemoryIdempotencyStore store = new(() => T0);
        await store.TryReserveAsync("expired", null, "hash", TimeSpan.FromMinutes(1), TimeSpan.FromHours(1));
        IdemPruneBackgroundService service = new(
            store,
            Options.Create(new IdemPruneOptions()),
            timeProvider: new FixedTimeProvider(T0.AddMinutes(5)));

        int removed = await service.PruneOnceAsync();

        Assert.Equal(1, removed);
        ReservationResult again = await store.TryReserveAsync("expired", null, "other", TimeSpan.FromMinutes(1), TimeSpan.FromHours(1));
        Assert.Equal(ReservationOutcome.Acquired, again.Outcome);
    }

    [Fact]
    public async Task ExecuteAsync_PrunesImmediatelyWithConfiguredBatchSize()
    {
        CountingStore store = new();
        IdemPruneBackgroundService service = new(
            store,
            Options.Create(new IdemPruneOptions { Interval = TimeSpan.FromHours(1), BatchSize = 42 }),
            timeProvider: new FixedTimeProvider(T0));

        await service.StartAsync(CancellationToken.None);
        DateTime cutoff = await store.Pruned.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await service.StopAsync(CancellationToken.None);

        Assert.Equal(T0, cutoff);
        Assert.Equal(42, store.LastBatchSize);
    }

    [Fact]
    public void Options_Validate_RejectsNonPositiveValues()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new IdemPruneOptions { Interval = TimeSpan.Zero }.Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => new IdemPruneOptions { BatchSize = -1 }.Validate());
    }
}
