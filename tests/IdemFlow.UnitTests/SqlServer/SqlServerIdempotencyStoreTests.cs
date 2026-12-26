using System;
using System.Data;
using System.Linq;
using System.Threading.Tasks;
using IdemFlow.Abstractions;
using IdemFlow.SqlServer;

namespace IdemFlow.UnitTests.SqlServer;

public sealed class SqlServerIdempotencyStoreTests
{
    private static readonly DateTime Now = new(2026, 1, 15, 10, 0, 0, DateTimeKind.Utc);
    private static readonly TimeSpan Lock = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan Retention = TimeSpan.FromHours(24);

    private readonly FakeDb _db = new();

    private SqlServerIdempotencyStore CreateStore(Action<SqlServerIdempotencyOptions>? configure = null)
    {
        SqlServerIdempotencyOptions options = new()
        {
            ConnectionFactory = _db.CreateConnection,
            UtcNowProvider = () => Now
        };
        configure?.Invoke(options);
        return new SqlServerIdempotencyStore(options);
    }

    private static object?[] Row(string hash, IdempotencyStatus status, DateTime? expires = null, int? statusCode = null, byte[]? body = null) =>
        new object?[]
        {
            "key-1", "scope-a", hash, (byte)status, statusCode, statusCode is null ? null : "application/json", body,
            statusCode is null ? null : "{\"Location\":[\"/items/1\"]}", Now.AddMinutes(-1), expires ?? Now.AddHours(1)
        };

    [Fact]
    public async Task TryReserve_InsertSucceeds_ReturnsAcquired()
    {
        SqlServerIdempotencyStore store = CreateStore();
        _db.Handler = _ => 1;

        ReservationResult result = await store.TryReserveAsync("key-1", "scope-a", "hash-1", Lock, Retention);

        Assert.Equal(ReservationOutcome.Acquired, result.Outcome);
        Assert.NotNull(result.Existing);
        Assert.Equal(IdempotencyStatus.InProgress, result.Existing!.Status);
        Assert.Equal(Now + Lock, result.Existing.ExpiresUtc);
        ExecutedCommand command = Assert.Single(_db.Executed);
        Assert.Equal(store.Statements.Reserve, command.CommandText);
        Assert.Equal(FakeCallKind.Scalar, command.Kind);
    }

    [Fact]
    public async Task TryReserve_BindsAllParameters()
    {
        SqlServerIdempotencyStore store = CreateStore();
        _db.Handler = _ => 1;

        await store.TryReserveAsync("key-1", null, "hash-1", Lock, Retention);

        ExecutedCommand command = Assert.Single(_db.Executed);
        Assert.Equal("key-1", command.Value("@StorageKey"));
        Assert.Equal(DBNull.Value, command.Value("@Scope"));
        Assert.Equal("hash-1", command.Value("@RequestHash"));
        Assert.Equal(Now, command.Value("@NowUtc"));
        Assert.Equal(Now + Lock, command.Value("@ExpiresUtc"));
        Assert.Equal(DbType.String, command.Parameters["@StorageKey"].DbType);
        Assert.Equal(200, command.Parameters["@StorageKey"].Size);
        Assert.Equal(DbType.DateTime2, command.Parameters["@NowUtc"].DbType);
    }

    [Fact]
    public async Task TryReserve_ExistingCompletedSameHash_ReturnsReplay()
    {
        SqlServerIdempotencyStore store = CreateStore();
        byte[] body = { 1, 2, 3 };
        _db.Handler = c => c.Kind == FakeCallKind.Scalar ? (object)0 : FakeDb.Rows(Row("hash-1", IdempotencyStatus.Completed, statusCode: 201, body: body));

        ReservationResult result = await store.TryReserveAsync("key-1", "scope-a", "hash-1", Lock, Retention);

        Assert.Equal(ReservationOutcome.Replay, result.Outcome);
        Assert.Equal(201, result.Existing!.StatusCode);
        Assert.Equal(body, result.Existing.ResponseBody);
        Assert.Equal("application/json", result.Existing.ContentType);
        Assert.Equal(DateTimeKind.Utc, result.Existing.ExpiresUtc.Kind);
        Assert.Equal(2, _db.Executed.Count);
        Assert.Equal(store.Statements.SelectByKey, _db.Executed[1].CommandText);
    }

    [Fact]
    public async Task TryReserve_ExistingInProgressSameHash_ReturnsConflict()
    {
        SqlServerIdempotencyStore store = CreateStore();
        _db.Handler = c => c.Kind == FakeCallKind.Scalar ? (object)0 : FakeDb.Rows(Row("hash-1", IdempotencyStatus.InProgress));

        ReservationResult result = await store.TryReserveAsync("key-1", "scope-a", "hash-1", Lock, Retention);

        Assert.Equal(ReservationOutcome.ConflictInProgress, result.Outcome);
    }

    [Theory]
    [InlineData(IdempotencyStatus.InProgress)]
    [InlineData(IdempotencyStatus.Completed)]
    public async Task TryReserve_ExistingDifferentHash_ReturnsPayloadMismatch(IdempotencyStatus status)
    {
        SqlServerIdempotencyStore store = CreateStore();
        _db.Handler = c => c.Kind == FakeCallKind.Scalar ? (object)0 : FakeDb.Rows(Row("other-hash", status, statusCode: 200));

        ReservationResult result = await store.TryReserveAsync("key-1", "scope-a", "hash-1", Lock, Retention);

        Assert.Equal(ReservationOutcome.PayloadMismatch, result.Outcome);
    }

    [Theory]
    [InlineData(2627, IdempotencyStatus.Completed, ReservationOutcome.Replay)]
    [InlineData(2601, IdempotencyStatus.InProgress, ReservationOutcome.ConflictInProgress)]
    public async Task TryReserve_DuplicateKeyRace_FallsBackToExistingRow(int errorNumber, IdempotencyStatus status, ReservationOutcome expected)
    {
        SqlServerIdempotencyStore store = CreateStore();
        _db.Handler = c => c.Kind == FakeCallKind.Scalar
            ? throw new FakeDbException(errorNumber)
            : FakeDb.Rows(Row("hash-1", status, statusCode: 200));

        ReservationResult result = await store.TryReserveAsync("key-1", "scope-a", "hash-1", Lock, Retention);

        Assert.Equal(expected, result.Outcome);
    }

    [Fact]
    public async Task TryReserve_NonDuplicateError_Propagates()
    {
        SqlServerIdempotencyStore store = CreateStore();
        _db.Handler = _ => throw new FakeDbException(1205);

        await Assert.ThrowsAsync<FakeDbException>(() => store.TryReserveAsync("key-1", "scope-a", "hash-1", Lock, Retention));
    }

    [Fact]
    public async Task TryReserve_CompetingRowVanished_RetriesAndAcquires()
    {
        SqlServerIdempotencyStore store = CreateStore();
        int scalarCalls = 0;
        _db.Handler = c =>
        {
            if (c.Kind == FakeCallKind.Scalar)
            {
                scalarCalls++;
                return scalarCalls == 1 ? 0 : 1;
            }

            return FakeDb.Rows();
        };

        ReservationResult result = await store.TryReserveAsync("key-1", "scope-a", "hash-1", Lock, Retention);

        Assert.Equal(ReservationOutcome.Acquired, result.Outcome);
        Assert.Equal(2, scalarCalls);
    }

    [Fact]
    public async Task TryReserve_SelectedRowExpired_Retries()
    {
        SqlServerIdempotencyStore store = CreateStore();
        int scalarCalls = 0;
        _db.Handler = c =>
        {
            if (c.Kind == FakeCallKind.Scalar)
            {
                scalarCalls++;
                return scalarCalls == 1 ? 0 : 1;
            }

            return FakeDb.Rows(Row("hash-1", IdempotencyStatus.InProgress, expires: Now.AddSeconds(-1)));
        };

        ReservationResult result = await store.TryReserveAsync("key-1", "scope-a", "hash-1", Lock, Retention);

        Assert.Equal(ReservationOutcome.Acquired, result.Outcome);
    }

    [Fact]
    public async Task TryReserve_PersistentlyVanishingRow_StopsAfterMaxAttempts()
    {
        SqlServerIdempotencyStore store = CreateStore();
        _db.Handler = c => c.Kind == FakeCallKind.Scalar ? (object)0 : FakeDb.Rows();

        ReservationResult result = await store.TryReserveAsync("key-1", "scope-a", "hash-1", Lock, Retention);

        Assert.Equal(ReservationOutcome.ConflictInProgress, result.Outcome);
        Assert.Equal(SqlServerIdempotencyStore.MaxReserveAttempts, _db.Executed.Count(c => c.Kind == FakeCallKind.Scalar));
    }

    [Fact]
    public async Task TryReserve_StorageKeyTooLong_Throws()
    {
        SqlServerIdempotencyStore store = CreateStore();
        await Assert.ThrowsAsync<ArgumentException>(() =>
            store.TryReserveAsync(new string('k', 201), "scope", "hash", Lock, Retention));
        Assert.Empty(_db.Executed);
    }

    [Fact]
    public async Task TryReserve_ScopeTooLong_Throws()
    {
        SqlServerIdempotencyStore store = CreateStore();
        await Assert.ThrowsAsync<ArgumentException>(() =>
            store.TryReserveAsync("key", new string('s', 129), "hash", Lock, Retention));
        Assert.Empty(_db.Executed);
    }

    [Fact]
    public async Task TryReserve_RequestHashTooLong_Throws()
    {
        SqlServerIdempotencyStore store = CreateStore();
        await Assert.ThrowsAsync<ArgumentException>(() =>
            store.TryReserveAsync("key", "scope", new string('h', 129), Lock, Retention));
        Assert.Empty(_db.Executed);
    }

    [Fact]
    public async Task TryReserve_ValuesAtColumnLimits_AreAccepted()
    {
        SqlServerIdempotencyStore store = CreateStore();
        _db.Handler = _ => 1;

        ReservationResult result = await store.TryReserveAsync(
            new string('k', 200), new string('s', 128), new string('h', 128), Lock, Retention);

        Assert.Equal(ReservationOutcome.Acquired, result.Outcome);
    }

    [Fact]
    public async Task Complete_ContentTypeTooLong_Throws()
    {
        SqlServerIdempotencyStore store = CreateStore();
        IdempotencyRecord record = new() { StorageKey = "key", RequestHash = "hash", ContentType = new string('c', 201) };

        await Assert.ThrowsAsync<ArgumentException>(() => store.CompleteAsync(record));
        Assert.Empty(_db.Executed);
    }

    [Fact]
    public async Task Complete_BindsSnapshotParameters()
    {
        SqlServerIdempotencyStore store = CreateStore();
        _db.Handler = _ => 1;
        byte[] body = { 7, 8, 9 };
        IdempotencyRecord record = new()
        {
            StorageKey = "key",
            RequestHash = "hash",
            StatusCode = 201,
            ContentType = "application/json",
            ResponseBody = body,
            ResponseHeadersJson = "{}",
            ExpiresUtc = Now.AddHours(24)
        };

        await store.CompleteAsync(record);

        ExecutedCommand command = Assert.Single(_db.Executed);
        Assert.Equal(store.Statements.Complete, command.CommandText);
        Assert.Equal(FakeCallKind.NonQuery, command.Kind);
        Assert.Equal(201, command.Value("@StatusCode"));
        Assert.Equal(body, command.Value("@ResponseBody"));
        Assert.Equal(Now.AddHours(24), command.Value("@ExpiresUtc"));
        Assert.Equal(IdempotencyStatus.Completed, record.Status);
    }

    [Fact]
    public async Task Release_DeletesOnlyMatchingInProgressRow()
    {
        SqlServerIdempotencyStore store = CreateStore();
        _db.Handler = _ => 1;

        await store.ReleaseAsync("key", "hash");

        ExecutedCommand command = Assert.Single(_db.Executed);
        Assert.Equal(store.Statements.Release, command.CommandText);
        Assert.Contains("[Status] = 0", command.CommandText, StringComparison.Ordinal);
        Assert.Contains("[RequestHash] = @RequestHash", command.CommandText, StringComparison.Ordinal);
        Assert.Equal("hash", command.Value("@RequestHash"));
    }

    [Fact]
    public async Task Prune_RunsChunkedBatchesUntilPartialBatch()
    {
        SqlServerIdempotencyStore store = CreateStore();
        int[] batches = { 100, 100, 42 };
        int call = 0;
        _db.Handler = _ => batches[call++];

        int removed = await store.PruneOlderThanAsync(Now, 100);

        Assert.Equal(242, removed);
        Assert.Equal(3, _db.Executed.Count);
        Assert.All(_db.Executed, c =>
        {
            Assert.Equal(store.Statements.PruneBatch, c.CommandText);
            Assert.Equal(100, c.Value("@BatchSize"));
            Assert.Equal(Now, c.Value("@CutoffUtc"));
        });
    }

    [Fact]
    public async Task Prune_NothingExpired_RunsSingleBatch()
    {
        SqlServerIdempotencyStore store = CreateStore();
        _db.Handler = _ => 0;

        int removed = await store.PruneOlderThanAsync(Now);

        Assert.Equal(0, removed);
        Assert.Single(_db.Executed);
    }

    [Fact]
    public async Task Prune_InvalidBatchSize_Throws()
    {
        SqlServerIdempotencyStore store = CreateStore();
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => store.PruneOlderThanAsync(Now, 0));
    }

    [Fact]
    public async Task EnsureSchema_ExecutesDdlWithConfiguredTimeout()
    {
        SqlServerIdempotencyStore store = CreateStore(o => o.CommandTimeoutSeconds = 77);

        await store.EnsureSchemaAsync();

        ExecutedCommand command = Assert.Single(_db.Executed);
        Assert.Equal(store.Statements.EnsureSchema, command.CommandText);
        Assert.Equal(77, command.CommandTimeout);
        Assert.Equal(1, _db.OpenCount);
    }

    [Theory]
    [InlineData(2627, true)]
    [InlineData(2601, true)]
    [InlineData(1205, false)]
    [InlineData(547, false)]
    public void IsDuplicateKeyViolation_MapsErrorNumbers(int number, bool expected)
    {
        Assert.Equal(expected, SqlServerIdempotencyStore.IsDuplicateKeyViolation(new FakeDbException(number)));
    }

    [Fact]
    public void IsDuplicateKeyViolation_InspectsInnerException()
    {
        Exception wrapped = new InvalidOperationException("wrapper", new FakeDbException(2627));
        Assert.True(SqlServerIdempotencyStore.IsDuplicateKeyViolation(wrapped));
        Assert.False(SqlServerIdempotencyStore.IsDuplicateKeyViolation(null));
    }
}
