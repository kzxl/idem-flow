using System;
using System.Collections.Generic;
using System.Linq;
using IdemFlow.SqlServer;

namespace IdemFlow.UnitTests.SqlServer;

public sealed class SqlServerStatementsTests
{
    private static readonly string[] ForbiddenSql2012Tokens =
    {
        "CREATE OR ALTER",
        "TRIM(",
        "STRING_AGG",
        "OPENJSON",
        "DROP TABLE IF EXISTS",
        "DROP INDEX IF EXISTS",
        "CONCAT_WS",
        "TRANSLATE(",
        "JSON_VALUE",
        "STRING_SPLIT",
        "GREATEST(",
        "LEAST("
    };

    public static IEnumerable<object[]> StatementNames() =>
        new SqlServerIdempotencyStatements("dbo", "App_", "IdempotencyRecords").All.Keys.Select(k => new object[] { k });

    [Theory]
    [MemberData(nameof(StatementNames))]
    public void Statement_UsesOnlySqlServer2012Syntax(string statementName)
    {
        string sql = new SqlServerIdempotencyStatements("dbo", "App_", "IdempotencyRecords").All[statementName];

        foreach (string token in ForbiddenSql2012Tokens)
        {
            Assert.DoesNotContain(token, sql, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public void All_ExposesEveryStatement()
    {
        SqlServerIdempotencyStatements statements = new("dbo", string.Empty, "IdempotencyRecords");

        Assert.Equal(6, statements.All.Count);
        Assert.All(statements.All.Values, sql => Assert.False(string.IsNullOrWhiteSpace(sql)));
    }

    [Fact]
    public void EnsureSchema_IsGuardedAndCreatesExpiryIndex()
    {
        SqlServerIdempotencyStatements statements = new("ops", "App_", "Keys");

        Assert.Equal("[ops].[App_Keys]", statements.QualifiedTableName);
        Assert.Contains("IF OBJECT_ID(N'[ops].[App_Keys]', N'U') IS NULL", statements.EnsureSchema, StringComparison.Ordinal);
        Assert.Contains("EXEC(N'CREATE SCHEMA [ops]')", statements.EnsureSchema, StringComparison.Ordinal);
        Assert.Contains("CONSTRAINT [PK_App_Keys] PRIMARY KEY CLUSTERED ([StorageKey])", statements.EnsureSchema, StringComparison.Ordinal);
        Assert.Contains("CREATE NONCLUSTERED INDEX [IX_App_Keys_ExpiresUtc] ON [ops].[App_Keys] ([ExpiresUtc])", statements.EnsureSchema, StringComparison.Ordinal);
        Assert.Contains("[StorageKey] NVARCHAR(200) NOT NULL", statements.EnsureSchema, StringComparison.Ordinal);
        Assert.Contains("[Scope] NVARCHAR(128) NULL", statements.EnsureSchema, StringComparison.Ordinal);
        Assert.Contains("[RequestHash] NVARCHAR(128) NOT NULL", statements.EnsureSchema, StringComparison.Ordinal);
        Assert.Contains("[ContentType] NVARCHAR(200) NULL", statements.EnsureSchema, StringComparison.Ordinal);
    }

    [Fact]
    public void Reserve_DeletesExpiredRowAndInsertsUnderRangeLock()
    {
        SqlServerIdempotencyStatements statements = new("dbo", string.Empty, "IdempotencyRecords");

        Assert.Contains("[ExpiresUtc] <= @NowUtc", statements.Reserve, StringComparison.Ordinal);
        Assert.Contains("WITH (UPDLOCK, HOLDLOCK)", statements.Reserve, StringComparison.Ordinal);
        Assert.Contains("WHERE NOT EXISTS", statements.Reserve, StringComparison.Ordinal);
        Assert.EndsWith("SELECT @@ROWCOUNT;", statements.Reserve, StringComparison.Ordinal);
    }

    [Fact]
    public void PruneBatch_UsesBoundedDeleteTop()
    {
        SqlServerIdempotencyStatements statements = new("dbo", string.Empty, "IdempotencyRecords");

        Assert.Equal(
            "DELETE TOP (@BatchSize) FROM [dbo].[IdempotencyRecords] WHERE [ExpiresUtc] < @CutoffUtc;",
            statements.PruneBatch);
    }

    [Fact]
    public void Complete_OnlyTransitionsOwnedInProgressRow()
    {
        SqlServerIdempotencyStatements statements = new("dbo", string.Empty, "IdempotencyRecords");

        Assert.Contains("SET [Status] = 1", statements.Complete, StringComparison.Ordinal);
        Assert.Contains("[RequestHash] = @RequestHash AND [Status] = 0", statements.Complete, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("dbo")]
    [InlineData("_private")]
    [InlineData("Table_2026")]
    public void SqlIdentifier_AcceptsValidNames(string name)
    {
        Assert.True(SqlIdentifier.IsValid(name));
        Assert.Equal("[" + name + "]", SqlIdentifier.Quote(name));
    }

    [Theory]
    [InlineData("")]
    [InlineData("1table")]
    [InlineData("bad name")]
    [InlineData("x]; DROP TABLE y; --")]
    [InlineData("dbo.table")]
    [InlineData("tbl'")]
    [InlineData("naïve")]
    public void SqlIdentifier_RejectsUnsafeNames(string name)
    {
        Assert.False(SqlIdentifier.IsValid(name));
        Assert.Throws<ArgumentException>(() => SqlIdentifier.Quote(name));
    }

    [Fact]
    public void SqlIdentifier_EnforcesMaximumLength()
    {
        Assert.True(SqlIdentifier.IsValid(new string('a', 128)));
        Assert.False(SqlIdentifier.IsValid(new string('a', 129)));
    }

    [Fact]
    public void Statements_RejectTableNameWhoseIndexNameExceedsLimit()
    {
        // 128 - "IX_".Length - "_ExpiresUtc".Length = 114 characters is the longest usable table name.
        _ = new SqlServerIdempotencyStatements("dbo", string.Empty, new string('t', 114));
        Assert.Throws<ArgumentException>(() => new SqlServerIdempotencyStatements("dbo", string.Empty, new string('t', 115)));
    }

    [Fact]
    public void Options_Defaults_AreDocumentedValues()
    {
        SqlServerIdempotencyOptions options = new();

        Assert.Equal("dbo", options.SchemaName);
        Assert.Equal(string.Empty, options.TablePrefix);
        Assert.Equal("IdempotencyRecords", options.TableName);
        Assert.Equal(30, options.CommandTimeoutSeconds);
    }

    [Fact]
    public void Options_Validate_RequiresConnectionSource()
    {
        Assert.Throws<ArgumentException>(() => new SqlServerIdempotencyOptions().Validate());
        new SqlServerIdempotencyOptions { ConnectionString = "Server=.;Database=x" }.Validate();
        new SqlServerIdempotencyOptions { ConnectionFactory = new FakeDb().CreateConnection }.Validate();
    }

    [Fact]
    public void Options_Validate_RejectsInvalidSettings()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new SqlServerIdempotencyOptions { ConnectionString = "x", CommandTimeoutSeconds = 0 }.Validate());
        Assert.Throws<ArgumentException>(() =>
            new SqlServerIdempotencyOptions { ConnectionString = "x", SchemaName = "bad schema" }.Validate());
        Assert.Throws<ArgumentException>(() =>
            new SqlServerIdempotencyOptions { ConnectionString = "x", TablePrefix = "pre-" }.Validate());
        Assert.Throws<ArgumentException>(() =>
            new SqlServerIdempotencyOptions { ConnectionString = "x", TablePrefix = new string('p', 60), TableName = new string('t', 60) }.Validate());
    }
}
