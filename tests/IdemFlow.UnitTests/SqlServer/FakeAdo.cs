using System;
using System.Collections;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using System.Linq;

namespace IdemFlow.UnitTests.SqlServer;

internal enum FakeCallKind
{
    NonQuery,
    Scalar,
    Reader
}

internal sealed record ExecutedCommand(
    string CommandText,
    int CommandTimeout,
    FakeCallKind Kind,
    IReadOnlyDictionary<string, FakeParameter> Parameters)
{
    public object? Value(string name) => Parameters[name].Value;
}

/// <summary>Scriptable in-process ADO.NET provider used to exercise the SQL store without a database.</summary>
internal sealed class FakeDb
{
    public List<ExecutedCommand> Executed { get; } = new();

    public int OpenCount { get; set; }

    public Func<ExecutedCommand, object?> Handler { get; set; } = _ => 0;

    public DbConnection CreateConnection() => new FakeConnection(this);

    internal object? Invoke(FakeCommand command, FakeCallKind kind)
    {
        ExecutedCommand executed = new(
            command.CommandText,
            command.CommandTimeout,
            kind,
            command.FakeParameters.Items.ToDictionary(p => p.ParameterName, p => p, StringComparer.Ordinal));
        Executed.Add(executed);
        return Handler(executed);
    }

    public static DbDataReader Rows(params object?[][] rows)
    {
        DataTable table = new();
        table.Columns.Add("StorageKey", typeof(string));
        table.Columns.Add("Scope", typeof(string));
        table.Columns.Add("RequestHash", typeof(string));
        table.Columns.Add("Status", typeof(byte));
        table.Columns.Add("StatusCode", typeof(int));
        table.Columns.Add("ContentType", typeof(string));
        table.Columns.Add("ResponseBody", typeof(byte[]));
        table.Columns.Add("ResponseHeadersJson", typeof(string));
        table.Columns.Add("CreatedUtc", typeof(DateTime));
        table.Columns.Add("ExpiresUtc", typeof(DateTime));
        foreach (object?[] row in rows)
        {
            table.Rows.Add(row.Select(v => v ?? DBNull.Value).ToArray());
        }

        return table.CreateDataReader();
    }
}

internal sealed class FakeDbException : DbException
{
    public FakeDbException(int number)
        : base("Simulated SQL error " + number)
    {
        Number = number;
    }

    public int Number { get; }
}

internal sealed class FakeConnection : DbConnection
{
    private readonly FakeDb _db;
    private string _connectionString = "fake";
    private ConnectionState _state = ConnectionState.Closed;

    public FakeConnection(FakeDb db) => _db = db;

    [AllowNull]
    public override string ConnectionString
    {
        get => _connectionString;
        set => _connectionString = value ?? string.Empty;
    }

    public override string Database => "fake";

    public override string DataSource => "fake";

    public override string ServerVersion => "11.0";

    public override ConnectionState State => _state;

    public override void ChangeDatabase(string databaseName)
    {
    }

    public override void Close() => _state = ConnectionState.Closed;

    public override void Open()
    {
        _db.OpenCount++;
        _state = ConnectionState.Open;
    }

    protected override DbTransaction BeginDbTransaction(IsolationLevel isolationLevel) => throw new NotSupportedException();

    protected override DbCommand CreateDbCommand() => new FakeCommand(_db) { Connection = this };
}

internal sealed class FakeCommand : DbCommand
{
    private readonly FakeDb _db;
    private string _commandText = string.Empty;

    public FakeCommand(FakeDb db) => _db = db;

    public FakeParameterCollection FakeParameters { get; } = new();

    [AllowNull]
    public override string CommandText
    {
        get => _commandText;
        set => _commandText = value ?? string.Empty;
    }

    public override int CommandTimeout { get; set; }

    public override CommandType CommandType { get; set; }

    public override bool DesignTimeVisible { get; set; }

    public override UpdateRowSource UpdatedRowSource { get; set; }

    protected override DbConnection? DbConnection { get; set; }

    protected override DbParameterCollection DbParameterCollection => FakeParameters;

    protected override DbTransaction? DbTransaction { get; set; }

    public override void Cancel()
    {
    }

    public override int ExecuteNonQuery() => Convert.ToInt32(_db.Invoke(this, FakeCallKind.NonQuery) ?? 0);

    public override object? ExecuteScalar() => _db.Invoke(this, FakeCallKind.Scalar);

    public override void Prepare()
    {
    }

    protected override DbParameter CreateDbParameter() => new FakeParameter();

    protected override DbDataReader ExecuteDbDataReader(CommandBehavior behavior) =>
        _db.Invoke(this, FakeCallKind.Reader) as DbDataReader ?? FakeDb.Rows();
}

internal sealed class FakeParameter : DbParameter
{
    private string _name = string.Empty;
    private string _sourceColumn = string.Empty;

    public override DbType DbType { get; set; }

    public override ParameterDirection Direction { get; set; } = ParameterDirection.Input;

    public override bool IsNullable { get; set; }

    [AllowNull]
    public override string ParameterName
    {
        get => _name;
        set => _name = value ?? string.Empty;
    }

    public override int Size { get; set; }

    [AllowNull]
    public override string SourceColumn
    {
        get => _sourceColumn;
        set => _sourceColumn = value ?? string.Empty;
    }

    public override bool SourceColumnNullMapping { get; set; }

    public override object? Value { get; set; }

    public override void ResetDbType() => DbType = DbType.String;
}

internal sealed class FakeParameterCollection : DbParameterCollection
{
    public List<FakeParameter> Items { get; } = new();

    public override int Count => Items.Count;

    public override object SyncRoot => Items;

    public override int Add(object? value)
    {
        Items.Add((FakeParameter)value!);
        return Items.Count - 1;
    }

    public override void AddRange(Array values)
    {
        foreach (object? value in values)
        {
            Add(value);
        }
    }

    public override void Clear() => Items.Clear();

    public override bool Contains(object? value) => value is FakeParameter p && Items.Contains(p);

    public override bool Contains(string value) => IndexOf(value) >= 0;

    public override void CopyTo(Array array, int index) => ((ICollection)Items).CopyTo(array, index);

    public override IEnumerator GetEnumerator() => Items.GetEnumerator();

    public override int IndexOf(object? value) => value is FakeParameter p ? Items.IndexOf(p) : -1;

    public override int IndexOf(string parameterName) => Items.FindIndex(p => p.ParameterName == parameterName);

    public override void Insert(int index, object? value) => Items.Insert(index, (FakeParameter)value!);

    public override void Remove(object? value)
    {
        if (value is FakeParameter p)
        {
            Items.Remove(p);
        }
    }

    public override void RemoveAt(int index) => Items.RemoveAt(index);

    public override void RemoveAt(string parameterName)
    {
        int index = IndexOf(parameterName);
        if (index >= 0)
        {
            Items.RemoveAt(index);
        }
    }

    protected override DbParameter GetParameter(int index) => Items[index];

    protected override DbParameter GetParameter(string parameterName) => Items[IndexOf(parameterName)];

    protected override void SetParameter(int index, DbParameter value) => Items[index] = (FakeParameter)value;

    protected override void SetParameter(string parameterName, DbParameter value) => Items[IndexOf(parameterName)] = (FakeParameter)value;
}
