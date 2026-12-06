using System.Data.Common;
using Cntryl.Cassie.Connection;
using Cntryl.Cassie.Data;

namespace Cntryl.Portia;

/// <summary>Provides commands in the read model's schema reset transaction.</summary>
public sealed class CassieProjectionSchema
{
    readonly CassieConnection _connection;
    readonly CassieTransaction _transaction;
    bool _closed;

    internal CassieProjectionSchema(CassieConnection connection, CassieTransaction transaction)
    {
        _connection = connection;
        _transaction = transaction;
    }

    /// <summary>Creates a command that runs inside schema preparation.</summary>
    /// <param name="sql">SQL that creates objects owned by this projector.</param>
    /// <returns>A command the callback must dispose before it returns.</returns>
    public DbCommand CreateCommand(string sql)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sql);
        ObjectDisposedException.ThrowIf(_closed, this);
        var command = _connection.CreateCommand();
        command.CommandText = sql;
        command.Transaction = _transaction;
        return command;
    }

    /// <summary>Creates a declared typed table and its indexes in the schema transaction.</summary>
    /// <typeparam name="TRow">The table's row type.</typeparam>
    /// <typeparam name="TKey">The table's application key type.</typeparam>
    /// <param name="table">The application's table definition.</param>
    /// <param name="ct">Cancels creation.</param>
    public ValueTask CreateTableAsync<TRow, TKey>(CassieProjectionTable<TRow, TKey> table, CancellationToken ct = default)
        where TRow : class
        where TKey : notnull
    {
        ArgumentNullException.ThrowIfNull(table);
        return table.CreateSchemaAsync(this, ct);
    }

    internal void Close() => _closed = true;
}
