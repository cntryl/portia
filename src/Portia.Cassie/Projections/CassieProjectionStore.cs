using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.Globalization;
using System.Runtime.ExceptionServices;
using Cntryl.Cassie;
using Cntryl.Cassie.Commands;
using Cntryl.Cassie.Connection;
using Cntryl.Cassie.Data;

namespace Cntryl.Portia;

/// <summary>Shares a native Cassie transaction between application projection writes and Portia checkpoints.</summary>
/// <remarks>
///     Derive an application repository from this class. Its updates use <see cref="CreateCommand" />
///     and include <see cref="GetBatchProjectionKey" /> in their keys or predicates. Query methods return
///     application data contracts through <see cref="OpenReadAsync" />. A batch waits for reads already
///     opened by this repository to be disposed. Each repository serves one explicitly named projector,
///     and each batch has an independent tenant, pattern, and generation key.
/// </remarks>
public abstract partial class CassieProjectionStore : IProjectionSourceStore, IProjectorBoundStore, IAsyncDisposable,
    IVersionedProjectionStore
{
    readonly CassieProjectionDatabase _database;
    readonly string _componentName;
    readonly CassieProjectionActivityGate _activity = new();
    readonly object _writeOwner = new();
    Session? _active;
    bool _disposed;

    /// <summary>Creates the application repository's projection persistence boundary.</summary>
    /// <param name="database">Shared Cassie connection and metadata initialization.</param>
    /// <param name="componentName">The explicit stable name used to register this projector.</param>
    protected CassieProjectionStore(CassieProjectionDatabase database, string componentName)
    {
        ArgumentNullException.ThrowIfNull(database);
        ArgumentException.ThrowIfNullOrWhiteSpace(componentName);
        _database = database;
        _componentName = componentName;
    }

    /// <summary>Gets the stable key for the identity owned by the supplied batch.</summary>
    protected string GetBatchProjectionKey(ProjectionWriteBatch batch) => batch.GetState<Session>(_writeOwner).Key;

    /// <summary>Creates an ADO.NET command enlisted in the supplied projection transaction.</summary>
    /// <param name="batch">The projection batch that owns the transaction.</param>
    /// <param name="sql">Application-owned SQL.</param>
    /// <returns>A command the application must dispose.</returns>
    /// <remarks>Portia retains the connection and transaction. The command can execute only while its batch is open.</remarks>
    protected DbCommand CreateCommand(ProjectionWriteBatch batch, string sql)
    {
        var session = batch.GetState<Session>(_writeOwner);
        var command = Command(session.Connection, session.Transaction, sql);
        return new BatchCommand(command, batch, _writeOwner);
    }

    /// <summary>Copies typed rows into a native table within the active projection transaction.</summary>
    /// <param name="batch">The projection batch that owns the transaction.</param>
    /// <param name="table">The destination table name, optionally qualified by schema.</param>
    /// <param name="rows">The rows to copy.</param>
    /// <param name="columns">Destination columns and value selectors. Include the projection key in scoped rows.</param>
    /// <param name="ct">Cancels row enumeration and COPY.</param>
    /// <returns>The number of rows Cassie reports copied.</returns>
    protected Task<int> BulkCopyAsync<T>(
        ProjectionWriteBatch batch,
        string table,
        IEnumerable<T> rows,
        IReadOnlyList<(string ColumnName, Func<T, object?> Value)> columns,
        CancellationToken ct
    ) => batch.GetState<Session>(_writeOwner).Connection.BulkCopyAsync(table, rows, columns, ct);

    /// <summary>Copies asynchronously supplied typed rows within the active projection transaction.</summary>
    /// <param name="batch">The projection batch that owns the transaction.</param>
    /// <param name="table">The destination table name, optionally qualified by schema.</param>
    /// <param name="rows">The rows to copy.</param>
    /// <param name="columns">Destination columns and value selectors. Include the projection key in scoped rows.</param>
    /// <param name="ct">Cancels row enumeration and COPY.</param>
    /// <returns>The number of rows Cassie reports copied.</returns>
    protected Task<int> BulkCopyAsync<T>(
        ProjectionWriteBatch batch,
        string table,
        IAsyncEnumerable<T> rows,
        IReadOnlyList<(string ColumnName, Func<T, object?> Value)> columns,
        CancellationToken ct
    ) => batch.GetState<Session>(_writeOwner).Connection.BulkCopyAsync(table, rows, columns, ct);

    /// <summary>Copies the current rows of a data table within the active projection transaction.</summary>
    /// <param name="batch">The projection batch that owns the transaction.</param>
    /// <param name="table">The destination table name, optionally qualified by schema.</param>
    /// <param name="rows">The rows with destination column names and any required projection keys.</param>
    /// <param name="ct">Cancels row iteration and COPY.</param>
    /// <returns>The number of rows Cassie reports copied.</returns>
    protected Task<int> BulkCopyAsync(ProjectionWriteBatch batch, string table, DataTable rows, CancellationToken ct) =>
        batch.GetState<Session>(_writeOwner).Connection.BulkCopyAsync(table, rows, ct);

    /// <summary>Starts a committed query-side read outside an active batch.</summary>
    /// <param name="ct">Cancels opening the read's connection.</param>
    /// <returns>The read, which the query method must dispose before a batch can begin.</returns>
    /// <exception cref="NotSupportedException">This repository has a projection batch open; read through <see cref="CreateCommand" />.</exception>
    protected ValueTask<CassieProjectionReadSession> OpenReadAsync(CancellationToken ct = default)
    {
        if (_version is not null)
            throw new InvalidOperationException("Use ReadVersionedAsync for a versioned projection.");

        return OpenReadCoreAsync(ct);
    }

    async ValueTask<CassieProjectionReadSession> OpenReadCoreAsync(CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var lease = _activity.EnterRead();

        try
        {
            await _database.InitializeAsync(ct).ConfigureAwait(false);
            var connection = await _database.DataSource.OpenConnectionAsync(ct).ConfigureAwait(false);
            return new CassieProjectionReadSession(connection, lease, this);
        }
        catch
        {
            lease.Dispose();
            throw;
        }
    }

    /// <summary>Builds the same stable scope key used by projection writes, for application query predicates.</summary>
    /// <param name="identity">The explicit component, canonical pattern, and generation to query.</param>
    /// <returns>A structurally encoded key independent of CLR names.</returns>
    protected string GetProjectionKey(CheckpointIdentity identity)
    {
        EnsureServes(identity);
        return string.Concat(new[]
            {
                identity.ComponentName, identity.Pattern.Realm, identity.Pattern.Area,
                identity.Pattern.Resource, identity.RebuildId
            }
            .Select(static segment => segment is null
                ? "n;"
                : segment.Length.ToString(CultureInfo.InvariantCulture) + ":" + segment));
    }

    /// <inheritdoc />
    public async ValueTask<ProjectionCheckpoint> LoadCheckpointAsync(
        CheckpointIdentity identity,
        CancellationToken ct = default
    )
    {
        EnsureBoundIdentity(identity);
        var key = GetProjectionKey(identity);
        await using var read = await OpenReadCoreAsync(ct).ConfigureAwait(false);
        await using var command =
            read.CreateCommand($"SELECT cursor FROM {_database.CheckpointTable} WHERE identity = @identity");
        _ = command.Parameters.Add(new CassieParameter { ParameterName = "identity", Value = key });
        var value = await command.ExecuteScalarAsync(ct).ConfigureAwait(false);

        if (value is null)
            return ProjectionCheckpoint.Start;


        if (value is not string cursor)
        {
            throw new NotSupportedException(
                $"Cassie checkpoint table {_database.CheckpointTable} stores a cursor that is not text.");
        }

        return DecodeCheckpoint(cursor);
    }

    /// <inheritdoc />
    public async ValueTask<IProjectionBatch> BeginAsync(ProjectionBatchContext context, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        ObjectDisposedException.ThrowIf(_disposed, this);
        EnsureBoundIdentity(context.Identity);
        _database.RequireWritable();
        var key = GetProjectionKey(context.Identity);
        var versionState = _versionState;

        if (_version is not null && versionState?.Identity != context.Identity)
            throw new InvalidOperationException("Prepare the configured Cassie projection version before starting a batch.");

        await _activity.EnterBatchAsync(ct).ConfigureAwait(false);
        CassieConnection? connection = null;
        CassieTransaction? transaction = null;

        try
        {
            await _database.InitializeAsync(ct).ConfigureAwait(false);
            connection = await _database.DataSource.OpenConnectionAsync(ct).ConfigureAwait(false);
            transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct)
                .ConfigureAwait(false);
            var policy = _database.WritePolicy switch
            {
                CassieProjectionWritePolicy.CassieDefault => null,
                CassieProjectionWritePolicy.Replayable => "replayable",
                _ => throw new InvalidOperationException("Unsupported Cassie projection write policy.")
            };

            if (policy is not null)
            {
                await using var declare = Command(connection, transaction,
                    $"SET LOCAL cassie.projection_write_mode = '{policy}'");
                _ = await declare.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            var checkpoint = await ReadCheckpointAsync(connection, transaction, key, ct).ConfigureAwait(false);

            if (checkpoint is null)
            {
                if (context.Checkpoint.Cursor.Value is not null and not "")
                    throw new ProjectionConcurrencyException("The Cassie projection checkpoint changed; reload progress.");

                await using var create = Command(connection, transaction,
                    $"INSERT INTO {_database.CheckpointTable} (identity, cursor, revision) VALUES (@identity, '', 0) ON CONFLICT (identity) DO NOTHING",
                    ("identity", key));
                var inserted = await create.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                checkpoint = inserted == 1
                    ? ("", 0L, null)
                    : await ReadCheckpointAsync(connection, transaction, key, ct).ConfigureAwait(false)
                      ?? throw new ProjectionConcurrencyException("Cassie could not initialize the projection checkpoint; reload progress.");
            }

            if (checkpoint.Value.Cursor != (context.Checkpoint.Cursor.Value ?? ""))
                throw new ProjectionConcurrencyException("The Cassie projection checkpoint changed; reload progress.");

            var session = new Session(this, connection, transaction, context.Identity, key, checkpoint.Value.Revision, versionState, ct);
            ObjectDisposedException.ThrowIf(_disposed, this);
            _active = session;
            return session;
        }
        catch (Exception original)
        {
            try
            {
                await ReleaseAsync(connection, transaction).ConfigureAwait(false);
            }
            catch (Exception cleanup)
            {
                original.Data["Portia.CleanupException"] = cleanup;
            }

            _active = null;
            _activity.ExitBatch();

            if (original is CassieException { Kind: CassieFailureKind.TransactionConflict } conflict)
                throw new ProjectionConcurrencyException("Cassie rejected concurrent projection initialization.", conflict);

            throw;
        }
    }

    async ValueTask<(string Cursor, long Revision, DomainEventPosition? Source)?> ReadCheckpointAsync(
        CassieConnection connection,
        CassieTransaction? transaction,
        string key,
        CancellationToken ct
    )
    {
        await using var read = Command(connection, transaction,
            $"SELECT cursor, revision, source_event FROM {_database.CheckpointTable} WHERE identity = @identity", ("identity", key));
        await using var values = await read.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await values.ReadAsync(ct).ConfigureAwait(false) ? (values.GetString(0), values.GetInt64(1), DecodeSource(values, 2)) : null;
    }

    /// <summary>Discards a leaked batch when its repository scope ends.</summary>
    public virtual async ValueTask DisposeAsync()
    {
        if (_disposed)
            return;

        _disposed = true;

        if (_active is { } session)
            await session.DisposeAsync().ConfigureAwait(false);

        GC.SuppressFinalize(this);
    }

    void IProjectorBoundStore.EnsureServes(CheckpointIdentity identity) => EnsureBoundIdentity(identity);

    void IProjectorBoundStore.EnsureWritable() => _database.RequireWritable();

    void EnsureBoundIdentity(CheckpointIdentity identity)
    {
        if (identity.ComponentName != _componentName)
            throw new InvalidOperationException($"Repository '{GetType().Name}' serves projector '{_componentName}' but was given workload '{identity.ComponentName}'.");

        if (_boundProjection is { } bound)
        {
            var configured = identity.Pattern.IsTenantTemplate
                ? identity.BindTenant(new TenantId(bound.Pattern.Realm))
                : identity;

            if (configured != bound)
                throw new InvalidOperationException($"Cassie repository '{GetType().Name}' is bound to '{bound}', but the projector uses '{configured}'.");
        }
    }

    void EnsureServes(CheckpointIdentity identity)
    {
        ArgumentNullException.ThrowIfNull(identity);

        if (identity.ComponentName != _componentName || identity.Pattern.IsTenantTemplate)
        {
            throw new ArgumentException("Use this repository's registered projector name and a bound stream pattern.",
                nameof(identity));
        }

        if (_boundProjection is { } bound && bound.Pattern != identity.Pattern)
            throw new ArgumentException("Use the stream pattern bound to this repository.", nameof(identity));
    }

    internal static CassieCommand Command(
        CassieConnection connection,
        CassieTransaction? transaction,
        string sql,
        params (string Name, object Value)[] parameters
    )
    {
        var command = connection.CreateCommand();
        command.CommandText = sql;
        command.Transaction = transaction;

        foreach (var parameter in parameters)
            _ = command.Parameters.Add(new CassieParameter { ParameterName = parameter.Name, Value = parameter.Value });

        return command;
    }

    static async ValueTask ReleaseAsync(CassieConnection? connection, CassieTransaction? transaction)
    {
        Exception? failure = null;

        if (transaction is not null)
        {
            if (transaction.Outcome == CassieTransactionOutcome.Active)
            {
                try
                {
                    await transaction.RollbackAsync().ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    failure = ex;
                }
            }

            try
            {
                await transaction.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                failure = failure is null ? ex : new AggregateException(failure, ex);
            }
        }


        if (connection is not null)
        {
            try
            {
                await connection.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                failure = failure is null ? ex : new AggregateException(failure, ex);
            }
        }

        if (failure is not null)
            ExceptionDispatchInfo.Capture(failure).Throw();
    }

    sealed class Session : IProjectionBatch, IProjectionCommitEvidence
    {
        readonly CassieProjectionStore _owner;
        readonly long _revision;
        readonly VersionState? _versionState;
        int _disposed;
        int _finished;
        bool _commitStarted;

        public Session(
            CassieProjectionStore owner,
            CassieConnection connection,
            CassieTransaction transaction,
            CheckpointIdentity identity,
            string key,
            long revision,
            VersionState? versionState,
            CancellationToken ct
        )
        {
            _owner = owner;
            Connection = connection;
            Transaction = transaction;
            Key = key;
            _revision = revision;
            _versionState = versionState;
            Writes = new ProjectionWriteBatch(identity, owner._writeOwner, this, ct);
        }

        public CassieConnection Connection { get; }
        public CassieTransaction Transaction { get; }
        public string Key { get; }
        public ProjectionWriteBatch Writes { get; }
        public DomainEventPosition? Source { get; set; }

        public ProjectionCommitOutcome CommitOutcome => Transaction.Outcome switch
        {
            CassieTransactionOutcome.Committed when _commitStarted => ProjectionCommitOutcome.Committed,
            CassieTransactionOutcome.Unconfirmed when _commitStarted => ProjectionCommitOutcome.Unconfirmed,
            _ => ProjectionCommitOutcome.NotCommitted
        };

        public async ValueTask CommitAsync(ProjectionCheckpoint checkpoint, CancellationToken ct = default)
        {
            if (Volatile.Read(ref _disposed) != 0 || Interlocked.Exchange(ref _finished, 1) != 0)
                throw new InvalidOperationException("This projection batch has already finished.");

            Writes.Close();

            try
            {
                await _owner.FenceVersionWriteAsync(Connection, Transaction, _versionState, checkpoint, ct).ConfigureAwait(false);
                await using var command = Command(Connection, Transaction,
                    $"UPDATE {_owner._database.CheckpointTable} SET cursor = @cursor, revision = revision + 1, source_event = @source "
                    + "WHERE identity = @identity AND revision = @revision",
                    ("cursor", checkpoint.Cursor.Value ?? ""), ("source", EncodeSource(Source) ?? (object)DBNull.Value),
                    ("identity", Key), ("revision", _revision));

                if (await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false) != 1)
                {
                    throw new ProjectionConcurrencyException(
                        "The Cassie projection checkpoint changed; reload progress.");
                }

                _commitStarted = true;
                await Transaction.CommitAsync(ct).ConfigureAwait(false);
            }
            catch (CassieException ex) when (ex.Kind == CassieFailureKind.TransactionConflict &&
                                             CommitOutcome == ProjectionCommitOutcome.NotCommitted)
            {
                throw new ProjectionConcurrencyException("Cassie rejected a concurrent projection commit.", ex);
            }
        }

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;

            Writes.Close();

            try
            {
                await ReleaseAsync(Connection, Transaction).ConfigureAwait(false);
            }
            finally
            {
                _owner._active = null;
                _owner._activity.ExitBatch();
            }
        }
    }
}
