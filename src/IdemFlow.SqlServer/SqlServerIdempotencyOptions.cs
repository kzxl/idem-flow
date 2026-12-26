using System;
using System.Data.Common;

namespace IdemFlow.SqlServer
{
    /// <summary>
    /// Configuration for <see cref="SqlServerIdempotencyStore"/>.
    /// </summary>
    public sealed class SqlServerIdempotencyOptions
    {
        /// <summary>Gets or sets the SQL Server connection string. Ignored when <see cref="ConnectionFactory"/> is set.</summary>
        public string ConnectionString { get; set; } = string.Empty;

        /// <summary>Gets or sets an optional factory creating unopened connections (takes precedence over <see cref="ConnectionString"/>).</summary>
        public Func<DbConnection>? ConnectionFactory { get; set; }

        /// <summary>Gets or sets the schema containing the table. Default: <c>dbo</c>.</summary>
        public string SchemaName { get; set; } = "dbo";

        /// <summary>Gets or sets an optional prefix prepended to <see cref="TableName"/>. Default: empty.</summary>
        public string TablePrefix { get; set; } = string.Empty;

        /// <summary>Gets or sets the table name. Default: <c>IdempotencyRecords</c>.</summary>
        public string TableName { get; set; } = "IdempotencyRecords";

        /// <summary>Gets or sets the command timeout in seconds. Default: 30.</summary>
        public int CommandTimeoutSeconds { get; set; } = 30;

        /// <summary>Gets or sets an optional UTC clock used for expiry comparisons. Default: <see cref="DateTime.UtcNow"/>.</summary>
        public Func<DateTime>? UtcNowProvider { get; set; }

        /// <summary>Gets the effective table name (<see cref="TablePrefix"/> + <see cref="TableName"/>).</summary>
        public string EffectiveTableName => (TablePrefix ?? string.Empty) + (TableName ?? string.Empty);

        /// <summary>Validates option invariants.</summary>
        public void Validate()
        {
            if (ConnectionFactory is null && string.IsNullOrWhiteSpace(ConnectionString))
            {
                throw new ArgumentException("Either ConnectionString or ConnectionFactory must be provided.", nameof(ConnectionString));
            }

            if (CommandTimeoutSeconds <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(CommandTimeoutSeconds), "CommandTimeoutSeconds must be positive.");
            }

            SqlIdentifier.Validate(SchemaName, nameof(SchemaName));
            SqlIdentifier.Validate(TableName, nameof(TableName));
            if (!SqlIdentifier.IsValidFragment(TablePrefix))
            {
                throw new ArgumentException("TablePrefix may contain only ASCII letters, digits, or underscores.", nameof(TablePrefix));
            }

            string table = EffectiveTableName;
            SqlIdentifier.Validate(table, nameof(TableName));
            SqlIdentifier.Validate(SqlServerIdempotencyStatements.BuildPrimaryKeyName(table), nameof(TableName));
            SqlIdentifier.Validate(SqlServerIdempotencyStatements.BuildExpiresIndexName(table), nameof(TableName));
        }
    }
}
