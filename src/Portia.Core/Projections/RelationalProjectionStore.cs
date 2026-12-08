using System.Data;
using System.Data.Common;

namespace Cntryl.Portia;

/// <summary>Coordinates a relational projection and its checkpoint in one ADO.NET transaction.</summary>
/// <remarks>
///     A scoped adapter supplies its database's checkpoint commands and uses the batch command
///     methods for application writes. Portia owns the transaction's lifetime. The provider
///     must discard pending work when the transaction and connection close.
/// </remarks>
public abstract class RelationalProjectionStore : IProjectionStore, IProjectorBoundStore
{
    readonly string _componentName;
    readonly IsolationLevel _isolationLevel;
    Batch? _active;
    int _batchOpen;

    /// <summary>Creates a store for one projector and its transaction isolation level.</summary>
    protected RelationalProjectionStore(DbDataSource dataSource, string componentName, IsolationLevel isolationLevel)
    {
        DataSource = dataSource ?? throw new ArgumentNullException(nameof(dataSource));
        _componentName = IdentityText.Require(componentName, nameof(componentName));
        _isolationLevel = isolationLevel;
    }

    /// <summary>Gets the configured source of ADO.NET connections.</summary>
    protected DbDataSource DataSource { get; }

    /// <summary>Gets the identity whose data and progress the current batch can write.</summary>
    protected CheckpointIdentity BatchIdentity => Active.Identity;

    /// <summary>Executes an application command inside the active projection batch.</summary>
    protected async ValueTask<int> ExecuteBatchAsync(
        string sql,
        IReadOnlyList<(string Name, object? Value)> parameters,
        CancellationToken ct
    )
    {
        await using var command = CreateBatchCommand();
        Bind(command, sql, parameters);
        return await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Reads application data inside the active projection batch.</summary>
    /// <remarks>The callback consumes results before Portia closes the reader.</remarks>
    protected async ValueTask<T> QueryBatchAsync<T>(
        string sql,
        IReadOnlyList<(string Name, object? Value)> parameters,
        Func<DbDataReader, CancellationToken, ValueTask<T>> read,
        CancellationToken ct
    )
    {
        ArgumentNullException.ThrowIfNull(read);
        await using var command = CreateBatchCommand();
        Bind(command, sql, parameters);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await read(reader, ct).ConfigureAwait(false);
    }

    DbCommand CreateBatchCommand()
    {
        var transaction = Active.Transaction;
        var connection = transaction.Connection ?? throw new InvalidOperationException("The projection transaction has no connection.");
        return connection.CreateCommand();
    }

    void Bind(DbCommand command, string sql, IReadOnlyList<(string Name, object? Value)> parameters)
    {
        command.Transaction = Active.Transaction;
        command.CommandText = sql;

        foreach (var (name, value) in parameters)
        {
            var parameter = command.CreateParameter();
            parameter.ParameterName = name;
            parameter.Value = value ?? DBNull.Value;
            _ = command.Parameters.Add(parameter);
        }
    }

    Batch Active => _active is { Finished: false } batch
        ? batch
        : throw new InvalidOperationException("A projection batch must be open to stage writes.");

    /// <summary>Reads committed progress, returning the origin if the checkpoint is absent.</summary>
    protected abstract ValueTask<ProjectionCheckpoint> ReadCheckpointAsync(
        DbConnection connection,
        CheckpointIdentity identity,
        CancellationToken ct
    );

    /// <summary>
    ///     Acquires write authority for the identity and returns the checkpoint in the same transaction.
    ///     Create the initial row if needed. The authority must prevent a competing writer from
    ///     advancing the checkpoint until this transaction finishes.
    /// </summary>
    protected abstract ValueTask<ProjectionCheckpoint> LockCheckpointAsync(
        DbTransaction transaction,
        CheckpointIdentity identity,
        CancellationToken ct
    );

    /// <summary>Stages progress and returns whether the locked checkpoint was updated.</summary>
    protected abstract ValueTask<bool> WriteCheckpointAsync(
        DbTransaction transaction,
        CheckpointIdentity identity,
        ProjectionCheckpoint checkpoint,
        CancellationToken ct
    );

    /// <inheritdoc />
    public async ValueTask<ProjectionCheckpoint> LoadCheckpointAsync(CheckpointIdentity identity, CancellationToken ct = default)
    {
        EnsureIdentity(identity);
        await using var connection = await DataSource.OpenConnectionAsync(ct).ConfigureAwait(false);
        return await ReadCheckpointAsync(connection, identity, ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask<IProjectionBatch> BeginAsync(ProjectionBatchContext context, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        EnsureIdentity(context.Identity);

        if (Interlocked.CompareExchange(ref _batchOpen, 1, 0) != 0)
            throw new InvalidOperationException("This store already has an open projection batch.");

        DbConnection? connection = null;
        DbTransaction? transaction = null;

        try
        {
            connection = await DataSource.OpenConnectionAsync(ct).ConfigureAwait(false);
            transaction = await connection.BeginTransactionAsync(_isolationLevel, ct).ConfigureAwait(false);
            var current = await LockCheckpointAsync(transaction, context.Identity, ct).ConfigureAwait(false);

            if (current != context.Checkpoint)
                throw new ProjectionConcurrencyException("The projection checkpoint changed. Reload progress before replay.");

            var batch = new Batch(this, connection, transaction, context.Identity);
            _active = batch;
            return batch;
        }
        catch (Exception error)
        {
            try
            {
                await ReleaseAsync(connection, transaction).ConfigureAwait(false);
            }
            catch (Exception cleanup)
            {
                error.Data["Portia.CleanupException"] = cleanup;
            }
            finally
            {
                Volatile.Write(ref _batchOpen, 0);
            }

            throw;
        }
    }

    void EnsureIdentity(CheckpointIdentity identity)
    {
        ArgumentNullException.ThrowIfNull(identity);
        EnsureServes(identity.ComponentName);

        if (identity.Pattern.IsTenantTemplate)
            throw new ArgumentException("Bind the projection identity to a tenant before accessing its store.", nameof(identity));
    }

    void IProjectorBoundStore.EnsureServes(CheckpointIdentity identity) => EnsureServes(identity.ComponentName);

    void EnsureServes(string componentName)
    {
        if (!string.Equals(componentName, _componentName, StringComparison.Ordinal))
            throw new InvalidOperationException($"The relational store serves projector '{_componentName}', not '{componentName}'.");
    }

    static async ValueTask ReleaseAsync(DbConnection? connection, DbTransaction? transaction)
    {
        try
        {
            if (transaction is not null)
                await transaction.DisposeAsync().ConfigureAwait(false);
        }
        finally
        {
            if (connection is not null)
                await connection.DisposeAsync().ConfigureAwait(false);
        }
    }

    sealed class Batch(RelationalProjectionStore store, DbConnection connection, DbTransaction transaction, CheckpointIdentity identity)
        : IProjectionBatch, IProjectionCommitEvidence
    {
        int _finished;
        int _disposed;

        public DbTransaction Transaction => transaction;
        public CheckpointIdentity Identity => identity;
        public bool Finished => Volatile.Read(ref _finished) != 0;
        public ProjectionCommitOutcome CommitOutcome { get; private set; }

        public async ValueTask CommitAsync(ProjectionCheckpoint checkpoint, CancellationToken ct = default)
        {
            if (Interlocked.Exchange(ref _finished, 1) != 0)
                throw new InvalidOperationException("This projection batch has already finished.");

            if (!await store.WriteCheckpointAsync(transaction, identity, checkpoint, ct).ConfigureAwait(false))
                throw new ProjectionConcurrencyException("The locked projection checkpoint is missing.");

            CommitOutcome = ProjectionCommitOutcome.Unconfirmed;
            await transaction.CommitAsync(ct).ConfigureAwait(false);
            CommitOutcome = ProjectionCommitOutcome.Committed;
        }

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;

            Volatile.Write(ref _finished, 1);
            store._active = null;

            try
            {
                await ReleaseAsync(connection, transaction).ConfigureAwait(false);
            }
            finally
            {
                Volatile.Write(ref store._batchOpen, 0);
            }
        }
    }
}
