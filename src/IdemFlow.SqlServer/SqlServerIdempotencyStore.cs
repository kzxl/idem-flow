using System;
using System.Data;
using System.Data.Common;
using System.Globalization;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using IdemFlow.Abstractions;
using Microsoft.Data.SqlClient;

namespace IdemFlow.SqlServer
{
    /// <summary>
    /// SQL Server 2012+ <see cref="IIdempotencyStore"/> using atomic conditional inserts and primary key race detection.
    /// </summary>
    public sealed class SqlServerIdempotencyStore : IIdempotencyStore
    {
        /// <summary>Maximum <see cref="IdempotencyRecord.StorageKey"/> length (column NVARCHAR(200)).</summary>
        public const int MaxStorageKeyLength = 200;

        /// <summary>Maximum <see cref="IdempotencyRecord.Scope"/> length (column NVARCHAR(128)).</summary>
        public const int MaxScopeLength = 128;

        /// <summary>Maximum <see cref="IdempotencyRecord.RequestHash"/> length (column NVARCHAR(128)).</summary>
        public const int MaxRequestHashLength = 128;

        /// <summary>Maximum <see cref="IdempotencyRecord.ContentType"/> length (column NVARCHAR(200)).</summary>
        public const int MaxContentTypeLength = 200;

        /// <summary>SQL Server error number for a PRIMARY KEY or UNIQUE constraint violation.</summary>
        public const int UniqueConstraintViolation = 2627;

        /// <summary>SQL Server error number for a duplicate key row in a unique index.</summary>
        public const int UniqueIndexViolation = 2601;

        internal const int MaxReserveAttempts = 3;

        private readonly SqlServerIdempotencyOptions _options;
        private readonly Func<DateTime> _clock;

        /// <summary>Creates a store using validated <paramref name="options"/>.</summary>
        public SqlServerIdempotencyStore(SqlServerIdempotencyOptions options)
        {
            _options = options ?? throw new ArgumentNullException(nameof(options));
            _options.Validate();
            _clock = options.UtcNowProvider ?? (() => DateTime.UtcNow);
            Statements = new SqlServerIdempotencyStatements(options);
        }

        /// <summary>Gets the SQL statements executed by this store.</summary>
        public SqlServerIdempotencyStatements Statements { get; }

        /// <inheritdoc />
        public async Task<ReservationResult> TryReserveAsync(
            string storageKey,
            string? scope,
            string requestHash,
            TimeSpan inProgressLockDuration,
            TimeSpan retentionDuration,
            CancellationToken cancellationToken = default)
        {
            ValidateRequired(storageKey, nameof(storageKey), MaxStorageKeyLength);
            ValidateRequired(requestHash, nameof(requestHash), MaxRequestHashLength);
            ValidateOptional(scope, nameof(scope), MaxScopeLength);
            if (inProgressLockDuration <= TimeSpan.Zero)
            {
                throw new ArgumentOutOfRangeException(nameof(inProgressLockDuration), "Lock duration must be positive.");
            }

            for (int attempt = 0; attempt < MaxReserveAttempts; attempt++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                DateTime now = NormalizeUtc(_clock());
                DateTime expires = now + inProgressLockDuration;

                using DbConnection connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);

                bool inserted;
                try
                {
                    using DbCommand insert = CreateCommand(connection, Statements.Reserve);
                    AddString(insert, "@StorageKey", storageKey, MaxStorageKeyLength);
                    AddString(insert, "@Scope", scope, MaxScopeLength);
                    AddString(insert, "@RequestHash", requestHash, MaxRequestHashLength);
                    AddDateTime(insert, "@NowUtc", now);
                    AddDateTime(insert, "@ExpiresUtc", expires);
                    object? scalar = await insert.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
                    inserted = scalar is not null && scalar != DBNull.Value
                        && Convert.ToInt32(scalar, CultureInfo.InvariantCulture) > 0;
                }
                catch (DbException ex) when (IsDuplicateKeyViolation(ex))
                {
                    inserted = false;
                }

                if (inserted)
                {
                    return new ReservationResult(ReservationOutcome.Acquired, new IdempotencyRecord
                    {
                        StorageKey = storageKey,
                        Scope = scope,
                        RequestHash = requestHash,
                        Status = IdempotencyStatus.InProgress,
                        CreatedUtc = now,
                        ExpiresUtc = expires
                    });
                }

                IdempotencyRecord? existing = await SelectAsync(connection, storageKey, cancellationToken).ConfigureAwait(false);
                if (existing is null || existing.ExpiresUtc <= now)
                {
                    // The competing row vanished (released/pruned) or expired between statements: retry the reservation.
                    continue;
                }

                return new ReservationResult(Classify(existing, requestHash), existing);
            }

            return new ReservationResult(ReservationOutcome.ConflictInProgress);
        }

        /// <inheritdoc />
        public async Task CompleteAsync(IdempotencyRecord record, CancellationToken cancellationToken = default)
        {
            if (record is null) throw new ArgumentNullException(nameof(record));
            ValidateRequired(record.StorageKey, nameof(record.StorageKey), MaxStorageKeyLength);
            ValidateRequired(record.RequestHash, nameof(record.RequestHash), MaxRequestHashLength);
            ValidateOptional(record.Scope, nameof(record.Scope), MaxScopeLength);
            ValidateOptional(record.ContentType, nameof(record.ContentType), MaxContentTypeLength);

            using DbConnection connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            using DbCommand command = CreateCommand(connection, Statements.Complete);
            AddString(command, "@StorageKey", record.StorageKey, MaxStorageKeyLength);
            AddString(command, "@RequestHash", record.RequestHash, MaxRequestHashLength);
            AddInt32(command, "@StatusCode", record.StatusCode);
            AddString(command, "@ContentType", record.ContentType, MaxContentTypeLength);
            AddBinary(command, "@ResponseBody", record.ResponseBody);
            AddString(command, "@ResponseHeadersJson", record.ResponseHeadersJson, -1);
            AddDateTime(command, "@ExpiresUtc", NormalizeUtc(record.ExpiresUtc));
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            record.Status = IdempotencyStatus.Completed;
        }

        /// <inheritdoc />
        public async Task ReleaseAsync(string storageKey, string requestHash, CancellationToken cancellationToken = default)
        {
            ValidateRequired(storageKey, nameof(storageKey), MaxStorageKeyLength);
            ValidateRequired(requestHash, nameof(requestHash), MaxRequestHashLength);

            using DbConnection connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            using DbCommand command = CreateCommand(connection, Statements.Release);
            AddString(command, "@StorageKey", storageKey, MaxStorageKeyLength);
            AddString(command, "@RequestHash", requestHash, MaxRequestHashLength);
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        /// <inheritdoc />
        public async Task<int> PruneOlderThanAsync(DateTime cutoffUtc, int batchSize = 500, CancellationToken cancellationToken = default)
        {
            if (batchSize <= 0) throw new ArgumentOutOfRangeException(nameof(batchSize), "Batch size must be positive.");

            DateTime cutoff = NormalizeUtc(cutoffUtc);
            int total = 0;
            using DbConnection connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                using DbCommand command = CreateCommand(connection, Statements.PruneBatch);
                AddInt32(command, "@BatchSize", batchSize);
                AddDateTime(command, "@CutoffUtc", cutoff);
                int affected = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                if (affected > 0)
                {
                    total += affected;
                }

                if (affected < batchSize)
                {
                    return total;
                }
            }
        }

        /// <inheritdoc />
        public async Task EnsureSchemaAsync(CancellationToken cancellationToken = default)
        {
            using DbConnection connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            using DbCommand command = CreateCommand(connection, Statements.EnsureSchema);
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        /// <summary>
        /// Returns <c>true</c> when <paramref name="exception"/> (or an inner exception) carries SQL error number 2627 or 2601.
        /// </summary>
        public static bool IsDuplicateKeyViolation(Exception? exception)
        {
            for (Exception? current = exception; current is not null; current = current.InnerException)
            {
                if (current is SqlException sql)
                {
                    foreach (SqlError error in sql.Errors)
                    {
                        if (error.Number == UniqueConstraintViolation || error.Number == UniqueIndexViolation)
                        {
                            return true;
                        }
                    }
                }

                int? number = TryGetErrorNumber(current);
                if (number == UniqueConstraintViolation || number == UniqueIndexViolation)
                {
                    return true;
                }
            }

            return false;
        }

        internal static ReservationOutcome Classify(IdempotencyRecord existing, string requestHash)
        {
            if (!string.Equals(existing.RequestHash, requestHash, StringComparison.Ordinal))
            {
                return ReservationOutcome.PayloadMismatch;
            }

            return existing.Status == IdempotencyStatus.Completed
                ? ReservationOutcome.Replay
                : ReservationOutcome.ConflictInProgress;
        }

        private static int? TryGetErrorNumber(Exception exception)
        {
            PropertyInfo? property = exception.GetType().GetProperty("Number", BindingFlags.Public | BindingFlags.Instance);
            if (property is null || property.PropertyType != typeof(int))
            {
                return null;
            }

            return (int?)property.GetValue(exception);
        }

        private async Task<IdempotencyRecord?> SelectAsync(DbConnection connection, string storageKey, CancellationToken cancellationToken)
        {
            using DbCommand command = CreateCommand(connection, Statements.SelectByKey);
            AddString(command, "@StorageKey", storageKey, MaxStorageKeyLength);
            using DbDataReader reader = await command.ExecuteReaderAsync(CommandBehavior.SingleRow, cancellationToken).ConfigureAwait(false);
            if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                return null;
            }

            return new IdempotencyRecord
            {
                StorageKey = reader.GetString(reader.GetOrdinal("StorageKey")),
                Scope = GetNullableString(reader, "Scope"),
                RequestHash = reader.GetString(reader.GetOrdinal("RequestHash")),
                Status = (IdempotencyStatus)Convert.ToInt32(reader.GetValue(reader.GetOrdinal("Status")), CultureInfo.InvariantCulture),
                StatusCode = GetNullableInt32(reader, "StatusCode"),
                ContentType = GetNullableString(reader, "ContentType"),
                ResponseBody = GetNullableBytes(reader, "ResponseBody"),
                ResponseHeadersJson = GetNullableString(reader, "ResponseHeadersJson"),
                CreatedUtc = DateTime.SpecifyKind(reader.GetDateTime(reader.GetOrdinal("CreatedUtc")), DateTimeKind.Utc),
                ExpiresUtc = DateTime.SpecifyKind(reader.GetDateTime(reader.GetOrdinal("ExpiresUtc")), DateTimeKind.Utc)
            };
        }

        private async Task<DbConnection> OpenConnectionAsync(CancellationToken cancellationToken)
        {
            DbConnection connection = _options.ConnectionFactory is not null
                ? _options.ConnectionFactory() ?? throw new InvalidOperationException("ConnectionFactory returned null.")
                : new SqlConnection(_options.ConnectionString);
            try
            {
                if (connection.State != ConnectionState.Open)
                {
                    await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
                }

                return connection;
            }
            catch
            {
                connection.Dispose();
                throw;
            }
        }

        private DbCommand CreateCommand(DbConnection connection, string sql)
        {
            DbCommand command = connection.CreateCommand();
#pragma warning disable CA2100 // Statements are built exclusively from validated identifiers; all values are parameterized.
            command.CommandText = sql;
#pragma warning restore CA2100
            command.CommandType = CommandType.Text;
            command.CommandTimeout = _options.CommandTimeoutSeconds;
            return command;
        }

        private static void AddString(DbCommand command, string name, string? value, int size)
        {
            DbParameter p = command.CreateParameter();
            p.ParameterName = name;
            p.DbType = DbType.String;
            p.Size = size;
            p.Value = (object?)value ?? DBNull.Value;
            command.Parameters.Add(p);
        }

        private static void AddDateTime(DbCommand command, string name, DateTime value)
        {
            DbParameter p = command.CreateParameter();
            p.ParameterName = name;
            p.DbType = DbType.DateTime2;
            p.Value = value;
            command.Parameters.Add(p);
        }

        private static void AddInt32(DbCommand command, string name, int? value)
        {
            DbParameter p = command.CreateParameter();
            p.ParameterName = name;
            p.DbType = DbType.Int32;
            p.Value = value.HasValue ? value.Value : DBNull.Value;
            command.Parameters.Add(p);
        }

        private static void AddBinary(DbCommand command, string name, byte[]? value)
        {
            DbParameter p = command.CreateParameter();
            p.ParameterName = name;
            p.DbType = DbType.Binary;
            p.Size = -1;
            p.Value = (object?)value ?? DBNull.Value;
            command.Parameters.Add(p);
        }

        private static string? GetNullableString(DbDataReader reader, string column)
        {
            int ordinal = reader.GetOrdinal(column);
            return reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);
        }

        private static int? GetNullableInt32(DbDataReader reader, string column)
        {
            int ordinal = reader.GetOrdinal(column);
            return reader.IsDBNull(ordinal) ? null : Convert.ToInt32(reader.GetValue(ordinal), CultureInfo.InvariantCulture);
        }

        private static byte[]? GetNullableBytes(DbDataReader reader, string column)
        {
            int ordinal = reader.GetOrdinal(column);
            return reader.IsDBNull(ordinal) ? null : (byte[])reader.GetValue(ordinal);
        }

        private static DateTime NormalizeUtc(DateTime value) => value.Kind switch
        {
            DateTimeKind.Local => value.ToUniversalTime(),
            DateTimeKind.Unspecified => DateTime.SpecifyKind(value, DateTimeKind.Utc),
            _ => value
        };

        private static void ValidateRequired(string? value, string name, int maxLength)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                throw new ArgumentException(name + " must not be empty.", name);
            }

            if (value!.Length > maxLength)
            {
                throw new ArgumentException(
                    name + " length " + value.Length.ToString(CultureInfo.InvariantCulture) +
                    " exceeds the column maximum of " + maxLength.ToString(CultureInfo.InvariantCulture) + ".",
                    name);
            }
        }

        private static void ValidateOptional(string? value, string name, int maxLength)
        {
            if (value is not null && value.Length > maxLength)
            {
                throw new ArgumentException(
                    name + " length " + value.Length.ToString(CultureInfo.InvariantCulture) +
                    " exceeds the column maximum of " + maxLength.ToString(CultureInfo.InvariantCulture) + ".",
                    name);
            }
        }
    }
}
