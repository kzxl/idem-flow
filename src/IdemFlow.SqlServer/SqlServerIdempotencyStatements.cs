using System;
using System.Collections.Generic;

namespace IdemFlow.SqlServer
{
    /// <summary>
    /// Builds every DDL/DML statement used by <see cref="SqlServerIdempotencyStore"/>.
    /// All statements are restricted to syntax available in SQL Server 2012 (11.x).
    /// </summary>
    public sealed class SqlServerIdempotencyStatements
    {
        private const string Columns =
            "[StorageKey], [Scope], [RequestHash], [Status], [StatusCode], [ContentType], [ResponseBody], [ResponseHeadersJson], [CreatedUtc], [ExpiresUtc]";

        /// <summary>Creates statements for the specified schema, table prefix, and table name.</summary>
        public SqlServerIdempotencyStatements(string schemaName, string tablePrefix, string tableName)
        {
            string schema = SqlIdentifier.Validate(schemaName, nameof(schemaName));
            if (!SqlIdentifier.IsValidFragment(tablePrefix))
            {
                throw new ArgumentException("Table prefix may contain only ASCII letters, digits, or underscores.", nameof(tablePrefix));
            }

            string table = SqlIdentifier.Validate((tablePrefix ?? string.Empty) + tableName, nameof(tableName));
            string pkName = SqlIdentifier.Validate(BuildPrimaryKeyName(table), nameof(tableName));
            string ixName = SqlIdentifier.Validate(BuildExpiresIndexName(table), nameof(tableName));

            SchemaName = schema;
            TableName = table;
            PrimaryKeyName = pkName;
            ExpiresIndexName = ixName;
            QualifiedTableName = "[" + schema + "].[" + table + "]";

            EnsureSchema = BuildEnsureSchema();
            Reserve = BuildReserve();
            SelectByKey = "SELECT " + Columns + " FROM " + QualifiedTableName + " WHERE [StorageKey] = @StorageKey;";
            Complete =
                "UPDATE " + QualifiedTableName + " SET [Status] = 1, [StatusCode] = @StatusCode, [ContentType] = @ContentType, " +
                "[ResponseBody] = @ResponseBody, [ResponseHeadersJson] = @ResponseHeadersJson, [ExpiresUtc] = @ExpiresUtc " +
                "WHERE [StorageKey] = @StorageKey AND [RequestHash] = @RequestHash AND [Status] = 0;";
            Release =
                "DELETE FROM " + QualifiedTableName +
                " WHERE [StorageKey] = @StorageKey AND [RequestHash] = @RequestHash AND [Status] = 0;";
            PruneBatch =
                "DELETE TOP (@BatchSize) FROM " + QualifiedTableName + " WHERE [ExpiresUtc] < @CutoffUtc;";

            All = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                [nameof(EnsureSchema)] = EnsureSchema,
                [nameof(Reserve)] = Reserve,
                [nameof(SelectByKey)] = SelectByKey,
                [nameof(Complete)] = Complete,
                [nameof(Release)] = Release,
                [nameof(PruneBatch)] = PruneBatch
            };
        }

        /// <summary>Creates statements from validated <paramref name="options"/>.</summary>
        public SqlServerIdempotencyStatements(SqlServerIdempotencyOptions options)
            : this(
                (options ?? throw new ArgumentNullException(nameof(options))).SchemaName,
                options.TablePrefix ?? string.Empty,
                options.TableName)
        {
        }

        /// <summary>Gets the unquoted schema name.</summary>
        public string SchemaName { get; }

        /// <summary>Gets the unquoted effective table name (prefix + name).</summary>
        public string TableName { get; }

        /// <summary>Gets the bracket-quoted two-part table name.</summary>
        public string QualifiedTableName { get; }

        /// <summary>Gets the primary key constraint name.</summary>
        public string PrimaryKeyName { get; }

        /// <summary>Gets the name of the nonclustered index on <c>ExpiresUtc</c>.</summary>
        public string ExpiresIndexName { get; }

        /// <summary>Gets the idempotent schema/table/index creation batch.</summary>
        public string EnsureSchema { get; }

        /// <summary>
        /// Gets the reservation batch: deletes an expired row for the key, inserts a new in-progress row when none exists,
        /// and returns the inserted row count as a scalar.
        /// </summary>
        public string Reserve { get; }

        /// <summary>Gets the single-row lookup by storage key.</summary>
        public string SelectByKey { get; }

        /// <summary>Gets the statement transitioning an owned in-progress row to completed.</summary>
        public string Complete { get; }

        /// <summary>Gets the statement deleting an owned in-progress row.</summary>
        public string Release { get; }

        /// <summary>Gets the bounded batch delete of expired rows.</summary>
        public string PruneBatch { get; }

        /// <summary>Gets every statement keyed by property name.</summary>
        public IReadOnlyDictionary<string, string> All { get; }

        /// <summary>Builds the primary key constraint name for <paramref name="tableName"/>.</summary>
        public static string BuildPrimaryKeyName(string tableName) => "PK_" + tableName;

        /// <summary>Builds the expiry index name for <paramref name="tableName"/>.</summary>
        public static string BuildExpiresIndexName(string tableName) => "IX_" + tableName + "_ExpiresUtc";

        private string BuildEnsureSchema()
        {
            string objectLiteral = "N'" + QualifiedTableName + "'";
            return
                "SET NOCOUNT ON;\n" +
                "IF SCHEMA_ID(N'" + SchemaName + "') IS NULL\n" +
                "    EXEC(N'CREATE SCHEMA [" + SchemaName + "]');\n" +
                "IF OBJECT_ID(" + objectLiteral + ", N'U') IS NULL\n" +
                "BEGIN\n" +
                "    CREATE TABLE " + QualifiedTableName + " (\n" +
                "        [StorageKey] NVARCHAR(200) NOT NULL,\n" +
                "        [Scope] NVARCHAR(128) NULL,\n" +
                "        [RequestHash] NVARCHAR(128) NOT NULL,\n" +
                "        [Status] TINYINT NOT NULL,\n" +
                "        [StatusCode] INT NULL,\n" +
                "        [ContentType] NVARCHAR(200) NULL,\n" +
                "        [ResponseBody] VARBINARY(MAX) NULL,\n" +
                "        [ResponseHeadersJson] NVARCHAR(MAX) NULL,\n" +
                "        [CreatedUtc] DATETIME2(7) NOT NULL,\n" +
                "        [ExpiresUtc] DATETIME2(7) NOT NULL,\n" +
                "        CONSTRAINT [" + PrimaryKeyName + "] PRIMARY KEY CLUSTERED ([StorageKey])\n" +
                "    );\n" +
                "END;\n" +
                "IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE [name] = N'" + ExpiresIndexName +
                "' AND [object_id] = OBJECT_ID(" + objectLiteral + "))\n" +
                "BEGIN\n" +
                "    CREATE NONCLUSTERED INDEX [" + ExpiresIndexName + "] ON " + QualifiedTableName + " ([ExpiresUtc]);\n" +
                "END;";
        }

        private string BuildReserve()
        {
            return
                "SET NOCOUNT ON;\n" +
                "DELETE FROM " + QualifiedTableName + " WHERE [StorageKey] = @StorageKey AND [ExpiresUtc] <= @NowUtc;\n" +
                "INSERT INTO " + QualifiedTableName + " ([StorageKey], [Scope], [RequestHash], [Status], [CreatedUtc], [ExpiresUtc])\n" +
                "SELECT @StorageKey, @Scope, @RequestHash, 0, @NowUtc, @ExpiresUtc\n" +
                "WHERE NOT EXISTS (SELECT 1 FROM " + QualifiedTableName +
                " WITH (UPDLOCK, HOLDLOCK) WHERE [StorageKey] = @StorageKey);\n" +
                "SELECT @@ROWCOUNT;";
        }
    }
}
