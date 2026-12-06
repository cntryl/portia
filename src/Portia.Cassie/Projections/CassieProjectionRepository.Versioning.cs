using Cntryl.Cassie.Commands;
using Cntryl.Cassie.Connection;
using Cntryl.Cassie.Data;

namespace Cntryl.Portia;

public abstract partial class CassieProjectionRepository
{
    readonly long? _version;
    readonly string? _schemaIdentity;
    readonly Func<CassieConnection, CancellationToken, ValueTask>? _prepareSchema;
    VersionState? _versionState;

    /// <summary>Configures an isolated application schema for an automatically activated projection version.</summary>
    /// <param name="database">Shared Cassie connection and metadata initialization.</param>
    /// <param name="componentName">The stable projector name shared by all versions.</param>
    /// <param name="version">The positive, increasing projection version.</param>
    /// <param name="schemaIdentity">A stable name for the exclusive physical objects owned by this generation.</param>
    /// <param name="prepareSchema">Creates the generation's objects. Repeating preparation must be safe.</param>
    protected CassieProjectionRepository(
        CassieProjectionDatabase database,
        string componentName,
        long version,
        string schemaIdentity,
        Func<CassieConnection, CancellationToken, ValueTask> prepareSchema
    ) : this(database, componentName)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(version);
        ArgumentException.ThrowIfNullOrWhiteSpace(schemaIdentity);
        ArgumentNullException.ThrowIfNull(prepareSchema);
        _version = version;
        _schemaIdentity = schemaIdentity;
        _prepareSchema = prepareSchema;
    }

    /// <summary>Opens the configured generation for query once its activation is committed.</summary>
    /// <param name="pattern">The same bound source the projector reads.</param>
    /// <param name="ct">Cancels opening the read or loading readiness.</param>
    /// <returns>The read session, or a retryable unavailable result.</returns>
    protected async ValueTask<Result<CassieProjectionReadSession>> OpenVersionedReadAsync(
        EventStreamPattern pattern,
        CancellationToken ct = default
    )
    {
        if (_version is null)
            throw new InvalidOperationException("Configure a version for this projection repository.");

        var key = GetProjectionKey(new CheckpointIdentity(_componentName, pattern));
        await _database.InitializeVersionsAsync(ct).ConfigureAwait(false);
        var read = await OpenReadCoreAsync(ct).ConfigureAwait(false);

        try
        {
            await using var command = read.CreateCommand(
                $"SELECT active_binding FROM {_database.VersionTable} WHERE identity = @identity AND active = @version");
            _ = command.Parameters.Add(new CassieParameter { ParameterName = "identity", Value = key });
            _ = command.Parameters.Add(new CassieParameter { ParameterName = "version", Value = _version.Value });

            if (await command.ExecuteScalarAsync(ct).ConfigureAwait(false) is string binding && binding == _schemaIdentity)
            {
                read.VersionedIdentity = GetVersionedProjectionIdentity(pattern);
                return Result<CassieProjectionReadSession>.Success(read);
            }
        }
        catch
        {
            await read.DisposeAsync().ConfigureAwait(false);
            throw;
        }

        await read.DisposeAsync().ConfigureAwait(false);
        return Result<CassieProjectionReadSession>.Failure(RequestError.Unavailable(
            $"Projection '{_componentName}' version {_version} is unavailable."));
    }

    /// <summary>Builds the configured generation's key for an application query predicate.</summary>
    /// <param name="pattern">The query's bound source.</param>
    /// <returns>The key used by writes for the same version and pattern.</returns>
    protected string GetVersionedProjectionKey(EventStreamPattern pattern) =>
        GetProjectionKey(GetVersionedProjectionIdentity(pattern));

    /// <summary>Builds the configured generation's identity for a typed read once that generation is ready.</summary>
    /// <param name="pattern">The query's bound source.</param>
    /// <returns>The identity that scopes the configured generation's reads and writes.</returns>
    protected CheckpointIdentity GetVersionedProjectionIdentity(EventStreamPattern pattern)
    {
        var version = _version ?? throw new InvalidOperationException("Configure a version for this projection repository.");
        return new CheckpointIdentity(_componentName, pattern, CheckpointIdentity.VersionId(version));
    }

    async ValueTask IVersionedProjectionStore.PrepareVersionAsync(
        CheckpointIdentity identity,
        long version,
        ProjectionVersionOwner owner,
        IDomainEventReader reader,
        CancellationToken ct
    )
    {
        if (_version != version || reader is not IProjectionRebuildSource source)
        {
            throw new NotSupportedException(
                "Versioned Cassie processing requires a matching repository version and a replay-capable source.");
        }

        var key = GetProjectionKey(new CheckpointIdentity(identity.ComponentName, identity.Pattern));
        await _database.InitializeVersionsAsync(ct).ConfigureAwait(false);
        await using var connection = await _database.DataSource.OpenConnectionAsync(ct).ConfigureAwait(false);
        var row = await ReadVersionAsync(connection, key, ct).ConfigureAwait(false);

        if (row is { } observed && (observed.Requested > version ||
                observed.Requested == version && observed.Binding != _schemaIdentity ||
                observed.Owner == owner.Id && observed.Requested != version))
        {
            throw VersionChanged();
        }

        var target = row?.Requested == version
            ? row.Target : await source.CaptureRebuildTargetAsync(identity.Pattern, ct).ConfigureAwait(false);
        var prepareSchema = row?.Active != version &&
            await ClaimSchemaAsync(connection, identity, version, ct).ConfigureAwait(false);

        if (row?.Owner != owner.Id)
        {
            var fence = checked((row?.Fence ?? 0) + 1);

            if (owner.Fence is { } attempted && attempted != fence)
                throw VersionChanged();

            ct.ThrowIfCancellationRequested();
            owner.Fence = fence;
            await using var claim = row is null
                ? Command(connection, null,
                    $"INSERT INTO {_database.VersionTable} (identity, requested, binding, active, active_binding, target, owner, fence, write_count, reached) "
                    + "VALUES (@identity, @version, @binding, 0, '', @target, @owner, @fence, 0, FALSE) ON CONFLICT (identity) DO NOTHING",
                    ("identity", key), ("version", version), ("binding", _schemaIdentity!),
                    ("target", target.Value ?? ""), ("owner", owner.Id), ("fence", fence))
                : row.Requested == version
                    ? Command(connection, null,
                        $"UPDATE {_database.VersionTable} SET owner = @owner, fence = @fence "
                        + "WHERE identity = @identity AND fence = @expected",
                        ("owner", owner.Id), ("fence", fence), ("identity", key), ("expected", row.Fence))
                    : Command(connection, null,
                        $"UPDATE {_database.VersionTable} SET requested = @version, binding = @binding, target = @target, "
                        + "owner = @owner, fence = @fence, reached = FALSE WHERE identity = @identity AND fence = @expected",
                        ("version", version), ("binding", _schemaIdentity!), ("target", target.Value ?? ""),
                        ("owner", owner.Id), ("fence", fence), ("identity", key), ("expected", row.Fence));

            if (await claim.ExecuteNonQueryAsync(ct).ConfigureAwait(false) != 1)
                throw VersionChanged();

            row = new VersionRow(version, _schemaIdentity!, row?.Active ?? 0, target, owner.Id, fence);
        }

        owner.Fence = row.Fence;

        if (prepareSchema)
            await PrepareSchemaAsync(connection, ct).ConfigureAwait(false);

        _versionState = new VersionState(identity, key, row, source);
    }

    async ValueTask<VersionRow?> ReadVersionAsync(CassieConnection connection, string key, CancellationToken ct)
    {
        await using var select = Command(connection, null,
            $"SELECT requested, binding, active, target, owner, fence FROM {_database.VersionTable} WHERE identity = @identity",
            ("identity", key));
        await using var row = await select.ExecuteReaderAsync(ct).ConfigureAwait(false);

        if (!await row.ReadAsync(ct).ConfigureAwait(false))
            return null;

        var target = row.GetString(3);
        return new VersionRow(row.GetInt64(0), row.GetString(1), row.GetInt64(2),
            target.Length == 0 ? EventCursor.Start : new EventCursor(target), row.GetString(4), row.GetInt64(5));
    }

    async ValueTask<bool> ClaimSchemaAsync(
        CassieConnection connection,
        CheckpointIdentity identity,
        long version,
        CancellationToken ct
    )
    {
        var schema = _schemaIdentity!;
        await using var claim = Command(connection, null,
            $"INSERT INTO {_database.SchemaTable} (identity, component, version, ready) "
            + "VALUES (@identity, @component, @version, FALSE) ON CONFLICT (identity) DO NOTHING",
            ("identity", schema), ("component", identity.ComponentName), ("version", version));
        _ = await claim.ExecuteNonQueryAsync(ct).ConfigureAwait(false);

        await using var read = Command(connection, null,
            $"SELECT component, version, ready FROM {_database.SchemaTable} WHERE identity = @identity",
            ("identity", schema));
        await using var row = await read.ExecuteReaderAsync(ct).ConfigureAwait(false);

        if (!await row.ReadAsync(ct).ConfigureAwait(false) ||
            row.GetString(0) != identity.ComponentName || row.GetInt64(1) != version)
        {
            throw new InvalidOperationException($"Physical projection binding '{schema}' belongs to a different generation.");
        }

        return !row.GetBoolean(2);
    }

    async ValueTask PrepareSchemaAsync(CassieConnection connection, CancellationToken ct)
    {
        await _prepareSchema!(connection, ct).ConfigureAwait(false);
        await using var receipt = Command(connection, null,
            $"UPDATE {_database.SchemaTable} SET ready = TRUE WHERE identity = @identity",
            ("identity", _schemaIdentity!));
        _ = await receipt.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    async ValueTask IVersionedProjectionStore.ActivateVersionAsync(
        ProjectionCheckpoint checkpoint,
        bool sourceDrained,
        CancellationToken ct
    )
    {
        var state = _versionState ?? throw new InvalidOperationException("Prepare the projection version before activation.");

        if (state.Row.Active == state.Row.Requested)
            return;

        if (state.Source.Compare(state.Identity.Pattern, checkpoint.Cursor, state.Row.Target) < 0)
        {
            if (sourceDrained)
                throw new InvalidOperationException($"Projection '{_componentName}' could not replay through its recorded source end.");

            return;
        }

        await using var connection = await _database.DataSource.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(ct).ConfigureAwait(false);
        var committed = await ReadCheckpointAsync(connection, transaction, GetProjectionKey(state.Identity), ct)
            .ConfigureAwait(false);

        if ((committed?.Cursor ?? "") != (checkpoint.Cursor.Value ?? ""))
            throw VersionChanged();

        await using var select = Command(connection, transaction,
            $"UPDATE {_database.VersionTable} SET active = @requested, active_binding = @binding "
            + "WHERE identity = @identity AND requested = @requested AND fence = @fence AND (reached = TRUE OR target = '')",
            ("requested", state.Row.Requested), ("binding", state.Row.Binding),
            ("identity", state.Key), ("fence", state.Row.Fence));

        if (await select.ExecuteNonQueryAsync(ct).ConfigureAwait(false) != 1)
            throw VersionChanged();

        await transaction.CommitAsync(ct).ConfigureAwait(false);
    }

    async ValueTask FenceVersionWriteAsync(
        CassieConnection connection,
        CassieTransaction transaction,
        ProjectionCheckpoint checkpoint,
        CancellationToken ct
    )
    {
        if (_versionState is not { } state)
            return;

        var reached = state.Source.Compare(state.Identity.Pattern, checkpoint.Cursor, state.Row.Target) >= 0;
        await using var fence = Command(connection, transaction,
            $"UPDATE {_database.VersionTable} SET write_count = write_count + 1, reached = @reached "
            + "WHERE identity = @identity AND requested = @requested AND fence = @fence",
            ("identity", state.Key), ("requested", state.Row.Requested), ("fence", state.Row.Fence), ("reached", reached));

        if (await fence.ExecuteNonQueryAsync(ct).ConfigureAwait(false) != 1)
            throw VersionChanged();
    }

    ProjectionConcurrencyException VersionChanged() =>
        new($"Projection '{_componentName}' no longer owns the requested generation or its schema binding has changed.");

    sealed record VersionRow(long Requested, string Binding, long Active, EventCursor Target, string Owner, long Fence);

    sealed record VersionState(CheckpointIdentity Identity, string Key, VersionRow Row, IProjectionRebuildSource Source);
}
